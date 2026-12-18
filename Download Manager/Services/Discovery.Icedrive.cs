using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Icedrive = "icedrive.net";
    private static readonly Uri IcedriveOrigin = new("https://icedrive.net/");
    private static readonly Uri IcedriveApi = new("https://apis.icedrive.net/v3/webapp/");
    private static readonly Regex IcedriveSharePath = new(
        @"\A/(?:s|0)/[A-Za-z0-9]{1,150}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex IcedriveFilePath = new(
        @"\A/file/(?<id>[0-9]{1,32})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex IcedriveFileId = new(@"\A[0-9]{1,32}\z", RegexOptions.CultureInvariant);
    private static readonly Regex IcedriveControls = new(
        @"<(?:a|button)\b(?<attributes>[^>]*)>(?<label>.*?)</(?:a|button)\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex IcedriveDownloadFolder = new(
        """\A\s*(?:return\s+)?downloadFolderZip\(\s*(?:(?<quote>["'])(?<folder>[A-Za-z0-9 _-]{1,160})\k<quote>|(?<folder>[0-9]{1,32}))\s*\)\s*;?\s*\z""",
        RegexOptions.CultureInvariant);
    private static readonly Regex IcedriveDownloadFile = new(
        """\A\s*(?:return\s+)?(?:downloadItem|downloadFile)\(\s*(?:(?<quote>["'])(?<id>[0-9]{1,32})\k<quote>|(?<id>[0-9]{1,32}))\s*\)\s*;?\s*\z""",
        RegexOptions.CultureInvariant);
    private static readonly Regex IcedriveFolderId = new(@"\A[A-Za-z0-9 _-]{1,160}\z", RegexOptions.CultureInvariant);

    private static Uri IcedriveShare(Uri uri)
    {
        if (uri == null || !IsWeb(uri) || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Host is not (Icedrive or "www.icedrive.net") || !IcedriveSharePath.IsMatch(uri.AbsolutePath))
            return null;
        return new UriBuilder(uri) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
    }

    private static Uri IcedriveFileAddress(Uri share, string fileId) =>
        new UriBuilder(share) { Fragment = "file-" + fileId }.Uri;

    private static bool IsIcedriveStorage(Uri uri) =>
        uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 && IsHost(uri, Icedrive);

    private sealed record IcedrivePublicShare(Uri Page, string Name, string FolderId, string FileId, long? Size);
    private sealed record IcedrivePublicFile(string Id, string Name, long? Size, string RelativeFolder);

    private async Task<Package> DiscoverIcedrive(Uri source, string destination, CancellationToken token)
    {
        if (IcedriveShare(source) is not { } page) return null;
        var share = await ReadIcedriveShare(page, token);
        if (share == null) return null;
        var files = await ListIcedriveFiles(share, token);
        if (files == null || files.Count == 0) return null;
        var package = new Package { Source = share.Page, Destination = destination, Name = share.Name ?? "Icedrive" };
        foreach (var item in files)
            package.Files.Add(CreateIcedriveFile(share, item));
        return package;
    }

    private static DownloadFile CreateIcedriveFile(IcedrivePublicShare share, IcedrivePublicFile item) => new()
    {
        Name = item.Name, Url = IcedriveFileAddress(share.Page, item.Id), Category = FileNames.Category(item.Name),
        RelativeFolder = item.RelativeFolder, Size = item.Size, HasEstimatedSize = share.FolderId == null,
        IcedriveFile = item.Id,
        HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
    };

    private async Task<IcedrivePublicShare> ReadIcedriveShare(Uri page, CancellationToken token)
    {
        using var response = await GetFollowing(page, token, (_, address) =>
        {
            if (address.Scheme != "https" || IcedriveShare(address) == null ||
                !string.Equals(address.Segments.Last().Trim('/'), page.Segments.Last().Trim('/'), StringComparison.Ordinal))
                throw new IOException("Icedrive redirected outside the selected share.");
        });
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new FileNotFoundException("This Icedrive share is unavailable.");
        if (!response.IsSuccessStatusCode) return null;
        string html = await ReadText(response.Content, token);
        string name = IcedriveShareField(html, "Filename");
        string type = IcedriveShareField(html, "Type");
        long? size = ReadPublishedSize(IcedriveShareField(html, "Size"));
        string fileId = null;
        string folderId = null;
        foreach (Match control in IcedriveControls.Matches(html))
        {
            string attributes = control.Groups["attributes"].Value;
            if (Regex.IsMatch(attributes, @"\s(?:disabled|hidden)(?:\s|=|$)", RegexOptions.IgnoreCase) ||
                ReadHtmlAttribute(attributes, "aria-disabled").Equals("true", StringComparison.OrdinalIgnoreCase))
                continue;
            string action = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "onclick"));
            var folder = IcedriveDownloadFolder.Match(action);
            var file = IcedriveDownloadFile.Match(action);
            if (folder.Success) folderId = folder.Groups["folder"].Value;
            if (file.Success) fileId = file.Groups["id"].Value;
        }
        if (folderId != null && type.Equals("Folder", StringComparison.OrdinalIgnoreCase))
            return new IcedrivePublicShare(page, name.Length == 0 ? null : name, folderId, null, null);
        if (fileId == null || name.Length == 0 || type.Equals("Folder", StringComparison.OrdinalIgnoreCase))
            return null;
        return new IcedrivePublicShare(page, name, null, fileId, size);
    }

    private static string IcedriveShareField(string html, string label)
    {
        string pattern = @">\s*" + label + """\s*</p>\s*<p\b[^>]*\bclass\s*=\s*["']value["'][^>]*>(?<value>[^<]*)""";
        var field = Regex.Match(html, pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        return WebUtility.HtmlDecode(field.Groups["value"].Value).Trim();
    }

    private async Task<List<IcedrivePublicFile>> ListIcedriveFiles(IcedrivePublicShare share, CancellationToken token,
        string requestedFile = null)
    {
        var files = new List<IcedrivePublicFile>();
        if (share.FolderId == null)
        {
            if (requestedFile == null || requestedFile == share.FileId)
                files.Add(new IcedrivePublicFile(share.FileId, share.Name, share.Size, null));
            return files;
        }

        var folders = new Queue<(string Id, string Path)>();
        folders.Enqueue((share.FolderId, null));
        var visited = new HashSet<string>(StringComparer.Ordinal) { share.FolderId };
        var found = new HashSet<string>(StringComparer.Ordinal);
        while (folders.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (folder, path) = folders.Dequeue();
            var address = new Uri(IcedriveOrigin, "API/Internal/V1/?request=collection&type=public&folderId=" +
                Uri.EscapeDataString(folder) + "&sess=1");
            var data = await ReadIcedriveJson(address, share.Page, token);
            if (data == null || data.TryGetValue("error", out var error) && error is true ||
                !data.TryGetValue("data", out var entries) || entries is not IList rows || Number(data, "results") != rows.Count)
                return null;
            foreach (object entry in rows)
            {
                if (entry is not Dictionary<string, object> row) return null;
                if (row.TryGetValue("downloadAllowed", out var allowed) && allowed is false) continue;
                string id = Get(row, "id");
                string name = WebUtility.HtmlDecode(Get(row, "filename"));
                if (id == null || string.IsNullOrWhiteSpace(name)) return null;
                bool isFolder = row.TryGetValue("isFolder", out var kind) && (kind is true || kind is int number && number == 1);
                if (isFolder)
                {
                    if (!IcedriveFolderId.IsMatch(id)) return null;
                    if (visited.Add(id))
                    {
                        if (visited.Count > 1000) return null;
                        folders.Enqueue((id, Path.Combine(path ?? "", FileNames.Safe(name))));
                    }
                    continue;
                }
                if (!IcedriveFileId.IsMatch(id) || Number(row, "filesize") is not long length) return null;
                if (!found.Add(id) || requestedFile != null && id != requestedFile) continue;
                files.Add(new IcedrivePublicFile(id, name, length, path));
                if (requestedFile != null) return files;
            }
        }
        return files;
    }

    private async Task<Dictionary<string, object>> ReadIcedriveJson(Uri endpoint, Uri page, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        try { return Parse(await ReadText(response.Content, token)); }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private async Task<HttpResponseMessage> OpenIcedrive(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        var page = IcedriveShare(file.Url);
        if (page == null || !IcedriveFileId.IsMatch(file.IcedriveFile))
            throw new InvalidDataException("The saved Icedrive share is invalid.");
        var share = await ReadIcedriveShare(page, token);
        var selection = share == null ? null : (await ListIcedriveFiles(share, token, file.IcedriveFile))?.SingleOrDefault();
        if (selection == null || !file.HasEstimatedSize && file.Size.HasValue && selection.Size != file.Size)
            throw new IOException("Icedrive no longer lists this file as downloadable from the saved share.");
        var endpoint = new Uri(IcedriveApi, "download-multi&items=file-" + selection.Id + "&public=1");
        var data = await ReadIcedriveJson(endpoint, page, token);
        if (data == null || data.TryGetValue("error", out var error) && error is true ||
            !data.TryGetValue("urls", out var options) || options is not IList mirrors)
            throw new IOException("Icedrive did not offer a download for this file.");
        Uri target = null;
        foreach (var mirror in mirrors.OfType<Dictionary<string, object>>())
        {
            long? length = Number(mirror, "filesize");
            if (file.Size.HasValue && !file.HasEstimatedSize && length != file.Size ||
                !Uri.TryCreate(Get(mirror, "url"), UriKind.Absolute, out var candidate) || !IsIcedriveStorage(candidate))
                continue;
            target = candidate;
            break;
        }
        if (target == null) throw new IOException("Icedrive did not provide a matching file on its download service.");
        var response = await GetFollowing(target, token, (request, uri) =>
        {
            if (!IsIcedriveStorage(uri)) throw new IOException("Icedrive redirected outside its download service.");
            setRange(request, uri);
        });
        if (response.IsSuccessStatusCode &&
            response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json") &&
            !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new IOException("Icedrive returned a page instead of the requested file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedIcedrive(DownloadFile file, Uri source, CancellationToken token)
    {
        try
        {
            var properties = ReadQueuedProperties(file);
            string id = Get(properties, "internal_file_id") ??
                IcedriveFilePath.Match(file.Url?.AbsolutePath ?? "").Groups["id"].Value;
            Uri page = IcedriveShare(DirectHttpAddress(Get(properties, "URL_CONTENT"))) ??
                IcedriveShare(source) ?? IcedriveShare(file.Url);
            if (page == null || !IcedriveFileId.IsMatch(id) || file.RequiresAccount) return null;
            var share = await ReadIcedriveShare(page, token);
            var item = share == null ? null : (await ListIcedriveFiles(share, token, id))?.SingleOrDefault();
            if (item == null || file.Size.HasValue && !file.HasEstimatedSize && item.Size != file.Size) return null;
            var candidate = CreateIcedriveFile(share, item);
            candidate.Checksum = QueuedChecksum(file, properties);
            return candidate;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or HttpRequestException or
            TimeoutException or InvalidDataException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
