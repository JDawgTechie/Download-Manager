using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string SwissTransfer = "swisstransfer.com";
    private static readonly Uri SwissTransferOrigin = new("https://www.swisstransfer.com/");
    private sealed class SwissTransferPasswordRequired() : IOException("SwissTransfer requires the transfer password.");
    internal Func<string, CancellationToken, Task<string>> RequestSwissTransferPassword { get; set; }

    private static string SwissId(string value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty
        ? id.ToString("D") : null;

    private static bool SwissTransferHost(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && IsHost(uri, SwissTransfer);

    private static (string Link, string File, bool Download) SwissTransferIdentity(Uri uri)
    {
        if (uri == null || !IsWeb(uri) || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !IsHost(uri, SwissTransfer))
            return default;
        string[] path = uri.AbsolutePath.Trim('/').Split('/');
        if (path.Length == 2 && path[0] == "d" && (uri.Host is SwissTransfer or "www.swisstransfer.com"))
            return (SwissId(path[1]), null, false);
        if (path.Length is 3 or 4 && path[0] == "api" && path[1] == "download" &&
            (path.Length == 3 || SwissId(path[3]) != null))
            return (SwissId(path[2]), path.Length == 4 ? SwissId(path[3]) : null, true);
        return default;
    }

    private static bool IsSwissTransferQueue(DownloadFile file) =>
        file.EngineHost == SwissTransfer || SwissTransferIdentity(DirectHttpAddress(file.Url?.OriginalString)).Link != null ||
        SwissTransferV2Identity(DirectHttpAddress(file.Url?.OriginalString)).FileId != null;

    private async Task<Package> DiscoverSwissTransfer(Uri source, string destination, CancellationToken token)
    {
        var modern = SwissTransferV2Identity(source);
        if (modern.LinkId != null)
            return await ReadSwissTransferV2(modern.LinkId, modern.FileId, destination, token, allowPrompt: true);
        var (link, selectedFile, download) = SwissTransferIdentity(source);
        if (link == null) return null;
        return await ReadSwissTransfer(link, selectedFile, download, destination, token, allowPrompt: true);
    }

    private async Task<Package> ReadSwissTransfer(string link, string selectedFile, bool download, string destination,
        CancellationToken token, bool allowPrompt, string protectedPassword = null)
    {
        string password = SavedAccount.ReadProtectedValue(protectedPassword);
        Dictionary<string, object> data;
        try { data = await ReadSwissTransferMetadata(link, password, token); }
        catch (SwissTransferPasswordRequired) when (allowPrompt && RequestSwissTransferPassword != null)
        {
            password = await RequestSwissTransferPassword(SwissTransfer, token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(password)) throw new InvalidDataException("SwissTransfer password entry was canceled.");
            data = await ReadSwissTransferMetadata(link, password, token);
            protectedPassword = SavedAccount.ProtectValue(password);
        }

        string containerId = SwissId(Get(data, "containerUUID"));
        var container = Map(data, "container");
        if (SwissId(Get(data, "linkUUID")) != link || containerId == null ||
            container == null || !container.TryGetValue("files", out var entries) || entries is not IList rows)
            throw new InvalidDataException("SwissTransfer returned an invalid file list.");

        string title = Get(container, "message")?.Trim();
        var source = new Uri(SwissTransferOrigin, "d/" + link);
        var package = new Package
        {
            Name = string.IsNullOrWhiteSpace(title) ? "SwissTransfer" : title,
            Source = source, Destination = destination
        };
        if (download && selectedFile == null)
        {
            string name = "SwissTransfer " + link + ".zip";
            package.Files.Add(new DownloadFile
            {
                Name = name, Category = FileNames.Category(name), Url = source,
                SwissTransferFile = new SwissTransferDownload(link, containerId, null, protectedPassword)
            });
            return package;
        }

        long? limit = Number(container, "downloadLimit");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.OfType<Dictionary<string, object>>())
        {
            string id = SwissId(Get(row, "UUID"));
            string name = Get(row, "fileName");
            if (id == null || selectedFile != null && selectedFile != id || !seen.Add(id) ||
                string.IsNullOrWhiteSpace(name) || name.Contains('/') || name.Contains('\\') || name is "." or "..")
                continue;
            string folder = Get(row, "path");
            package.Files.Add(new DownloadFile
            {
                Name = name, Category = FileNames.Category(name),
                Url = new Uri(SwissTransferOrigin, "api/download/" + link + "/" + id),
                Size = Number(row, "fileSizeInBytes") ?? Number(row, "sizeUploaded"),
                RelativeFolder = string.IsNullOrWhiteSpace(folder) ? null : Path.Combine(folder
                    .Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries).Select(FileNames.Safe).ToArray()),
                Offline = !string.IsNullOrEmpty(Get(row, "deletedDate")) ||
                    limit is > 0 && Number(row, "downloadCounter") >= limit,
                SwissTransferFile = new SwissTransferDownload(link, containerId, id, protectedPassword)
            });
        }

        if (package.Files.Count == 0) throw new InvalidDataException("SwissTransfer did not list any files for this link.");
        if (package.Files.Count == 1 && string.IsNullOrWhiteSpace(title)) package.Name = package.Files[0].Name;
        return package;
    }

    private async Task<Dictionary<string, object>> ReadSwissTransferMetadata(string link, string password, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(SwissTransferOrigin, "api/links/" + link));
        if (!string.IsNullOrEmpty(password))
            request.Headers.TryAddWithoutValidation("Authorization", Convert.ToBase64String(Encoding.UTF8.GetBytes(password)));
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new InvalidDataException("This SwissTransfer link is unavailable or has expired.");
        if ((int)response.StatusCode == 429)
            throw new InvalidDataException("SwissTransfer reports that the download limit has been reached.");
        string body = await ReadText(response.Content, token);
        Dictionary<string, object> payload;
        try { payload = Parse(body); }
        catch (ArgumentException) when (!response.IsSuccessStatusCode) { payload = null; }
        catch (InvalidOperationException) when (!response.IsSuccessStatusCode) { payload = null; }
        string code = Get(Map(payload, "error"), "code") ?? Get(payload, "error") ?? Get(payload, "message") ?? body.Trim().Trim('"');
        if (code == "need_password") throw new SwissTransferPasswordRequired();
        if (code == "wrong_password")
            throw new InvalidDataException("SwissTransfer rejected the transfer password.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidDataException("SwissTransfer did not grant access to this transfer.");
        var data = Map(payload, "data") ?? throw new InvalidDataException("SwissTransfer returned an invalid transfer response.");
        string needsPassword = Get(Map(data, "container"), "needPassword");
        if (string.IsNullOrEmpty(password) && (needsPassword == "1" || bool.TryParse(needsPassword, out bool required) && required))
            throw new SwissTransferPasswordRequired();
        return data;
    }

    private async Task<DownloadFile> ResolveQueuedSwissTransfer(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        var properties = ReadQueuedProperties(file);
        var modern = SwissTransferV2Identity(DirectHttpAddress(file.Url?.OriginalString));
        if (modern.FileId != null)
        {
            var original = SwissTransferV2Identity(source);
            if (original.LinkId != null && original.LinkId != modern.LinkId) return null;
            try
            {
                var listing = await ReadSwissTransferV2(modern.LinkId, modern.FileId, destination, token, allowPrompt: false);
                var item = listing.Files.SingleOrDefault();
                if (!MatchesQueuedMetadata(file, item, null)) return null;
                item.Checksum = QueuedChecksum(file, properties);
                return item;
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is IOException or InvalidDataException or
                HttpRequestException or TimeoutException or ArgumentException or InvalidOperationException)
            {
                return null;
            }
        }
        var (link, fileId, direct) = SwissTransferIdentity(DirectHttpAddress(file.Url?.OriginalString));
        link ??= SwissId(Get(properties, "link_uuid"));
        fileId ??= SwissId(Get(properties, "file_id"));
        var (sourceId, _, _) = SwissTransferIdentity(source);
        bool zip = direct && fileId == null || properties?.TryGetValue("is_zip", out var archive) == true && archive is true;
        if (link == null || sourceId != null && sourceId != link || fileId == null && !zip) return null;
        try
        {
            var package = await ReadSwissTransfer(link, fileId, download: true, destination, token, allowPrompt: false);
            var candidate = package.Files.SingleOrDefault();
            if (!MatchesQueuedMetadata(file, candidate, null) ||
                Get(properties, "container_uuid") != null &&
                SwissId(Get(properties, "container_uuid")) != candidate.SwissTransferFile.ContainerId)
                return null;
            candidate.Checksum = QueuedChecksum(file, properties);
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or InvalidDataException or
            HttpRequestException or TimeoutException or ArgumentException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> OpenSwissTransferFile(SwissTransferDownload file,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        if (file.Modern) return await OpenSwissTransferV2File(file, setRange, token);
        if (file.LinkId == null || file.ContainerId == null || SwissId(file.LinkId) != file.LinkId || SwissId(file.ContainerId) != file.ContainerId ||
            file.FileId != null && SwissId(file.FileId) != file.FileId)
            throw new InvalidDataException("The saved SwissTransfer file ID is invalid.");
        string password = SavedAccount.ReadProtectedValue(file.ProtectedPassword);
        var current = await ReadSwissTransferMetadata(file.LinkId, password, token);
        if (SwissId(Get(current, "linkUUID")) != file.LinkId ||
            SwissId(Get(current, "containerUUID")) != file.ContainerId ||
            !Uri.TryCreate("https://" + Get(current, "downloadHost"), UriKind.Absolute, out var host) ||
            !SwissTransferHost(host) || host.PathAndQuery != "/" || host.Fragment.Length != 0)
            throw new InvalidDataException("SwissTransfer returned a different transfer or an invalid download server.");
        var address = new Uri(host, "/api/download/" + file.LinkId + (file.FileId == null ? "" : "/" + file.FileId));
        if (!string.IsNullOrEmpty(password))
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(SwissTransferOrigin, "api/generateDownloadToken"))
            {
                Content = new StringContent(new JavaScriptSerializer().Serialize(new
                {
                    containerUUID = file.ContainerId, fileUUID = file.FileId, password
                }), Encoding.UTF8, "application/json")
            };
            using var signed = await SendForHeaders(request, token);
            if (!signed.IsSuccessStatusCode) throw new InvalidDataException("SwissTransfer did not approve the password for this file.");
            string signature = SwissId((await ReadText(signed.Content, token)).Trim().Trim('"'));
            if (signature == null) throw new InvalidDataException("SwissTransfer returned an invalid download token.");
            address = new UriBuilder(address) { Query = "token=" + signature }.Uri;
        }
        return await OpenSwissTransferPayload(address, SwissTransferHost, setRange, token);
    }

    private async Task<HttpResponseMessage> OpenSwissTransferPayload(Uri address, Predicate<Uri> trusted,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, uri) =>
        {
            if (!trusted(uri)) throw new InvalidDataException("SwissTransfer redirected outside its HTTPS download service.");
            setRange(request, uri);
        });
        if ((int)response.StatusCode == 429)
        {
            using (response) throw new InvalidDataException("SwissTransfer reports that the download limit has been reached.");
        }
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentDisposition?.DispositionType != "attachment" &&
            response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json"))
        {
            using (response) throw new InvalidDataException("SwissTransfer returned an error page instead of the file.");
        }
        return response;
    }
}
