using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string XChina = "xchina.co";
    private static readonly Regex XChinaPhotos = Route(@"/photo/id-(?<value>[a-f0-9]{4,64})\.html");
    private static readonly Regex XChinaVideo = Route(@"/video/id-(?<value>[a-f0-9]{4,64})\.html");
    private static readonly Regex XChinaTorrent = Route(@"/torrent/id-(?<value>[a-f0-9]{4,64})\.html");
    private static readonly Regex XChinaDownload = Route(@"/download/id-(?<value>[a-f0-9]{4,64})\.html");
    private static readonly Regex XChinaHls = new("""\bhlsUrl\s*=\s*["'](?<value>https://[^"']+)["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex XChinaPublicImage = new("""["'](?<value>https://img\.[a-z0-9.-]+/[^"'<>\s]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex XChinaPublicTarget = new("""<div\b[^>]*class\s*=\s*["'][^"']*\b_download\b[^"']*["'][^>]*>\s*<div\b[^>]*>\s*<a\b(?<attrs>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsXChinaTransfer(Uri source) => IsPostVideoAddress(source, XChina) &&
        (XChinaTorrent.IsMatch(source.AbsolutePath) || XChinaDownload.IsMatch(source.AbsolutePath));

    private static bool IsXChinaEntry(Uri source) => IsPostVideoAddress(source, XChina) &&
        (XChinaPhotos.IsMatch(source.AbsolutePath) || XChinaVideo.IsMatch(source.AbsolutePath) || IsXChinaTransfer(source));

    private static readonly Regex XbabeVideo = Route(@"/(?:videos/[a-z0-9_-]+|embed/[0-9]+)");
    private static readonly Regex XcafeVideo = Route(@"/(?:videos?/[0-9]+(?:/[^/]+)?|embed/[0-9]+)");
    private static readonly Regex XtitsVideo = Route(@"/(?:videos?/[a-z0-9_-]+(?:/[^/]+)?|embed/[0-9]+)");
    private static readonly Regex XcumVideo = Route(@"/(?:v|embed)/[0-9]+");

    private static Regex XMediaPath(string host) => host switch
    {
        "xbabe.com" => XbabeVideo,
        "xcafe.com" => XcafeVideo,
        "xcum.com" => XcumVideo,
        "x-x-x.tube" => XtitsVideo,
        "xxxsexzoo.com" => XxxSexZooPage,
        "xerotica.com" => XbabeVideo,
        "xtits.com" or "xtits.xxx" => XtitsVideo,
        XChina => XChinaVideo,
        _ => null
    };

    private async Task<IReadOnlyList<Package>> DiscoverXChina(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsXChinaEntry(source)) return null;
        if (IsXChinaTransfer(source))
            return expand ? await DiscoverBundleTargets(await ReadXChinaPublishedTargets(new[] { source }, token), destination, token) : null;
        string photo = FilePageValue(XChinaPhotos, source.AbsolutePath);
        string video = FilePageValue(XChinaVideo, source.AbsolutePath);
        if (photo.Length == 0 && video.Length == 0) return null;
        if (photo.Length == 0 && !expand) return null;

        var (page, markup) = await ReadPublicVideoPost(JPublicAddress(source), XChina, token);
        if (markup == null || ShareChallenge.IsMatch(markup) ||
            (photo.Length > 0 ? FilePageValue(XChinaPhotos, page.AbsolutePath) != photo :
                FilePageValue(XChinaVideo, page.AbsolutePath) != video)) return null;
        if (photo.Length > 0)
        {
            var package = new Package { Name = EGalleryTitle(page, markup), Source = source, Destination = destination };
            var images = SMediaTag.Matches(markup).Cast<Match>().Where(tag => tag.Groups["kind"].Value.Equals("img", StringComparison.OrdinalIgnoreCase))
                .Select(tag =>
                {
                    string attrs = tag.Groups["value"].Value;
                    string original = ReadHtmlAttribute(attrs, "data-original");
                    if (original.Length == 0) original = ReadHtmlAttribute(attrs, "data-src");
                    return ReadMediaLink(page, original.Length > 0 ? original : ReadHtmlAttribute(attrs, "src"));
                }).Concat(XChinaPublicImage.Matches(markup).Cast<Match>()
                    .Select(match => ReadMediaLink(page, match.Groups["value"].Value)))
                .Where(address => IsPublishedFileDelivery(address) && address.Host.StartsWith("img.", StringComparison.OrdinalIgnoreCase) &&
                    FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp")
                .Distinct().Take(1000);
            foreach (var image in images)
                AddEGalleryFile(package, image);
            return package.Files.Count == 0 ? null : new[] { package };
        }

        var transfers = SPageLinks(page, markup).Where(IsXChinaTransfer).Distinct().Take(12);
        var packages = (await DiscoverBundleTargets(await ReadXChinaPublishedTargets(transfers, token), destination, token)).ToList();
        if (await DiscoverSMedia(source, destination, token) is { } stream) packages.Add(stream);
        return packages.Count == 0 ? null : packages;
    }

    private async Task<IReadOnlyList<Uri>> ReadXChinaPublishedTargets(IEnumerable<Uri> links, CancellationToken token)
    {
        var pending = new Queue<Uri>(links.Where(IsXChinaTransfer).Select(JPublicAddress));
        var visited = new HashSet<Uri>();
        var published = new HashSet<Uri>();
        while (pending.Count > 0 && visited.Count < 24)
        {
            var address = pending.Dequeue();
            if (!visited.Add(address)) continue;
            var (page, markup) = await ReadPublicVideoPost(address, XChina, token);
            if (markup == null || ShareChallenge.IsMatch(markup) || !IsXChinaTransfer(page)) continue;
            foreach (var child in SPageLinks(page, markup).Where(link => IsXChinaTransfer(link) && XChinaDownload.IsMatch(link.AbsolutePath)).Take(12))
                if (!visited.Contains(child)) pending.Enqueue(child);
            foreach (Match anchor in XChinaPublicTarget.Matches(markup))
            {
                var asset = ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attrs"].Value, "href"));
                if (IsPublishedFileDelivery(asset) && !IsXChinaEntry(asset)) published.Add(asset);
            }
        }
        return published.ToArray();
    }
}
