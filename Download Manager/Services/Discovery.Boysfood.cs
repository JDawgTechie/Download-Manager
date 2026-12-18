using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Boysfood = "boysfood.com";
    private static readonly Regex BoysfoodVideo = new(
        @"\A/(?:embed/[0-9]+|(?:free-porn-videos|videos)/[0-9]+/[a-z0-9-]+)/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BoysfoodDownload = new(
        """\bDownload:\s*<a\b(?<attributes>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsBoysfoodVideo(Uri source) =>
        IsPostVideoAddress(source, Boysfood) && BoysfoodVideo.IsMatch(source.AbsolutePath);

    private async Task<Package> DiscoverBoysfood(Uri source, string destination, CancellationToken token, bool includeExternal = true)
    {
        if (!IsBoysfoodVideo(source)) return null;
        var watch = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(watch, Boysfood, token);
        if (html == null) return null;
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        var package = new Package
        {
            Source = page, Destination = destination, Name = title.Length == 0 ? Boysfood : FileNames.Safe(title)
        };
        var seen = new HashSet<Uri>();
        var frames = await AddPublicPostMedia(package, page, html, Boysfood, seen, token);
        foreach (Match anchor in BoysfoodDownload.Matches(html))
        {
            var link = PublicPostMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"), Boysfood);
            await AddPostVideoResource(package, link, seen, token, referrer: page);
        }
        if (package.Files.Count > 0) return SetBoysfoodReferrer(package, page);

        foreach (var frame in frames.Where(frame => frame.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase) &&
            BoysfoodVideo.IsMatch(frame.AbsolutePath)))
        {
            var (embed, markup) = await ReadPublicVideoPost(frame, Boysfood, token);
            if (markup == null) continue;
            int firstFile = package.Files.Count;
            await AddPublicPostMedia(package, embed, markup, Boysfood, seen, token);
            foreach (var file in package.Files.Skip(firstFile))
                SetBoysfoodReferrer(file, embed);
        }
        if (package.Files.Count > 0) return package;
        if (!includeExternal) return null;

        foreach (Match tag in PostMediaTags.Matches(html))
        {
            if (!tag.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(tag.Groups["attributes"].Value, "src")), out var embed) ||
                embed.Scheme != "https" || !IsDebridPublicLink(embed) || IsHost(embed, Boysfood) || !seen.Add(embed)) continue;
            var published = await DiscoverPublicVideoPost(embed, destination, token) ?? await DiscoverBitChute(embed, destination, token);
            if (published != null) package.Files.AddRange(published.Files.Where(file => seen.Add(file.Url)));
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static Package SetBoysfoodReferrer(Package package, Uri page)
    {
        foreach (var file in package.Files)
            SetBoysfoodReferrer(file, page);
        return package;
    }

    private static void SetBoysfoodReferrer(DownloadFile file, Uri page)
    {
        if (file.Hls == null)
            file.SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
        else
            file.Hls = file.Hls with { Referrer = page };
    }

    private async Task<DownloadFile> ResolveQueuedBoysfood(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.Size is not > 0 || file.HasEstimatedSize) return null;
        var page = IsBoysfoodVideo(file.Url) ? file.Url :
            IsPostVideoAddress(file.Url, Boysfood) && IsBoysfoodVideo(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverBoysfood(page, destination, token, includeExternal: false);
        return await MatchQueuedPublishedMedia(file, package, uri => IsPostVideoAddress(uri, Boysfood), token);
    }
}
