using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] PeeplinkDomains = { "peeplink.in", "alfalink.info", "alfalink.to" };
    private static readonly string[] Q32Domains = { "q32.pw", "q32.link", "q32.ru" };
    private static readonly Regex Q32Page = Route(@"/(?:[0-9]+/c/[a-z0-9_-]+|[a-z0-9]+)");
    private static readonly Regex Q32Heading = new(@"<h3\b[^>]*>(?<value>[^<>]+)</h3>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly string[] PromoDjDomains =
        { "promodj.com", "promodj.ru", "promodeejay.net", "promodeejay.ru", "djkolya.net", "pdj.ru", "pdj.cc" };
    private static readonly Regex ProShPage = Route(@"/[a-z0-9]+");
    private static readonly Regex ProtectedFolder = Route(@"/f-[a-f0-9]{16}");
    private static readonly Regex PeeplinkPage = Route(@"/[a-f0-9]+");
    private static readonly Regex PrimePlusPage = Route(@"/file/[a-f0-9]{13}(?:/[^/]+)?");
    private static readonly Regex SocAdvQuery = new(@"\A\?[a-z0-9-]+\z", RegexOptions.IgnoreCase);
    private static readonly Regex RelayLocation = new(
        """\blocation\.replace\(\s*["'](?<value>[^"']+)["']\s*\)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PeeplinkArticle = new(
        @"<article\b[^>]*>(?<value>.*?)</article>", RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PropStorePath = new(
        @"\A/(?:lot-details/index/catalog/|(?:view-)?auctions/catalog/id/)[^?#]+", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PropStoreImages = new(
        """background-image\s*:\s*url\(\s*['"]?(?<value>[^'")\s]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PropStoreItem = new(
        """<li\b[^>]*class\s*=\s*["'][^"']*(?:products-gallery|image-slide)[^"']*["'][^>]*>(?<value>.*?)</li>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex PropStoreThumbnail = new(@"-[0-9]+(?=\.[a-z0-9]+$)", RegexOptions.IgnoreCase);
    private static readonly Regex PromoDjPage = Route(
        @"/(?:[a-z0-9_.-]+/)?(?:acapellas|groups|mixes|podcasts|promos|radioshows|realtones|remixes|samples|tracks|videos)/[0-9]+(?:/[^/]+)?");
    private static readonly Regex PromoDjAsset = Route(@"/(?:download|source|prelisten)/[0-9]+/[^/]+");
    private static readonly Regex PromoDjPlaylist = Route(@"/prelisten_m3u/[0-9]+/[^/]+\.m3u");
    private static readonly Regex PromoDjJson = Route(@"/audio/[0-9]+\.json");

    private static bool IsQ32Page(Uri source) =>
        Q32Domains.Any(host => IsPostVideoAddress(source, host)) && Q32Page.IsMatch(source.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedQ32(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || !IsQ32Page(source) || !IsPublishedFileDelivery(saved.Url) || IsQ32Page(saved.Url)) return null;
        var packages = await DiscoverPRelayCollection(source, destination, token, allowBrowser: false);
        var matches = packages?.SelectMany(package => package.Files)
            .Where(file => !file.RequiresAccount && file.Url.AbsoluteUri == saved.Url.AbsoluteUri &&
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
                Equals(file.Hls?.Variant, saved.Hls?.Variant) && file.Dash == saved.Dash)
            .Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<IReadOnlyList<Package>> DiscoverPRelayCollection(Uri source, string destination, CancellationToken token,
        bool allowBrowser = true)
    {
        string peeplink = PeeplinkDomains.FirstOrDefault(host => IsPostVideoAddress(source, host));
        bool proSh = IsPostVideoAddress(source, "pro.sh") && ProShPage.IsMatch(source.AbsolutePath);
        bool protectedItem = IsPostVideoAddress(source, "protected.to") && source.AbsolutePath == "/" &&
            !string.IsNullOrWhiteSpace(HttpUtility.ParseQueryString(source.Query)["code"]);
        bool protectedFolder = IsPostVideoAddress(source, "protected.to") && ProtectedFolder.IsMatch(source.AbsolutePath);
        bool protectedSocAdv = IsPostVideoAddress(source, "protected.socadvnet.com") && SocAdvQuery.IsMatch(source.Query);
        bool q32 = IsQ32Page(source);
        if (!proSh && !protectedItem && !protectedFolder && !protectedSocAdv && !q32 &&
            (peeplink == null || !PeeplinkPage.IsMatch(source.AbsolutePath))) return null;

        var page = JPublicAddress(source);
        var links = new HashSet<Uri>();
        {
            bool interactiveRelay = protectedSocAdv;
            using var request = new HttpRequestMessage(HttpMethod.Get, page);
            using var response = await SendForHeaders(request, token);
            if (response.Headers.Location is { } location)
                Add(ReadMediaLink(page, location.OriginalString));
            else if (response.IsSuccessStatusCode && !interactiveRelay)
            {
                string html = await ReadText(response.Content, token);
                if (protectedItem) Add(ReadMediaLink(page, FilePageValue(RelayLocation, html)));
                if (q32)
                    foreach (Match tag in AlphaEpisodeAnchors.Matches(html))
                    {
                        if (!ReadHtmlAttribute(tag.Groups["attributes"].Value, "class").Split(' ').Contains("link")) continue;
                        string target = System.Net.WebUtility.HtmlDecode(FilePageValue(Q32Heading, tag.Groups["label"].Value)).Trim();
                        if (target.Length == 0) continue;
                        if (!target.Contains("://") && !target.StartsWith("//", StringComparison.Ordinal)) target = "https://" + target;
                        Add(ReadMediaLink(page, target));
                    }
                string article = peeplink == null ? html : FilePageValue(PeeplinkArticle, html);
                if (peeplink != null && article.Length == 0) article = html;
                if (proSh || protectedFolder || peeplink != null)
                    foreach (Match item in AlphaEpisodeAnchors.Matches(article))
                    {
                        string label = AlphaMarkupTags.Replace(item.Groups["label"].Value, "").Trim();
                        if (proSh && !label.Equals("Redirect me", StringComparison.OrdinalIgnoreCase)) continue;
                        string href = ReadHtmlAttribute(item.Groups["attributes"].Value, "href");
                        if (peeplink != null && !Uri.TryCreate(href, UriKind.Absolute, out _)) continue;
                        Add(ReadMediaLink(page, href));
                    }
            }
        }
        if (links.Count > 0)
        {
            var packages = await DiscoverBundleTargets(links.Take(100), destination, token);
            if (packages.Count > 0) return packages;
        }
        if (!allowBrowser || RequestBrowserLink == null || proSh) return null;
        var (selected, account) = await RequestBrowserLink(page, token);
        if (!IsPublishedFileDelivery(selected) || selected == page ||
            protectedSocAdv && IsPostVideoAddress(selected, "protected.socadvnet.com")) return null;
        return await DiscoverPackagesCore(selected, destination, account, null, token, expandModSources: false);

        void Add(Uri target)
        {
            if (IsPublishedFileDelivery(target) && !IsPostVideoAddress(target, source.Host) &&
                (peeplink == null || !PeeplinkDomains.Any(host => IsPostVideoAddress(target, host))) &&
                (!q32 || !Q32Domains.Any(host => IsPostVideoAddress(target, host))) &&
                (!protectedFolder || !IsPostVideoAddress(target, "protected.to"))) links.Add(target);
        }
    }

    private async Task<Package> DiscoverPropStore(Uri source, string destination, CancellationToken token)
    {
        const string host = "propstoreauction.com";
        if (!IsPostVideoAddress(source, host) || !PropStorePath.IsMatch(source.AbsolutePath) &&
            !(source.AbsolutePath == "/search" && source.Query.Length > 1)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), host, token);
        if (html == null) return null;
        var package = new Package { Source = page, Name = EGalleryTitle(page, html), Destination = destination };
        var seen = new HashSet<Uri>();
        foreach (Match image in PropStoreImages.Matches(html)) Add(image.Groups["value"].Value);
        foreach (Match item in PropStoreItem.Matches(html))
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(item.Groups["value"].Value))
                Add(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
        return package.Files.Count > 0 ? package : null;

        void Add(string raw)
        {
            var image = ReadMediaLink(page, raw);
            if (!IsPublishedFileDelivery(image) || FileNames.Category(image.AbsolutePath) != FileCategory.Images) return;
            if (image.Query.Length == 0)
                image = new UriBuilder(image) { Path = PropStoreThumbnail.Replace(image.AbsolutePath, "") }.Uri;
            if (seen.Add(image)) AddEGalleryFile(package, image, Uri.UnescapeDataString(image.Segments.Last()));
        }
    }

    private async Task<Package> DiscoverPromoDj(Uri source, string destination, CancellationToken token)
    {
        string host = PromoDjDomains.FirstOrDefault(domain => IsPostVideoAddress(source, domain));
        bool json = (source.Host is "xml.promodj.com" or "xml.maases.com") && PromoDjJson.IsMatch(source.AbsolutePath);
        if (!json && (host == null || !PromoDjPage.IsMatch(source.AbsolutePath) && !PromoDjAsset.IsMatch(source.AbsolutePath) &&
            !PromoDjPlaylist.IsMatch(source.AbsolutePath))) return null;
        var start = JPublicAddress(source);
        if (PromoDjAsset.IsMatch(start.AbsolutePath)) return await DiscoverHttpAttachment(source, start, destination, token,
            IsPublishedFileDelivery, getOnUnsupportedHead: true, allowInline: true);
        var package = new Package { Source = start, Name = EGalleryTitle(start, ""), Destination = destination };
        var seen = new HashSet<Uri>();
        if (json || PromoDjPlaylist.IsMatch(start.AbsolutePath))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, start);
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) return null;
            string body = await ReadText(response.Content, token);
            if (json)
            {
                var metadata = ReadProviderJsonObject(body);
                if (metadata != null)
                    foreach (var item in IJsonObjects(metadata)) Add(Get(item, "@download_url"));
            }
            else
                foreach (string line in body.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0 && line[0] != '#'))
                    Add(line);
        }
        else
        {
            var (page, html) = await ReadPublicVideoPost(start, host, token);
            if (html == null) return null;
            package.Name = EGalleryTitle(page, html);
            foreach (Match item in AlphaEpisodeAnchors.Matches(html))
            {
                string href = ReadHtmlAttribute(item.Groups["attributes"].Value, "href");
                var address = ReadMediaLink(page, href);
                if (address != null && PromoDjAsset.IsMatch(address.AbsolutePath)) Add(href);
            }
        }
        return package.Files.Count > 0 ? package : null;

        void Add(string raw)
        {
            var address = ReadMediaLink(start, raw);
            if (IsPublishedFileDelivery(address) && FileNames.Category(address.AbsolutePath) is FileCategory.Audio or FileCategory.Video &&
                seen.Add(address)) AddEGalleryFile(package, address, Uri.UnescapeDataString(address.Segments.Last()));
        }
    }
}
