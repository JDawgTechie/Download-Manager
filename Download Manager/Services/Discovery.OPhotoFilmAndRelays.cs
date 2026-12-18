using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Video123 = "123video.nl";
    private const string OneX = "1x.com";
    private static readonly string[] OneInkSites = { "1ink.cc", "1link.live", "cuturl.cc", "1ink.info" };
    private static readonly Regex OneInkPath = new(@"\A/[a-z0-9]{1,150}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OneInkLocation = new("""\bwindow\.location\.href\s*=\s*["'](?<value>[^"'<>]+)["']""", RegexOptions.IgnoreCase);
    private const string PoopeeGirls = "poopeegirls.com";
    private const string Porncide = "porncide.online";
    private static readonly Regex PorncidePath = Route(@"/video/[a-z0-9]+/video/[^/]+");
    private static readonly Regex PorncideSource = new("""\bsrc_d\s*=\s*["'](?<value>[^"'<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PoopeePath = Route(@"/v-[0-9]+-[a-z0-9-]+\.html");
    private static readonly Regex PoopeeSource = new("""["']?(?:file|video|url)["']?\s*:\s*["'](?<value>https?://[^"'<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Video123Path = new(@"\A/sexvideo/[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex Video123Source = new("""["'](?<value>(?:https?:)?//stream\.123video\.nl/[^"']+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex Video123Title = new("""<header\b[^>]*class=["']titlerow["'][^>]*>\s*<h1[^>]*>(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex OneXPhoto = new(@"\A/photo/(?<id>[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NfbFilm = new(@"\A/film/(?<slug>[a-z0-9_-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NfbSource = new("""\bsource["']?\s*:\s*["'](?<value>[^"']+\.m3u8(?:\?[^"']*)?)["']""", RegexOptions.IgnoreCase);

    private static string OneInkSite(Uri address) => OneInkSites.FirstOrDefault(site => IsPostVideoAddress(address, site));

    private async Task<IReadOnlyList<Package>> DiscoverOneInk(Uri source, string destination, CancellationToken token)
    {
        string site = OneInkSite(source);
        if (site == null || !OneInkPath.IsMatch(source.AbsolutePath)) return null;
        var visited = new HashSet<Uri>();
        var address = source;
        while (site != null && visited.Count < 5 && visited.Add(address))
        {
            var (page, moved, html) = await ReadPublishedRelay(address, site, token);
            Uri target = moved;
            if (target == null && html != null && !ShareChallenge.IsMatch(html) &&
                html.IndexOf("captcha.php", StringComparison.OrdinalIgnoreCase) < 0)
                target = ReadMediaLink(page, FilePageValue(OneInkLocation, html)) ?? ReadLiteralRedirect(page, html);
            if (target == null && RequestBrowserLink != null)
            {
                var (selected, _) = await RequestBrowserLink(page, token);
                if (IsPublishedFileDelivery(selected)) target = selected;
            }
            if (target == null) return null;
            site = OneInkSite(target);
            if (site == null) return await DiscoverBundleTargets(new[] { target }, destination, token);
            address = target;
        }
        return null;
    }

    private static string OPublishedSite(Uri address) =>
        IsPostVideoAddress(address, Video123) && Video123Path.IsMatch(address.AbsolutePath) ? Video123 :
        IsPostVideoAddress(address, OneX) && OneXPhoto.IsMatch(address.AbsolutePath) ? OneX :
        IsPostVideoAddress(address, PoopeeGirls) && PoopeePath.IsMatch(address.AbsolutePath) ? PoopeeGirls :
        IsPostVideoAddress(address, Porncide) && PorncidePath.IsMatch(address.AbsolutePath) ? Porncide :
        IsPostVideoAddress(address, "onf.ca") && NfbFilm.IsMatch(address.AbsolutePath) ? "onf.ca" :
        IsPostVideoAddress(address, "nfb.ca") && NfbFilm.IsMatch(address.AbsolutePath) ? "nfb.ca" : null;

    private async Task<(Uri Page, Uri Media, string Title)> ReadOPublishedAsset(Uri address, string site, CancellationToken token)
    {
        if (site is "nfb.ca" or "onf.ca")
        {
            var origin = new Uri("https://www." + site + "/");
            string slug = NfbFilm.Match(address.AbsolutePath).Groups["slug"].Value;
            var embed = new Uri(origin, "film/" + slug + "/embed/player/?player_mode=&embed_mode=0&context_type=film");
            var (player, markup) = await ReadPublicVideoPost(embed, site, token);
            if (markup == null || markup.IndexOf("MESSAGE_GEOBLOCKED", StringComparison.OrdinalIgnoreCase) >= 0) return default;
            var playlist = ReadMediaLink(player, FilePageValue(NfbSource, markup.Replace(@"\/", "/"))) ??
                HPublishedVideo(player, markup).FirstOrDefault();
            if (playlist == null) return default;
            var endpoint = new Uri(origin, "remote/services/oembed/?url=" + Uri.EscapeDataString(new Uri(origin, "film/" + slug + "/").AbsoluteUri) + "&format=json");
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await SendForHeaders(request, token);
            var metadata = response.IsSuccessStatusCode ? ReadProviderJsonObject(await ReadText(response.Content, token)) : null;
            return (player, playlist, FileNames.Safe(Get(metadata, "title") ?? slug.Replace('_', ' ')));
        }
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(address), site, token);
        if (html == null || OPublishedSite(page) != site) return default;
        string title = EGalleryTitle(page, html);
        if (site == Porncide)
        {
            var start = ReadMediaLink(page, FilePageValue(PorncideSource, html));
            if (!IsPublishedFileDelivery(start)) return default;
            var delivery = new UriBuilder(start) { Path = start.AbsolutePath.TrimEnd('/') + "/0" }.Uri;
            return (page, delivery, title);
        }
        if (site == PoopeeGirls)
        {
            var media = PoopeeSource.Matches(html).Cast<Match>()
                .Select(match => ReadMediaLink(page, match.Groups["value"].Value))
                .Concat(HPublishedVideo(page, html))
                .Where(candidate => IsPublishedFileDelivery(candidate) &&
                    FileNames.Extension(candidate.AbsolutePath).ToLowerInvariant() is ".mp4" or ".flv" or ".m3u8")
                .OrderByDescending(EMediaQuality).FirstOrDefault();
            return (page, media, title);
        }
        if (site == Video123)
        {
            string name = FilePageValue(Video123Title, html);
            var media = ReadMediaLink(page, FilePageValue(Video123Source, html)) ?? HPublishedVideo(page, html).FirstOrDefault();
            return (page, media, name.Length > 0 ? FileNames.Safe(name) : title);
        }

        string id = "img-" + OneXPhoto.Match(page.AbsolutePath).Groups["id"].Value;
        var image = NhentaiImageTag.Matches(html).Cast<Match>().Select(tag => tag.Groups["attrs"].Value)
            .Where(attributes => ReadHtmlAttribute(attributes, "id") == id)
            .Select(attributes => ReadMediaLink(page, ReadHtmlAttribute(attributes, "src")))
            .FirstOrDefault(IsNovelImage);
        return (page, image, title);
    }

    private async Task<Package> DiscoverOPublishedAsset(Uri source, string destination, CancellationToken token)
    {
        string site = OPublishedSite(source);
        if (site == null) return null;
        var (page, delivery, title) = await ReadOPublishedAsset(source, site, token);
        if (delivery == null) return null;
        string extension = FileNames.Extension(delivery.AbsolutePath);
        if (extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            return await DiscoverHlsPackage(JPublicAddress(source), delivery, title, destination, token, page);
        var package = new Package { Source = source, Destination = destination, Name = title };
        if (extension.Length == 0) extension = site == OneX ? ".jpg" : ".mp4";
        AddEGalleryFile(package, source, title + extension);
        package.Files[0].HttpPolicy = site == OneX ? new SavedHttpPolicy(false, false, 0, MaximumChunks: 1) : new SavedHttpPolicy(true, true, 0);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedOPublishedAsset(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        bool IsPage(Uri address) => saved.EngineHost switch
        {
            "onetwothreevideonl" => OPublishedSite(address) == Video123,
            "onexcom" => OPublishedSite(address) == OneX,
            "poopeegirlscom" => OPublishedSite(address) == PoopeeGirls,
            "porncideonline" => OPublishedSite(address) == Porncide,
            _ => OPublishedSite(address) is "onf.ca" or "nfb.ca"
        };
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverOPublishedAsset(page, destination, token);
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        string site = OPublishedSite(page);
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenOPublishedAsset(file, site, range, cancellation), token,
            !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenOPublishedAsset(DownloadFile file, string site, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var (page, media, _) = await ReadOPublishedAsset(file.Url, site, token);
        if (media == null) throw new IOException($"{site} did not publish the requested media.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
