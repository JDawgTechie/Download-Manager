using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] DouyinSites = { "douyin.com", "iesdouyin.com" };
    private static readonly string[] DouyinMediaSites =
        { "douyinvod.com", "douyinpic.com", "bytecdn.cn", "byteimg.com", "amemv.com", "snssdk.com", "ixigua.com" };
    private static readonly Regex DouyinVideoPath = new(
        @"\A/(?:share/)?video/(?<id>[0-9]{1,24})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DouyinShortPath = new(@"\A/[a-zA-Z0-9]{1,100}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DouyinState = new(
        """<script\b(?=[^>]*\bid\s*=\s*["'](?:RENDER_DATA|__NEXT_DATA__)["'])[^>]*>(?<data>.*?)</script\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex DouyinPageState = new(
        """\bwindow\._ROUTER_DATA\s*=\s*(?<data>\{.*\})\s*;?\s*</script>""",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static bool IsDouyinSite(Uri source) => DouyinSites.Any(site => IsPostVideoAddress(source, site));
    private static bool IsDouyinVideo(Uri source) => IsDouyinSite(source) && DouyinVideoPath.IsMatch(source.AbsolutePath);
    private static bool IsDouyinShort(Uri source) => IsDouyinSite(source) &&
        source.Host is "v.douyin.com" or "v.iesdouyin.com" && DouyinShortPath.IsMatch(source.AbsolutePath);

    private static bool IsDouyinMedia(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (DouyinMediaSites.Any(site => IsHost(address, site)) || IsDouyinSite(address) &&
            address.AbsolutePath.StartsWith("/aweme/", StringComparison.OrdinalIgnoreCase));

    private async Task<Uri> ResolveDouyinShort(Uri source, CancellationToken token)
    {
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var visited = new HashSet<Uri>();
        while (visited.Count < 5 && visited.Add(address))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location == null) return null;
            var target = new Uri(address, response.Headers.Location);
            if (target.Scheme != "https") return null;
            if (IsDouyinVideo(target)) return target;
            if (!IsDouyinShort(target)) return null;
            address = target;
        }
        return null;
    }

    private static Dictionary<string, object> FindDouyinPost(string html, string id)
    {
        string markup = DouyinState.Match(html).Groups["data"].Value;
        if (markup.Length == 0) markup = DouyinPageState.Match(html).Groups["data"].Value;
        if (markup.Length == 0) return null;
        markup = WebUtility.HtmlDecode(markup).Trim();
        if (markup.StartsWith("%", StringComparison.Ordinal)) markup = Uri.UnescapeDataString(markup);
        var root = DocumentData(markup);
        if (root == null) return null;
        var pending = new Stack<object>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            object current = pending.Pop();
            if (current is Dictionary<string, object> node)
            {
                if ((Get(node, "awemeId") ?? Get(node, "aweme_id") ?? Get(node, "id")) == id && Map(node, "video") != null)
                    return node;
                foreach (var value in node.Values)
                    if (value is IDictionary or IList) pending.Push(value);
            }
            else if (current is IList list)
                foreach (var value in list)
                    if (value is IDictionary or IList) pending.Push(value);
        }
        return null;
    }

    private static Uri DouyinAddress(object value)
    {
        if (value is string url)
            return Uri.TryCreate(url, UriKind.Absolute, out var address) && IsDouyinMedia(address) ? address : null;
        if (value is Dictionary<string, object> node)
        {
            foreach (string key in new[] { "urlList", "url_list", "url" })
                if (node.TryGetValue(key, out var urls) && DouyinAddress(urls) is { } media) return media;
        }
        if (value is IList items)
            foreach (var item in items)
                if (DouyinAddress(item) is { } media) return media;
        return null;
    }

    private async Task<(Uri Page, Uri Media, string Name)> ReadDouyin(Uri source, CancellationToken token)
    {
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Query = "", Fragment = "" }.Uri;
        string id = DouyinVideoPath.Match(address.AbsolutePath).Groups["id"].Value;
        using var response = await GetFollowing(address, token, (_, target) =>
        {
            if (target.Scheme != "https" || !IsDouyinSite(target)) throw new InvalidDataException("Douyin redirected outside its sharing service.");
        });
        var page = response.RequestMessage.RequestUri;
        if (!response.IsSuccessStatusCode || !IsDouyinVideo(page) ||
            DouyinVideoPath.Match(page.AbsolutePath).Groups["id"].Value != id) return default;
        string html = await ReadText(response.Content, token);
        if (ShareChallenge.IsMatch(html) || html.IndexOf("TTGCaptcha", StringComparison.OrdinalIgnoreCase) >= 0) return default;
        var post = FindDouyinPost(html, id);
        var control = Map(post, "videoControl") ?? Map(post, "video_control");
        if (DownloadProhibited(post) || DownloadProhibited(control) || ArdFlag(post, "isPrivate") ||
            IsFalseDownloadSetting(Get(control, "allowDownload")) || IsFalseDownloadSetting(Get(control, "allow_download")))
            return default;
        var video = Map(post, "video");
        Uri media = null;
        if (video != null)
            foreach (string key in new[] { "downloadAddr", "download_addr", "playAddr", "play_addr", "playApi" })
                if (video.TryGetValue(key, out var candidate) && (media = DouyinAddress(candidate)) != null) break;

        if (media == null)
            foreach (Match tag in PostMediaTags.Matches(html))
            {
                string attrs = tag.Groups["attributes"].Value;
                string tagName = tag.Groups["tag"].Value.ToLowerInvariant();
                string url = tagName == "meta" && ReadHtmlAttribute(attrs, "property") is "og:video" or "og:video:secure_url" ?
                    ReadHtmlAttribute(attrs, "content") : tagName is "source" or "video" ? ReadHtmlAttribute(attrs, "src") : "";
                if (Uri.TryCreate(WebUtility.HtmlDecode(url), UriKind.Absolute, out var published) && IsDouyinMedia(published))
                {
                    media = published;
                    break;
                }
            }
        string title = Get(post, "desc") ?? WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        if (string.IsNullOrWhiteSpace(title)) title = id;
        else if (title.Length > 100) title = title.Substring(0, 100).TrimEnd();
        return (page, media, FileNames.Safe(title) + ".mp4");
    }

    private static bool IsFalseDownloadSetting(string value) =>
        value == "0" || string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);

    private async Task<Package> DiscoverDouyin(Uri source, string destination, CancellationToken token)
    {
        if (IsDouyinShort(source)) source = await ResolveDouyinShort(source, token);
        if (!IsDouyinVideo(source)) return null;
        var (page, media, name) = await ReadDouyin(source, token);
        if (media == null) return null;
        var package = new Package { Source = page, Destination = destination };
        AddDirect(package, page, name, null);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0);
        return package;
    }

    private async Task<HttpResponseMessage> OpenDouyin(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _) = await ReadDouyin(file.Url, token);
        if (media == null) throw new IOException("Douyin did not provide a downloadable public video.");
        return await SendDouyinMedia(file, page, media, range, token);
    }

    private async Task<DownloadFile> ResolveQueuedDouyin(DownloadFile saved, Uri source, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool savedPage = IsDouyinVideo(saved.Url) || IsDouyinShort(saved.Url);
        var original = savedPage ? saved.Url : IsDouyinMedia(saved.Url) &&
            (IsDouyinVideo(source) || IsDouyinShort(source)) ? source : null;
        if (IsDouyinShort(original)) original = await ResolveDouyinShort(original, token);
        if (!IsDouyinVideo(original)) return null;
        var (page, media, name) = await ReadDouyin(original, token);
        if (media == null || !string.Equals(saved.Name, name, StringComparison.OrdinalIgnoreCase) ||
            !savedPage && media.GetLeftPart(UriPartial.Path) != saved.Url.GetLeftPart(UriPartial.Path)) return null;
        var current = new DownloadFile
        {
            Name = name, Url = page, Category = FileCategory.Video, HttpPolicy = new SavedHttpPolicy(true, false, 0)
        };
        using var response = await SendDouyinMedia(current, page, media, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        if (response.StatusCode != HttpStatusCode.PartialContent ||
            response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range)
            return null;
        current.Size = range.Length;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> SendDouyinMedia(DownloadFile file, Uri page, Uri media,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await GetFollowing(media, token, (request, target) =>
        {
            if (!IsDouyinMedia(target)) throw new InvalidDataException("Douyin redirected outside its media service.");
            request.Headers.Referrer = new Uri(page.GetLeftPart(UriPartial.Authority));
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Douyin returned a page instead of its video.");
        }
        return RequireSavedDeliverySize(response, file, "Douyin");
    }
}
