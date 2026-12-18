using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string SfileProvider = "sfile.mobi";
    private const string SexComProvider = "sex.com";
    private const string SextbProvider = "sextb.net";
    private static readonly Uri SexComWeb = new("https://www.sex.com/");
    private static readonly Uri SexComShorts = new("https://shorts.sex.com/");
    private static readonly Uri ServusPlayer = new("https://api-player.redbull.com/");
    private static readonly Regex XFreePath = Route(@"/video");
    private static readonly Regex SMediaNumbered = Route(@"/(?:[a-z]{2}/)?(?:videos?/[0-9]+(?:/[^/]+)?|embed/[0-9]+)");
    private static readonly Regex ServeMediaPath = Route(@"/(?:filme|filmy|videos?|ver)/[a-z0-9_%.-]{1,240}");
    private static readonly Regex SMusicPath = Route(@"/(?:down|play)/(?<value>[0-9]+)\.htm");
    private static readonly Regex ServusMediaPath = Route(@"/(?:(?:[^/]+/)*(?:videos|v)|(?:de|at)/p(?:age)?/[^/]+)/(?<value>[a-z0-9-]+)");
    private static readonly Regex SSlugPage = Route(@"/(?!(?:category|categories|latest-updates|models|most-popular|search|tags?|top-rated|get_file|rss|login-required|signup|login|feedback|terms|dmca|2257)(?:/|$))[a-z0-9_%.-]+");
    private static readonly Regex SHtmlPage = Route(@"/(?:[^/]+/)*[a-z0-9-]+\.html");
    private static readonly Regex SexuPath = Route(@"/(?<value>[0-9]+)");
    private static readonly Regex SexComPicture = Route(@"/(?:pin/[0-9]+(?:-[a-z0-9-]+)?|(?:[a-z]{2}/)?(?:pics|gifs|picture)/[0-9]+)");
    private static readonly Regex SexComProfile = Route(@"/user/[a-z0-9-]+/[a-z0-9-]+");
    private static readonly Regex SexComShortPath = Route(@"/(?:[a-z]{2}/)?shorts/(?:creator/)?(?<value>[a-z0-9_-]+/video/[a-z0-9_-]+)");
    private static readonly Regex SexComShortAlias = Route(@"/(?<value>[a-z0-9_-]+/video/[a-z0-9_-]+)");
    private static readonly Regex SexHdGallery = Route(@"/gallery/[a-z0-9-]+/[a-z0-9-]+/[a-z0-9-]+");
    private static readonly Regex SexyFunnyPage = Route(@"/(?:watch_video/[a-z0-9_-]+_[0-9]+|image_gallery/[a-z0-9_-]+_[0-9]+_[0-9]+)\.html");
    private static readonly Regex Sextube6Page = Route(@"/(?:video/[a-z0-9-]+\.html|flplayer\.php)");
    private static readonly Regex SFilePage = Route(@"/(?!(?:loads|search|login|upload|register)(?:/|$))(?<value>[a-z0-9]+)");
    private static readonly Regex SFileFinal = Route(@"/download/[0-9]+/[^/]+");
    private static readonly Regex SeriesCatalog = Route(@"/(?:serie/|anime/(?:stream/)?)[a-z0-9_-]+(?:/staffel-[0-9]+(?:/episode-[0-9]+)?|/filme(?:/film-[0-9]+)?)?");
    private static readonly Regex SeriesRedirect = Route(@"/(?:redirect/[0-9]+|r)");
    private static readonly Regex SMediaTag = new("""<(?<kind>source|video|audio|meta|link|img|iframe|embed)\b(?<value>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SMediaScriptUrl = new(
        """(?<![\w-])(?:["']?(?:contentUrl|downloadUrl|video(?:_[a-z0-9]+)?_url|file|url)["']?)\s*:\s*(?:"(?<double>(?:\\.|[^"\\])*)"|'(?<single>[^']+)')""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SMediaQuality = new("""\b(?<value>[0-9]{3,4})p\b""", RegexOptions.IgnoreCase);
    private static readonly Regex Sextube6Player = new("""\batob\(\s*["'](?<value>[a-z0-9+/=]{4,262144})["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Sextube6Embed = new(@"/flplayer\.php\?id=[0-9]+", RegexOptions.IgnoreCase);
    private static readonly Regex SFileQueryKey = new("""['"]&k=['"]\s*\+\s*['"](?<value>[a-f0-9]+)['"]""", RegexOptions.IgnoreCase);
    private static readonly Regex SFileTitle = new("""\btitle\s*:\s*'Download (?<value>[^']+)'""", RegexOptions.IgnoreCase);
    private static readonly Regex SFileSizeLabel = new("""Download File\s*\((?<value>[^)]+)\)""", RegexOptions.IgnoreCase);
    private static readonly Regex SextbFilm = new(@"\bfilmId\s*=\s*(?<value>[0-9]+)\s*;");
    private static readonly Regex SextbToken = new("window\\.__pt\\s*=\\s*\"(?<value>[^\"]+)\"");
    private static readonly Regex SextbMirror = new("""\bdata-id\s*=\s*["'](?<value>[0-9]+)["']""");
    private static readonly string[] SeriesHosts =
    {
        "serienstream.to", "serienstream.sx", "s.to", "serienstream.ch", "serienstream.stream", "serienstream.cloud",
        "serien.sx", "serien.domains", "aniworld.to", "aniworld.info"
    };
    private static readonly string[] ServeMediaHosts =
        { "drpornofilme.com", "filmikiporno.tv", "heureporno.com", "muchoporno.xxx", "pornodoido.com", "serviporno.com", "koloporno.com" };
    private static readonly string[] CakeMediaHosts =
        { "filmexnxx.net", "bluevideos.net", "pornoxnxx.video", "videospornograficos.net", "rubias19.red", "redporn.video",
          "porncomixone.net", "voglioporno.gratis", "vogliosesso.org", "xnxxvideos.gratis", "pretoporno.com", "xxxbucetas.net" };

    private static string CakeMediaSite(string domain) => domain switch
    {
        "bluevideos.net" => "filmexnxx.net",
        "videospornograficos.net" => "pornoxnxx.video",
        "porncomixone.net" => "redporn.video",
        "vogliosesso.org" => "voglioporno.gratis",
        "pretoporno.com" => "xnxxvideos.gratis",
        _ => domain
    };

    private static bool IsQueuedSPlayerHost(string host) => host is "serveporncom" or "sexcakecom" ||
        ServeMediaHosts.Concat(CakeMediaHosts).Any(domain => domain == host || domain.Replace(".", "") == host);

    private static string SMediaProvider(Uri source)
    {
        if (source is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } || !IsWeb(source)) return null;
        string host = source.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? source.Host.Substring(4) : source.Host;
        if (IsPostVideoAddress(source, "eyny.com")) host = "eyny.com";
        host = YouPornHosts.FirstOrDefault(domain => IsPostVideoAddress(source, domain)) ?? host;
        if (IsStreamFlash(source)) return StreamFlash;
        if (IsStreamable(source)) return Streamable;
        if (IsTapeVideo(source)) return StreamTape;
        if (IsWishVideo(source)) return StreamWish;
        if (IsSuperVideo(source)) return SuperVideo;
        if (IsStile(source) || IsWorldStarVideo(source)) return host;
        if (host == XxxBunker && (XxxBunkerSlug.IsMatch(source.AbsolutePath) || XxxBunkerPlayer.IsMatch(source.AbsolutePath))) return host;
        Regex pattern = host switch
        {
            "servus.com" or "servustv.com" or "pm-wissen.com" => ServusMediaPath,
            "72dj.com" => SMusicPath,
            "xfree.com" when long.TryParse(HttpUtility.ParseQueryString(source.Query)["id"], out long videoId) && videoId > 0 => XFreePath,
            Streamcash => StreamcashPath,
            "sunporno.com" => SunPornoPage,
            "superporn.com" => SuperPornPage,
            "yogaporn.net" => YogaPornPage,
            "youjizz.com" => YouJizzPage,
            "youporn.com" or "youpornru.com" or "youporngay.com" or "yourporn.sexy" => YouPornPage,
            "youramateurporn.com" => YourAmateurPage,
            "yourlust.com" => YourLustPage,
            "yourporntube.com" => YourPornTubePage,
            "yuvutu.com" when source.AbsolutePath == "/modules.php" &&
                HttpUtility.ParseQueryString(source.Query) is var yuvutu && yuvutu["name"] == "Video" && yuvutu["op"] == "view" &&
                long.TryParse(yuvutu["video_id"], out long yuvutuId) && yuvutuId > 0 => YuvutuLegacyPage,
            "yuvutu.com" => YuvutuPage,
            "v.youku.com" => YoukuWatchPage,
            "video.tudou.com" or "tudou.com" => TudouWatchPage,
            StreamCl => StreamClPath,
            "eyny.com" when Regex.IsMatch(HttpUtility.ParseQueryString(source.Query)["v"] ?? "", @"\A[a-zA-Z0-9_-]+\z") => EynyWatch,
            "snotr.com" => SnotrWatch,
            Sledujteto => SledujtetoPath,
            SigmaTv => SigmaTvPath,
            "sex3.com" or "sexbot.com" or "sextvx.com" => SMediaNumbered,
            "sexalarab.com" => SSlugPage.IsMatch(source.AbsolutePath) ? SSlugPage : SMediaNumbered,
            "sextube-6.com" => Sextube6Page,
            "sexu.com" or "sexu.site" => SexuPath,
            "sexvid.xxx" or "pornid.xxx" => SHtmlPage,
            "sexyandfunny.com" => SexyFunnyPage,
            "shorts.sex.com" => SexComShortAlias,
            SexComProvider => SexComPicture.IsMatch(source.AbsolutePath) ? SexComPicture : SexComShortPath,
            _ => ServeMediaHosts.Contains(host) ? ServeMediaPath : CakeMediaHosts.Contains(host) ? SHtmlPage : WMediaPath(host) ?? XMediaPath(host)
        };
        return pattern?.IsMatch(source.AbsolutePath) == true ? host : null;
    }

    private static bool IsSMediaDelivery(Uri address, bool allowPictures, bool allowAudio) =>
        IsPublishedFileDelivery(address) && (IsPlaylist(address) ||
        (FileNames.Extension(address.AbsolutePath).ToLowerInvariant() switch
        {
            ".mp4" or ".flv" or ".webm" => true,
            ".mp3" or ".m4a" or ".aac" => allowAudio,
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".avif" => allowPictures,
            _ => false
        }));

    private static bool IsLegacy72DjAudio(Uri address) => IsDebridPublicLink(address) && address.Host == "data.72dj.com" &&
        address.AbsolutePath.StartsWith("/mp3/", StringComparison.OrdinalIgnoreCase) &&
        address.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);

    private static int SMediaHeight(string value) => int.TryParse(FilePageValue(SMediaQuality, value ?? ""), out int height) ? height : 0;

    private static string SMediaJsValue(Match match)
    {
        if (!match.Groups["double"].Success) return match.Groups["single"].Value.Replace(@"\/", "/");
        try { return ParseSProviderBody("\"" + match.Groups["double"].Value + "\"") as string; }
        catch (InvalidDataException) { return null; }
    }

    private static IEnumerable<(Uri Address, int Height)> SMediaCandidates(Uri page, string html, bool allowPictures, bool allowAudio)
    {
        bool legacyAudio = allowAudio && page.Scheme == "http" && page.Host is ("72dj.com" or "www.72dj.com");
        Uri ReadAddress(string raw) => ReadMediaLink(page, raw) ??
            (legacyAudio && Uri.TryCreate(page, WebUtility.HtmlDecode(raw), out var legacy) && IsLegacy72DjAudio(legacy) ? legacy : null);
        foreach (Match match in SMediaTag.Matches(html))
        {
            string kind = match.Groups["kind"].Value.ToLowerInvariant();
            string attrs = match.Groups["value"].Value;
            string property = ReadHtmlAttribute(attrs, "property");
            string css = ReadHtmlAttribute(attrs, "class");
            string role = ReadHtmlAttribute(attrs, "rel");
            string raw = kind switch
            {
                "audio" or "video" or "source" => ReadHtmlAttribute(attrs, "src"),
                "meta" when property is "og:video" or "og:video:url" or "og:video:secure_url" or "og:audio" => ReadHtmlAttribute(attrs, "content"),
                "meta" when allowPictures && property == "og:image" => ReadHtmlAttribute(attrs, "content"),
                "img" when allowPictures && (css.Contains("pin-carousel-image") || css.Contains("content-photo")) => ReadHtmlAttribute(attrs, "src"),
                "link" when allowPictures && (role == "image_src" || role == "preload" && ReadHtmlAttribute(attrs, "as") == "image") => ReadHtmlAttribute(attrs, "href"),
                _ => null
            };
            var address = ReadAddress(raw);
            if (IsSMediaDelivery(address, allowPictures, allowAudio) || legacyAudio && IsLegacy72DjAudio(address))
                yield return (address, SMediaHeight(ReadHtmlAttribute(attrs, "title") + " " + ReadHtmlAttribute(attrs, "label") + " " + address.AbsolutePath));
        }
        foreach (Match match in SMediaScriptUrl.Matches(html))
        {
            var address = ReadAddress(SMediaJsValue(match));
            if (IsSMediaDelivery(address, allowPictures, allowAudio) || legacyAudio && IsLegacy72DjAudio(address))
                yield return (address, SMediaHeight(address.AbsolutePath));
        }
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadServusMedia(Uri source, CancellationToken token)
    {
        string id = FilePageValue(ServusMediaPath, source.AbsolutePath).ToUpperInvariant();
        var endpoint = new Uri(ServusPlayer, $"tv?videoId={id}&deviceGroup=group_5&locale=at&tenant=stv&playerMode=modal");
        var data = await ReadSProviderJson(endpoint, token) as Dictionary<string, object>;
        if (data == null || Get(data, "videoMediaType") == "application/dash+xml" ||
            data.TryGetValue("playabilityErrors", out var value) && value is System.Collections.IList { Count: > 0 }) return default;
        var media = ReadMediaLink(source, Get(data, "videoUrl"));
        if (!IsSMediaDelivery(media, false, false)) return default;
        return (JPublicAddress(source), media, FileNames.Safe(Get(data, "title") ?? id));
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadSexComShort(Uri source, string provider, CancellationToken token)
    {
        string route = FilePageValue(provider == "shorts.sex.com" ? SexComShortAlias : SexComShortPath, source.AbsolutePath);
        if (route.Length == 0) return default;
        var page = new Uri(SexComWeb, "en/shorts/" + route);
        var web = await ReadPublicVideoPost(page, SexComProvider, token);
        if (web.Html == null) return default;
        var data = await ReadSProviderJson(new Uri(SexComShorts, "api/media/getMedia?relativeUrl=" + Uri.EscapeDataString(route)), token)
            as Dictionary<string, object>;
        var media = Map(data, "media");
        if (media == null || IsArchiveFlagSet(Get(media, "subscriptionRequired")) || IsArchiveFlagSet(Get(media, "mediaPurchaseRequired")))
            return default;
        var delivery = AlfafileRows(media, "sources").Select(row => ReadMediaLink(page, Get(row, "fullPath")))
            .Where(address => IsSMediaDelivery(address, false, false))
            .OrderBy(address => address.AbsolutePath.IndexOf("blurred", StringComparison.OrdinalIgnoreCase) >= 0)
            .ThenByDescending(address => SMediaHeight(address.AbsolutePath)).FirstOrDefault();
        if (delivery == null) return default;
        string title = FileNames.Safe(Get(media, "title") ?? route.Split('/').Last().Replace('-', ' '));
        return (page, delivery, title);
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadSMedia(Uri source, string provider, CancellationToken token)
    {
        if (provider == Sledujteto) return await ReadSledujteto(source, token);
        if (provider is StreamTape or StreamWish or SuperVideo or "sunporno.com" or "superporn.com") return await ReadStreamHostVideo(source, token);
        if (provider is Streamable or Streamcash or StreamCl or StreamFlash) return await ReadStreamWord(source, provider, token);
        if (provider is "servus.com" or "servustv.com" or "pm-wissen.com") return await ReadServusMedia(source, token);
        if (provider == "shorts.sex.com" || provider == SexComProvider && SexComShortPath.IsMatch(source.AbsolutePath))
            return await ReadSexComShort(source, provider, token);

        bool audio = provider == "72dj.com";
        string musicId = audio ? FilePageValue(SMusicPath, source.AbsolutePath) : null;
        var (page, html) = audio ? await ReadScopedFilePage(new Uri(source, "/play/" + musicId + ".htm"),
                target => target.Host is ("72dj.com" or "www.72dj.com") && FilePageValue(SMusicPath, target.AbsolutePath) == musicId, token)
            : CakeMediaHosts.Contains(provider) ? await ReadScopedFilePage(JPublicAddress(source), target =>
                SMediaProvider(target) is { } site && CakeMediaSite(site) == CakeMediaSite(provider) &&
                string.Equals(target.AbsolutePath.TrimEnd('/'), source.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase), token)
            : await ReadPublicVideoPost(JPublicAddress(source), provider, token);
        if (html == null) return default;
        string servedProvider = CakeMediaHosts.Contains(provider) ? SMediaProvider(page) : provider;
        bool images = provider == SexComProvider || provider == "sexyandfunny.com" && page.AbsolutePath.StartsWith("/image_gallery/", StringComparison.OrdinalIgnoreCase);
        var options = SMediaCandidates(page, html, images, audio).ToList();
        if (provider == WcoPlayer && options.Count == 0 && !ShareChallenge.IsMatch(html) &&
            await ReadWcoPublishedSource(page, html, token) is { } wcoAsset) options.Add((wcoAsset, 0));
        if (YouPornHosts.Contains(provider)) options.AddRange(await ReadYouPornSources(page, html, provider, token));
        if (provider == XChina && ReadMediaLink(page, FilePageValue(XChinaHls, html)) is { } playlist &&
            IsSMediaDelivery(playlist, false, false) && IsPlaylist(playlist)) options.Add((playlist, 0));
        var frames = SMediaTag.Matches(html).Cast<Match>().Where(match => match.Groups["kind"].Value.ToLowerInvariant() is "iframe" or "embed")
            .Select(match => ReadMediaLink(page, ReadHtmlAttribute(match.Groups["value"].Value, "src")))
            .Concat(provider == "sextube-6.com" ? Sextube6Embed.Matches(html).Cast<Match>().Select(match => ReadMediaLink(page, match.Value))
                : Enumerable.Empty<Uri>())
            .Where(address => IsPostVideoAddress(address, servedProvider) && address != page &&
                (address.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase) || address.AbsolutePath == "/flplayer.php" ||
                 provider is ("youjizz.com" or "yourlust.com") && address.AbsolutePath.StartsWith("/videos/embed/", StringComparison.OrdinalIgnoreCase) || provider == XxxBunker && XxxBunkerPlayer.IsMatch(address.AbsolutePath)))
            .Distinct().Take(3);
        if (options.Count == 0)
            foreach (var frame in frames)
            {
                var (framePage, markup) = await ReadPublicVideoPost(JPublicAddress(frame), servedProvider, token);
                if (markup == null) continue;
                options.AddRange(SMediaCandidates(framePage, markup, images, audio));
                if (provider == "sextube-6.com") options.AddRange(DecodeSextubePlayer(framePage, markup));
            }
        if (options.Count == 0 && provider == XxxBunker)
        {
            var canonical = XxxBunkerPostFromPlayer(page, html);
            if (canonical != null)
            {
                var (post, content) = await ReadPublicVideoPost(JPublicAddress(canonical), XxxBunker, token);
                if (content != null)
                {
                    var canonicalMedia = SMediaCandidates(post, content, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
                    if (canonicalMedia != null) return (post, canonicalMedia, EGalleryTitle(post, content));
                }
            }
        }
        if (options.Count == 0 && WMediaPath(provider) != null)
        {
            var embedded = await ReadPublishedWMediaFrame(page, provider, html, token);
            if (embedded.Asset != null) return (embedded.Page, embedded.Asset, EGalleryTitle(page, html));
            if (provider == WebmShare)
            {
                string id = FilePageValue(WebmSharePath, page.AbsolutePath);
                if (id.Length > 0 && SPageLinks(page, html).Any(link => IsPostVideoAddress(link, WebmShare) && link.AbsolutePath == "/play/" + id))
                    return (page, new Uri(page, "/download-webm/" + id), EGalleryTitle(page, html));
            }
        }
        if (provider == "sextube-6.com" && options.Count == 0) options.AddRange(DecodeSextubePlayer(page, html));
        if (provider is "sexu.com" or "sexu.site" && options.Count == 0)
        {
            var endpoint = new Uri(page, "/api/video-info");
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Referrer = page;
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["videoId"] = FilePageValue(SexuPath, source.AbsolutePath) });
            using var response = await SendForHeaders(request, token);
            if (response.IsSuccessStatusCode)
            {
                var data = ReadProviderJsonObject(await ReadText(response.Content, token));
                var delivery = ReadMediaLink(page, Get(data, "downloadUrl"));
                if (IsSMediaDelivery(delivery, false, false)) options.Add((delivery, 0));
            }
        }
        if (provider == "sextvx.com" && options.Count == 0)
        {
            var candidate = SMediaTag.Matches(html).Cast<Match>().Where(match => match.Groups["kind"].Value.Equals("source", StringComparison.OrdinalIgnoreCase))
                .Select(match => ReadMediaLink(page, ReadHtmlAttribute(match.Groups["value"].Value, "src")))
                .FirstOrDefault(address => IsPostVideoAddress(address, provider) && address != page);
            if (candidate != null)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, JPublicAddress(candidate));
                request.Headers.Referrer = page;
                using var response = await SendForHeaders(request, token);
                Uri target = response.Headers.Location == null
                    ? response.IsSuccessStatusCode ? ReadMediaLink(candidate, (await ReadText(response.Content, token)).Trim()) : null
                    : ReadMediaLink(candidate, response.Headers.Location.OriginalString);
                if (IsSMediaDelivery(target, false, false)) options.Add((target, 0));
            }
        }
        if (audio && options.Count == 0)
        {
            var down = await ReadPublicVideoPost(new Uri(page, "/down/" + FilePageValue(SMusicPath, source.AbsolutePath) + ".htm"), provider, token);
            if (down.Html != null)
            {
                options.AddRange(SMediaCandidates(down.Page, down.Html, false, true));
                options.AddRange(SPageLinks(down.Page, down.Html).Where(link => IsSMediaDelivery(link, false, true)).Select(link => (link, 0)));
            }
        }
        if (images && provider == "sexyandfunny.com" && options.Count == 0)
        {
            var photo = Regex.Match(html, """<[^>]+\bclass=["'][^"']*\bcontent-photo\b[^"']*["'][^>]*>\s*<img\b(?<value>[^>]*)>""",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            var address = ReadMediaLink(page, ReadHtmlAttribute(photo.Groups["value"].Value, "src"));
            if (IsSMediaDelivery(address, true, false)) options.Add((address, 0));
        }
        var media = options.OrderByDescending(item => item.Height).FirstOrDefault().Address;
        return media == null ? default : (page, media, EGalleryTitle(page, html));
    }

    private static IEnumerable<(Uri Address, int Height)> DecodeSextubePlayer(Uri frame, string html)
    {
        string value = FilePageValue(Sextube6Player, html);
        if (value.Length == 0) return Enumerable.Empty<(Uri, int)>();
        try
        {
            string markup = Encoding.UTF8.GetString(Convert.FromBase64String(Encoding.ASCII.GetString(Convert.FromBase64String(value))));
            return SMediaCandidates(frame, markup, false, false);
        }
        catch (FormatException) { return Enumerable.Empty<(Uri, int)>(); }
    }

    private async Task<Package> DiscoverSMedia(Uri source, string destination, CancellationToken token)
    {
        string provider = SMediaProvider(source);
        if (provider == null) return null;
        var (page, media, title) = await ReadSMedia(source, provider, token);
        if (media == null) return null;
        if (IsPlaylist(media)) return await DiscoverHlsPackage(JPublicAddress(source), media, title, destination, token, page);
        string extension = FileNames.Extension(media.AbsolutePath);
        if (provider is Sledujteto or StreamFlash or StreamTape && extension.Length == 0) extension = ".mp4";
        if (provider == WebmShare && extension.Length == 0) extension = ".webm";
        string name = title.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? title : title + extension;
        var package = new Package { Source = source, Destination = destination, Name = title };
        AddEGalleryFile(package, provider == "72dj.com" ? new UriBuilder(source) { Fragment = "" }.Uri : JPublicAddress(source), name);
        return package;
    }

    private async Task<HttpResponseMessage> OpenSMedia(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string provider = SMediaProvider(file.Url);
        var (page, media, _) = await ReadSMedia(file.Url, provider, token);
        if (media == null || IsPlaylist(media) || provider is not (Sledujteto or StreamFlash or StreamTape or WebmShare) &&
            !string.Equals(FileNames.Extension(file.Name), FileNames.Extension(media.AbsolutePath), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The provider did not renew the selected media format.");
        if (provider == "72dj.com" && media.Scheme == "http")
            return await OpenLegacyPublicFile(file, media, target => IsLegacy72DjAudio(target) &&
                target.AbsolutePath == media.AbsolutePath, range, token);
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private static bool IsSeriesSource(Uri source) => SeriesHosts.Any(host => IsPostVideoAddress(source, host)) &&
        (SeriesCatalog.IsMatch(source.AbsolutePath) || SeriesRedirect.IsMatch(source.AbsolutePath));

    private static bool IsPublicRelayTarget(Uri address, string domain) =>
        IsPublishedFileDelivery(address) && !IsPostVideoAddress(address, domain);

    private async Task<IReadOnlyList<Package>> DiscoverSeriesRelay(Uri source, string destination, CancellationToken token,
        bool allowBrowser = true)
    {
        if (!IsSeriesSource(source)) return null;
        string domain = SeriesHosts.First(host => IsPostVideoAddress(source, host));
        var pending = new Queue<Uri>();
        var seen = new HashSet<Uri>();
        var targets = new HashSet<Uri>();
        pending.Enqueue(JPublicAddress(source));
        while (pending.Count > 0)
        {
            Uri current = pending.Dequeue();
            if (!seen.Add(current)) continue;
            if (SeriesRedirect.IsMatch(current.AbsolutePath))
            {
                var target = await ReadPRelayLocation(current, token);
                if (IsPublicRelayTarget(target, domain) && !IsSeriesSource(target)) targets.Add(target);
                continue;
            }
            var (page, html) = await ReadPublicVideoPost(current, domain, token);
            if (html == null) continue;
            foreach (var next in SPageLinks(page, html).Where(IsSeriesSource))
            {
                if (!IsPostVideoAddress(next, domain) || seen.Contains(next)) continue;
                bool sameSeries = next.AbsolutePath.StartsWith(current.AbsolutePath.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);
                if (SeriesRedirect.IsMatch(next.AbsolutePath) || sameSeries)
                    pending.Enqueue(JPublicAddress(next));
            }
        }
        if (targets.Count == 0 && allowBrowser && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(JPublicAddress(source), token);
            if (IsPublicRelayTarget(selected, domain) && !IsSeriesSource(selected)) targets.Add(selected);
        }
        return targets.Count == 0 ? null : await DiscoverBundleTargets(targets, destination, token);
    }

    private async Task<IReadOnlyList<Package>> DiscoverSex3Relay(Uri source, string destination, CancellationToken token)
    {
        const string domain = "sex3.com";
        if (!IsPostVideoAddress(source, domain) || source.AbsolutePath != "/go" ||
            !Regex.IsMatch(HttpUtility.ParseQueryString(source.Query)["vx"] ?? "", @"\A[a-z0-9]+\z", RegexOptions.IgnoreCase)) return null;
        var target = await ReadPRelayLocation(JPublicAddress(source), token);
        if (IsPublicRelayTarget(target, domain)) return await DiscoverBundleTargets(new[] { target }, destination, token);
        if (SMediaProvider(target) != domain) return null;
        var package = await DiscoverSMedia(target, destination, token);
        return package == null ? null : new[] { package };
    }

    private async Task<IReadOnlyList<Package>> DiscoverSexComProfile(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, SexComProvider)) return null;
        if (source.AbsolutePath == "/link/out" && Regex.IsMatch(HttpUtility.ParseQueryString(source.Query)["id"] ?? "", @"\A[0-9]+\z"))
        {
            var redirect = await ReadPRelayLocation(JPublicAddress(source), token);
            return IsPublicRelayTarget(redirect, SexComProvider) ? await DiscoverBundleTargets(new[] { redirect }, destination, token) : null;
        }
        if (!SexComProfile.IsMatch(source.AbsolutePath)) return null;
        var packages = new List<Package>();
        var seen = new HashSet<Uri>();
        var visited = new HashSet<Uri>();
        for (Uri next = JPublicAddress(source); next != null && visited.Add(next);)
        {
            var (page, html) = await ReadPublicVideoPost(next, SexComProvider, token);
            if (html == null) break;
            foreach (var link in SPageLinks(page, html).Where(link => SMediaProvider(link) is SexComProvider or "shorts.sex.com"))
                if (seen.Add(link) && await DiscoverSMedia(link, destination, token) is { } package) packages.Add(package);
            next = AlphaEpisodeAnchors.Matches(html).Cast<Match>()
                .Where(anchor => ReadHtmlAttribute(anchor.Groups["attributes"].Value, "rel") == "next" ||
                    SendspaceText(anchor.Groups["label"].Value).Equals("Next", StringComparison.OrdinalIgnoreCase))
                .Select(anchor => ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href")))
                .FirstOrDefault(link => IsPostVideoAddress(link, SexComProvider) && link.AbsolutePath == page.AbsolutePath);
            if (next != null) next = JPublicAddress(next);
        }
        return packages;
    }

    private async Task<Package> DiscoverSexHdGallery(Uri source, string destination, CancellationToken token)
    {
        const string domain = "sexhd.pics";
        if (!IsPostVideoAddress(source, domain) || !SexHdGallery.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), domain, token);
        if (html == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        foreach (var address in SPageLinks(page, html).Where(link => IsSMediaDelivery(link, true, false) &&
            FileNames.Category(link.AbsolutePath) == FileCategory.Images).Distinct())
            AddEGalleryFile(package, address);
        return package.Files.Count == 0 ? null : package;
    }

    private static bool IsSextbVideo(Uri source) => IsPostVideoAddress(source, SextbProvider) && SSlugPage.IsMatch(source.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverSextb(Uri source, string destination, CancellationToken token)
    {
        if (!IsSextbVideo(source)) return null;
        var origin = new Uri("https://" + source.Host + "/");
        var cookies = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, JPublicAddress(source), cookies, token, siteName: SextbProvider);
        if (ShareChallenge.IsMatch(html) || html.IndexOf("Access Restricted", StringComparison.OrdinalIgnoreCase) >= 0 ||
            html.IndexOf("currently unavailable in your region", StringComparison.OrdinalIgnoreCase) >= 0) return null;
        string film = FilePageValue(SextbFilm, html);
        string session = FilePageValue(SextbToken, html);
        var known = new HashSet<Uri>();
        void AddPublicTargets(string markup)
        {
            if (string.IsNullOrWhiteSpace(markup) || markup.IndexOf("VIP Members", StringComparison.OrdinalIgnoreCase) >= 0) return;
            foreach (var target in SPageLinks(page, markup).Concat(SMediaTag.Matches(markup).Cast<Match>()
                .Where(match => match.Groups["kind"].Value.ToLowerInvariant() is "iframe" or "source" or "video")
                .Select(match => ReadMediaLink(page, ReadHtmlAttribute(match.Groups["value"].Value, "src")))))
                if (IsPublicRelayTarget(target, SextbProvider)) known.Add(target);
        }

        AddPublicTargets(html);
        if (film.Length > 0 && session.Length > 0)
            foreach (string mirror in SextbMirror.Matches(html).Cast<Match>().Select(match => match.Groups["value"].Value).Distinct())
            {
                var fields = new Dictionary<string, string> { ["episode"] = mirror, ["filmId"] = film, ["pt"] = session };
                var (_, reply) = await ReadScopedMemberPage(origin, new Uri(origin, "ajax/player"), cookies, token, fields, SextbProvider,
                    request =>
                    {
                        request.Headers.Referrer = page;
                        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                        request.Headers.TryAddWithoutValidation("Origin", origin.GetLeftPart(UriPartial.Authority));
                    });
                var data = ReadProviderJsonObject(reply);
                AddPublicTargets(Get(data, "player"));
                session = Get(data, "next_pt") ?? session;
            }
        if (known.Count == 0 && RequestBrowserLink != null)
        {
            var (chosen, _) = await RequestBrowserLink(page, token);
            if (IsPublicRelayTarget(chosen, SextbProvider)) known.Add(chosen);
        }
        return known.Count == 0 ? null : await DiscoverBundleTargets(known, destination, token);
    }

    private static bool IsSFileShare(Uri source) => IsPostVideoAddress(source, SfileProvider) && SFilePage.IsMatch(source.AbsolutePath);

    private async Task<(Uri Address, Uri Page, string Name, long? Size)> ResolveSFile(Uri source, CancellationToken token)
    {
        string id = FilePageValue(SFilePage, source.AbsolutePath);
        var canonical = JPublicAddress(source);
        var (page, html) = await ReadPublicVideoPost(canonical, SfileProvider, token);
        if (html == null || ShareChallenge.IsMatch(html)) return default;
        string prefix = "/download/" + id;
        var next = SPageLinks(page, html).FirstOrDefault(link => IsPostVideoAddress(link, SfileProvider) &&
            (link.AbsolutePath == prefix || link.AbsolutePath.StartsWith(prefix + "/", StringComparison.Ordinal)));
        if (next == null) return default;
        string title = FilePageValue(SFileTitle, html);
        if (title.Length == 0) title = EGalleryTitle(page, html);
        string size = FilePageValue(SFileSizeLabel, html);
        if (SFileFinal.IsMatch(next.AbsolutePath)) return (JPublicAddress(next), page, title, ParseDataHuSize(size));

        using var request = new HttpRequestMessage(HttpMethod.Get, JPublicAddress(next));
        request.Headers.Referrer = page;
        using var response = await SendForHeaders(request, token);
        if (response.Headers.Location is { } location)
        {
            var target = ReadMediaLink(next, location.OriginalString);
            return IsPostVideoAddress(target, SfileProvider) && SFileFinal.IsMatch(target.AbsolutePath)
                ? (JPublicAddress(target), page, title, ParseDataHuSize(size)) : default;
        }
        if (!response.IsSuccessStatusCode) return default;

        string stage = await ReadText(response.Content, token);
        if (ShareChallenge.IsMatch(stage)) return default;
        var delivery = SPageLinks(next, stage).FirstOrDefault(link => IsPostVideoAddress(link, SfileProvider) && SFileFinal.IsMatch(link.AbsolutePath));
        if (delivery == null) return default;
        string key = FilePageValue(SFileQueryKey, stage);
        var signed = new UriBuilder(JPublicAddress(delivery));
        if (key.Length > 0)
        {
            var query = HttpUtility.ParseQueryString(delivery.Query);
            query["k"] = key;
            signed.Query = query.ToString();
        }
        return (signed.Uri, page, title, ParseDataHuSize(size));
    }

    private async Task<Package> DiscoverSFile(Uri source, string destination, CancellationToken token)
    {
        if (!IsSFileShare(source)) return null;
        var (delivery, page, title, size) = await ResolveSFile(source, token);
        if (delivery == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = title };
        AddEGalleryFile(package, page, title, size);
        package.Files.Last().HttpPolicy = new SavedHttpPolicy(true, true, 0);
        return package;
    }

    private async Task<HttpResponseMessage> OpenSFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (address, page, _, size) = await ResolveSFile(file.Url, token);
        if (address == null || file.Size.HasValue && size.HasValue && file.Size != size)
            throw new IOException("Sfile did not renew the matching file.");
        return await OpenKFileDelivery(file, address, range, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedSMedia(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null || saved.Hds != null) return null;
        bool sfile = saved.EngineHost == "sfilemobi";
        bool snipboard = saved.EngineHost == "snipboardio";
        bool softpedia = saved.EngineHost == "softpediacom";
        bool IsItem(Uri address)
        {
            if (sfile) return IsSFileShare(address);
            if (snipboard) return IsSnipboardSource(address);
            if (softpedia) return IsSoftpediaSource(address);
            string provider = SMediaProvider(address);
            if (provider == null) return false;
            if (IsQueuedSPlayerHost(saved.EngineHost))
            {
                if (saved.EngineHost == "serveporncom") return ServeMediaHosts.Contains(provider);
                if (saved.EngineHost == "sexcakecom") return CakeMediaHosts.Contains(provider);
                return ServeMediaHosts.Concat(CakeMediaHosts).Any(domain => (domain == saved.EngineHost ||
                    domain.Replace(".", "") == saved.EngineHost) && CakeMediaSite(domain) == CakeMediaSite(provider));
            }
            return saved.EngineHost switch
            {
                "servuscom" => provider is "servus.com" or "servustv.com" or "pm-wissen.com",
                "seventwodjcom" => provider == "72dj.com",
                "sextube6com" => provider == "sextube-6.com",
                "simpletubes" or "eyny.com" => provider == "eyny.com",
                "sexucom" => provider is "sexu.com" or "sexu.site",
                "sexvidxxx" => provider is "sexvid.xxx" or "pornid.xxx",
                "sexcomshortscrawler" => provider is SexComProvider or "shorts.sex.com",
                "stileprojectcom" => IsStile(address),
                _ => provider.Replace(".", "") == saved.EngineHost
            };
        }
        var page = IsItem(saved.Url) ? saved.Url : IsItem(source) ? source : null;
        if (page == null && (IsQueuedSPlayerHost(saved.EngineHost) ||
            saved.EngineHost is "seventwodjcom" or "simpletubes" or "eyny.com" or "eynycom"))
        {
            var originalPages = ReadQueuedStreamPages(saved, source, IsItem).GroupBy(address =>
                (CakeMediaSite(SMediaProvider(address)), address.PathAndQuery.TrimEnd('/'))).Take(2).ToArray();
            if (originalPages.Length == 1) page = originalPages[0].First();
        }
        if (page == null) return null;
        var package = sfile ? await DiscoverSFile(page, destination, token) :
            snipboard ? await DiscoverSnipboard(page, destination, token) :
            softpedia ? await DiscoverSoftpedia(page, destination, token) : await DiscoverSMedia(page, destination, token);
        if (package?.Files.Any(file => file.Hls != null) == true)
        {
            var match = MatchQueuedHlsVariant(saved, package);
            if (match != null) match.RelativeFolder = saved.RelativeFolder ?? match.RelativeFolder;
            return match;
        }
        if (saved.Hls != null) return null;
        var current = package?.Files.SingleOrDefault();
        if (snipboard)
        {
            if (current == null || !string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase)) return null;
            current.RelativeFolder = saved.RelativeFolder;
            return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        }
        return await ProbeQueuedFile(saved, current, sfile ? OpenSFile : softpedia ? OpenSoftpedia : OpenSMedia, token,
            !IsItem(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedSCollection(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.EngineHost == "sextbnet")
            return await ResolveQueuedSextb(saved, source, destination, token);
        if (saved.RequiresAccount || source == null || !IsPublishedFileDelivery(saved.Url)) return null;
        IReadOnlyList<Package> packages = saved.EngineHost switch
        {
            "serienstreamto" => await DiscoverSeriesRelay(source, destination, token, allowBrowser: false),
            "sex3comcrawler" => await DiscoverSex3Relay(source, destination, token),
            "sexcomcrawler" => await DiscoverSexComProfile(source, destination, token),
            "sexhdpics" => new[] { await DiscoverSexHdGallery(source, destination, token) },
            _ => await DiscoverShooshRelay(source, destination, token)
        };
        var matches = packages?.Where(package => package != null).SelectMany(package => package.Files)
            .Where(file => !file.RequiresAccount && file.Url.AbsoluteUri == saved.Url.AbsoluteUri &&
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
                file.Hls?.Variant == saved.Hls?.Variant && file.Dash == saved.Dash && file.Hds == saved.Hds)
            .Take(2).ToArray();
        if (matches?.Length != 1) return null;
        matches[0].RelativeFolder = saved.RelativeFolder ?? matches[0].RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved));
    }

    private async Task<DownloadFile> ResolveQueuedSextb(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || !IsPublishedFileDelivery(saved.Url)) return null;
        var pages = ReadQueuedStreamPages(saved, source, IsSextbVideo)
            .GroupBy(address => address.PathAndQuery.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        if (pages.Length != 1) return null;
        var page = pages[0].First();
        var packages = await DiscoverSextb(page, destination, token);
        var exact = await MatchQueuedSCollection(saved, page, packages, probeDirect: false, token);
        if (exact != null || saved.HasSegmentedMedia || saved.Size is not > 0 || saved.HasEstimatedSize) return exact;
        var matches = packages?.Where(package => package != null).SelectMany(package => package.Files).Where(file =>
            !file.RequiresAccount && !file.HasSegmentedMedia && file.Url.Host == saved.Url.Host &&
            file.Url.AbsolutePath == saved.Url.AbsolutePath && string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (matches?.Length != 1) return null;
        return await ProbeQueuedFile(saved, matches[0], (file, range, cancel) => OpenKFileDelivery(file, file.Url, range, cancel, page),
            token, saved.Url);
    }

    private async Task<DownloadFile> ResolveQueuedSPublic(DownloadFile file, string destination, CancellationToken token)
    {
        try
        {
            var source = file.Url;
            var package = IsSFileShare(source) ? await DiscoverSFile(source, destination, token) :
                IsSoftpediaSource(source) ? await DiscoverSoftpedia(source, destination, token) :
                IsSnipboardSource(source) ? await DiscoverSnipboard(source, destination, token) :
                IsTurkceSubtitle(source) ? await DiscoverTurkceSubtitle(source, destination, token) :
                IsTvigleSource(source) ? await DiscoverTvigle(source, destination, token) :
                IsUaFile(source) ? await DiscoverUaFile(source, destination, token) :
                IsUflashVideo(source) ? await DiscoverUflash(source, destination, token) :
                UUploadFileSite(source) != null ? await DiscoverUUploadFile(source, destination, token) :
                IsUploaderJpFile(source) ? await DiscoverUploaderJp(source, destination, false, token) :
                TThirdMediaProvider(source) != null || TThirdFileProvider(source) != null ? await DiscoverTThirdAsset(source, destination, token) :
                await DiscoverSMedia(source, destination, token);
            var matches = package?.Files.Where(candidate =>
                string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) && MatchesQueuedMetadata(file, candidate, null))
                .Take(2).ToArray();
            if (matches?.Length != 1) return null;
            matches[0].Checksum = QueuedChecksum(file, ReadQueuedProperties(file));
            return matches[0];
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
