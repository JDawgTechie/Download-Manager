using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string BibelTv = "bibeltv.de";
    private static readonly Regex BibelTvPath = new(
        @"\A/mediathek/videos/(?:crn/[0-9]+|[a-z0-9-]+-[0-9]+|[0-9]+-[a-z0-9-]+)/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BibelTvPageData = new(
        """<script\b[^>]*(?:id\s*=\s*["']__NEXT_DATA__["']|type\s*=\s*["']application/ld\+json["'])[^>]*>(?<json>.*?)</script>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static bool IsBibelTvPage(Uri source) => IsPostVideoAddress(source, BibelTv) && BibelTvPath.IsMatch(source.AbsolutePath);

    private static bool IsBibelTvMedia(Uri source) => source is { Scheme: "https" } &&
        (IsPostVideoAddress(source, BibelTv) || IsPostVideoAddress(source, "medianac.com") || IsPostVideoAddress(source, "kaltura.com"));

    private async Task<Package> DiscoverBibelTv(Uri source, string destination, CancellationToken token)
    {
        if (!IsBibelTvPage(source)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, BibelTv, token);
        if (html == null) return null;
        string title = FileNames.Safe(WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim());
        var package = new Package { Source = page, Destination = destination, Name = title };
        var known = new HashSet<Uri>();
        foreach (Match tag in BibelTvPageData.Matches(html))
        {
            object root;
            try { root = new JavaScriptSerializer().DeserializeObject(WebUtility.HtmlDecode(tag.Groups["json"].Value)); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException) { continue; }
            var pending = new Stack<object>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                object value = pending.Pop();
                if (value is IList array)
                {
                    foreach (object item in array) pending.Push(item);
                    continue;
                }
                if (value is not Dictionary<string, object> record || ArdFlag(record, "drm") || ArdFlag(record, "isDrmProtected")) continue;
                string type = Get(record, "type") ?? Get(record, "mimeType");
                if (Get(record, "@type") == "VideoObject")
                    await AddBibelTvMedia(package, page, Get(record, "contentUrl"), known, token);
                else if (type is "video/mp4" or "application/x-mpegURL" or "application/vnd.apple.mpegurl")
                    await AddBibelTvMedia(package, page, Get(record, "url") ?? Get(record, "src"), known, token);
                foreach (object child in record.Values)
                    if (child is IDictionary or IList) pending.Push(child);
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task AddBibelTvMedia(Package package, Uri page, string value, HashSet<Uri> known, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(page, value, out var stream) || !IsBibelTvMedia(stream)) return;
        await AddPostVideoResource(package, stream, known, token, referrer: page);
    }

    private async Task<DownloadFile> ResolveQueuedBibelTv(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        var page = IsBibelTvPage(file.Url) ? file.Url : IsBibelTvMedia(file.Url) && IsBibelTvPage(source) ? source : null;
        if (page == null || file.Size is not > 0 || file.HasEstimatedSize) return null;
        try
        {
            var package = await DiscoverBibelTv(page, destination, token);
            return await MatchQueuedPublishedMedia(file, package, IsBibelTvMedia, token);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
