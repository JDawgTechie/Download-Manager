using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] UrlGalleriesDomains = { "urlgalleries.com", "urlgalleries.net" };
    private static readonly string[] RapidMoviezDomains =
        { "rapidmoviez.me", "rapidmoviez.com", "rapidmoviez.cr", "rapidmoviez.lat", "rmz.watch", "rmz.cr", "rapidmoviez.click",
            "rapidmoviez.website", "rapidmoviez.online", "rmz.lat" };
    private static readonly Regex RinkuPath = Route(@"/[a-z0-9]+");
    private static readonly Regex UrlGalleryPath = Route(
        @"/(?:[a-z]{2}/)?[a-z0-9_-]+/(?<id>[0-9]+)/[a-z0-9_-]+(?:/(?<image>[^/]+))?");
    private static readonly Regex UrlGalleryRelay = Route(@"/dl?/[0-9]+");
    private static readonly Regex UrlGalleryImage = new(
        """(?:\bIMAGE_URL\s*=|\bwindow\.location\.href\s*=)\s*["'](?<value>[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RapidMoviezPage = Route(@"/release/[a-z0-9_-]+");
    private static readonly Regex RapidMoviezLink = new(@"<!--sse-->\s*(?<value>https?://[^<\s]+)\s*<!--/sse-->",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RpNetShareRow = new(
        """<a\b(?<attrs>[^>]+)>(?<label>[^<]+)</a>\s*</td>\s*<td[^>]*>(?<size>[^<]*)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsRpNetShare(Uri uri) => IsPostVideoAddress(uri, "rpnet.biz") &&
        uri.Host.StartsWith("tor-", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith("/files/", StringComparison.OrdinalIgnoreCase);

    private async Task<DownloadFile> ResolveQueuedRPublishedCollection(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null || saved.Hds != null || !IsPublishedFileDelivery(saved.Url)) return null;
        IReadOnlyList<Package> packages;
        switch (saved.EngineHost)
        {
            case "rozhlascz":
                packages = await DiscoverRozhlas(source, destination, token);
                break;
            case "rpnetbiz":
                if (!IsRpNetShare(source) || !IsRpNetShare(saved.Url)) return null;
                packages = new[] { await DiscoverRpNetShare(source, destination, token) };
                break;
            case "rshrbchn":
                packages = await DiscoverHoerbuch(source, destination, token, allowBrowser: false);
                break;
            case "rule34pahealnet":
                packages = new[] { await DiscoverPaheal(source, destination, true, token) };
                break;
            default:
                packages = new[] { await DiscoverRuleXxx(source, destination, true, token) };
                break;
        }
        var matches = packages?.Where(package => package != null).SelectMany(package => package.Files)
            .Where(file => !file.RequiresAccount && file.Url.AbsoluteUri == saved.Url.AbsoluteUri &&
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
                (saved.Hls?.Variant is { } variant ? file.Hls?.Variant == variant : file.Hls == null))
            .Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var item = matches[0];
        item.RelativeFolder = saved.RelativeFolder ?? item.RelativeFolder;
        if (item.Hls != null)
        {
            item.Checksum = ReadQueuedChecksum(saved);
            return item;
        }
        if (saved.EngineHost == "rshrbchn") return RestoreIdentifiedQueuedFile(saved, item, ReadQueuedChecksum(saved));
        return await ProbeQueuedFile(saved, item,
            (file, range, cancel) => OpenKFileDelivery(file, file.Url, range, cancel, source), token, saved.Url);
    }

    private async Task<Package> DiscoverRpNetShare(Uri source, string destination, CancellationToken token)
    {
        if (!IsRpNetShare(source)) return null;
        var page = JPublicAddress(source);
        bool folder = page.AbsolutePath.EndsWith("/", StringComparison.Ordinal);
        if (!folder)
        {
            var direct = await DiscoverHttpAttachment(source, page, destination, token, IsRpNetShare, getOnUnsupportedHead: true, allowInline: true);
            if (direct != null) return direct;
        }
        string path = page.AbsolutePath.TrimEnd('/') + "/";
        var queue = new Queue<(Uri Address, string Folder)>();
        queue.Enqueue((page, null));
        var visited = new HashSet<Uri>();
        var files = new HashSet<Uri>();
        var package = new Package { Source = page, Destination = destination, Name = Uri.UnescapeDataString(page.Segments.Last().Trim('/')) };
        while (queue.Count > 0)
        {
            var (address, local) = queue.Dequeue();
            if (!visited.Add(address)) continue;
            var (current, html) = await ReadPublicVideoPost(address, page.Host, token);
            if (html == null) continue;
            foreach (Match row in RpNetShareRow.Matches(html))
            {
                var resource = ReadMediaLink(current, ReadHtmlAttribute(row.Groups["attrs"].Value, "href"));
                if (!IsRpNetShare(resource) || resource.Host != page.Host || !resource.AbsolutePath.StartsWith(path, StringComparison.Ordinal) ||
                    resource == current) continue;
                string name = FileNames.Safe(WebUtility.HtmlDecode(row.Groups["label"].Value).Trim().TrimEnd('/'));
                string size = WebUtility.HtmlDecode(row.Groups["size"].Value).Trim();
                if (size == "-" && resource.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
                    queue.Enqueue((resource, local == null ? name : System.IO.Path.Combine(local, name)));
                else if (size != "-" && files.Add(resource))
                {
                    AddEGalleryFile(package, resource, name, ReadPublishedSize(size));
                    package.Files.Last().RelativeFolder = local;
                }
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverRPublicCollections(Uri source, string destination, CancellationToken token)
    {
        if (IsPostVideoAddress(source, "rinku.me") && RinkuPath.IsMatch(source.AbsolutePath))
        {
            var page = JPublicAddress(source);
            var result = await ReadPRelayLocation(page, token);
            if (IsPublishedFileDelivery(result) && !IsPostVideoAddress(result, "rinku.me"))
                return await DiscoverBundleTargets(new[] { result }, destination, token);
            if (RequestBrowserLink == null) return null;
            var (selected, account) = await RequestBrowserLink(page, token);
            return IsPublishedFileDelivery(selected) && !IsPostVideoAddress(selected, "rinku.me")
                ? await DiscoverPackagesCore(selected, destination, account, null, token, expandModSources: false) : null;
        }
        string gallery = UrlGalleriesDomains.FirstOrDefault(domain => IsPostVideoAddress(source, domain));
        if (gallery != null && (UrlGalleryPath.IsMatch(source.AbsolutePath) || UrlGalleryRelay.IsMatch(source.AbsolutePath)))
            return await DiscoverUrlGallery(source, gallery, destination, token);
        string release = RapidMoviezDomains.FirstOrDefault(domain => IsPostVideoAddress(source, domain));
        if (release != null && RapidMoviezPage.IsMatch(source.AbsolutePath))
        {
            var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), release, token);
            if (html == null) return null;
            var package = new Package { Source = page, Destination = destination, Name = EGalleryTitle(page, html) };
            var images = new HashSet<Uri>();
            foreach (Match tag in ImageAssetTag.Matches(html))
            {
                var image = ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attrs"].Value, "src"));
                if (IsPublishedFileDelivery(image) && image.AbsolutePath.StartsWith("/data/images/movies/", StringComparison.OrdinalIgnoreCase) &&
                    FileNames.Category(image.AbsolutePath) == FileCategory.Images && images.Add(image)) AddEGalleryFile(package, image);
            }
            var links = RapidMoviezLink.Matches(html).Cast<Match>().Select(match => ReadMediaLink(page, match.Groups["value"].Value))
                .Where(address => IsPublishedFileDelivery(address) && !RapidMoviezDomains.Any(domain => IsPostVideoAddress(address, domain)));
            var results = (await DiscoverBundleTargets(links, destination, token)).ToList();
            if (package.Files.Count > 0) results.Insert(0, package);
            return results.Count > 0 ? results : null;
        }
        return null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverUrlGallery(Uri source, string domain, string destination, CancellationToken token)
    {
        var page = JPublicAddress(source);
        if (UrlGalleryRelay.IsMatch(page.AbsolutePath))
        {
            var target = await ReadPRelayLocation(page, token);
            if (IsPublishedFileDelivery(target) && !UrlGalleriesDomains.Any(host => IsPostVideoAddress(target, host)))
                return await DiscoverBundleTargets(new[] { target }, destination, token);
            if (RequestBrowserLink == null) return null;
            var (selected, account) = await RequestBrowserLink(page, token);
            return IsPublishedFileDelivery(selected) && !UrlGalleriesDomains.Any(host => IsPostVideoAddress(selected, host))
                ? await DiscoverPackagesCore(selected, destination, account, null, token, expandModSources: false) : null;
        }
        var (address, html) = await ReadPublicVideoPost(page, domain, token);
        if (html == null) return null;
        string id = UrlGalleryPath.Match(address.AbsolutePath).Groups["id"].Value;
        var package = new Package { Source = page, Destination = destination, Name = EGalleryTitle(address, html) };
        var seen = new HashSet<Uri>();
        AddImage(ReadMediaLink(address, FilePageValue(UrlGalleryImage, html)));
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = anchor.Groups["attributes"].Value;
            var imagePage = ReadMediaLink(address, ReadHtmlAttribute(attrs, "href"));
            if (!IsPublishedFileDelivery(imagePage)) continue;
            if (FileNames.Category(imagePage.AbsolutePath) == FileCategory.Images)
            {
                AddImage(imagePage);
                continue;
            }
            if (!IsPostVideoAddress(imagePage, domain) || !seen.Add(imagePage)) continue;
            var path = UrlGalleryPath.Match(imagePage.AbsolutePath);
            if (!path.Success || path.Groups["id"].Value != id || !path.Groups["image"].Success) continue;
            var (detail, markup) = await ReadPublicVideoPost(imagePage, domain, token);
            if (markup != null) AddImage(ReadMediaLink(detail, FilePageValue(UrlGalleryImage, markup)));
        }
        return package.Files.Count > 0 ? new[] { package } : null;

        void AddImage(Uri target)
        {
            if (IsPublishedFileDelivery(target) && FileNames.Category(target.AbsolutePath) == FileCategory.Images && seen.Add(target))
                AddEGalleryFile(package, target);
        }
    }
}
