using System.Net;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] ImgShotHosts = { "imgdrive.net", "imgadult.com", "imgwallet.com", "imgtaxi.com", "acidimg.cc" };
    private static readonly Regex ImgShotPage = new(@"\A/img-(?<id>[a-z0-9]{1,100})\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex ImgShotGallery = new(@"\A/(?:gallery|user)-[0-9]{1,18}\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex ImgShotId = new(@"\A[a-z0-9]{1,100}\z", RegexOptions.IgnoreCase);
    private static readonly Regex ImgShotLarge = new("""["'](?<url>(?:https?://[^"'<>\s]+)?/(?:upload/big/|big/|(?:uploads/)?images/big/)[^"'<>\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ImgShotName = new("""<title\b[^>]*>(?<value>[^<|]+?)(?:\s*\||</title>)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ImgShotThumbnail = new("""\bsrc\s*=\s*["'](?<url>[^"']*/images/small/[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string ImgShotProvider(Uri source) => ImgShotHosts.FirstOrDefault(host => IsPostVideoAddress(source, host));

    private async Task<Package> DiscoverImgShot(Uri source, string destination, bool expand, CancellationToken token)
    {
        string site = ImgShotProvider(source);
        if (site == null) return null;
        bool gallery = expand && ImgShotGallery.IsMatch(source.AbsolutePath);
        string id = ReadImgShotId(source);
        if (!gallery && id == null) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (!gallery) start = new Uri(start, "/img-" + id + ".html");
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        if (!gallery)
        {
            string name = FilePageValue(ImgShotName, html);
            var large = ReadImgShotImage(page, html, site);
            if (name.Length == 0 && large != null) name = Uri.UnescapeDataString(large.Segments.Last());
            if (name.Length == 0) name = id + ".jpg";
            else if (FileNames.Extension(name).Length == 0)
                name += large == null ? ".jpg" : FileNames.Extension(large.AbsolutePath);
            package.Name = FileNames.Safe(name);
            AddImage(page, name);
            return package;
        }

        string initialPage = HttpUtility.ParseQueryString(source.Query)["p"];
        bool singlePage = int.TryParse(initialPage, out _);
        var seen = new HashSet<Uri>();
        var pages = new HashSet<Uri>();
        for (int index = 0; index < 100 && pages.Add(page); index++)
        {
            Uri next = null;
            int nextIndex = int.MaxValue;
            int.TryParse(HttpUtility.ParseQueryString(page.Query)["p"], out int current);
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = anchor.Groups["attributes"].Value;
                var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                if (address == null || address.Host != page.Host) continue;
                if (ReadImgShotId(address) is { } entryId)
                {
                    var image = new Uri(page, "/img-" + entryId + ".html");
                    if (!seen.Add(image)) continue;
                    var thumbnail = ReadMediaLink(page, ImgShotThumbnail.Match(anchor.Groups["label"].Value).Groups["url"].Value);
                    AddImage(image, thumbnail == null ? entryId + ".jpg" : Uri.UnescapeDataString(thumbnail.Segments.Last()));
                }
                else if (!singlePage && address.AbsolutePath == page.AbsolutePath && !pages.Contains(address) &&
                    int.TryParse(HttpUtility.ParseQueryString(address.Query)["p"], out int candidate) && candidate > current && candidate < nextIndex)
                {
                    next = address;
                    nextIndex = candidate;
                }
            }
            if (next == null || seen.Count >= 10000) break;
            (page, html) = await ReadPublicVideoPost(next, site, token);
            if (html == null) break;
        }
        return package.Files.Count == 0 ? null : package;

        void AddImage(Uri address, string name)
        {
            AddEGalleryFile(package, address, name);
            var file = package.Files.Last();
            file.FFilePage = new PublishedFilePage(site, address, null, null);
            file.HttpPolicy = new SavedHttpPolicy(false, false, 0);
        }
    }

    private static string ReadImgShotId(Uri address)
    {
        if (address == null) return null;
        string id = address.AbsolutePath == "/dlimg.php" ? HttpUtility.ParseQueryString(address.Query)["id"] :
            ImgShotPage.Match(address.AbsolutePath).Groups["id"].Value;
        return ImgShotId.IsMatch(id ?? "") ? id : null;
    }

    private static Uri ReadImgShotImage(Uri page, string html, string site) => ImgShotLarge.Matches(html).Cast<Match>()
        .Select(match => ReadMediaLink(page, match.Groups["url"].Value))
        .FirstOrDefault(address => address != null && IsHost(address, site));

    private async Task<Uri> ResolveImgShot(PublishedFilePage saved, CancellationToken token)
    {
        string id = ReadImgShotId(saved.Page);
        if (id == null || ImgShotProvider(saved.Page) != saved.Provider) return null;
        var (page, html) = await ReadPublicVideoPost(saved.Page, saved.Provider, token);
        if (html == null) return null;
        var media = ReadImgShotImage(page, html, saved.Provider);
        if (media != null) return media;
        var official = new Uri(page, "/dlimg.php?id=" + id);
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            var address = ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (address == official) return official;
        }
        return null;
    }
}
