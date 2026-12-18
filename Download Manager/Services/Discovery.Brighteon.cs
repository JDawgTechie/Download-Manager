using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Brighteon = "brighteon.com";
    private static readonly Regex BrighteonWatchPath = new(
        @"\A/(?:embed/)?(?<id>[a-f0-9-]{32,36}|[0-9]+)/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BrighteonPageData = new(
        """<script\b[^>]*\bid\s*=\s*["']__NEXT_DATA__["'][^>]*>(?<json>.*?)</script>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static bool IsBrighteonPage(Uri source) =>
        IsPostVideoAddress(source, Brighteon) && BrighteonWatchPath.IsMatch(source.AbsolutePath);

    private static string BrighteonId(Uri page) => BrighteonWatchPath.Match(page.AbsolutePath).Groups["id"].Value;

    private async Task<Package> DiscoverBrighteon(Uri source, string destination, CancellationToken token)
    {
        if (!IsBrighteonPage(source)) return null;
        var watch = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(watch, Brighteon, token);
        if (html == null || !BrighteonId(page).Equals(BrighteonId(watch), StringComparison.OrdinalIgnoreCase)) return null;
        string raw = BrighteonPageData.Match(html).Groups["json"].Value;
        var props = raw.Length == 0 ? null : Map(Map(ReadProviderJsonObject(raw), "props"), "pageProps");
        var video = Map(props, "video");
        if (ArdFlag(video, "fullVideoIsForSale")) throw new IOException("Brighteon requires a purchase for this video.");

        string title = Get(video, "name") ?? WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        string date = Get(video, "createdAt");
        string channel = Get(Map(props, "channel"), "shortUrl");
        string prefix = date is { Length: >= 10 } ? date.Substring(0, 10) : null;
        string name = FileNames.Safe(string.Join("_", new[] { prefix, channel, title.Length == 0 ? page.Segments.Last().Trim('/') : title }
            .Where(part => !string.IsNullOrWhiteSpace(part))));
        var package = new Package { Source = page, Destination = destination, Name = name };
        var known = new HashSet<Uri>();
        foreach (var option in ArdObjects(video, "source"))
        {
            var media = ReadMediaLink(page, Get(option, "src"));
            if (!IsDebridPublicLink(media) || media.Scheme != "https") continue;
            if (Get(option, "type")?.ToLowerInvariant() is "application/x-mpegurl" or "application/vnd.apple.mpegurl")
            {
                if (!known.Add(media)) continue;
                try
                {
                    if (await DiscoverHlsPackage(page, media, package.Name, destination, token, page) is { } streams)
                        package.Files.AddRange(streams.Files);
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
                { }
            }
            else
                await AddPostVideoResource(package, media, known, token,
                    quality: ReadPublicVideoQuality(Get(option, "label")), referrer: page);
        }
        if (package.Files.Count == 0) await AddPublicPostMedia(package, page, html, Brighteon, known, token);
        foreach (var file in package.Files.Where(item => item.Hls == null))
            file.SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<DownloadFile> ResolveQueuedBrighteon(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        var properties = ReadQueuedProperties(file);
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        if (file.RequiresAccount || ArdFlag(properties, "premiumonly")) return null;
        var pages = ReadQueuedStreamPages(file, source, IsBrighteonPage).Concat(ReadQueuedDescriptorPages(file, IsBrighteonPage))
            .GroupBy(BrighteonId, StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (pages.Length > 1) return null;
        var watch = pages.SingleOrDefault()?.First();
        bool IsDelivery(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) && !IsBrighteonPage(address);
        var savedDeliveries = new[] { file.Url, DirectHttpAddress(Get(properties, "directurl")), DirectHttpAddress(Get(descriptor, "directurl")) }
            .Where(IsDelivery).GroupBy(address => address.GetLeftPart(UriPartial.Path)).Take(2).ToArray();
        if (savedDeliveries.Length > 1) return null;
        var direct = savedDeliveries.SingleOrDefault()?.First();
        Package package = null;
        try
        {
            if (watch != null) package = await DiscoverBrighteon(watch, destination, token);
        }
        catch (HttpRequestException) when (!token.IsCancellationRequested) { }
        if (file.Hls == null && TryRestoreRetainedHls(file, package, out var retained)) return retained;
        if (file.Hls != null || IsDelivery(direct) && direct.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var streams = package?.Files.Where(item => IsMatchingPublishedHls(item.Hls, file.Hls, direct)).Take(2).ToArray();
            if (streams?.Length != 1) return null;
            streams[0].Name = file.Name;
            streams[0].RelativeFolder = file.RelativeFolder;
            streams[0].Checksum = ReadQueuedChecksum(file);
            return streams[0];
        }
        if (direct != null)
            package?.Files.RemoveAll(item => item.Url?.GetLeftPart(UriPartial.Path) != direct.GetLeftPart(UriPartial.Path));
        var hosts = package?.Files.Where(item => IsDelivery(item.Url)).Select(item => item.Url.Host)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (await MatchQueuedPublishedMedia(file, package, address => IsDelivery(address) && hosts?.Contains(address.Host) == true,
            token, allowUnknownSize: direct != null) is { } renewed) return renewed;
        if (!IsPostVideoAddress(direct, Brighteon) ||
            !FileNames.Extension(direct.AbsolutePath).Equals(FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
            return null;
        var cached = new Package { Source = watch ?? new Uri("https://www.brighteon.com/") };
        cached.Files.Add(new DownloadFile { Url = direct, Name = file.Name, Category = FileCategory.Video });
        return await MatchQueuedPublishedMedia(file, cached, address => IsPostVideoAddress(address, Brighteon) &&
            IsDelivery(address), token, allowUnknownSize: true);
    }
}
