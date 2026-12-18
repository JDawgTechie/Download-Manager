using System.Collections;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string TorBox = "torbox.app";
    private static readonly Uri TorBoxApi = new("https://api.torbox.app/v1/api/");
    private static readonly Uri TorBoxSite = new("https://torbox.app/");

    private static string TorBoxIdParameter(string kind) => kind switch
    {
        "torrents" => "torrent_id",
        "usenet" => "usenet_id",
        "webdl" => "web_id",
        _ => null
    };

    private static string TorBoxKind(string type) => type?.ToLowerInvariant() switch
    {
        "torrents" => "torrents",
        "usenet_downloads" => "usenet",
        "web_downloads" => "webdl",
        _ => null
    };

    private async Task<Package> DiscoverTorBoxDownload(Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account?.Provider != TorBox || !IsWeb(source) || source.Host is not (TorBox or "www.torbox.app") ||
            source.AbsolutePath != "/download" || !source.IsDefaultPort || source.UserInfo.Length != 0)
            return null;

        var query = HttpUtility.ParseQueryString(source.Query);
        string type = query["type"]?.ToLowerInvariant();
        string kind = TorBoxKind(type);
        if (kind == null || !long.TryParse(query["id"], NumberStyles.None, CultureInfo.InvariantCulture, out long id))
            return null;

        var reply = await ReadAccountApi(new Uri(TorBoxApi, kind + "/mylist?files=true&id=" +
            id.ToString(CultureInfo.InvariantCulture)), TorBoxKey(account), token);
        var metadata = TorBoxData(reply) as Dictionary<string, object>;
        return TorBoxPackage(metadata, kind, type, id, destination, account, token);
    }

    private static Package TorBoxPackage(Dictionary<string, object> metadata, string kind, string type, long id,
        string destination, SavedAccount account, CancellationToken token)
    {
        if (Number(metadata, "id") != id || !metadata.TryGetValue("files", out object value) || value is not IList files)
                throw new InvalidDataException("TorBox did not return the selected cloud download.");

        var address = new Uri(TorBoxSite, "download?id=" + id.ToString(CultureInfo.InvariantCulture) + "&type=" + type);
        var package = new Package
        {
            Source = address, Destination = destination, Account = account, Name = Get(metadata, "name") ?? "TorBox"
        };
        var seen = new HashSet<long>();
        foreach (object item in files)
        {
            token.ThrowIfCancellationRequested();
            var entry = item as Dictionary<string, object>;
            string internalPath = Get(entry, "name");
            string[] parts = internalPath?.Split('/');
            if (Number(entry, "id") is not long fileId || !seen.Add(fileId) || parts == null ||
                parts.Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".." ||
                    part.Contains('\\') || part.Any(char.IsControl)))
                throw new InvalidDataException("TorBox returned an incomplete or invalid file entry.");

            string name = parts.Last();
            string checksum = Get(entry, "md5");
            package.Files.Add(new DownloadFile
            {
                Name = name, Url = address, Category = FileNames.Category(name), Size = Number(entry, "size"),
                RelativeFolder = parts.Length > 1 ? Path.Combine(parts.Take(parts.Length - 1).Select(FileNames.Safe).ToArray()) : null,
                Checksum = checksum?.Length == 32 && checksum.All(Uri.IsHexDigit) ? checksum : null,
                RequiresAccount = true, TorBoxFile = new TorBoxCloudFile(kind, id, fileId),
                DisabledByCrawler = entry.TryGetValue("infected", out object infected) && infected is true
            });
        }
        package.SetAccountStatus(AccountState.Connected);
        return package.Files.Count > 0 ? package : null;
    }

    internal async Task<IReadOnlyList<Package>> QueueTorBoxTransfer(Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account?.Provider != TorBox || string.IsNullOrWhiteSpace(account.Name))
            throw new InvalidDataException("Choose a saved TorBox account.");
        if (await DiscoverTorBoxDownload(source, destination, account, token) is { } existing)
        {
            foreach (var file in existing.Files) file.TorBoxAccountName = account.Name;
            return new[] { existing };
        }
        bool magnet = source.Scheme == "magnet" && source.OriginalString.StartsWith("magnet:?xt=", StringComparison.OrdinalIgnoreCase);
        bool web = IsWeb(source) && source.UserInfo.Length == 0 && source.IsDefaultPort && !source.IsLoopback &&
            source.HostNameType == UriHostNameType.Dns && source.Host.Contains('.') && !IsHost(source, TorBox);
        if (!source.IsFile && !magnet && !web)
            throw new InvalidDataException("Enter a public download URL or magnet link, or choose an NZB or torrent file.");
        if (web) source = new UriBuilder(source) { Fragment = "" }.Uri;
        string extension = Path.GetExtension(source.IsFile ? source.LocalPath : source.AbsolutePath).ToLowerInvariant();
        var (kind, endpoint, responseId) = (magnet, source.IsFile, extension) switch
        {
            (true, _, _) or (_, true, ".torrent") => ("torrents", "createtorrent", "torrent_id"),
            (_, _, ".nzb") => ("usenet", "createusenetdownload", "usenet_id"),
            (_, false, _) => ("webdl", "createwebdownload", "webdownload_id"),
            _ => throw new InvalidDataException("Choose an NZB or torrent file.")
        };
        using var body = TorBoxTransferBody(source, kind);
        var response = await ReadAccountApi(new Uri(TorBoxApi, $"{kind}/{endpoint}"), TorBoxKey(account), token, body);
        var data = TorBoxData(response) as Dictionary<string, object>;
        var details = Map(data, "details");
        long? id = Number(data, responseId) ?? Number(details, "id");
        if (id == null) throw new InvalidDataException("TorBox did not return an ID for this cloud download.");
        string name = Get(details, "name");
        if (string.IsNullOrWhiteSpace(name))
            name = source.IsFile ? Path.GetFileName(source.LocalPath) : magnet ? "TorBox torrent" : source.Host;
        var package = new Package { Name = name, Source = source, Destination = destination, Account = account };
        package.Files.Add(new DownloadFile
        {
            Name = name, Url = source, RequiresAccount = true, TorBoxAccountName = account.Name,
            TorBoxPending = new TorBoxPendingDownload(kind, id.Value)
        });
        package.SetAccountStatus(AccountState.Connected);
        return new[] { package };
    }

    private static HttpContent TorBoxTransferBody(Uri source, string kind)
    {
        if (kind == "webdl")
            return new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["link"] = source.AbsoluteUri,
                ["details"] = "true"
            });
        var multipart = source.IsFile ? CreateCloudUpload(source.LocalPath, "file") : new MultipartFormDataContent();
        if (!source.IsFile) multipart.Add(new StringContent(source.AbsoluteUri), kind == "torrents" ? "magnet" : "link");
        multipart.Add(new StringContent("true"), "details");
        return multipart;
    }

    internal async Task<CloudTransferResult[]> PollTorBoxTransfers(string[] ids, SavedAccount account, CancellationToken token)
    {
        string secret = TorBoxKey(account);
        var results = new List<CloudTransferResult>();
        foreach (string id in ids.Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            string[] parts = id.Split(':');
            if (parts.Length != 2 || TorBoxIdParameter(parts[0]) == null ||
                !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long number))
                continue;
            string kind = parts[0];
            string type = kind switch { "torrents" => "torrents", "usenet" => "usenet_downloads", _ => "web_downloads" };
            var response = await ReadAccountApi(new Uri(TorBoxApi, $"{kind}/mylist?files=true&id={parts[1]}"), secret, token);
            var data = TorBoxData(response) as Dictionary<string, object>;
            if (Number(data, "id") != number)
            {
                results.Add(new CloudTransferResult(id, "TorBox did not return this cloud download.", null));
                continue;
            }
            if (Get(data, "download_state") is "error" or "failed")
            {
                results.Add(new CloudTransferResult(id, "Check this download in the TorBox dashboard.", null));
                continue;
            }
            if (!data.TryGetValue("download_finished", out object finished) || finished is not true ||
                !data.TryGetValue("download_present", out object present) || present is not true)
                continue;
            var package = TorBoxPackage(data, kind, type, number, null, account, token);
            if (package == null) continue;
            foreach (var file in package.Files) file.TorBoxAccountName = account.Name;
            results.Add(new CloudTransferResult(id, null, package.Files));
        }
        return results.ToArray();
    }

    private async Task<DownloadFile> ResolveQueuedTorBoxFile(DownloadFile file, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (account?.Provider != TorBox || file.Offline || file.DisabledByCrawler) return null;

        Dictionary<string, object> properties;
        try { properties = Map(Parse(file.EngineLink), "properties"); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return null; }
        string type = Get(properties, "download_type")?.ToLowerInvariant();
        string kind = TorBoxKind(type);
        if (kind == null || Number(properties, "download_download_id") is not long downloadId ||
            Number(properties, "download_file_id") is not long fileId ||
            properties.TryGetValue("is_infected", out object infected) && infected is true)
            return null;

        string name = Get(properties, "download_file_internal_name");
        if (string.IsNullOrWhiteSpace(name)) return null;
        var address = new Uri(TorBoxSite, "download?id=" + downloadId.ToString(CultureInfo.InvariantCulture) + "&type=" + type);
        var package = await DiscoverTorBoxDownload(address, destination, account, token);
        var identity = new TorBoxCloudFile(kind, downloadId, fileId);
        var candidate = package?.Files.SingleOrDefault(entry => entry.TorBoxFile == identity);
        if (candidate == null || candidate.DisabledByCrawler ||
            file.Size.HasValue && !file.HasEstimatedSize && file.Size != candidate.Size)
            return null;

        string[] components = name.Split('/');
        string relative = string.Join(Path.DirectorySeparatorChar.ToString(), components.Take(components.Length - 1).Select(FileNames.Safe));
        if (candidate.Name != components.Last() || (candidate.RelativeFolder ?? "") != relative) return null;

        return RestoreIdentifiedQueuedFile(file, candidate, QueuedChecksum(file, properties));
    }

    internal async Task<DownloadFile> ResolveTorBoxDownload(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var cloud = file.TorBoxFile;
        string parameter = TorBoxIdParameter(cloud?.Kind);
        if (parameter == null || cloud.DownloadId < 0 || cloud.FileId < 0 || file.DisabledByCrawler)
            throw new InvalidDataException("This TorBox file is unavailable for download.");

        string secret = TorBoxKey(account);
        var endpoint = new Uri(TorBoxApi, cloud.Kind + "/requestdl?token=" + Uri.EscapeDataString(secret) +
            "&" + parameter + "=" + cloud.DownloadId.ToString(CultureInfo.InvariantCulture) +
            "&file_id=" + cloud.FileId.ToString(CultureInfo.InvariantCulture) + "&redirect=false");
        Dictionary<string, object> reply;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode)
                throw new InvalidDataException($"TorBox rejected the download link request (HTTP {(int)response.StatusCode}).");
            reply = Parse(await ReadText(response.Content, token));
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or TimeoutException or IOException or ArgumentException)
        {
            throw new InvalidDataException("Could not read the TorBox download link.");
        }

        if (TorBoxData(reply) is not string link || !Uri.TryCreate(link, UriKind.Absolute, out var download) ||
            download.Scheme != Uri.UriSchemeHttps || !download.IsDefaultPort || download.UserInfo.Length != 0 ||
            Uri.UnescapeDataString(download.AbsoluteUri).Contains(secret))
            throw new InvalidDataException("TorBox did not provide a secure download address.");

        return new DownloadFile { Name = file.Name, Url = download, Size = file.Size, Checksum = file.Checksum };
    }

    private async Task CheckTorBoxAccount(SavedAccount account, CancellationToken token)
    {
        var response = await ReadAccountApi(new Uri(TorBoxApi, "user/me"), TorBoxKey(account), token);
        var profile = TorBoxData(response) as Dictionary<string, object>;
        if (Number(profile, "id") == null)
            throw new InvalidDataException("TorBox did not return an account profile.");

        account.EngineStatus = Number(profile, "plan") switch
        {
            0 => "Free",
            1 => "Essential",
            2 => "Pro",
            3 => "Standard",
            _ => null
        };
        account.EngineTraffic = null;
        account.EngineUnlimitedTraffic = false;
    }

    private static object TorBoxData(Dictionary<string, object> reply) =>
        reply != null && reply.TryGetValue("success", out object success) && success is true &&
        reply.TryGetValue("data", out object data) ? data : null;

    private static string TorBoxKey(SavedAccount account)
    {
        if (account?.Provider != TorBox)
            throw new InvalidDataException("Choose a saved TorBox account for this download.");
        string secret = account.Secret()?.Trim();
        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidDataException("Enter the TorBox API key in account settings.");
        return secret;
    }
}
