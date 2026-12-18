using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string MySpace = "myspace.com";
    private const string MySiterip = "mysiterip.com";
    private static readonly Regex MySpacePhotos = new(@"\A/(?<user>[\w.-]+)/photos/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MySpacePhotoItem = new(
        """<li\b(?<attrs>[^>]*)>(?<body>.*?)</li>""", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex MySpacePhotoSize = new(@"/[0-9]+x[0-9]+\.jpg\z", RegexOptions.IgnoreCase);
    private static readonly Regex MySiteripPage = new(@"\A/(?<id>[0-9]+)-(?<slug>[\w-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MySiteripLinkNumber = new(
        """\bdata-num=["'](?<id>[0-9]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MySiteripImages = new(
        """<img\b(?<attrs>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<DownloadFile> ResolveQueuedMyGallery(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize || !IsPublishedFileDelivery(saved.Url)) return null;
        if (saved.EngineHost == "myspacecom")
        {
            if (!IsPostVideoAddress(source, MySpace) || !MySpacePhotos.IsMatch(source.AbsolutePath)) return null;
            var package = await DiscoverMySpace(source, destination, token);
            var photo = package?.Files.FirstOrDefault(file => file.Url == saved.Url &&
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase));
            return await RestorePublicListedFile(saved, photo, source, address => address == saved.Url, token);
        }
        if (!IsPostVideoAddress(source, MySiterip) || !MySiteripPage.IsMatch(source.AbsolutePath)) return null;
        var photos = await DiscoverMySiterip(source, destination, token, expandMirrors: false);
        var image = photos?.SelectMany(package => package.Files).SingleOrDefault(file => file.Url == saved.Url);
        return await RestorePublicListedFile(saved, image, source, address => address == saved.Url, token);
    }

    private async Task<Package> DiscoverMySpace(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, MySpace) || MySpacePhotos.Match(source.AbsolutePath) is not { Success: true } selection)
            return null;
        string user = selection.Groups["user"].Value;
        var origin = new Uri("https://" + source.Host + "/");
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, JPublicAddress(source), jar, token, siteName: MySpace);
        if (html == null) return null;
        string hash = MyMailField(html, "hashMashter");
        var package = new Package { Source = source, Name = FileNames.Safe(user), Destination = destination };
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var endpoint = new Uri(origin, "ajax/" + Uri.EscapeDataString(user) + "/photosStream");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string last = null;
            foreach (Match image in MySpacePhotoItem.Matches(html))
            {
                string attrs = image.Groups["attrs"].Value + " " + image.Groups["body"].Value;
                string id = ReadHtmlAttribute(attrs, "data-photoId");
                var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "data-image-url"));
                if (id.Length == 0 || address == null || !ids.Add(id)) continue;
                last = id;
                if (MySpacePhotoSize.IsMatch(address.AbsolutePath))
                    address = new UriBuilder(address) { Path = MySpacePhotoSize.Replace(address.AbsolutePath, "/full.jpg") }.Uri;
                string name = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "data-title"));
                AddEGalleryFile(package, address, user + "_" + ids.Count.ToString("D4") + (name.Length == 0 ? "" : "_" + name) + ".jpg");
            }

            if (last == null || string.IsNullOrWhiteSpace(hash) || hash.Any(char.IsControl)) break;
            var (_, body) = await ReadScopedMemberPage(origin, endpoint, jar, token,
                new Dictionary<string, string> { ["lastImageId"] = last }, MySpace, request =>
                {
                    request.Headers.TryAddWithoutValidation("Hash", hash);
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                    request.Headers.Referrer = page;
                });
            if (body == null) break;
            body = body.TrimStart();
            html = body.StartsWith("{", StringComparison.Ordinal) ? Get(Parse(body), "html") ?? body :
                body.StartsWith("\"", StringComparison.Ordinal) ? new JavaScriptSerializer().Deserialize<string>(body) : body;
            html = html.Replace("\\\"", "\"").Replace(@"\/", "/");
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<Dictionary<string, object>> ReadMySiterip(Uri page, CookieContainer jar, string id, string kind,
        CancellationToken token, string linkNumber = null)
    {
        var origin = new Uri(page.GetLeftPart(UriPartial.Authority));
        var endpoint = new Uri(origin, "wp-content/themes/chocowp/ajax.php");
        var fields = new Dictionary<string, string> { ["data_id"] = id, ["type"] = kind };
        if (linkNumber == null) fields["scr_page"] = "1";
        else fields["num_link"] = linkNumber;
        var (_, response) = await ReadScopedMemberPage(origin, endpoint, jar, token, fields, MySiterip, request =>
        {
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            request.Headers.Referrer = page;
        });
        return response != null && response.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(response) : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverMySiterip(Uri source, string destination, CancellationToken token,
        bool expandMirrors = true)
    {
        if (!IsPostVideoAddress(source, MySiterip) || MySiteripPage.Match(source.AbsolutePath) is not { Success: true } selection)
            return null;
        var origin = new Uri("https://" + source.Host + "/");
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, JPublicAddress(source), jar, token, siteName: MySiterip);
        if (html == null) return null;
        string id = selection.Groups["id"].Value;
        var screens = await ReadMySiterip(page, jar, id, "screens", token);
        var photos = new Package { Source = source, Name = FileNames.Safe(selection.Groups["slug"].Value.Replace('-', ' ')), Destination = destination };
        var images = MySiteripImages.Matches(Get(screens, "scr_str") ?? "").Cast<Match>()
            .Where(match => ReadHtmlAttribute(match.Groups["attrs"].Value, "class").Split(' ').Contains("so_galery_img"))
            .Select(match => ReadMediaLink(page, ReadHtmlAttribute(match.Groups["attrs"].Value, "src")))
            .Where(address => address != null).Distinct();
        foreach (var address in images) AddEGalleryFile(photos, address);
        if (!expandMirrors) return photos.Files.Count > 0 ? new[] { photos } : Array.Empty<Package>();
        var listing = await ReadMySiterip(page, jar, id, "links", token);
        var numbers = MySiteripLinkNumber.Matches(Get(listing, "fo_str") ?? "").Cast<Match>()
            .Select(link => link.Groups["id"].Value).Distinct();
        var mirrors = new HashSet<Uri>();
        foreach (var number in numbers)
        {
            var detail = await ReadMySiterip(page, jar, id, "curr_link", token, number);
            foreach (Match link in MirrorAnchors.Matches(Get(detail, "fo_str") ?? ""))
            {
                string attrs = link.Groups["attrs"].Value;
                var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                if (address != null && !IsPostVideoAddress(address, MySiterip) &&
                    ReadHtmlAttribute(attrs, "class").Split(' ').Contains("so_dwn_curr_lnk")) mirrors.Add(address);
            }
        }
        var packages = new List<Package>();
        if (photos.Files.Count > 0) packages.Add(photos);
        packages.AddRange(await DiscoverBundleTargets(mirrors, destination, token));
        return packages;
    }
}
