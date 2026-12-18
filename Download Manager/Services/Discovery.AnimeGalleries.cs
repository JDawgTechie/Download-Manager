using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string AnimeGalleries = "animegalleries.net";
    private static readonly Regex AnimeGalleryPath = new(
        @"\A/(?<kind>img|album)/(?<id>[0-9]{1,20})(?:/page/[0-9]{1,8})?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex AnimeGalleryImage = new(
        """<img\b(?<attributes>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AnimeGalleryHolder = new(
        """\bid\s*=\s*["']photoholder["'][^>]*>\s*<img\b(?<attributes>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AnimeGalleryName = new(
        @"\bFilename:\s*</td>\s*<td\b[^>]*>\s*(?<name>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static Match AnimeGallerySelection(Uri address) =>
        address is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(address) && address.Host is (AnimeGalleries or "www.animegalleries.net") ? AnimeGalleryPath.Match(address.AbsolutePath) : null;

    private static bool IsAnimeGalleryMedia(Uri address) =>
        address is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsHost(address, AnimeGalleries) && address.AbsolutePath.StartsWith("/albums/", StringComparison.Ordinal);

    private async Task<(Uri Page, string Html)> ReadAnimeGalleryPage(Uri source, CancellationToken token)
    {
        var selection = AnimeGallerySelection(source);
        using var response = await GetFollowing(source, token, (_, uri) =>
        {
            var target = AnimeGallerySelection(uri);
            if (uri.Scheme != "https" || target?.Success != true ||
                target.Groups["kind"].Value != selection.Groups["kind"].Value || target.Groups["id"].Value != selection.Groups["id"].Value)
                throw new InvalidDataException("Anime Galleries redirected outside the selected page.");
        });
        return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"
            ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
    }

    private async Task<(Uri Media, string Name)> ReadAnimeGalleryImage(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadAnimeGalleryPage(source, token);
        if (html == null) return default;
        var holder = AnimeGalleryHolder.Match(html);
        IEnumerable<Match> candidates = holder.Success ? new[] { holder } : AnimeGalleryImage.Matches(html).Cast<Match>();
        foreach (string value in candidates.SelectMany(candidate => new[] { "data-original", "data-src", "src" }
            .Select(attribute => WebUtility.HtmlDecode(ReadHtmlAttribute(candidate.Groups["attributes"].Value, attribute)))))
        {
            if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(page, value, out var media) || !IsWeb(media) || !media.IsDefaultPort)
                continue;
            var secure = new UriBuilder(media) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            string remoteName = Uri.UnescapeDataString(secure.Segments.Last());
            if (!IsAnimeGalleryMedia(secure) || FileNames.Category(remoteName) != FileCategory.Images ||
                remoteName.StartsWith("thumb_", StringComparison.OrdinalIgnoreCase)) continue;
            string name = WebUtility.HtmlDecode(AnimeGalleryName.Match(html).Groups["name"].Value).Trim();
            return (secure, FileNames.Safe(FileNames.Category(name) == FileCategory.Images ? name : remoteName));
        }
        return default;
    }

    private async Task<Package> DiscoverAnimeGallery(Uri source, string destination, CancellationToken token)
    {
        var selection = AnimeGallerySelection(source);
        if (selection?.Success != true) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Query = "", Fragment = "" }.Uri;
        string album = selection.Groups["id"].Value;
        var package = new Package { Source = address, Destination = destination, Name = "Anime Galleries " + album };
        if (selection.Groups["kind"].Value == "img")
        {
            var (media, name) = await ReadAnimeGalleryImage(address, token);
            if (media == null) return null;
            package.Name = name;
            package.Files.Add(new DownloadFile { Url = address, Name = name, Category = FileCategory.Images });
            return package;
        }

        package.UseSubfolder = true;
        var pending = new Queue<Uri>();
        pending.Enqueue(address);
        var pages = new HashSet<string>(StringComparer.Ordinal) { address.AbsolutePath.TrimEnd('/') };
        var images = new Dictionary<string, DownloadFile>(StringComparer.Ordinal);
        while (pending.Count > 0)
        {
            var listing = pending.Dequeue();
            var (page, html) = await ReadAnimeGalleryPage(listing, token);
            if (html == null) continue;
            if (listing == address)
            {
                string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
                if (title.Length > 0) package.Name = FileNames.Safe(title);
            }
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
                if (href.Length == 0 || !Uri.TryCreate(page, href, out var target)) continue;
                var child = AnimeGallerySelection(target);
                if (child?.Success != true) continue;
                target = new UriBuilder(target) { Scheme = "https", Port = -1, Query = "", Fragment = "" }.Uri;
                string id = child.Groups["id"].Value;
                if (child.Groups["kind"].Value == "album")
                {
                    if (id == album && pages.Add(target.AbsolutePath.TrimEnd('/'))) pending.Enqueue(target);
                    continue;
                }
                if (!images.TryGetValue(id, out var file))
                {
                    file = new DownloadFile { Url = target, Name = id + ".jpg", Category = FileCategory.Images };
                    images.Add(id, file);
                }
                string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim();
                if (FileNames.Category(label) == FileCategory.Images) file.Name = FileNames.Safe(label);
            }
        }
        foreach (var group in images.GroupBy(entry => entry.Value.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() < 2) continue;
            foreach (var entry in group)
                entry.Value.Name = FileNames.Safe(Path.GetFileNameWithoutExtension(entry.Value.Name) + " - " + entry.Key) +
                    FileNames.Extension(entry.Value.Name);
        }
        package.Files.AddRange(images.Values);
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<HttpResponseMessage> OpenAnimeGalleryImage(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token, HttpMethod method = null)
    {
        var (media, _) = await ReadAnimeGalleryImage(file.Url, token);
        if (media == null) throw new FileNotFoundException("Anime Galleries no longer lists this image.");
        var response = await GetFollowing(media, token, (request, target) =>
        {
            if (!IsAnimeGalleryMedia(target)) throw new InvalidDataException("The image redirected outside Anime Galleries.");
            setRange?.Invoke(request, target);
        }, method);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Anime Galleries returned a page instead of the requested image.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedAnimeGallery(DownloadFile file, string destination, CancellationToken token)
    {
        try
        {
            if (AnimeGallerySelection(file.Url)?.Groups["kind"].Value != "img") return null;
            var package = await DiscoverAnimeGallery(file.Url, destination, token);
            var candidate = package?.Files.SingleOrDefault();
            bool exactSize = file.Size is > 0 && !file.HasEstimatedSize;
            if (candidate == null || !string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
                (!exactSize || !FileNames.Extension(file.Name).Equals(FileNames.Extension(candidate.Name), StringComparison.OrdinalIgnoreCase)))
                return null;
            if (exactSize)
            {
                using var head = await OpenAnimeGalleryImage(candidate,
                    (request, _) => request.Headers.AcceptEncoding.ParseAdd("identity"), token, HttpMethod.Head);
                long? size = head.IsSuccessStatusCode ? head.Content.Headers.ContentLength : null;
                if (size == null && (head.IsSuccessStatusCode ||
                    head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented))
                {
                    using var probe = await OpenAnimeGalleryImage(candidate, (request, _) =>
                    {
                        request.Headers.Range = new RangeHeaderValue(0, 0);
                        request.Headers.AcceptEncoding.ParseAdd("identity");
                    }, token);
                    if (probe.StatusCode == HttpStatusCode.PartialContent &&
                        probe.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range)
                        size = range.Length;
                }
                if (size != file.Size) return null;
                candidate.Size = file.Size;
            }
            candidate.Name = file.Name;
            candidate.Checksum = ReadQueuedChecksum(file);
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
