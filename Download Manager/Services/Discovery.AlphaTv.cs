using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string AlphaTv = "alphatv.gr";
    private static readonly Regex AlphaEpisodePath = new(
        @"\A/(?:show|shows|series)/[^/]+/(?:show-episode|episode)/(?<id>[0-9]+)(?:-[^/]+)?/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AlphaVideoNumber = new(@"\A[0-9]{1,20}\z", RegexOptions.CultureInvariant);
    private static readonly Regex AlphaTags = new(
        @"<(?<tag>meta|source|video|div|span|input)\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AlphaTitles = new(
        """<\w+\b[^>]*\bid\s*=\s*["']currentVideoTitle["'][^>]*>\s*(?<name>[^<]+)|<title\b[^>]*>\s*(?<name>[^<]+)</title>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AlphaDate = new(@"/(?<date>[0-9]{8})_[^/]+\.mp4\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsAlphaSite(Uri uri) => uri is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(uri) && uri.Host is (AlphaTv or "www.alphatv.gr");

    private static Uri AlphaPlayerEndpoint(Uri source)
    {
        var query = HttpUtility.ParseQueryString(source.Query);
        string id = query["vid"];
        string show = query["showId"];
        if (id == null || show == null || !AlphaVideoNumber.IsMatch(id) || !AlphaVideoNumber.IsMatch(show)) return null;
        string year = query["year"];
        string parameters = "vid=" + id + "&showId=" + show;
        if (!string.IsNullOrEmpty(year) && AlphaVideoNumber.IsMatch(year)) parameters += "&year=" + year;
        return new Uri("https://www.alphatv.gr/ajax/Isobar.AlphaTv.Components.PopUpVideo.PopUpVideo.PlayMedia/?" + parameters);
    }

    private static bool IsAlphaEpisode(Uri source) => IsAlphaSite(source) &&
        (AlphaEpisodePath.IsMatch(source.AbsolutePath) || AlphaPlayerEndpoint(source) != null);

    private static bool IsAlphaDelivery(Uri uri) => uri is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0, Scheme: "https" } &&
        (IsHost(uri, AlphaTv) || IsHost(uri, "siliconweb.com"));

    private static Uri AlphaMedia(Uri origin, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(origin, WebUtility.HtmlDecode(value), out var media) ||
            !IsWeb(media) || !media.IsDefaultPort || media.UserInfo.Length != 0) return null;
        var secure = new UriBuilder(media) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        return IsAlphaDelivery(secure) && FileNames.Extension(secure.AbsolutePath).ToLowerInvariant() is (".mp4" or ".m3u8") ? secure : null;
    }

    private async Task<(Uri Media, string Title)> ReadAlphaEpisode(Uri source, CancellationToken token)
    {
        if (!IsAlphaEpisode(source)) return default;
        var legacy = AlphaPlayerEndpoint(source);
        string episodeId = AlphaEpisodePath.Match(source.AbsolutePath).Groups["id"].Value;
        var page = legacy ?? new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var response = await GetFollowing(page, token, (request, uri) =>
        {
            if (!IsAlphaSite(uri) || uri.Scheme != "https" ||
                (legacy == null ? AlphaEpisodePath.Match(uri.AbsolutePath).Groups["id"].Value != episodeId : uri.PathAndQuery != legacy.PathAndQuery))
                throw new InvalidDataException("Alpha TV redirected outside the selected episode.");
            if (legacy != null) request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        });
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return default;
        string html = await ReadText(response.Content, token);
        var current = response.RequestMessage.RequestUri;
        Uri media = null;
        string title = null;
        foreach (Match tag in AlphaTags.Matches(html))
        {
            string attributes = tag.Groups["attributes"].Value;
            string kind = tag.Groups["tag"].Value.ToLowerInvariant();
            if (kind == "meta")
            {
                string property = ReadHtmlAttribute(attributes, "property");
                if (property == "og:title") title = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "content"));
                if (property is ("og:video" or "og:video:secure_url"))
                    media ??= AlphaMedia(current, ReadHtmlAttribute(attributes, "content"));
            }
            else if (kind is ("source" or "video"))
            {
                media ??= AlphaMedia(current, ReadHtmlAttribute(attributes, "src"));
            }
            else if (ReadHtmlAttribute(attributes, "id").Equals("currentvideourl", StringComparison.OrdinalIgnoreCase))
            {
                media ??= AlphaMedia(current, ReadHtmlAttribute(attributes, "data-url"));
                string config = ReadHtmlAttribute(attributes, "data-plugin-player");
                if (config.Length == 0) config = ReadHtmlAttribute(attributes, "data-plugin-kplayer");
                if (media == null && config.Length > 0)
                {
                    try { media = AlphaMedia(current, Get(Parse(WebUtility.HtmlDecode(config)), "url")); }
                    catch (Exception error) when (error is ArgumentException or InvalidOperationException) { }
                }
            }
        }
        if (media == null)
        {
            var published = new Package();
            AddPublishedMedia(published, html, current, new HashSet<Uri>());
            media = published.Files.Where(file => file.Category == FileCategory.Video)
                .Select(file => AlphaMedia(current, file.Url.AbsoluteUri)).FirstOrDefault(address => address != null);
        }
        if (media == null) return default;
        if (string.IsNullOrWhiteSpace(title))
            title = WebUtility.HtmlDecode(AlphaTitles.Match(html).Groups["name"].Value);
        title = title.Replace(" | AlphaTV", "").Trim();
        if (title.Length == 0) title = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(media.Segments.Last()));
        if (legacy != null)
        {
            string prefix = DateTime.TryParseExact(AlphaDate.Match(media.AbsolutePath).Groups["date"].Value, "yyyyMMdd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date.ToString("yyyy-MM-dd_", CultureInfo.InvariantCulture) : "";
            title = prefix + "alphatv_" + title;
        }
        return (media, FileNames.Safe(title));
    }

    private async Task<Package> DiscoverAlphaEpisode(Uri source, string destination, CancellationToken token)
    {
        var (media, title) = await ReadAlphaEpisode(source, token);
        if (media == null) return null;
        if (FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            return await DiscoverHlsPackage(source, media, title, destination, token);
        var package = new Package { Source = source, Destination = destination, Name = title };
        package.Files.Add(new DownloadFile { Url = source, Name = title + ".mp4", Category = FileCategory.Video });
        return package;
    }

    private async Task<HttpResponseMessage> OpenAlphaEpisode(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token, HttpMethod method = null)
    {
        var (media, _) = await ReadAlphaEpisode(file.Url, token);
        if (media == null || !FileNames.Extension(media.AbsolutePath).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Alpha TV did not return the selected video file.");
        var response = await GetFollowing(media, token, (request, uri) =>
        {
            if (!IsAlphaDelivery(uri)) throw new InvalidDataException("Alpha TV redirected outside its video service.");
            setRange?.Invoke(request, uri);
        }, method);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Alpha TV returned a page instead of the selected video file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedAlphaEpisode(DownloadFile file, string destination, CancellationToken token)
    {
        try
        {
            var package = await DiscoverAlphaEpisode(file.Url, destination, token);
            bool hasExactSize = file.Size is > 0 && !file.HasEstimatedSize;
            var candidate = package?.Files.FirstOrDefault(item => string.Equals(item.Name, file.Name, StringComparison.OrdinalIgnoreCase));
            if (candidate == null && hasExactSize && package?.Files.Count == 1 && package.Files[0].Hls == null &&
                FileNames.Extension(file.Name).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                candidate = package.Files[0];
            if (candidate == null) return null;
            if (file.Size.HasValue && !file.HasEstimatedSize)
            {
                if (candidate.Hls != null) return null;
                using var head = await OpenAlphaEpisode(candidate, (request, _) => request.Headers.AcceptEncoding.ParseAdd("identity"),
                    token, HttpMethod.Head);
                long? size = head.IsSuccessStatusCode ? head.Content.Headers.ContentLength : null;
                if (size == null && (head.IsSuccessStatusCode ||
                    head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented))
                {
                    using var firstByte = await OpenAlphaEpisode(candidate, (request, _) =>
                    {
                        request.Headers.Range = new RangeHeaderValue(0, 0);
                        request.Headers.AcceptEncoding.ParseAdd("identity");
                    }, token);
                    if (firstByte.StatusCode == HttpStatusCode.PartialContent &&
                        firstByte.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range)
                        size = range.Length;
                }
                if (size != file.Size) return null;
                candidate.Size = file.Size;
            }
            candidate.Name = file.Name;
            candidate.Checksum = QueuedChecksum(file, ReadQueuedProperties(file));
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
