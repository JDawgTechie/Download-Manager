using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string JpgPrimary = "goonbox.cr";
    private static readonly string[] JpgDomains = { JpgPrimary, "jpg6.su", "jpg7.cr", "jpg5.su", "jpg4.su", "jpg3.su",
        "jpg2.su", "jpg1.su", "jpeg.pet", "jpg.pet", "jpg.fishing", "jpg.fish", "jpg.church", "putmega.com" };
    private static readonly Regex JpgFilePath = new(@"\A/(?:img|image|video)/(?<slug>[a-z0-9.%_-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex JpgAlbumPath = new(@"\A/(?:album|a)/(?<slug>[a-z0-9._-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex JpgMetaLink = new("""<(?<tag>a|meta|link)\b(?<attrs>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JpgDownloadAttribute = new("""(?:^|\s)download(?=[\s=]|$)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JpgPreviewSuffix = new(@"\.md(?=\.(?:jpe?g|webp|gif|png|bmp)\z)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string JpgSite(Uri address) => JpgDomains.FirstOrDefault(domain => IsPostVideoAddress(address, domain));

    private static string JpgId(Match path)
    {
        string slug = path.Groups["slug"].Value;
        string id = slug.Substring(slug.LastIndexOf('.') + 1);
        return JFolderId.IsMatch(id) ? id : "";
    }

    private static string JpgFileId(Uri address) => JpgSite(address) != null ? JpgId(JpgFilePath.Match(address.AbsolutePath)) : "";

    private static Uri JpgOrigin(Uri source) => new("https://" + (JpgSite(source) == "putmega.com" ? "putmega.com" : JpgPrimary) + "/");

    private async Task<Package> DiscoverJpgShare(Uri source, string destination, bool expand, CancellationToken token,
        string protectedPassword = null, string scopedCookie = null)
    {
        if (JpgSite(source) == null) return null;
        var origin = JpgOrigin(source);
        string albumId = JpgId(JpgAlbumPath.Match(source.AbsolutePath));
        if (albumId.Length > 0 && expand)
        {
            string endpoint = "/api/albums/" + albumId;
            var entries = await ReadJpgJson(origin, new Uri(origin, endpoint), token);
            var album = Map(entries, "album");
            if (album == null) return null;
            var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(Get(album, "title") ?? albumId) };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int page = 1; entries != null; page++)
            {
                int start = seen.Count;
                foreach (var image in ArdObjects(entries, "images"))
                {
                    string id = Get(image, "encoded_id");
                    if (id == null || !JFolderId.IsMatch(id) || !seen.Add(id)) continue;
                    AddEGalleryFile(package, new Uri(origin, "img/" + id), Get(image, "original_filename"), Number(image, "size_bytes"));
                }
                if (page >= (Number(Map(entries, "pagination"), "last_page") ?? page) || seen.Count == start ||
                    seen.Count == Number(album, "images_count")) break;
                entries = await ReadJpgJson(origin, new Uri(origin, endpoint + "/images?page=" + (page + 1).ToString(CultureInfo.InvariantCulture)), token);
            }
            return package.Files.Count > 0 ? package : null;
        }
        string fileId = JpgFileId(source);
        if (fileId.Length == 0) return null;
        var pageAddress = new Uri(origin, (source.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase) ? "video/" : "img/") + fileId);
        var jar = protectedPassword != null || scopedCookie != null ? JpgSession(origin, scopedCookie) : null;
        var info = await ReadJpgFile(origin, pageAddress, jar, token, allowPrompt: false,
            password: SavedAccount.ReadProtectedValue(protectedPassword));
        if (info.Delivery == null && !info.PasswordRequired) return null;
        string title = FileNames.Safe(info.Title ?? fileId);
        string extension = info.Delivery == null ? "" : FileNames.Extension(info.Delivery.AbsolutePath);
        string name = extension.Length == 0 || title.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? title : title + extension;
        var result = new Package { Source = source, Destination = destination, Name = title };
        AddEGalleryFile(result, pageAddress, name);
        var selected = result.Files[0];
        if (protectedPassword != null) selected.FFilePage = new PublishedFilePage(origin.Host, pageAddress, null, protectedPassword);
        if (scopedCookie != null) selected.ProtectedHttpHeaders = ProtectSavedHttpRequest(pageAddress,
            new Dictionary<string, string> { ["Cookie"] = scopedCookie }, null);
        return result;
    }

    private static bool IsJpgSessionCookie(string header) => IsAbbyWintersCookie(header) &&
        header.StartsWith("PHPSESSID=", StringComparison.Ordinal) && !header.Contains(';');

    private static CookieContainer JpgSession(Uri origin, string header)
    {
        var jar = new CookieContainer();
        if (IsJpgSessionCookie(header))
            jar.Add(origin, new Cookie("PHPSESSID", header.Substring("PHPSESSID=".Length), "/") { Secure = true });
        return jar;
    }

    private async Task<Dictionary<string, object>> ReadJpgJson(Uri origin, Uri address, CancellationToken token)
    {
        using var response = await GetFollowing(address, token, (_, target) =>
        {
            if (!IsTakefileOrigin(origin, target)) throw new InvalidDataException("The gallery redirected outside its provider.");
        });
        if (!response.IsSuccessStatusCode) return null;
        string text = await ReadText(response.Content, token);
        return text.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(text) : null;
    }

    private async Task<(Uri Delivery, string Title, bool PasswordRequired)> ReadJpgFile(Uri origin, Uri page, CookieContainer jar,
        CancellationToken token, bool allowPrompt = true, string password = null, Action<string> rememberPassword = null)
    {
        if (!page.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(password) && jar?.GetCookies(origin)["PHPSESSID"] == null)
        {
            var info = await ReadJpgJson(origin, new Uri(origin, "/oembed/?format=json&url=" + Uri.EscapeDataString(page.AbsoluteUri)), token);
            var thumbnail = ReadMediaLink(page, Get(info, "url"));
            if (thumbnail != null)
                return (new UriBuilder(thumbnail) { Path = JpgPreviewSuffix.Replace(thumbnail.AbsolutePath, "") }.Uri, Get(info, "title"), false);
        }
        Uri finalPage;
        string html;
        if (jar == null) (finalPage, html) = await ReadPublicVideoPost(page, origin.Host, token);
        else (finalPage, html) = await ReadScopedMemberPage(origin, page, jar, token, siteName: origin.Host);
        if (html == null || JpgFileId(finalPage) != JpgFileId(page)) return default;
        foreach (Match form in TakefileForms.Matches(html))
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            bool protectedFile = false;
            foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
            {
                string attrs = input.Groups["attributes"].Value;
                string name = ReadHtmlAttribute(attrs, "name");
                if (name == "content-password") protectedFile = true;
                else if (name.Length != 0 && ReadHtmlAttribute(attrs, "type") == "hidden")
                    fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"));
            }
            if (!protectedFile) continue;
            if (jar == null || string.IsNullOrEmpty(password) && !allowPrompt) return (null, null, true);
            password = string.IsNullOrEmpty(password) ? await ReadDropCollectionPassword(JpgFileId(page), token) : password;
            fields["content-password"] = password;
            (finalPage, html) = await ReadScopedMemberPage(origin, finalPage, jar, token, fields, origin.Host);
            if (JpgFileId(finalPage) != JpgFileId(page) || html.IndexOf("content-password", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new IOException("The image host did not accept the password.");
            rememberPassword?.Invoke(password);
            break;
        }
        Uri official = null;
        Uri preview = null;
        foreach (Match link in JpgMetaLink.Matches(html))
        {
            string attrs = link.Groups["attrs"].Value;
            string kind = link.Groups["tag"].Value.ToLowerInvariant();
            if (kind == "a" && JpgDownloadAttribute.IsMatch(attrs)) official ??= ReadMediaLink(finalPage, ReadHtmlAttribute(attrs, "href"));
            if (kind == "meta" && ReadHtmlAttribute(attrs, "property") is "og:image" or "og:video")
                preview ??= ReadMediaLink(finalPage, ReadHtmlAttribute(attrs, "content"));
            if (kind == "link" && ReadHtmlAttribute(attrs, "rel") == "image_src")
                preview ??= ReadMediaLink(finalPage, ReadHtmlAttribute(attrs, "href"));
        }
        if (page.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase))
            preview = HPublishedVideo(finalPage, html).FirstOrDefault(address => FileNames.Extension(address.AbsolutePath) == ".mp4");
        return (official ?? preview, EGalleryTitle(finalPage, html), false);
    }

    private async Task<HttpResponseMessage> OpenJpgShare(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowPrompt = true)
    {
        var page = JPublicAddress(file.Url);
        var origin = new Uri(page.GetLeftPart(UriPartial.Authority));
        var (headers, _) = ReadSavedHttpRequest(file);
        string cookie = headers != null && headers.TryGetValue("Cookie", out string value) ? value : null;
        var jar = JpgSession(origin, cookie);
        string password = file.FFilePage?.Page == file.Url ? SavedAccount.ReadProtectedValue(file.FFilePage.ProtectedPassword) : null;
        var info = await ReadJpgFile(origin, page, jar, token, allowPrompt, password,
            rememberPassword: entered => file.FFilePage = new PublishedFilePage(origin.Host, file.Url, null,
                SavedAccount.ProtectValue(entered)));
        if (info.Delivery == null) throw new IOException("The image host did not publish a file.");
        var response = await GetFollowing(info.Delivery, token, (request, address) =>
        {
            if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("The file redirected to an invalid address.");
            if (IsTakefileOrigin(origin, address))
            {
                string cookies = jar.GetCookieHeader(address);
                if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
            }
            if (address.Host == info.Delivery.Host) request.Headers.Referrer = page;
            range(request, address);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The image host returned a page instead of the file.");
        }
        return response;
    }
}
