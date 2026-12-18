using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal sealed class RealDebridLinkExpiredException() : IOException("The Real-Debrid download link is no longer available.");

    private static bool RealDebridExternalSource(Uri address) => IsWeb(address) && address.IsDefaultPort &&
        address.UserInfo.Length == 0 && !address.IsLoopback && address.HostNameType == UriHostNameType.Dns &&
        address.Host.Contains('.') && !IsRealDebridDownloadHost(address);

    private static bool RealDebridTransferAddress(Uri address) => address.Scheme == Uri.UriSchemeHttps &&
        address.IsDefaultPort && address.UserInfo.Length == 0 && IsRealDebridDownloadHost(address);

    private static bool IsRealDebridDownloadHost(Uri address) =>
        IsHost(address, RealDebrid) || IsHost(address, "rdb.so") || IsHost(address, "rdeb.io");

    internal async Task<IReadOnlyList<Package>> DiscoverViaRealDebrid(Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account?.Provider != RealDebrid || !account.Enabled || string.IsNullOrWhiteSpace(account.Name))
            throw new InvalidDataException("Choose an enabled Real-Debrid account.");
        if (IsRealDebridHistory(source))
            return new[] { await DiscoverRealDebridHistory(source, destination, account, token) };
        if (IsRealDebridTorrents(source))
            return new[] { await DiscoverRealDebridTorrents(source, destination, account, token) };
        if (!RealDebridExternalSource(source))
            throw new InvalidDataException("Enter a public HTTP or HTTPS download link for Real-Debrid.");

        source = new UriBuilder(source) { Fragment = "" }.Uri;
        var prepared = await PrepareRealDebridLinks(source, account, token);
        var package = new Package { Source = source, Destination = destination, Account = account, Name = source.Host };
        foreach (var (link, size) in prepared)
            package.Files.Add(new DownloadFile
            {
                Name = link.OriginalName, Url = source, Category = FileNames.Category(link.OriginalName), Size = size,
                RequiresAccount = true, RealDebrid = link, RealDebridAccountName = account.Name
            });
        if (package.Files.Count == 1) package.Name = package.Files[0].Name;
        package.SetAccountStatus(AccountState.Connected);
        return new[] { package };
    }

    private async Task<List<(RealDebridDownload Download, long? Size)>> PrepareRealDebridLinks(Uri source, SavedAccount account,
        CancellationToken token)
    {
        string bearer = await RealDebridToken(account, token);
        object result = await RequestRealDebridLinks(source, bearer, token);
        if (result == null)
        {
            bearer = await RealDebridToken(account, token, rejectedToken: bearer);
            result = await RequestRealDebridLinks(source, bearer, token);
        }
        if (result == null) throw new InvalidDataException("Real-Debrid did not accept the saved authorization.");

        var entries = result is Dictionary<string, object> single ? new[] { single } :
            result is IList list ? list.OfType<Dictionary<string, object>>() : Enumerable.Empty<Dictionary<string, object>>();
        var prepared = new List<(RealDebridDownload, long?)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (ReadRealDebridLink(entry, bearer) is not { } parsed || !seen.Add(parsed.Download.Id))
                throw new InvalidDataException("Real-Debrid returned an invalid download link.");
            prepared.Add(parsed);
        }
        if (prepared.Count == 0) throw new InvalidDataException("Real-Debrid did not return any downloadable files.");
        return prepared;
    }

    private static (RealDebridDownload Download, long? Size)? ReadRealDebridLink(Dictionary<string, object> entry, string bearer)
    {
        string id = Get(entry, "id");
        string name = Get(entry, "filename");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name.Contains('/') || name.Contains('\\') || name.Any(char.IsControl) ||
            !Uri.TryCreate(Get(entry, "download"), UriKind.Absolute, out var download) || !RealDebridTransferAddress(download) ||
            Uri.UnescapeDataString(download.AbsoluteUri).Contains(bearer))
            return null;
        int maximumChunks = (int)Math.Min(AppSettings.MaximumChunksPerDownload, Math.Max(1, Number(entry, "chunks") ?? 1));
        return (new RealDebridDownload(id, name, Get(entry, "type"), download, maximumChunks),
            Number(entry, "filesize") is long size && size > 0 ? size : null);
    }

    private async Task<object> RequestRealDebridLinks(Uri source, string bearer, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(RealDebridApi, "unrestrict/link"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["link"] = source.AbsoluteUri, ["remote"] = "0"
        });
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return null;
        response.EnsureSuccessStatusCode();
        return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(await ReadText(response.Content, token));
    }

    internal async Task<RealDebridDownload> RefreshRealDebridDownload(DownloadFile file, SavedAccount account,
        CancellationToken token)
    {
        EnsureRealDebridTransferAccount(file, account);
        if (!RealDebridExternalSource(file.Url) && (file.RealDebridTorrent == null || !IsRealDebridTorrentLink(file.Url)))
            throw new InvalidDataException("The saved Real-Debrid source link is invalid.");

        var previous = file.RealDebrid;
        var matches = (await PrepareRealDebridLinks(file.Url, account, token)).Where(entry =>
            entry.Download.OriginalName == previous.OriginalName && entry.Download.Quality == previous.Quality &&
            (file.Size == null || file.Size == entry.Size)).ToArray();
        var byId = matches.FirstOrDefault(entry => entry.Download.Id == previous.Id).Download;
        if (byId != null) return byId;
        if (matches.Length == 1) return matches[0].Download;
        throw new InvalidDataException("Real-Debrid no longer returns the selected file. Find it again before downloading.");
    }

    internal static DownloadFile ResolveRealDebridDownload(DownloadFile file, SavedAccount account)
    {
        EnsureRealDebridTransferAccount(file, account);
        if (file.RealDebrid.Address == null || !RealDebridTransferAddress(file.RealDebrid.Address))
            throw new InvalidDataException("The saved Real-Debrid download address is invalid.");
        return new DownloadFile
        {
            Name = file.Name, Category = file.Category, Url = file.RealDebrid.Address, Size = file.Size,
            Checksum = file.Checksum, RealDebrid = file.RealDebrid, RealDebridAccountName = file.RealDebridAccountName
        };
    }

    private static void EnsureRealDebridTransferAccount(DownloadFile file, SavedAccount account)
    {
        if (account?.Provider != RealDebrid || !account.Enabled ||
            !string.Equals(account.Name, file.RealDebridAccountName, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(account.ProtectedRealDebridAuthorization))
            throw new InvalidDataException("Connect the Real-Debrid account used to find this file.");
    }

    private async Task<HttpResponseMessage> OpenRealDebridDownload(Uri address, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, uri) =>
        {
            if (!RealDebridTransferAddress(uri))
                throw new InvalidDataException("Real-Debrid redirected outside its HTTPS download service.");
            setRange(request, uri);
        });
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            using (response) throw new RealDebridLinkExpiredException();
        }
        return response;
    }
}
