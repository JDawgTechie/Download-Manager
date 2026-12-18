using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string VideoCelebs = "videocelebs.net";
    private const string VideoFloppy = "videofloppy.com";
    private const string GoogleVideoFile = "video.google.com";
    private const string HaberturkVideo = "haberturk.com";
    private const string VideoPress = "videopress.com";
    private const string VideoSection = "videosection.com";
    private const string Videq = "videq.com";
    private const string MyspaceVideo = "myspace.com";
    private const string Vidsonic = "vidsonic.net";
    private const string VidsSt = "vids.st";
    private static readonly string[] SapoDomains = { "videos.sapo.pt", "videos.sapo.cv", "videos.sapo.ao", "videos.sapo.mz", "videos.sapo.tl" };
    private static readonly string[] VideqDomains = { Videq, "videq.dev", "videq.co", "videq.tel", "videq.mom", "videym.pro", "luluv.do", "videqstream.com" };
    private static readonly Regex VideoCelebsPath = Route(@"/(?:[a-zA-Z0-9-]+\.html|embed/[0-9]+)");
    private static readonly Regex VideoFloppyPath = Route(@"/Video/[a-fA-F0-9-]+");
    private static readonly Regex HaberturkPath = Route(@"/(?:haber/video|video/haber/izle)/[a-zA-Z0-9_-]+/[0-9]+");
    private static readonly Regex VideoPressPath = Route(@"/(?:embed|v)/(?<value>[a-zA-Z0-9]+)");
    private static readonly Regex VideoSectionPath = Route(@"/(?:video|embed)/(?<value>[0-9]+)");
    private static readonly Regex SapoPath = Route(@"/[a-zA-Z0-9_]{20}");
    private static readonly Regex VideqPath = Route(@"/(?:d|e)/(?<value>[a-zA-Z0-9]{12})");
    private static readonly Regex MyspaceVideoPath = Route(@"/(?:[a-zA-Z0-9_.-]+/)?video/[a-zA-Z0-9_-]+/[0-9]+");
    private static readonly Regex MyspaceEmbed = Route(@"/services/media/embed\.aspx/m=[0-9]+");
    private static readonly Regex VidsStPath = Route(@"/(?:e|v)/(?<value>[0-9]+)");
    private static readonly Regex VidsStConfig = new(@"\bconst\s+playerConfig\s*=\s*(?<start>\{)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex MyspaceMp4 = new("""["']mp4StreamUrl["']\s*:\s*["'](?<value>[^"']+)["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VContentItem = new("""\bitemprop=["']contentUrl["'][^>]*\b(?:content|href)=["'](?<value>[^"']+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex SapoRssAsset = new("""<sapo:videoFile>\s*(?<value>[^<]+)\s*</sapo:videoFile>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsGoogleVideoDelivery(Uri address) => IsPublishedFileDelivery(address) &&
        ((IsHost(address, "googlevideo.com") || IsHost(address, "drive.google.com")) &&
            address.AbsolutePath.TrimEnd('/') == "/videoplayback" && address.Query.Length > 1 ||
            IsHost(address, "googleusercontent.com") && address.Host != "translate.googleusercontent.com");

    private static string VStandardVideoProvider(Uri address)
    {
        if (address is not { IsAbsoluteUri: true }) return null;
        if (IsPostVideoAddress(address, VideoCelebs) && VideoCelebsPath.IsMatch(address.AbsolutePath)) return VideoCelebs;
        if (IsGoogleVideoDelivery(address)) return GoogleVideoFile;
        if (IsPostVideoAddress(address, HaberturkVideo) && HaberturkPath.IsMatch(address.AbsolutePath)) return HaberturkVideo;
        if (IsPostVideoAddress(address, VideoPress) && VideoPressPath.IsMatch(address.AbsolutePath)) return VideoPress;
        if (IsPostVideoAddress(address, VideoSection) && VideoSectionPath.IsMatch(address.AbsolutePath)) return VideoSection;
        if (SapoPath.IsMatch(address.AbsolutePath))
        {
            var sapo = SapoDomains.FirstOrDefault(domain => IsPostVideoAddress(address, domain));
            if (sapo != null) return sapo;
        }
        if (VideqPath.IsMatch(address.AbsolutePath))
        {
            if (VideqDomains.Any(domain => IsPostVideoAddress(address, domain))) return Videq;
            if (IsPostVideoAddress(address, Vidsonic)) return Vidsonic;
        }
        if (IsPostVideoAddress(address, MyspaceVideo) &&
            (MyspaceVideoPath.IsMatch(address.AbsolutePath) ||
                address.Host == "mediaservices.myspace.com" && MyspaceEmbed.IsMatch(address.AbsolutePath))) return MyspaceVideo;
        if (IsPostVideoAddress(address, VidsSt) && VidsStPath.IsMatch(address.AbsolutePath)) return VidsSt;
        return null;
    }

    private async Task<(Uri Page, Uri Asset, string Title, long? Size)> ReadVStandardVideo(Uri source, string provider, CancellationToken token)
    {
        if (provider == GoogleVideoFile)
        {
            void Validate(HttpRequestMessage request, Uri address)
            {
                if (!IsGoogleVideoDelivery(address)) throw new InvalidDataException("The video redirected outside Google delivery.");
            }
            using var head = await GetFollowing(source, token, Validate, HttpMethod.Head);
            using var probe = head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ||
                head.IsSuccessStatusCode && head.Content.Headers.ContentLength == null
                ? await GetFollowing(source, token, (request, address) =>
                {
                    Validate(request, address);
                    request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                }) : null;
            var response = probe ?? head;
            var content = response.Content.Headers;
            if (!response.IsSuccessStatusCode || content.ContentType?.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) != true)
                return default;
            long? size = response.StatusCode switch
            {
                HttpStatusCode.PartialContent when content.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
                HttpStatusCode.OK => content.ContentLength,
                _ => null
            };
            return (source, response.RequestMessage.RequestUri, FileNames.Safe(content.ContentDisposition?.FileNameStar ??
                content.ContentDisposition?.FileName?.Trim('"') ?? "Video.mp4"), size);
        }
        if (provider == VideoPress)
        {
            string id = FilePageValue(VideoPressPath, source.AbsolutePath);
            var details = await ReadSProviderJson(new Uri("https://public-api.wordpress.com/rest/v1.1/videos/" + id), token) as Dictionary<string, object>;
            if (ArdFlag(details, "is_private") || ArdFlag(details, "private")) return default;
            var original = ReadMediaLink(source, Get(details, "original"));
            return (JPublicAddress(source), original, FileNames.Safe(WebUtility.HtmlDecode(Get(details, "title") ?? id)), null);
        }

        var canonical = provider switch
        {
            VideoSection => new Uri("https://videosection.com/video/" + FilePageValue(VideoSectionPath, source.AbsolutePath)),
            VidsSt => new Uri("https://vids.st/v/" + FilePageValue(VidsStPath, source.AbsolutePath)),
            Videq or Vidsonic => new UriBuilder(JPublicAddress(source)) { Path = "/e/" + FilePageValue(VideqPath, source.AbsolutePath) }.Uri,
            _ => JPublicAddress(source)
        };
        string domain = provider == Videq ? VideqDomains.First(host => IsPostVideoAddress(canonical, host)) : provider;
        var (page, html) = await ReadPublicVideoPost(canonical, domain, token);
        if (html == null || ShareChallenge.IsMatch(html)) return default;
        string name = EGalleryTitle(page, html);
        Uri asset = null;
        if (provider == VideoSection)
            asset = ReadMediaLink(page, FilePageValue(VContentItem, html));
        else if (provider == MyspaceVideo)
            asset = ReadMediaLink(page, FilePageValue(MyspaceMp4, html).Replace("\\/", "/"));
        else if (provider == VidsSt)
        {
            var config = ReadScriptObject(html, VidsStConfig);
            name = FileNames.Safe(Get(config, "videoName") ?? name);
            asset = ReadMediaLink(page, Get(config, "videoUrl"));
        }
        asset ??= SMediaCandidates(page, html, false, false).OrderByDescending(item => item.Height)
            .Select(item => item.Address).FirstOrDefault();

        if (asset == null && SapoDomains.Contains(provider))
        {
            var rss = new Uri(page, page.AbsolutePath.TrimEnd('/') + "/rss2?hide_comments=true");
            using var response = await GetFollowing(rss, token, (_, endpoint) =>
            {
                if (!IsPublishedFileDelivery(endpoint) || !IsHost(endpoint, provider))
                    throw new InvalidDataException("The video feed redirected outside SAPO.");
            });
            if (response.IsSuccessStatusCode)
            {
                var link = ReadMediaLink(page, FilePageValue(SapoRssAsset, await ReadText(response.Content, token)));
                if (IsPublishedFileDelivery(link) && IsHost(link, provider)) asset = link;
            }
        }
        if (asset == null && provider is Videq or Vidsonic)
        {
            foreach (var frame in UVideoFrames(page, html).Where(link => IsPostVideoAddress(link, domain)).Take(4))
            {
                if (frame == page) continue;
                var (player, markup) = await ReadUVideoEmbed(frame, page, token);
                if (markup == null || ShareChallenge.IsMatch(markup)) continue;
                asset = SMediaCandidates(player, markup, false, false).OrderByDescending(item => item.Height)
                    .Select(item => item.Address).FirstOrDefault();
                if (asset != null) return (player, asset, name, null);
            }
        }
        return (page, asset, name, null);
    }

    private async Task<IReadOnlyList<Package>> DiscoverVideoFloppy(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, VideoFloppy) || !VideoFloppyPath.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), VideoFloppy, token);
        if (html == null || ShareChallenge.IsMatch(html)) return null;
        var targets = UVideoFrames(page, html).Where(link => !IsHost(link, VideoFloppy)).Take(12).ToList();
        if (targets.Count == 0) return null;
        var packages = await DiscoverBundleTargets(targets, destination, token);
        return packages.Count == 0 ? null : packages;
    }

    private async Task<DownloadFile> ResolveQueuedVVideoMirrors(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        if (saved.EngineHost == "vidbasictop" &&
            (VPublicProvider(saved.Url) == Vidbasic || VPublicProvider(source) == Vidbasic) &&
            await ResolveQueuedVPublicAsset(saved, source, destination, token) is { } local) return local;
        if (!IsPublishedFileDelivery(saved.Url)) return null;
        var packages = saved.EngineHost == "vidbasictop" ? await DiscoverVidbasicMirrors(source, destination, token) :
            await DiscoverVideoFloppy(source, destination, token);
        return await MatchQueuedSCollection(saved, source, packages, probeDirect: false, token);
    }
}
