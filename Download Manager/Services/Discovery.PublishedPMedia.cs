using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] PrimeMusicDomains =
        { "primemusic.ru", "prime-music.net", "primemusic.cc", "primemusic.me", "freshmusic.club", "newhit.me", "new-hits.ru" };
    private static readonly string[] PrimewireDomains =
        { "primewire.tf", "primewire.zip", "primewire.si", "primewire.mov", "primewire.nexus" };
    private static readonly Regex PrimeMusicPage = Route(@"/media-page-(?<value>[0-9]+)\.html");
    private static readonly Regex PrimewireRedirect = Route(@"/links/gos/[a-z0-9-]+");
    private static readonly Regex LightshotPage = Route(@"/(?!gallery|mailto|manifest)[a-z0-9]+");
    private static readonly Regex PastePage = Route(@"/p/[a-z0-9]{8}");
    private static readonly Regex PasteRedirect = Route(@"/f[a-z]?\.php");
    private static readonly Regex PasteRedirectAddress = new(
        """\burl_redir\s*=\s*["'](?<value>https?://[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PasteToken = new(@"\A[A-Za-z0-9+/=%-]{1,1000}\z", RegexOptions.CultureInvariant);
    private static readonly Regex PasteTable = new(@"<table\b[^>]*>(?<value>.*?)</table>", RegexOptions.Singleline | RegexOptions.IgnoreCase,
        TimeSpan.FromSeconds(1));
    private static readonly Regex PornhostCollection = Route(@"/[0-9][a-z0-9_-]*");

    private static string PrimeMusicProvider(Uri address) => PrimeMusicPage.IsMatch(address.AbsolutePath)
        ? PrimeMusicDomains.FirstOrDefault(host => IsPostVideoAddress(address, host)) : null;

    private async Task<(Uri Page, Uri Delivery, string Name)> ReadPublishedPLeaf(Uri source, CancellationToken token)
    {
        var start = JPublicAddress(source);
        string music = PrimeMusicProvider(source);
        if (music != null && start.Host == music) start = new UriBuilder(start) { Host = "www." + music }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, music ?? "prnt.sc", token);
        if (html == null) return default;
        if (music == null)
        {
            if (!LightshotPage.IsMatch(page.AbsolutePath) || html.Contains("/img/0_173a7b_211be8ff.png")) return default;
            foreach (Match tag in PVideoMetaTag.Matches(html))
            {
                string attrs = tag.Groups["attrs"].Value;
                if (!ReadHtmlAttribute(attrs, "name").Equals("twitter:image:src", StringComparison.OrdinalIgnoreCase) &&
                    !ReadHtmlAttribute(attrs, "property").Equals("og:image", StringComparison.OrdinalIgnoreCase)) continue;
                var image = ReadMediaLink(page, ReadHtmlAttribute(attrs, "content"));
                if (IsPublishedFileDelivery(image) && FileNames.Category(image.AbsolutePath) == FileCategory.Images)
                    return (page, image, FileNames.Safe(Uri.UnescapeDataString(image.Segments.Last())));
            }
            return default;
        }
        string id = FilePageValue(PrimeMusicPage, page.AbsolutePath);
        if (id.Length == 0) return default;
        var downloadPage = new Uri(page, "/Media-download-" + id + ".html");
        using var request = new HttpRequestMessage(HttpMethod.Get, downloadPage);
        request.Headers.Referrer = page;
        using var response = await SendForHeaders(request, token);
        var delivery = response.Headers.Location is { } redirect ? ReadMediaLink(downloadPage, redirect.OriginalString) : null;
        if (delivery == null && response.IsSuccessStatusCode)
        {
            string markup = await ReadText(response.Content, token);
            delivery = AlphaEpisodeAnchors.Matches(markup).Cast<Match>()
                .Select(item => item.Groups["attributes"].Value)
                .Where(attrs => ReadHtmlAttribute(attrs, "class").Split(' ').Any(name => name is "download" or "download_link"))
                .Select(attrs => ReadMediaLink(downloadPage, ReadHtmlAttribute(attrs, "href")))
                .FirstOrDefault(IsPublishedFileDelivery);
        }
        if (!IsPublishedFileDelivery(delivery)) return default;
        string title = WebUtilityTitle(html, id);
        return (page, delivery, FileNames.Safe(FileNames.Extension(title).Equals(".mp3", StringComparison.OrdinalIgnoreCase) ? title : title + ".mp3"));
    }

    private static bool IsPublishedPLeaf(Uri source) =>
        source != null && (PrimeMusicProvider(source) != null ||
            IsPostVideoAddress(source, "prnt.sc") && LightshotPage.IsMatch(source.AbsolutePath));

    private async Task<Package> DiscoverPublishedPLeaf(Uri source, string destination, CancellationToken token)
    {
        var (page, delivery, name) = await ReadPublishedPLeaf(source, token);
        if (delivery == null) return null;
        var package = new Package { Source = page, Name = name, Destination = destination };
        AddEGalleryFile(package, page, name);
        return package;
    }

    private async Task<HttpResponseMessage> OpenPublishedPLeaf(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, delivery, _) = await ReadPublishedPLeaf(file.Url, token);
        if (delivery == null) throw new IOException("The page no longer publishes its downloadable file.");
        return await OpenKFileDelivery(file, delivery, range, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedPublishedPLeaf(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Hls != null || saved.Dash != null) return null;
        bool IsPage(Uri page) => page != null && (saved.EngineHost == "prntsc"
            ? IsPostVideoAddress(page, "prnt.sc") && LightshotPage.IsMatch(page.AbsolutePath)
            : PrimeMusicProvider(page) != null);
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverPublishedPLeaf(page, destination, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), OpenPublishedPLeaf, token,
            !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<IReadOnlyList<Package>> DiscoverPublishedPRelay(Uri source, string destination, CancellationToken token)
    {
        string domain = PrimewireDomains.FirstOrDefault(host => IsPostVideoAddress(source, host));
        bool primewire = domain != null && PrimewireRedirect.IsMatch(source.AbsolutePath);
        string paste = IsPostVideoAddress(source, "prialepaste.com") ? "prialepaste.com" :
            IsPostVideoAddress(source, "anonymizer.link") ? "anonymizer.link" : null;
        if (!primewire && (paste == null || !PastePage.IsMatch(source.AbsolutePath) && !PasteRedirect.IsMatch(source.AbsolutePath))) return null;
        var start = JPublicAddress(source);
        if (primewire)
        {
            var target = await ReadPRelayLocation(start, token);
            if (target != null && !IsPostVideoAddress(target, domain))
                return await DiscoverBundleTargets(new[] { target }, destination, token);
        }
        else
        {
            var (page, html) = await ReadPublicVideoPost(start, paste, token);
            if (html == null) return null;
            if (PasteRedirect.IsMatch(start.AbsolutePath))
            {
                string payload = source.Fragment.TrimStart('#');
                var endpoint = ReadMediaLink(page, FilePageValue(PasteRedirectAddress, html));
                if (!PasteToken.IsMatch(payload) || !IsPostVideoAddress(endpoint, paste) ||
                    !endpoint.AbsolutePath.StartsWith("/redirect", StringComparison.OrdinalIgnoreCase)) return null;
                string value = endpoint.AbsoluteUri + Uri.EscapeDataString(Uri.UnescapeDataString(payload));
                var link = await ReadPRelayLocation(new Uri(value), token);
                if (link != null && !IsPostVideoAddress(link, paste))
                    return await DiscoverBundleTargets(new[] { link }, destination, token);
            }
            else
            {
                var table = FilePageValue(PasteTable, html);
                var links = AlphaEpisodeAnchors.Matches(table).Cast<Match>()
                    .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attributes"].Value, "href")))
                    .Where(address => IsPublishedFileDelivery(address) && !IsPostVideoAddress(address, paste)).Take(100).ToArray();
                if (links.Length > 0) return await DiscoverBundleTargets(links, destination, token);
            }
        }
        if (RequestBrowserLink == null) return null;
        var (selected, account) = await RequestBrowserLink(source, token);
        return IsPublishedFileDelivery(selected) && !IsPostVideoAddress(selected, primewire ? domain : paste)
            ? await DiscoverPackagesCore(selected, destination, account, null, token, expandModSources: false) : null;
    }

    private async Task<Uri> ReadPRelayLocation(Uri endpoint, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var response = await SendForHeaders(request, token);
        var next = response.Headers.Location is { } location ? ReadMediaLink(endpoint, location.OriginalString) : null;
        return IsPublishedFileDelivery(next) ? next : null;
    }

    private async Task<Package> DiscoverPornhostCollection(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Pornhost) || !PornhostCollection.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Pornhost, token);
        if (html == null) return null;
        var package = new Package { Source = page, Name = EGalleryTitle(page, html), Destination = destination };
        var seen = new HashSet<Uri>();
        foreach (Match item in AlphaEpisodeAnchors.Matches(html))
        {
            var url = ReadMediaLink(page, ReadHtmlAttribute(item.Groups["attributes"].Value, "href"));
            if (url == null || url == page || PPublishedProvider(url) != Pornhost || !url.AbsolutePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                !seen.Add(url)) continue;
            AddEGalleryFile(package, url, Uri.UnescapeDataString(url.Segments.Last()).Replace(".html", ".mp4"));
        }
        return package.Files.Count > 0 ? package : null;
    }
}
