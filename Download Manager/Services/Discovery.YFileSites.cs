using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string YouPic = "youpic.com";
    private const string YourFileStore = "yourfilestore.com";
    private static readonly Regex YouPicPage = Route(@"/(?:image/[0-9]+(?:/[\w-]+)?|[\w-]+/[0-9]{15,}/[0-9]{15,})");
    private static readonly Regex YouPicDownload = new(
        """(?:^|\s)download(?:\s|=|$)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex YourFileStorePage = Route(@"/download/[0-9]+/(?<value>[^/]+)\.html");
    private static readonly Regex YourFileStoreName = new(
        """\b(?:have requested|requested file)\s*:?\s*<strong>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex YourUploadVideo = Route(@"/(?:watch|embed)/(?<value>[a-z0-9]+)");
    private static readonly Regex YourUploadTitle = new(
        """<h1\b[^>]*>\s*(?:Download\s+)?(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex YourUploadAsset = new(
        """\bdata-url\s*=\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsYouPic(Uri address) => IsPostVideoAddress(address, YouPic) && YouPicPage.IsMatch(address.AbsolutePath);
    private static string YouPicPhotoId(Uri address)
    {
        string[] parts = address.AbsolutePath.Trim('/').Split('/');
        return parts[0] == "image" ? parts[1] : parts[2];
    }

    private static bool IsYouPicImage(Uri address) => IsPostVideoAddress(address, YouPic) && address.Scheme == "https" &&
        !IsYouPic(address) && FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".avif";

    private async Task<(Uri Page, Uri Preview, Uri Original, string Title)> ReadYouPic(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), YouPic, token);
        if (html == null || !IsYouPic(page) || YouPicPhotoId(source) != YouPicPhotoId(page)) return default;
        var original = AlphaEpisodeAnchors.Matches(html).Cast<Match>().Select(link => link.Groups["attributes"].Value)
            .Where(attrs => YouPicDownload.IsMatch(attrs) &&
                !string.Equals(ReadHtmlAttribute(attrs, "aria-disabled"), "true", StringComparison.OrdinalIgnoreCase))
            .Select(attrs => ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"))).FirstOrDefault(IsYouPicImage);
        var preview = SMediaCandidates(page, html, true, false).Select(item => item.Address).FirstOrDefault(IsYouPicImage);
        return (page, preview, original, EGalleryTitle(page, html));
    }

    private async Task<Package> DiscoverYouPic(Uri source, string destination, CancellationToken token)
    {
        if (!IsYouPic(source)) return null;
        var (page, preview, original, title) = await ReadYouPic(source, token);
        if (page == null) return null;
        var package = new Package { Source = source, Name = title, Destination = destination };
        if (preview != null && source.Fragment != "#published-original")
        {
            string extension = FileNames.Extension(preview.AbsolutePath).ToLowerInvariant();
            AddEGalleryFile(package, page, title.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? title : title + extension);
        }
        if (original != null && (original != preview || source.Fragment == "#published-original"))
            AddEGalleryFile(package, new UriBuilder(page) { Fragment = "published-original" }.Uri,
                title + " - Original" + FileNames.Extension(original.AbsolutePath).ToLowerInvariant());
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<HttpResponseMessage> OpenYouPic(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, preview, original, _) = await ReadYouPic(file.Url, token);
        var image = file.Url.Fragment == "#published-original" ? original : preview;
        if (image == null || !FileNames.Extension(file.Name).Equals(FileNames.Extension(image.AbsolutePath), StringComparison.OrdinalIgnoreCase))
            throw new IOException("YouPic did not renew the selected image format.");
        return RequireSavedDeliverySize(await OpenAdditionalUFile(file, page, image, IsYouPicImage, range, token),
            file, "YouPic");
    }

    private static bool IsYourFileStore(Uri address) =>
        IsPostVideoAddress(address, YourFileStore) && YourFileStorePage.IsMatch(address.AbsolutePath);

    private async Task<(Uri Page, Uri Asset, string Name)> ReadYourFileStore(Uri address, CookieContainer jar, CancellationToken token)
    {
        var origin = new Uri(JPublicAddress(address).GetLeftPart(UriPartial.Authority));
        var (page, html) = await ReadScopedMemberPage(origin, JPublicAddress(address), jar, token, siteName: YourFileStore);
        var download = SPageLinks(page, html).FirstOrDefault(link => IsTakefileOrigin(origin, link) && link.AbsolutePath == "/get/file");
        string name = FilePageValue(YourFileStoreName, html).Replace("\\", "");
        if (download == null && name.Length == 0) return default;
        if (name.Length == 0) name = Uri.UnescapeDataString(FilePageValue(YourFileStorePage, page.AbsolutePath));
        return (page, download ?? new Uri(page, "/get/file"), FileNames.Safe(name));
    }

    private async Task<Package> DiscoverYourFileStore(Uri source, string destination, CancellationToken token)
    {
        if (!IsYourFileStore(source)) return null;
        var (page, asset, name) = await ReadYourFileStore(source, new CookieContainer(), token);
        if (asset == null) return null;
        var package = new Package { Source = source, Name = name, Destination = destination };
        AddEGalleryFile(package, page, name);
        package.Files.Last().HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenYourFileStore(DownloadFile file, CancellationToken token)
    {
        var jar = new CookieContainer();
        var (page, asset, name) = await ReadYourFileStore(file.Url, jar, token);
        if (asset == null || name != file.Name) throw new IOException("YourFileStore did not return the selected file.");
        var response = await GetFollowing(asset, token, (request, target) =>
        {
            if (!IsAnonymousDelivery(target, YourFileStore)) throw new InvalidDataException("YourFileStore redirected outside its download service.");
            if (!IsTakefileOrigin(page, target)) return;
            request.Headers.Referrer = page;
            string cookie = jar.GetCookieHeader(target);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("YourFileStore returned a page instead of the file.");
        }
        return response;
    }

    private static string YourUploadSite(Uri address) => IsPostVideoAddress(address, "yourupload.com") ? "yourupload.com" :
        IsPostVideoAddress(address, "yucache.net") ? "yucache.net" : null;

    private static bool IsYourUploadDownload(Uri address) =>
        YourUploadSite(address) != null && address.AbsolutePath == "/download" &&
        long.TryParse(HttpUtility.ParseQueryString(address.Query)["file"], out long id) && id > 0;

    private static bool IsYourUpload(Uri address) =>
        YourUploadSite(address) != null && (YourUploadVideo.IsMatch(address.AbsolutePath) || IsYourUploadDownload(address));

    private async Task<(Uri Page, Uri Asset, string Name)> ReadYourUpload(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), YourUploadSite(source), token);
        if (html == null) return default;
        if (!IsYourUploadDownload(page))
        {
            var stage = SPageLinks(page, html).FirstOrDefault(IsYourUploadDownload);
            if (stage == null) return default;
            (page, html) = await ReadPublicVideoPost(JPublicAddress(stage), YourUploadSite(stage), token);
            if (html == null) return default;
        }
        var asset = ReadMediaLink(page, FilePageValue(YourUploadAsset, html));
        if (asset == null || asset == page || YourUploadSite(asset) == null || asset.AbsolutePath != "/download") return default;
        var expected = HttpUtility.ParseQueryString(page.Query)["file"];
        var actual = HttpUtility.ParseQueryString(asset.Query)["file"];
        if (actual != null && !string.Equals(actual, expected, StringComparison.Ordinal)) return default;
        string title = FilePageValue(YourUploadTitle, html);
        string name = string.IsNullOrWhiteSpace(title) ? expected + ".mp4" : title;
        return (page, asset, FileNames.Safe(name));
    }

    private async Task<Package> DiscoverYourUpload(Uri source, string destination, CancellationToken token)
    {
        if (!IsYourUpload(source)) return null;
        var (page, asset, name) = await ReadYourUpload(source, token);
        if (asset == null) return null;
        var package = new Package { Source = source, Name = name, Destination = destination };
        AddEGalleryFile(package, page, name);
        return package;
    }

    private async Task<HttpResponseMessage> OpenYourUpload(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, asset, name) = await ReadYourUpload(file.Url, token);
        if (asset == null || name != file.Name) throw new IOException("YourUpload did not renew the selected file.");
        var response = await OpenAdditionalUFile(file, page, asset, target => YourUploadSite(target) != null && target.Scheme == "https", range, token);
        if (string.Equals(response.Headers.ETag?.ToString(), "W/\"3208b07-17e68b9dcf7\"", StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new IOException("YourUpload served its demo file in place of the selected video.");
        }
        return response;
    }
}
