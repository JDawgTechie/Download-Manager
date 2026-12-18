using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex BoxDirectPath = new(
        @"\A/shared/static/[a-zA-Z0-9_-]+(?:\.[a-zA-Z0-9._-]+)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex BoxSharePath = new(
        @"\A/(?:(?:s|shared)/[a-zA-Z0-9_-]{10,128}|v/[a-zA-Z0-9_-]{1,128})(?:/(?:file|folder)/[0-9]{1,24})?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex BoxPublicState = new(
        @"\bBox\.postStreamData\s*=\s*(?<start>\{)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private readonly ConditionalWeakTable<DownloadFile, SemaphoreSlim> boxShareRenewal = new();

    private static bool IsBoxFileServer(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && (IsHost(uri, "box.com") || IsHost(uri, "box.net") || IsHost(uri, "boxcloud.com"));

    private static bool IsBoxDirectFile(Uri source) => source != null && IsWeb(source) && source.IsDefaultPort &&
        source.UserInfo.Length == 0 && (IsHost(source, "box.com") || IsHost(source, "box.net")) &&
        BoxDirectPath.IsMatch(source.AbsolutePath);

    internal static bool IsBoxSharePage(Uri address) => address != null && IsWeb(address) && address.IsDefaultPort &&
        address.UserInfo.Length == 0 && (IsHost(address, "box.com") || IsHost(address, "box.net")) &&
        BoxSharePath.IsMatch(address.AbsolutePath);

    private static bool IsBoxBrowserDelivery(Uri address) => address != null && IsBoxFileServer(address) &&
        (IsBoxDirectFile(address) || IsHost(address, "boxcloud.com") && address.AbsolutePath.Length > 1);

    private Task<Package> DiscoverBoxDirectFile(Uri source, string destination, CancellationToken token)
    {
        if (!IsBoxDirectFile(source)) return Task.FromResult<Package>(null);
        var address = new UriBuilder(source) { Scheme = Uri.UriSchemeHttps, Port = -1, Fragment = "" }.Uri;
        return DiscoverHttpAttachment(source, address, destination, token, IsBoxFileServer, getOnUnsupportedHead: true, allowInline: true);
    }

    private async Task<DownloadFile> ResolveQueuedBoxDirectFile(DownloadFile file, string destination, CancellationToken token)
    {
        var package = await DiscoverBoxDirectFile(DirectHttpAddress(file.Url?.OriginalString), destination, token);
        var candidate = package?.Files.SingleOrDefault();
        if (!MatchesQueuedMetadata(file, candidate, null)) return null;
        candidate.Checksum = QueuedChecksum(file, ReadQueuedProperties(file));
        return candidate;
    }

    private async Task<Package> DiscoverBoxShareFile(Uri source, string destination, CancellationToken token)
    {
        if (!IsBoxSharePage(source) || RequestBrowserLink == null) return null;
        var page = new UriBuilder(source) { Scheme = Uri.UriSchemeHttps, Port = -1, Fragment = "" }.Uri;
        var package = await SelectBoxShareFile(page, destination, token);
        if (package == null) return null;

        var file = package.Files.Single();
        file.BoxShareFile = new BoxShareDownload(page, file.Name);
        file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(file.Url.AbsoluteUri);
        file.Url = page;
        file.HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0);
        return package;
    }

    private async Task<Package> DiscoverBoxPublicFolder(Uri source, string destination, CancellationToken token)
    {
        var root = BoxShareRoot(source);
        if (root == null || source.AbsolutePath.IndexOf("/file/", StringComparison.Ordinal) >= 0) return null;
        var initial = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "", Query = "" }.Uri;
        var package = new Package { Source = initial, Destination = destination, Name = "Box folder" };
        var folders = new Queue<(Uri Page, string Name)>();
        var seenFolders = new HashSet<Uri> { initial };
        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        folders.Enqueue((initial, null));
        while (folders.Count > 0)
        {
            var folder = folders.Dequeue();
            long pages = 1;
            for (long number = 1; number <= pages; number++)
            {
                var address = number == 1 ? folder.Page : new UriBuilder(folder.Page)
                {
                    Query = "page=" + number.ToString(CultureInfo.InvariantCulture)
                }.Uri;
                var state = await ReadBoxPublicFolderPage(address, root, token);
                var listing = Map(state, "/app-api/enduserapp/shared-folder");
                var shared = Map(state, "/app-api/enduserapp/shared-item");
                if (listing == null || !CanDownloadPublishedBoxItem(listing) || !CanDownloadPublishedBoxItem(shared)) break;
                if (folder.Page == initial && number == 1)
                    package.Name = FileNames.Safe(Get(listing, "currentFolderName") ?? package.Name);
                if (number == 1) pages = Math.Min(1000, Math.Max(1, Number(listing, "pageCount") ?? 1));
                if ((Number(listing, "pageNumber") ?? 1) != number) break;
                var entries = ArdObjects(listing, "items");
                if (entries.Length == 0) break;
                foreach (var entry in entries)
                {
                    string id = Get(entry, "id");
                    string name = Get(entry, "name");
                    string kind = Get(entry, "type");
                    if (!BoxItemId.IsMatch(id ?? "") || string.IsNullOrWhiteSpace(name) || !CanDownloadPublishedBoxItem(entry)) continue;
                    if (kind is not ("file" or "folder")) continue;
                    var child = new UriBuilder(root) { Path = $"{root.AbsolutePath}/{kind}/{id}" }.Uri;
                    string safeName = FileNames.Safe(name);
                    if (kind == "folder" && seenFolders.Add(child))
                        folders.Enqueue((child, Path.Combine(folder.Name ?? "", safeName)));
                    if (kind != "file" || Number(entry, "itemSize") is not long size || !seenFiles.Add(id)) continue;
                    var delivery = Uri.TryCreate(address, Get(entry, "downloadUrl"), out var published) &&
                        IsBoxBrowserDelivery(published) ? published : null;
                    package.Files.Add(new DownloadFile
                    {
                        Url = child, Name = safeName, Category = FileNames.Category(safeName), Size = size, RelativeFolder = folder.Name,
                        BoxShareFile = new BoxShareDownload(child, safeName),
                        GeneratedLinkProtectedDelivery = delivery == null ? null : SavedAccount.ProtectValue(delivery.AbsoluteUri),
                        HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0)
                    });
                }
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<Dictionary<string, object>> ReadBoxPublicFolderPage(Uri address, Uri root, CancellationToken token)
    {
        try
        {
            using var response = await GetFollowing(address, token, (_, target) =>
            {
                if (target.Scheme != "https" || BoxShareRoot(target)?.AbsolutePath != root.AbsolutePath ||
                    !string.Equals(target.AbsolutePath.TrimEnd('/'), address.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal))
                    throw new InvalidDataException("Box redirected outside the shared folder.");
            });
            return response.IsSuccessStatusCode ? ReadScriptObject(await ReadText(response.Content, token), BoxPublicState) : null;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is InvalidDataException or HttpRequestException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static bool CanDownloadPublishedBoxItem(Dictionary<string, object> item) =>
        !BoxDownloadDenied(item, true) && !(item?.TryGetValue("canDownload", out var allowed) == true && allowed is false) &&
        !(Map(item, "permissions")?.TryGetValue("canDownload", out var permission) == true && permission is false);

    private async Task<Package> SelectBoxShareFile(Uri page, string destination, CancellationToken token)
    {
        if (RequestBrowserLink == null) return null;
        var (delivery, _) = await RequestBrowserLink(page, token);
        token.ThrowIfCancellationRequested();
        if (delivery == null) return null;
        if (!IsBoxBrowserDelivery(delivery))
            throw new IOException("Select the Box file's download link in your browser.");
        return await DiscoverHttpAttachment(page, delivery, destination, token, IsBoxBrowserDelivery, getOnUnsupportedHead: true);
    }

    private async Task<DownloadFile> ResolveQueuedBoxFile(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        var url = DirectHttpAddress(file.Url?.OriginalString);
        if (IsBoxDirectFile(url) && await ResolveQueuedBoxDirectFile(file, destination, token) is { } direct)
            return direct;
        if (!IsBoxSharePage(url) && IsBoxBrowserDelivery(url)) url = source;
        if (!IsBoxSharePage(url) || !file.Size.HasValue) return null;
        var package = await DiscoverBoxShareFile(url, destination, token);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || candidate.Offline || candidate.Size != file.Size) return null;

        var properties = ReadQueuedProperties(file);
        string expectedName = Get(properties, "name") ?? file.Name;
        if (!string.Equals(candidate.Name, expectedName, StringComparison.Ordinal)) return null;
        candidate.Checksum = QueuedChecksum(file, properties);
        return candidate;
    }

    private async Task<HttpResponseMessage> OpenBoxShareFile(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        var share = file.BoxShareFile;
        if (!IsBoxSharePage(share.Page) || share.Page.Scheme != Uri.UriSchemeHttps || share.Page != file.Url)
            throw new IOException("The saved Box share page is invalid.");

        var gate = boxShareRenewal.GetValue(file, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(token);
        try
        {
            if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var saved) &&
                IsBoxBrowserDelivery(saved))
            {
                var response = await OpenBoxDirectFile(saved, setRange, token);
                if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone))
                    return response;
                response.Dispose();
            }

            var package = await SelectBoxShareFile(share.Page, null, token);
            var candidate = package?.Files.SingleOrDefault();
            if (file.Size == null || candidate?.Size != file.Size ||
                !string.Equals(candidate.Name, share.OriginalName, StringComparison.Ordinal))
                throw new IOException("Select the original Box file to continue this download.");
            var renewed = await OpenBoxDirectFile(candidate.Url, setRange, token);
            if (renewed.IsSuccessStatusCode)
                file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(candidate.Url.AbsoluteUri);
            return renewed;
        }
        finally { gate.Release(); }
    }

    private async Task<HttpResponseMessage> OpenBoxDirectFile(Uri address, Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, uri) =>
        {
            if (!IsBoxFileServer(uri)) throw new InvalidDataException("Box redirected outside its download service.");
            setRange(request, uri);
        });
        if (response.IsSuccessStatusCode &&
            response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/xhtml+xml") &&
            !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new InvalidDataException("Box returned a page instead of the file.");
        }
        return response;
    }
}
