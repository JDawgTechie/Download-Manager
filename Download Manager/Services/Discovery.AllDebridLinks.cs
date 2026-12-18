using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal static bool IsAllDebridLinks(Uri source) => IsWeb(source) && source.IsDefaultPort && source.UserInfo.Length == 0 &&
        source.Host is (AllDebrid or "www.alldebrid.com") && source.AbsolutePath.TrimEnd('/') == "/links" && source.Query.Length == 0;

    private static IEnumerable<(Uri Source, string Name, long? Size)> ReadAllDebridListedLinks(
        Dictionary<string, object> result, string key)
    {
        if (!result.TryGetValue("links", out var value) || value is not IList rows) yield break;
        foreach (var row in rows.OfType<Dictionary<string, object>>())
        {
            if (!Uri.TryCreate(Get(row, "link"), UriKind.Absolute, out var link) || !IsAllDebridSource(link) ||
                Uri.UnescapeDataString(link.AbsoluteUri).IndexOf(key, StringComparison.Ordinal) >= 0)
                continue;
            string name = Get(row, "filename");
            if (!IsAllDebridName(name)) continue;
            yield return (new UriBuilder(link) { Fragment = "" }.Uri, name, Number(row, "size"));
        }
    }

    private async Task<Package> DiscoverAllDebridLinks(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string key = AllDebridKey(account);
        var package = new Package { Source = source, Name = "AllDebrid Links", Destination = destination, Account = account };
        var seen = new HashSet<Uri>();
        foreach (string list in new[] { "user/links", "user/history" })
        {
            var response = await ReadAllDebridApi(list, key, token);
            foreach (var entry in ReadAllDebridListedLinks(response, key))
            {
                if (!seen.Add(entry.Source)) continue;
                package.Files.Add(new DownloadFile
                {
                    Name = entry.Name, Url = entry.Source, Category = FileNames.Category(entry.Name), Size = entry.Size,
                    RequiresAccount = true, AllDebridFile = new AllDebridDownload(account.Name, entry.Name, null)
                });
            }
        }
        if (package.Files.Count == 0) throw new InvalidDataException("AllDebrid did not list any saved or recent files.");
        package.SetAccountStatus(AccountState.Connected);
        return package;
    }

    internal async Task<DownloadFile> PrepareListedAllDebridLink(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (file.AllDebridFile is not { Address: null, Pending: false } saved ||
            !string.Equals(saved.AccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Enable the saved AllDebrid account to prepare this link.");

        var unlocked = await PrepareAllDebridFile(file, account, token, allowPrompt: true);
        if (saved.Stream != null && file.HasEstimatedSize) return unlocked;
        bool delayed = unlocked.AllDebridFile.DelayedId != null;
        if (delayed && unlocked.AllDebridFile.OriginalName == file.Url.Host)
            unlocked.AllDebridFile = unlocked.AllDebridFile with { OriginalName = saved.OriginalName };
        if (unlocked.AllDebridFile.OriginalName != saved.OriginalName ||
            !(delayed && unlocked.Size == null) && !MatchesQueuedMetadata(file, unlocked, null))
            throw new InvalidDataException("AllDebrid did not return the file selected from its saved links.");
        return unlocked;
    }

    internal static bool HasSavedAllDebridLink(DownloadFile file) => file.EngineLink != null &&
        !string.IsNullOrEmpty(Get(ReadQueuedProperties(file), "alldebrid.comdirecturl"));

    private async Task<DownloadFile> ResolveQueuedAllDebrid(DownloadFile file, SavedAccount account, Uri packageSource,
        CancellationToken token, bool restoreDirect = false)
    {
        if (file.FileAccount?.Matches(account) == false || file.AllDebridFile?.AccountName is { } savedAccount &&
            !string.Equals(savedAccount, account?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var properties = ReadQueuedProperties(file);
        string savedLink = Get(properties, "alldebrid.comdirecturl");
        string checksum = QueuedChecksum(file, properties);

        try
        {
            string key = AllDebridKey(account);
            if (file.EngineHost == AllDebrid && file.Url != null && IsAllDebridMagnetFile(file.Url))
                return await ResolveQueuedAllDebridMagnetFile(file, packageSource, account, key, checksum, token);
            if (!file.Size.HasValue || file.HasEstimatedSize) return null;

            Uri Original(Uri value) =>
                value is { IsAbsoluteUri: true } && IsAllDebridSource(value) && !IsAllDebridMagnetFile(value) &&
                !Uri.UnescapeDataString(value.AbsoluteUri).Contains(key)
                    ? new UriBuilder(value) { Fragment = "" }.Uri : null;
            var confirmedSource = Original(file.Url) ?? Original(DirectHttpAddress(Get(properties, "URL_CONTENT")));
            var rememberedSource = Original(DirectHttpAddress(Get(properties, "URL_ORIGIN")));
            var packageLink = Original(packageSource);
            var source = confirmedSource ?? rememberedSource ?? packageLink;
            if (source == null)
            {
                var descriptor = ReadProviderJsonObject(file.EngineLink);
                var savedSources = new[] { "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER" }
                    .SelectMany(field => new[] { Get(descriptor, field), Get(properties, field) })
                    .Select(value => Original(DirectHttpAddress(value))).Where(value => value != null)
                    .Distinct().Take(2).ToArray();
                if (savedSources.Length == 1) source = savedSources[0];
            }
            bool requireDigest = source == null;
            if (requireDigest && (!restoreDirect || checksum?.Length is not (64 or 128) || !checksum.All(Uri.IsHexDigit)))
                return null;
            var address = ReadAllDebridAddress(savedLink, key);

            string selectedName = null;
            var matches = new HashSet<(Uri Source, string Name)>();
            foreach (string list in new[] { "user/links", "user/history" })
            {
                var result = await ReadAllDebridApi(list, key, token);
                foreach (var entry in ReadAllDebridListedLinks(result, key))
                    if (entry.Size == file.Size && (source == null
                        ? string.Equals(entry.Name, file.Name, StringComparison.OrdinalIgnoreCase) : entry.Source == source))
                        matches.Add((entry.Source, entry.Name));
                if (source != null && matches.Count > 0) break;
            }
            if (matches.Count > 1) return null;
            if (matches.Count == 1)
            {
                (source, selectedName) = matches.Single();
            }
            else if (source != null && source.Host != "redirect.alldebrid.com")
            {
                var info = await ReadAllDebridApi("link/infos", key, token, new Dictionary<string, string>
                {
                    ["link[]"] = source.AbsoluteUri
                });
                if (info.TryGetValue("infos", out var records) && records is IList { Count: 1 } rows &&
                    rows[0] is Dictionary<string, object> row && !row.ContainsKey("error") &&
                    Original(DirectHttpAddress(Get(row, "link"))) == source && Number(row, "size") == file.Size &&
                    IsAllDebridName(Get(row, "filename"))) selectedName = Get(row, "filename");
            }
            if (selectedName == null) return null;
            if ((restoreDirect || confirmedSource == null) &&
                !string.Equals(selectedName, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
            var replacement = new DownloadFile
            {
                Name = file.Name, Url = source, Category = file.Category, Size = file.Size, RequiresAccount = true,
                Checksum = checksum, RelativeFolder = file.RelativeFolder,
                AllDebridFile = new AllDebridDownload(account.Name, selectedName, restoreDirect ? null : address)
            };
            BindFileToAccount(replacement, account);
            if (!restoreDirect && address != null) return replacement;
            var refreshed = await PrepareAllDebridFile(replacement, account, token, allowPrompt: false);
            if (refreshed.AllDebridFile.Address == null || refreshed.Size != file.Size ||
                refreshed.AllDebridFile.OriginalName != selectedName) return null;
            replacement.AllDebridFile = refreshed.AllDebridFile;
            if (requireDigest)
            {
                using var response = await OpenRepresentationProbe(ResolveAllDebridDownload(replacement, account), account, token);
                if (response.StatusCode != HttpStatusCode.PartialContent ||
                    response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range ||
                    range.Length != file.Size || IsUnexpectedHtml(response, replacement) ||
                    response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
                    !Transfers.TryReadRepresentationDigestHeader(response, out var digestHeader) ||
                    !string.Equals(checksum, Transfers.ReadRepresentationDigest(digestHeader, checksum.Length / 2), StringComparison.OrdinalIgnoreCase))
                    return null;
            }
            return replacement;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException or ArgumentException or CryptographicException)
        {
            return null;
        }
    }

    private async Task<DownloadFile> ResolveQueuedAllDebridMagnetFile(DownloadFile file, Uri packageSource,
        SavedAccount account, string key, string checksum, CancellationToken token)
    {
        var source = new Uri("https://alldebrid.com" + file.Url.AbsolutePath);
        if (source.AbsoluteUri.IndexOf(key, StringComparison.Ordinal) >= 0) return null;
        DownloadFile candidate = null;
        if (packageSource != null && IsAllDebridMagnetHost(packageSource) && AllDebridMagnetId(packageSource) is long id)
        {
            try
            {
                var rows = await ReadAllDebridMagnetFiles(new[] { id }, key, token);
                var listing = rows.Where(row => Number(row, "id") == id).Take(2).ToArray();
                if (listing.Length > 1) return null;
                if (listing.Length == 1 && listing[0].TryGetValue("files", out var nodes) && nodes is IList entries &&
                    BuildAllDebridMagnet(id, listing[0], entries, "", account, key) is { } package)
                {
                    var matches = package.Files.Where(entry => entry.Url.AbsolutePath == source.AbsolutePath).Take(2).ToArray();
                    if (matches.Length > 1) return null;
                    if (matches.Length == 1) candidate = matches[0];
                }
            }
            catch (AllDebridInvalidMagnetException) { }
        }
        if (candidate == null)
        {
            var reply = await ReadAllDebridApi("link/infos", key, token,
                new Dictionary<string, string> { ["link[]"] = source.AbsoluteUri });
            if (!reply.TryGetValue("infos", out var value) || value is not IList { Count: 1 } entries ||
                entries[0] is not Dictionary<string, object> info || info.ContainsKey("error") ||
                !Uri.TryCreate(Get(info, "link"), UriKind.Absolute, out var confirmed) ||
                !IsAllDebridMagnetFile(confirmed) || confirmed.AbsolutePath != source.AbsolutePath ||
                Number(info, "size") is not long size || !IsAllDebridName(Get(info, "filename")))
                return null;
            string name = Get(info, "filename");
            candidate = new DownloadFile
            {
                Url = source, Size = size,
                AllDebridFile = new AllDebridDownload(account.Name, name, null)
            };
        }
        if (!MatchesQueuedMetadata(file, candidate, null)) return null;
        candidate.Name = file.Name;
        candidate.Category = file.Category;
        candidate.Checksum = checksum;
        candidate.RequiresAccount = true;
        return candidate;
    }
}
