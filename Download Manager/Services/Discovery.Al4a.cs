using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Al4a = "al4a.com";
    private static readonly Regex Al4aPath = new(
        @"\A/(?:video/(?<slug>[a-z0-9-]*)-(?<id>[0-9]{1,18})\.html|embed/(?<id>[0-9]{1,18}))/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Al4aTags = new(
        @"<(?<tag>meta|source|video)\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Al4aPlayerFiles = new(
        """\b(?:(?:var\s+)?(?:defFile|mobFile)\s*=|(?:["']?(?:file|video|url)["']?)\s*:)\s*["'](?<url>https?://[^"'\s<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string Al4aId(Uri uri) => uri is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(uri) && uri.Host is (Al4a or "www.al4a.com") ? Al4aPath.Match(uri.AbsolutePath).Groups["id"].Value : "";

    private static bool IsAl4aMedia(Uri uri) => uri is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0, Scheme: "https" } &&
        IsHost(uri, Al4a) && !uri.IsLoopback;

    private sealed record Al4aAsset(Uri Address, string Extension);

    private static Al4aAsset Al4aSource(Uri page, string value, string mime = null)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(page, WebUtility.HtmlDecode(value).Replace(@"\/", "/"), out var uri) ||
            !uri.IsDefaultPort || !IsHost(uri, Al4a) || !IsWeb(uri)) return null;
        var secure = new UriBuilder(uri) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (!IsAl4aMedia(secure) || Al4aId(secure).Length != 0 || secure.AbsolutePath == "/") return null;
        string extension = FileNames.Extension(secure.AbsolutePath).ToLowerInvariant();
        if (extension is not (".mp4" or ".flv"))
        {
            extension = mime?.Split(';')[0].Trim().ToLowerInvariant() switch
            {
                "video/mp4" => ".mp4",
                "video/x-flv" or "video/flv" => ".flv",
                _ => null
            };
        }
        return extension == null ? null : new Al4aAsset(secure, extension);
    }

    private async Task<(Uri Page, Al4aAsset Media, string Title)> ReadAl4a(Uri source, CancellationToken token, string preferredExtension = null)
    {
        string id = Al4aId(source);
        if (id.Length == 0) return default;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var canonical = new Uri("https://www.al4a.com/video/-" + id + ".html");
        var candidates = source.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase)
            ? new[] { canonical, page } : new[] { page };
        foreach (var address in candidates)
        {
            using var response = await GetFollowing(address, token, (_, target) =>
            {
                if (target.Scheme != "https" || Al4aId(target) != id)
                    throw new InvalidDataException("AL4A redirected outside the selected video page.");
            });
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") continue;
            var current = response.RequestMessage.RequestUri;
            string html = await ReadText(response.Content, token);
            string title = null;
            var media = new List<Al4aAsset>();
            var tags = Al4aTags.Matches(html).Cast<Match>().ToArray();
            string videoMime = tags.Where(tag => tag.Groups["tag"].Value.Equals("meta", StringComparison.OrdinalIgnoreCase))
                .Select(tag => tag.Groups["attributes"].Value)
                .Where(attributes => ReadHtmlAttribute(attributes, "property") == "og:video:type")
                .Select(attributes => ReadHtmlAttribute(attributes, "content")).FirstOrDefault();
            foreach (var tag in tags)
            {
                string attributes = tag.Groups["attributes"].Value;
                if (tag.Groups["tag"].Value.Equals("meta", StringComparison.OrdinalIgnoreCase))
                {
                    string property = ReadHtmlAttribute(attributes, "property");
                    if (property == "og:title") title ??= WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "content"))?.Trim();
                    if (property is ("og:video" or "og:video:url" or "og:video:secure_url"))
                        media.Add(Al4aSource(current, ReadHtmlAttribute(attributes, "content"), videoMime));
                }
                else
                    media.Add(Al4aSource(current, ReadHtmlAttribute(attributes, "src"), ReadHtmlAttribute(attributes, "type")));
            }
            var selected = media.Concat(Al4aPlayerFiles.Matches(html).Cast<Match>()
                .Select(match => Al4aSource(current, match.Groups["url"].Value)))
                .FirstOrDefault(asset => asset != null && (preferredExtension == null ||
                    string.Equals(asset.Extension, preferredExtension, StringComparison.OrdinalIgnoreCase)));
            if (selected == null) continue;
            if (string.IsNullOrWhiteSpace(title))
                title = Al4aPath.Match(current.AbsolutePath).Groups["slug"].Value.Replace('-', ' ').Trim();
            return (current, selected, FileNames.Safe(title.Length == 0 ? id : title));
        }
        return default;
    }

    private async Task<Package> DiscoverAl4a(Uri source, string destination, CancellationToken token, string preferredExtension = null)
    {
        var (page, media, title) = await ReadAl4a(source, token, preferredExtension);
        if (media == null) return null;
        var package = new Package { Source = page, Name = title, Destination = destination };
        package.Files.Add(new DownloadFile
        {
            Url = page, Name = title + media.Extension, Category = FileCategory.Video
        });
        return package;
    }

    private async Task<HttpResponseMessage> OpenAl4a(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token, HttpMethod method = null)
    {
        var (page, media, _) = await ReadAl4a(file.Url, token, FileNames.Extension(file.Name));
        if (media == null)
            throw new IOException("AL4A did not publish the saved video format.");
        var response = await GetFollowing(media.Address, token, (request, target) =>
        {
            if (!IsAl4aMedia(target)) throw new InvalidDataException("AL4A redirected outside its media service.");
            request.Headers.Referrer = new Uri(page.GetLeftPart(UriPartial.Authority) + "/");
            setRange?.Invoke(request, target);
        }, method);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("AL4A returned a page instead of the requested video.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedAl4a(DownloadFile file, string destination, CancellationToken token)
    {
        try
        {
            var package = await DiscoverAl4a(file.Url, destination, token, FileNames.Extension(file.Name));
            var candidate = package?.Files.SingleOrDefault();
            string checksum = ReadQueuedChecksum(file);
            bool knownSize = file.Size.HasValue && !file.HasEstimatedSize;
            if (candidate == null || (!string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) &&
                (!knownSize || checksum == null)))
                return null;
            if (knownSize)
            {
                using var head = await OpenAl4a(candidate, null, token, HttpMethod.Head);
                using var probe = head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented
                    ? await OpenRepresentationProbe(candidate, null, token) : null;
                var response = probe ?? head;
                var range = response.Content.Headers.ContentRange;
                long? length = response.StatusCode switch
                {
                    HttpStatusCode.OK => response.Content.Headers.ContentLength,
                    HttpStatusCode.PartialContent when range is { Unit: "bytes", From: 0, To: 0 } => range.Length,
                    _ => null
                };
                if (length != file.Size) return null;
                candidate.Size = file.Size;
            }
            candidate.Name = file.Name;
            candidate.Checksum = checksum;
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
