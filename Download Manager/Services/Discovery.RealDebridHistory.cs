using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private sealed record RealDebridHistoryItem(RealDebridDownload Download, long? Size, Uri Source);
    private static readonly Regex RealDebridDirectPath = new(@"\A/dl?/[A-Za-z0-9_]+(?:/.*)?\z", RegexOptions.CultureInvariant);

    internal static bool IsRealDebridHistory(Uri source) => IsWeb(source) && source.IsDefaultPort && source.UserInfo.Length == 0 &&
        source.Host is (RealDebrid or "www.real-debrid.com") &&
        source.AbsolutePath.TrimEnd('/') == "/downloads" && source.Query.Length == 0;

    private async Task<Package> DiscoverRealDebridHistory(Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account?.Provider != RealDebrid || !account.Enabled || string.IsNullOrWhiteSpace(account.Name))
            throw new InvalidDataException("Choose a saved Real-Debrid account to find its download history.");

        var entries = await ReadRealDebridHistory(account, token);
        var package = new Package { Source = source, Destination = destination, Name = "Real-Debrid Downloads", Account = account };
        foreach (var entry in entries)
        {
            package.Files.Add(new DownloadFile
            {
                Name = entry.Download.OriginalName, Category = FileNames.Category(entry.Download.OriginalName),
                Url = entry.Source ?? source, Size = entry.Size, RealDebrid = entry.Download,
                RealDebridAccountName = account.Name, RequiresAccount = true
            });
        }
        if (package.Files.Count == 0) throw new InvalidDataException("Real-Debrid did not list any downloadable history.");
        package.SetAccountStatus(AccountState.Connected);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedRealDebridFile(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (account?.Provider != RealDebrid || !account.Enabled || string.IsNullOrWhiteSpace(account.Name) ||
            string.IsNullOrEmpty(account.ProtectedRealDebridAuthorization) || file.FileAccount?.Matches(account) == false ||
            file.RealDebridAccountName != null && !string.Equals(file.RealDebridAccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        var addresses = ReadSavedCrawlerValues(descriptor, properties, "real-debrid.comdirectlink")
            .Select(DirectHttpAddress).Prepend(file.RealDebrid?.Address).Append(file.Url)
            .Where(link => link is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
                IsWeb(link) && IsRealDebridDownloadHost(link) && RealDebridDirectPath.IsMatch(link.AbsolutePath))
            .Select(JPublicAddress).Distinct().Take(2).ToArray();
        string historyId = string.IsNullOrWhiteSpace(file.RealDebrid?.Id) ? null : file.RealDebrid.Id;
        if (addresses.Length > 1 && string.IsNullOrEmpty(historyId)) return null;
        var address = addresses.FirstOrDefault();
        bool IsOriginal(Uri link) => link != null && RealDebridExternalSource(link);
        var retained = ReadSavedCrawlerValues(descriptor, properties, "URL", "url", "mainlink", "URL_CONTENT",
            "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER").Select(DirectHttpAddress).Where(IsOriginal);
        var sources = ReadQueuedStreamPages(file, source, IsOriginal)
            .Concat(retained)
            .Select(link => new UriBuilder(link) { Fragment = "" }.Uri).Distinct().Take(2).ToArray();
        if (sources.Length > 1) return null;
        var original = sources.SingleOrDefault();

        try
        {
            if (address != null || !string.IsNullOrEmpty(historyId))
            {
                var exact = (await ReadRealDebridHistory(account, token,
                    string.IsNullOrEmpty(historyId) ? address : null, id: historyId)).SingleOrDefault();
                if (exact != null && (original == null || exact.Source == null || exact.Source == original) &&
                    string.Equals(FileNames.Safe(exact.Download.OriginalName), FileNames.Safe(file.RealDebrid?.OriginalName ?? file.Name),
                        StringComparison.OrdinalIgnoreCase) &&
                    (!file.Size.HasValue || file.HasEstimatedSize || file.Size == exact.Size))
                    return Restore(exact.Download, exact.Size, exact.Source ?? original ?? exact.Download.Address);
            }
            if (original == null || file.Size is not > 0 || file.HasEstimatedSize) return null;
            var history = await ReadRealDebridHistory(account, token, original: original);
            var matches = history.Where(entry => Match(entry.Download.OriginalName, entry.Size)).Take(2).ToArray();
            if (matches.Length == 1) return Restore(matches[0].Download, matches[0].Size, original);
            if (matches.Length > 1) return null;
            var packages = await DiscoverViaRealDebrid(original, destination, account, token);
            var recovered = packages.SelectMany(package => package.Files)
                .Where(candidate => candidate.Url == original && Match(candidate.Name, candidate.Size)).Take(2).ToArray();
            return recovered.Length == 1 ? Restore(recovered[0].RealDebrid, recovered[0].Size, original) : null;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException or ArgumentException)
        {
            return null;
        }

        bool Match(string name, long? size) => size == file.Size &&
            string.Equals(FileNames.Safe(name), FileNames.Safe(file.Name), StringComparison.OrdinalIgnoreCase);

        DownloadFile Restore(RealDebridDownload download, long? size, Uri originalAddress) => new()
        {
            Name = file.Name, Category = file.Category, Url = originalAddress, Size = size, RelativeFolder = file.RelativeFolder,
            Checksum = QueuedChecksum(file, properties), RealDebrid = download,
            RealDebridAccountName = account.Name, RequiresAccount = true
        };
    }

    private async Task<List<RealDebridHistoryItem>> ReadRealDebridHistory(SavedAccount account, CancellationToken token,
        Uri address = null, Uri original = null, string id = null)
    {
        const int pageSize = 100;
        var entries = new List<RealDebridHistoryItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string bearer = await RealDebridToken(account, token);
        for (long offset = 0; ;)
        {
            var api = new Uri(RealDebridApi, string.Format(CultureInfo.InvariantCulture, "downloads?offset={0}&limit={1}", offset, pageSize));
            var (rows, total) = await ReadRealDebridListPage(api, bearer, token);
            if (rows == null)
            {
                bearer = await RealDebridToken(account, token, rejectedToken: bearer);
                (rows, total) = await ReadRealDebridListPage(api, bearer, token);
            }
            if (rows == null) throw new InvalidDataException("Real-Debrid did not accept the saved authorization.");

            int newRows = 0;
            foreach (var row in rows.OfType<Dictionary<string, object>>())
            {
                string rowId = Get(row, "id");
                if (string.IsNullOrEmpty(rowId) || !seen.Add(rowId)) continue;
                newRows++;
                if (id != null && rowId != id) continue;
                if (ReadRealDebridLink(row, bearer) is not { } item ||
                    address != null && item.Download.Address != address)
                    continue;

                Uri source = Uri.TryCreate(Get(row, "link"), UriKind.Absolute, out var supplied) && RealDebridExternalSource(supplied) &&
                    !Uri.UnescapeDataString(supplied.AbsoluteUri).Contains(bearer) ? new UriBuilder(supplied) { Fragment = "" }.Uri : null;
                if (original != null && source != original) continue;
                entries.Add(new RealDebridHistoryItem(item.Download, item.Size, source));
                if (address != null || id != null) return entries;
            }

            offset += rows.Count;
            if (total.HasValue ? offset >= total : rows.Count < pageSize) return entries;
            if (newRows == 0) throw new InvalidDataException("Real-Debrid repeated a history page before the end of the list.");
        }
    }

    private async Task<(IList Rows, long? Total)> ReadRealDebridListPage(Uri api, string bearer, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, api);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return (null, null);
        response.EnsureSuccessStatusCode();

        long? total = response.Headers.TryGetValues("X-Total-Count", out var values) &&
            long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count >= 0
            ? count : null;
        var result = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(await ReadText(response.Content, token));
        if (result is not IList rows) throw new InvalidDataException("Real-Debrid did not return a list page.");
        return (rows, total);
    }
}
