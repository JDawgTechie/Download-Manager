using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string FilesFm = "files.fm";
    private static readonly Uri FilesFmOrigin = new("https://files.fm/");
    private static readonly Regex FilesFmId = new(@"\A[a-z0-9]{1,160}\z", RegexOptions.IgnoreCase);
    private static readonly Regex FilesFmPath = new(@"\A/(?<type>f|u)/(?<id>[a-z0-9]{1,160})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FilesFmEntries = new(@"\b(?:var\s+)?objFilesData\s*=\s*(?<value>\{.*?\})\s*;", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex FilesFmName = new("""\barrDisplayNames\s*=\s*\[\s*"(?<value>[^"]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilesFmSize = new(@"\barrSizesInBytes\s*=\s*\[\s*(?<value>[0-9]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilesFmTorrent = new(@"\bnew\s+WebTorrentDownloadForm\s*\(", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string FilesFmFileId(Uri source)
    {
        if (!IsPostVideoAddress(source, FilesFm)) return null;
        if (source.AbsolutePath.Equals("/down.php", StringComparison.OrdinalIgnoreCase))
        {
            string id = System.Web.HttpUtility.ParseQueryString(source.Query)["i"];
            return id != null && FilesFmId.IsMatch(id) ? id : null;
        }
        var match = FilesFmPath.Match(source.AbsolutePath);
        return match.Success && match.Groups["type"].Value.Equals("f", StringComparison.OrdinalIgnoreCase) ? match.Groups["id"].Value : null;
    }

    private static bool IsFilesFmDelivery(Uri address) => address is { Scheme: "https" } && IsPostVideoAddress(address, FilesFm);

    private async Task<Package> DiscoverFilesFm(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, FilesFm)) return null;
        string fileId = FilesFmFileId(source);
        var match = FilesFmPath.Match(source.AbsolutePath);
        bool folder = expand && match.Success && match.Groups["type"].Value.Equals("u", StringComparison.OrdinalIgnoreCase);
        if (fileId == null && !folder) return null;
        var package = new Package { Source = source, Destination = destination };
        if (!folder)
        {
            var page = new Uri(FilesFmOrigin, "f/" + fileId);
            var (effective, html) = await ReadPublicVideoPost(page, FilesFm, token);
            string name = html == null ? null : FilePageValue(FilesFmName, html);
            if (string.IsNullOrWhiteSpace(name)) name = System.Web.HttpUtility.ParseQueryString(source.Query)["n"] ?? fileId;
            long? size = html != null && long.TryParse(FilePageValue(FilesFmSize, html), out long bytes) ? bytes : null;
            if (html != null && FilesFmTorrent.IsMatch(html))
            {
                var torrent = new Uri(FilesFmOrigin, "torrent/get_torrent.php?file_hash=" + fileId);
                var detected = await DiscoverHttpAttachment(page, new Uri(FilesFmOrigin, "down.php?i=" + fileId), destination,
                    token, IsFilesFmDelivery, getOnUnsupportedHead: true, allowInline: true);
                if (detected == null)
                {
                    package.Name = FileNames.Safe(name);
                    AddEGalleryFile(package, torrent, name + ".torrent");
                    return package;
                }
            }
            if (effective == null && await DiscoverHttpAttachment(source, new Uri(FilesFmOrigin, "down.php?i=" + fileId),
                destination, token, IsFilesFmDelivery, getOnUnsupportedHead: true, allowInline: true) is { } direct)
                return direct;
            if (html == null) return null;
            package.Name = FileNames.Safe(name);
            AddFilesFmItem(package, fileId, name, size, page, null);
            return package;
        }

        string root = match.Groups["id"].Value;
        var pending = new Queue<(string Id, string Path)>();
        var seenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Enqueue((root, null));
        while (pending.Count > 0 && seenFolders.Count < 150)
        {
            var item = pending.Dequeue();
            if (!seenFolders.Add(item.Id)) continue;
            var gallery = new Uri(FilesFmOrigin, "u/" + item.Id);
            var listing = new Uri(gallery, "?view=gallery&items_only=true&index=0&count=10000");
            var (effective, html) = await ReadPublicVideoPost(listing, FilesFm, token);
            if (html == null) continue;
            if (html.IndexOf("list_private_upload_msg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                Regex.IsMatch(html, """\bname\s*=\s*["']upl_passw["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            {
                if (item.Id == root) throw new IOException("Open the protected Files.fm share in your browser to access its files.");
                continue;
            }
            if (item.Id == root) package.Name = EGalleryTitle(effective, html).Replace(" | files.fm", "").Trim();
            string json = FilesFmEntries.Match(html).Groups["value"].Value;
            if (json.Length > 0)
            {
                var entries = Parse(json);
                foreach (var data in (entries?.Values.AsEnumerable() ?? Enumerable.Empty<object>()).OfType<Dictionary<string, object>>())
                {
                    string id = Get(data, "hash");
                    string name = Get(data, "display_name");
                    if (id == null || !FilesFmId.IsMatch(id) || string.IsNullOrWhiteSpace(name) || !seenFiles.Add(id)) continue;
                    AddFilesFmItem(package, id, WebUtility.HtmlDecode(name), Number(data, "size"), gallery, item.Path);
                }
            }
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                var target = PublicPostMediaLink(effective, ReadHtmlAttribute(link.Groups["attributes"].Value, "href"), FilesFm);
                if (target == null) continue;
                var child = FilesFmPath.Match(target.AbsolutePath);
                if (!child.Success || child.Groups["type"].Value != "u" || seenFolders.Contains(child.Groups["id"].Value)) continue;
                string title = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
                title = FileNames.Safe(title.Length == 0 ? child.Groups["id"].Value : title);
                pending.Enqueue((child.Groups["id"].Value, item.Path == null ? title : Path.Combine(item.Path, title)));
            }
            string redirected = FilesFmFileId(effective);
            if (redirected != null && seenFiles.Add(redirected))
                AddFilesFmItem(package, redirected, EGalleryTitle(effective, html), null, effective, item.Path);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static void AddFilesFmItem(Package package, string id, string name, long? size, Uri source, string folder)
    {
        Uri delivery = new(FilesFmOrigin, "down.php?i=" + id);
        AddEGalleryFile(package, delivery, name, size);
        var file = package.Files[package.Files.Count - 1];
        file.RelativeFolder = folder;
        file.FFilePage = new PublishedFilePage(FilesFm, source, null, null);
        file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
    }

    private async Task<DownloadFile> ResolveQueuedFilesFm(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        bool IsFilesFmPage(Uri address) => IsPostVideoAddress(address, FilesFm);
        var retained = ReadQueuedStreamPages(saved, source, IsFilesFmPage).Prepend(saved.FFilePage?.Page)
            .Concat(ReadQueuedDescriptorPages(saved, IsFilesFmPage))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")))
            .Append(DirectHttpAddress(Get(properties, "mainlink"))).Append(DirectHttpAddress(Get(descriptor, "mainlink")))
            .Where(IsFilesFmPage).ToArray();
        var files = retained.Where(address => FilesFmFileId(address) != null).ToArray();
        if (files.Length == 0 || files.Select(FilesFmFileId).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any()) return null;
        var original = files[0];
        string id = FilesFmFileId(original);
        var parents = retained.Where(address => string.Equals(FilesFmPath.Match(address.AbsolutePath).Groups["type"].Value,
                "u", StringComparison.OrdinalIgnoreCase))
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        var parent = parents.Length == 1
            ? new UriBuilder(parents[0].First()) { Scheme = "https", Port = -1, Fragment = "" }.Uri
            : null;
        bool exactSize = saved.Size is > 0 && !saved.HasEstimatedSize;
        var current = (await DiscoverFilesFm(original, destination, false, token))?.Files.SingleOrDefault();
        if (current == null && exactSize && parent != null && !string.IsNullOrWhiteSpace(saved.Name))
        {
            var package = new Package { Source = parent, Destination = destination };
            AddFilesFmItem(package, id, saved.Name, null, parent, saved.RelativeFolder);
            current = package.Files.Single();
        }
        if (current == null || !string.Equals(FilesFmFileId(current.Url), id, StringComparison.OrdinalIgnoreCase))
            return null;
        var expectedNames = new[] { saved.Name, Get(properties, "originalname"), Get(descriptor, "originalname") }
            .Where(name => !string.IsNullOrWhiteSpace(name));
        if (!expectedNames.Any(name => string.Equals(FileNames.Safe(name), current.Name, StringComparison.OrdinalIgnoreCase)))
            return null;
        if (parent != null && current.FFilePage != null)
            current.FFilePage = current.FFilePage with { Page = parent };
        if ((current.Size == null || current.HasEstimatedSize) && current.FFilePage != null)
        {
            using var probe = await OpenFilesFm(current, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token, allowPreview: false);
            if (probe.Content.Headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase)) &&
                (probe.StatusCode switch
                {
                    HttpStatusCode.PartialContent when probe.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
                    HttpStatusCode.OK => probe.Content.Headers.ContentLength,
                    _ => null
                }) is long length && length > 0)
            {
                current.Size = length;
                current.HasEstimatedSize = false;
            }
        }
        current.Name = saved.Name;
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenFilesFm(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowPreview = true)
    {
        string id = FilesFmFileId(file.Url);
        Uri referrer = file.FFilePage.Page;
        if (id == null || !IsFilesFmDelivery(referrer)) throw new InvalidDataException("The saved Files.fm item is invalid.");
        var response = await Request(new Uri(FilesFmOrigin, "down.php?i=" + id));
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file) || response.StatusCode == HttpStatusCode.Forbidden)
        {
            response.Dispose();
            if (!allowPreview || file.Category != FileCategory.Images)
                throw new IOException("Files.fm did not return a downloadable file.");
            response = await Request(new Uri(FilesFmOrigin, "thumb_show.php?i=" + id + "&n=" + Uri.EscapeDataString(file.Name) + "&refresh1"));
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true)
            {
                using (response) throw new IOException("Files.fm did not return the published image.");
            }
        }
        return RequireSavedDeliverySize(response, file, "Files.fm");

        Task<HttpResponseMessage> Request(Uri start) => GetFollowing(start, token, (request, target) =>
        {
            if (!IsFilesFmDelivery(target))
                throw new InvalidDataException("The file redirected outside Files.fm.");
            request.Headers.Referrer = referrer;
            range(request, target);
        });
    }
}
