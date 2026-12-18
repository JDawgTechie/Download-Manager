using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Hearthis = "hearthis.at";
    private const string HamburgOne = "hamburg1.de";
    private const string HdPorn92 = "hdporn92.com";
    private const string HqMatureTube = "hqmaturetube.com";
    private const string HqPorner = "hqporner.com";
    private static readonly (string Site, Regex Path)[] HMediaRoutes =
    {
        (Hearthis, new(@"\A/(?!categories/|_/|hc/|podcast/)[a-z0-9_.-]+/(?!live/?\z|0/?\z)[a-z0-9.-]+/?\z", RegexOptions.IgnoreCase)),
        ("hdpussy.xxx", new(@"\A/video/[a-f0-9]{32}/?\z", RegexOptions.IgnoreCase)),
        ("hdsex.org", new(@"\A/(?:video|embed)/[0-9]+/?\z", RegexOptions.IgnoreCase)),
        ("hdsex2.com", new(@"\A/(?:video|embed)/[0-9]+/?\z", RegexOptions.IgnoreCase)),
        ("hdtube.porn", new(@"\A/(?:videos?/[a-z0-9_-]+|embed/[0-9]+)/?\z", RegexOptions.IgnoreCase)),
        ("heavy-r.com", new(@"\A/video/[0-9]+(?:/[a-z0-9_-]+)?/?\z", RegexOptions.IgnoreCase)),
        ("hog.tv", new(@"\A/video/[0-9]+_[a-z0-9_-]+/?\z", RegexOptions.IgnoreCase)),
        ("hog.mobi", new(@"\A/video/[0-9]+_[a-z0-9_-]+/?\z", RegexOptions.IgnoreCase)),
        ("hoodamateurs.com", new(@"\A/[0-9]+/[a-z0-9_-]+(?:/[a-z0-9_-]+)?/?\z", RegexOptions.IgnoreCase)),
        ("hotscope.tv", new(@"\A/(?:video/[a-z0-9]+|[a-z0-9_]+/[0-9]+)/?\z", RegexOptions.IgnoreCase)),
        ("hqwo.cc", new(@"\A/player/[a-f0-9]{32}/?\z", RegexOptions.IgnoreCase))
    };

    private static readonly Regex HVideoValue = new("""(?:\b(?:file|url|contentUrl|downloadUrl|video(?:_[a-z0-9]+)?_url|videoURL)\b["']?\s*[:=]\s*["'](?<address>[^"'<>\\\s]+)["']|<file>\s*(?:<!\[CDATA\[)?(?<address>https?://[^<>\s\]]+))""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HMediaTag = new("""<(?<tag>source|video|audio|meta|a|iframe)\b(?<attrs>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HAbsolutePlayback = new("""["'](?<address>(?:https:)?//[^"'<>\\\s]+?\.(?:mp4|webm|m3u8)(?:\?[^"'<>\\\s]+)?)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HamburgArticle = new(@"\A/[^/]+/[0-9]+/[^/]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex HamburgPlayer = new("""(?:https?:)?//(?:embed|video)\.telvi\.de/[^"'<>\\\s]+""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HamburgPlayerArgument = new("""\bvideo\.show\(\s*"player"[^)]+?"(?<path>[0-9]+/clip/[0-9]+)"\s*\)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HExternalPost = new(@"\A/[a-z0-9-]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HqPornerPost = new(@"\A/hdporn/[0-9]+-[a-z0-9-]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex HqMaturePost = new(@"\A/cms/watch/[0-9]+\.php\z", RegexOptions.IgnoreCase);

    private static string HMediaSite(Uri address) => HMediaRoutes.FirstOrDefault(entry =>
        IsPostVideoAddress(address, entry.Site) && entry.Path.IsMatch(address.AbsolutePath)).Site;

    private static IEnumerable<Uri> HPublishedVideo(Uri page, string text)
    {
        text = text.Replace(@"\/", "/");
        var candidates = new HashSet<Uri>();
        foreach (Match field in HVideoValue.Matches(text).Cast<Match>().Concat(HAbsolutePlayback.Matches(text).Cast<Match>()))
            Check(field.Groups["address"].Value);
        foreach (Match match in HMediaTag.Matches(text))
        {
            string tag = match.Groups["tag"].Value.ToLowerInvariant();
            string attributes = match.Groups["attrs"].Value;
            if (tag is "source" or "video") Check(ReadHtmlAttribute(attributes, "src"));
            if (tag == "meta" && ReadHtmlAttribute(attributes, "property").StartsWith("og:video", StringComparison.OrdinalIgnoreCase))
                Check(ReadHtmlAttribute(attributes, "content"));
        }
        return candidates.OrderByDescending(EMediaQuality);

        void Check(string raw)
        {
            var address = ReadMediaLink(page, raw);
            if (address != null && FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm" or ".flv" or ".m3u8")
                candidates.Add(address);
        }
    }

    private async Task<(Uri Page, string Title, Uri Address)> ReadHMedia(Uri source, string site, CancellationToken token)
    {
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (site is "hdsex.org" or "hdsex2.com" && start.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase))
            start = new Uri(start, "/video/" + start.Segments.Last());
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return default;
        var target = site == Hearthis ? ReadHearthisAudio(page, html) : HPublishedVideo(page, html).FirstOrDefault();
        return (page, EGalleryTitle(page, html), target);
    }

    private static Uri ReadHearthisAudio(Uri page, string html)
    {
        Uri stream = null;
        foreach (Match match in HMediaTag.Matches(html))
        {
            string attributes = match.Groups["attrs"].Value;
            if (ReadHtmlAttribute(attributes, "data-player-action") == "download" &&
                ReadHtmlAttribute(attributes, "data-lock").Length == 0 &&
                ReadMediaLink(page, ReadHtmlAttribute(attributes, "href")) is { } official && official != page)
                return official;
            string raw = ReadHtmlAttribute(attributes, "property") == "og:audio" ? ReadHtmlAttribute(attributes, "content") :
                ReadHtmlAttribute(attributes, "data-mp3");
            var candidate = ReadMediaLink(page, raw);
            if (candidate != null && candidate.AbsolutePath.IndexOf("/untitled/", StringComparison.OrdinalIgnoreCase) < 0)
                stream ??= candidate;
        }
        return stream;
    }

    private async Task<Package> DiscoverHMedia(Uri source, string destination, CancellationToken token)
    {
        string site = HMediaSite(source);
        if (site == null) return null;
        var (page, title, address) = await ReadHMedia(source, site, token);
        if (address == null) return null;
        string extension = FileNames.Extension(address.AbsolutePath).ToLowerInvariant();
        if (extension == ".m3u8")
            return await DiscoverHlsPackage(page, address, title, destination, token,
                new Uri(page.GetLeftPart(UriPartial.Authority) + "/"));
        var package = new Package { Source = source, Destination = destination, Name = title };
        if (FileNames.Extension(title).Length == 0)
            title += site == Hearthis && FileNames.Category(address.AbsolutePath) != FileCategory.Audio ? ".mp3" : extension;
        AddEGalleryFile(package, page, title);
        var file = package.Files[0];
        file.FFilePage = new PublishedFilePage(site, page, null, null);
        file.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedHMedia(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        string provider = saved.EngineHost switch
        {
            "hearthisat" => Hearthis,
            "hdpussyxxx" => "hdpussy.xxx",
            "hdsexorg" => "hdsex.org",
            "hdtubeporn" => "hdtube.porn",
            "heavyrcom" => "heavy-r.com",
            "hogtv" => "hog.tv",
            "hoodamateurscom" => "hoodamateurs.com",
            "hotscopetv" => "hotscope.tv",
            "hqwocc" => "hqwo.cc",
            _ => saved.EngineHost
        };
        bool IsMediaPage(Uri address)
        {
            string site = HMediaSite(address);
            return (site == provider || provider == "hdsex.org" && site == "hdsex2.com" ||
                provider == "hog.tv" && site == "hog.mobi") &&
                (site != Hearthis || FileNames.Category(address.AbsolutePath) != FileCategory.Audio);
        }
        var page = IsMediaPage(saved.Url) ? saved.Url : IsMediaPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverHMedia(page, destination, token);
        if (package?.Files.Any(file => file.Hls != null) == true)
            return MatchQueuedHlsVariant(saved, package);
        var current = package?.Files.SingleOrDefault();
        if (current == null || saved.Size is not > 0 || saved.HasEstimatedSize ||
            !string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase)) return null;

        using var response = await OpenFFilePage(current, null, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token, allowBrowser: false);
        var delivery = response.RequestMessage.RequestUri;
        if (saved.Url is { IsAbsoluteUri: true } && !IsMediaPage(saved.Url) &&
            (saved.Url.Host != delivery.Host || saved.Url.AbsolutePath != delivery.AbsolutePath)) return null;
        if (response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return null;
        current.Size = response.StatusCode switch
        {
            HttpStatusCode.PartialContent when response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
            HttpStatusCode.OK => response.Content.Headers.ContentLength,
            _ => null
        };
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<DownloadFile> ResolveQueuedHMediaArticle(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool IsArticle(Uri address) => saved.EngineHost switch
        {
            HamburgOne or "hamburg1de" => IsPostVideoAddress(address, HamburgOne) && HamburgArticle.IsMatch(address.AbsolutePath),
            HdPorn92 or "hdporn92com" => IsPostVideoAddress(address, HdPorn92) && HExternalPost.IsMatch(address.AbsolutePath),
            HqMatureTube or "hqmaturetubecom" => IsPostVideoAddress(address, HqMatureTube) && HqMaturePost.IsMatch(address.AbsolutePath),
            _ => IsPostVideoAddress(address, HqPorner) && HqPornerPost.IsMatch(address.AbsolutePath) ||
                IsPostVideoAddress(address, "hqpornerpro.com") && HExternalPost.IsMatch(address.AbsolutePath)
        };
        if (saved.RequiresAccount) return null;
        var page = IsArticle(saved.Url) ? saved.Url : IsArticle(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverHMediaLinks(page, destination, token, followMirrors: false);
        if (packages == null) return null;
        var matches = packages.SelectMany(package => package.Files).Where(file =>
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (file.Hls != null || saved.Url == null || IsArticle(saved.Url) ||
                file.Url.Host == saved.Url.Host && file.Url.AbsolutePath == saved.Url.AbsolutePath)).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var current = matches[0];
        if (current.Hls != null)
        {
            if (saved.Hls?.Variant is { } variant && variant != current.Hls.Variant) return null;
            current.Checksum = ReadQueuedChecksum(saved);
            return current;
        }
        return await RestorePublicListedFile(saved, current, page, address => address == current.Url, token);
    }

    private async Task<IReadOnlyList<Package>> DiscoverHMediaLinks(Uri source, string destination, CancellationToken token,
        bool followMirrors = true)
    {
        string site = IsPostVideoAddress(source, HamburgOne) && HamburgArticle.IsMatch(source.AbsolutePath) ? HamburgOne :
            IsPostVideoAddress(source, HdPorn92) && HExternalPost.IsMatch(source.AbsolutePath) ? HdPorn92 :
            IsPostVideoAddress(source, HqPorner) && HqPornerPost.IsMatch(source.AbsolutePath) ? HqPorner :
            IsPostVideoAddress(source, "hqpornerpro.com") && HExternalPost.IsMatch(source.AbsolutePath) ? "hqpornerpro.com" :
            IsPostVideoAddress(source, HqMatureTube) && (HqMaturePost.IsMatch(source.AbsolutePath) ||
                source.AbsolutePath == "/go" && !string.IsNullOrEmpty(HttpUtility.ParseQueryString(source.Query)["vx"])) ? HqMatureTube : null;
        if (site == null) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (site == HqMatureTube && start.AbsolutePath == "/go")
        {
            if (!followMirrors) return null;
            using var request = new HttpRequestMessage(HttpMethod.Get, start);
            using var response = await SendForHeaders(request, token);
            var mirror = response.Headers.Location is { } location ? ReadMediaLink(start, location.OriginalString) : null;
            return (int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && mirror != null && !IsHost(mirror, site)
                ? await DiscoverBundleTargets(new[] { mirror }, destination, token) : null;
        }
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;
        string title = EGalleryTitle(page, html);
        var videos = new HashSet<Uri>(HPublishedVideo(page, html));
        var external = new HashSet<Uri>();
        foreach (Match tag in HMediaTag.Matches(html))
        {
            string type = tag.Groups["tag"].Value.ToLowerInvariant();
            string attrs = tag.Groups["attrs"].Value;
            var link = ReadMediaLink(page, type == "iframe" ? ReadHtmlAttribute(attrs, "src") :
                type == "a" ? ReadHtmlAttribute(attrs, "href") :
                type == "meta" && ReadHtmlAttribute(attrs, "itemprop") == "embedURL" ? ReadHtmlAttribute(attrs, "content") : "");
            if (link == null || link == page || videos.Contains(link)) continue;
            if (type is "iframe" or "meta" || type == "a" && (site == HdPorn92 &&
                (ReadHtmlAttribute(attrs, "class").Split(' ').Contains("button") || ReadHtmlAttribute(attrs, "rel").Split(' ').Contains("noopener")) ||
                site == HqMatureTube && (link.AbsolutePath == "/go" && IsHost(link, HqMatureTube) || !IsHost(link, HqMatureTube))))
                external.Add(link);
        }
        if (site == HamburgOne)
        {
            foreach (Match match in HamburgPlayer.Matches(html))
                if (ReadMediaLink(page, match.Value) is { } link && !videos.Contains(link)) external.Add(link);
            foreach (Match match in HamburgPlayerArgument.Matches(html))
                external.Add(new Uri("https://embed.telvi.de/" + match.Groups["path"].Value));
            foreach (var player in external.Where(link => link.Host == "embed.telvi.de").Take(12))
            {
                var (frame, markup) = await ReadPublicVideoPost(player, "telvi.de", token);
                if (markup != null)
                    foreach (var video in HPublishedVideo(frame, markup)) videos.Add(video);
            }
        }

        var packages = new List<Package>();
        var selected = site == HamburgOne ? videos.OrderByDescending(EMediaQuality) : videos.OrderByDescending(EMediaQuality).Take(1);
        foreach (var address in selected)
        {
            string extension = FileNames.Extension(address.AbsolutePath).ToLowerInvariant();
            string name = site == HamburgOne && videos.Count > 1 ? title + " " + (packages.Count + 1) : title;
            if (extension == ".m3u8")
            {
                if (await DiscoverHlsPackage(page, address, name, destination, token) is { } stream) packages.Add(stream);
                continue;
            }
            var package = new Package { Source = page, Destination = destination, Name = name };
            AddEGalleryFile(package, address, name + extension);
            package.Files[0].ProtectedHttpHeaders = ProtectSavedHttpRequest(address,
                new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, null);
            packages.Add(package);
        }
        if (followMirrors && (site is HdPorn92 or HqMatureTube || packages.Count == 0 && site != HamburgOne))
            packages.AddRange(await DiscoverBundleTargets(external.Take(24), destination, token));
        return packages.Count == 0 ? null : packages;
    }
}
