using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] MissavHosts = { "missav.ws", "missav.com", "missavtv.com" };
    private static readonly string[] MixdropHosts =
    {
        "mixdrop.ag", "mixdrop.co", "mixdrop.to", "mixdrop.top", "mixdrop.club", "mixdrop.sx", "mixdrop.bz", "mixdroop.bz",
        "mixdrop.vc", "mdy48tn97.com", "mdbekjwqa.pw", "mdfx9dc8n.net", "mdzsmutpcvykb.net", "mixdrop.ms", "mixdrop.is",
        "mixdrop.si", "mixdrop.ps", "mixdrop.my", "mixdrop.sn", "mixdrop.cfd", "mixdrop.cv", "mixdrop23.net", "mxdrop.to",
        "m1xdrop.net", "m1xdrop.com", "m1xdrop.bz", "m1xdrop.click", "mixdrp.click", "miixdrop.net", "miiixdrop.net",
        "miiiixdrop.net", "miixdrop.com", "miixdrop.top", "mixdrop.vip", "mxdrop.sx", "mxdrop.top", "mxdrop.click"
    };
    private static readonly Regex MissavRoute = new(@"\A/(?:dm[0-9]+/)?[a-z]{2}/(?<id>[a-z0-9-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MissavPlayer = new(
        """https?://(?:nineyu|sixyik)\.com[^/"']?/(?<id>[a-f0-9-]{12,64})(?=[/"'])""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MixdropRoute = new(@"\A/(?:f|e|emb)/(?<id>[a-z0-9]+?)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MixdropDelivery = new(
        """(?:\b(?:MDCore|MDPlayer)\.(?:wurl|vurl)|\b(?:file|src)\s*:)\s*=?\s*["'](?<url>(?:https:)?//[^"'<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MixoticRoute = new(@"\A/dj-(?<type>sets|mixes)/(?<slug>[a-z0-9_-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MixUploadRoute = new(@"\A/(?:[a-z]{2}/)?track/[\w-]+-(?<id>[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MixUploadTrack = new(
        """(?:\bpl_track|\bplayTrackId(?:Part)?\(\s*|\bpage_id\s*=\s*["'])(?<id>[0-9]+)\b""", RegexOptions.IgnoreCase);
    private static readonly Regex SimpleHeading = new("""<h2\b[^>]*>(?<value>[^<]+)</h2>""", RegexOptions.IgnoreCase);

    private static string MissavDomain(Uri source) => MissavHosts.FirstOrDefault(host => IsPostVideoAddress(source, host));
    private static string MixdropDomain(Uri source) => MixdropHosts.FirstOrDefault(host => IsPostVideoAddress(source, host));
    private static string MixUploadDomain(Uri source) => IsPostVideoAddress(source, "mixupload.org") ? "mixupload.org" :
        IsPostVideoAddress(source, "mixupload.com") ? "mixupload.com" : null;
    private static bool IsMissavVideo(Uri source) => MissavDomain(source) != null && MissavRoute.IsMatch(source.AbsolutePath);
    private static bool IsMixdropVideo(Uri source) => MixdropDomain(source) != null && MixdropRoute.IsMatch(source.AbsolutePath);
    private static bool IsMixUploadTrack(Uri source) => MixUploadDomain(source) != null && MixUploadRoute.IsMatch(source.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedMixMedia(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        Func<Uri, bool> isPage = saved.EngineHost switch
        {
            "milfzrcom" => IsMilfzr,
            "mixdropco" => IsMixdropVideo,
            "mixuploadorg" => IsMixUploadTrack,
            _ => IsMissavVideo
        };
        var page = isPage(saved.Url) ? saved.Url : isPage(source) ? source : null;
        if (page == null) return null;
        var package = saved.EngineHost switch
        {
            "milfzrcom" => await DiscoverMilfzr(page, destination, token),
            "mixdropco" => await DiscoverMixdrop(page, destination, token, allowBrowser: false),
            "mixuploadorg" => await DiscoverMixUpload(page, destination, token),
            _ => (await DiscoverMissav(page, destination, false, token, preferBest: false))?.SingleOrDefault()
        };
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        var previous = !isPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        Func<DownloadFile, Action<HttpRequestMessage, Uri>, CancellationToken, Task<HttpResponseMessage>> open = saved.EngineHost switch
        {
            "milfzrcom" => OpenMilfzr,
            "mixdropco" => (file, range, cancellation) => OpenMixdrop(file, range, cancellation, allowBrowser: false),
            _ => OpenMixUpload
        };
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(), open, token, previous);
    }

    private async Task<DownloadFile> ResolveQueuedMixotic(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || !IsPostVideoAddress(source, "mixotic.net") || !IsPostVideoAddress(saved.Url, "mixotic.net"))
            return null;
        var package = await DiscoverMixotic(source, destination, token);
        var current = package?.Files.SingleOrDefault(file => file.Url == saved.Url);
        return await RestorePublicListedFile(saved, current, source,
            address => IsPostVideoAddress(address, "mixotic.net") && address.AbsolutePath.StartsWith("/files/", StringComparison.Ordinal),
            token);
    }

    private async Task<(Uri Page, Uri Playlist, string Title, Uri[] External)> ReadMissav(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), MissavDomain(source), token);
        if (html == null || !IsMissavVideo(page)) return default;
        var playlist = HPublishedVideo(page, html).FirstOrDefault(media =>
            FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase));
        string player = MissavPlayer.Match(html).Groups["id"].Value;
        if (playlist == null && player.Length > 0)
            playlist = new Uri("https://surrit.com/" + player + "/playlist.m3u8");
        var external = MirrorAnchors.Matches(html).Cast<Match>().Select(match => match.Groups["attrs"].Value)
            .Where(attrs => ReadHtmlAttribute(attrs, "target") == "_blank" &&
                ReadHtmlAttribute(attrs, "rel").Split(' ').Contains("nofollow"))
            .Select(attrs => ReadMediaLink(page, ReadHtmlAttribute(attrs, "href")))
            .Where(address => address != null && MissavDomain(address) == null).Distinct().ToArray();
        return (page, playlist, EGalleryTitle(page, html), external);
    }

    private async Task<IReadOnlyList<Package>> DiscoverMissav(Uri source, string destination, bool expand, CancellationToken token,
        bool preferBest = true)
    {
        var (page, playlist, title, external) = await ReadMissav(source, token);
        if (page == null) return null;
        var packages = new List<Package>();
        if (playlist != null && await DiscoverHlsPackage(page, playlist, title, destination, token, page) is { } streams)
        {
            if (preferBest && streams.Files.Count > 1)
            {
                var best = streams.Files.OrderByDescending(file => int.TryParse(
                    MilfzrHeight.Match(file.Name).Groups["height"].Value, out int height) ? height : 0).First();
                streams.Files.RemoveAll(file => !ReferenceEquals(file, best));
            }
            packages.Add(streams);
        }
        if (expand && external.Length > 0)
            packages.AddRange(await DiscoverBundleTargets(external, destination, token));
        return packages;
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadMixdrop(Uri source, CancellationToken token)
    {
        string originalSite = MixdropDomain(source);
        string id = MixdropRoute.Match(source.AbsolutePath).Groups["id"].Value;
        var entry = new UriBuilder(JPublicAddress(source)) { Path = "/f/" + id, Query = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(entry, originalSite, token);
        if (html == null && originalSite != "mixdrop.ag")
            (page, html) = await ReadPublicVideoPost(new Uri("https://mixdrop.ag/f/" + id), "mixdrop.ag", token);
        if (html == null || !IsMixdropVideo(page)) return default;
        var media = ReadMediaLink(page, MixdropDelivery.Match(html).Groups["url"].Value) ??
            HPublishedVideo(page, html).FirstOrDefault();
        return (page, media, EGalleryTitle(page, html));
    }

    private async Task<Package> DiscoverMixdrop(Uri source, string destination, CancellationToken token, bool allowBrowser = true)
    {
        var (page, media, title) = await ReadMixdrop(source, token);
        if (page == null) return null;
        if (media != null && FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            return await DiscoverHlsPackage(page, media, title, destination, token, page);
        var package = new Package { Source = source, Name = title, Destination = destination };
        if (media != null || allowBrowser && RequestBrowserLink != null)
        {
            if (FileNames.Extension(title).Length == 0) title += ".mp4";
            AddEGalleryFile(package, page, title);
            package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 20);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenMixdrop(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowBrowser = true)
    {
        var (page, media, _) = await ReadMixdrop(file.Url, token);
        if (media == null && page != null && allowBrowser && RequestBrowserLink != null)
        {
            var browser = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(browser.Address) && !IsMixdropVideo(browser.Address)) media = browser.Address;
        }
        if (media == null) throw new IOException("Open the Mixdrop file page to complete the download step.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private async Task<Package> DiscoverMixotic(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "mixotic.net") || MixoticRoute.Match(source.AbsolutePath) is not { Success: true } id)
            return null;
        var entry = new UriBuilder(JPublicAddress(source)) { Query = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(entry, "mixotic.net", token);
        if (html == null) return null;
        string section = id.Groups["type"].Value.Equals("sets", StringComparison.OrdinalIgnoreCase) ? "set" : "mix";
        var details = new Uri(page, "/dj-" + section + "-download/" + id.Groups["slug"].Value);
        var (filesPage, filesHtml) = await ReadPublicVideoPost(details, "mixotic.net", token);
        if (filesHtml == null) return null;
        string title = FilePageValue(SimpleHeading, html);
        if (title.Length == 0) title = EGalleryTitle(page, html);
        var package = new Package { Source = source, Name = title, Destination = destination };
        var files = MirrorAnchors.Matches(filesHtml).Cast<Match>()
            .Select(match => ReadMediaLink(filesPage, ReadHtmlAttribute(match.Groups["attrs"].Value, "href")))
            .Where(uri => IsPostVideoAddress(uri, "mixotic.net") && uri.AbsolutePath.StartsWith("/files/", StringComparison.Ordinal))
            .Distinct();
        foreach (var file in files) AddEGalleryFile(package, file, title + FileNames.Extension(file.AbsolutePath));
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadMixUpload(Uri source, CancellationToken token)
    {
        string site = MixUploadDomain(source);
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), site, token);
        if (html == null || !IsMixUploadTrack(page)) return default;
        string id = MixUploadTrack.Match(html).Groups["id"].Value;
        if (id.Length == 0) id = MixUploadRoute.Match(page.AbsolutePath).Groups["id"].Value;
        if (id.Length == 0) return default;
        var metadata = await ReadMProviderJson(new Uri(page, "/player/getTrackInfo/" + id), page, token);
        string artist = Get(metadata, "artist");
        string title = Get(metadata, "title");
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title)) return default;
        var media = new Uri(page, "/player/play/" + id + "/0/track.mp3");
        return (page, media, FileNames.Safe(artist + " - " + title));
    }

    private async Task<Package> DiscoverMixUpload(Uri source, string destination, CancellationToken token)
    {
        var (page, media, title) = await ReadMixUpload(source, token);
        if (media == null) return null;
        var package = new Package { Source = source, Name = title, Destination = destination };
        AddEGalleryFile(package, page, title + ".mp3");
        return package;
    }

    private async Task<HttpResponseMessage> OpenMixUpload(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _) = await ReadMixUpload(file.Url, token);
        if (media == null) throw new IOException("MixUpload did not return the audio track.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
