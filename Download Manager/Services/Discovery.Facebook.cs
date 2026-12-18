using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Facebook = "facebook.com";
    private static readonly Uri FacebookOrigin = new("https://www.facebook.com/");
    private static readonly Regex FacebookMediaPath = new(@"\A/(?:(?:[^/]+/)?(?:videos|photos|posts)/[^/?]+(?:/[^/?]+)?|reel/[0-9]+|share/(?:v|r|p)/[a-zA-Z0-9_-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FacebookVideoField = new(@"""(?<field>browser_native_hd_url|browser_native_sd_url|playable_url_quality_hd|playable_url|hd_src|sd_src)""\s*:\s*""(?<url>(?:\\.|[^""\\])+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly HashSet<string> FacebookQueryPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/watch", "/watch/live", "/video", "/video.php", "/video/video.php", "/video/embed", "/photo", "/photo.php", "/media/set", "/story.php", "/permalink.php"
    };

    private static bool IsFacebookPage(Uri address) => IsPostVideoAddress(address, Facebook) &&
        address.Host is Facebook or "www.facebook.com" or "m.facebook.com" or "web.facebook.com";

    private static bool IsFacebookDelivery(Uri uri) => uri is { Scheme: "https" } && IsDebridPublicLink(uri) &&
        (IsHost(uri, "fbcdn.net") || IsHost(uri, "fbsbx.com"));

    private static bool IsFacebookMediaPage(Uri address)
    {
        if (!IsFacebookPage(address)) return false;
        string path = address.AbsolutePath.TrimEnd('/');
        return FacebookMediaPath.IsMatch(path) || FacebookQueryPaths.Contains(path) && address.Query.Length > 1;
    }

    private static string FacebookCookie(SavedAccount account) => account is { Enabled: true, Provider: Facebook } ?
        ReadSiteCookieHeader(account.Secret(), Facebook, FacebookOrigin.Host) : null;

    private async Task<(Uri Page, string Html)> ReadFacebookPage(Uri page, string cookie, CancellationToken token)
    {
        using var response = await GetFollowing(page, token, (request, target) =>
        {
            if (!IsFacebookPage(target) || target.Scheme != "https") throw new InvalidDataException("Facebook redirected outside its site.");
            if (cookie != null && target.Host == FacebookOrigin.Host) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        });
        if (!response.IsSuccessStatusCode) return default;
        return (response.RequestMessage.RequestUri, await ReadText(response.Content, token));
    }

    private async Task CheckFacebookAccount(SavedAccount account, CancellationToken token)
    {
        string cookie = FacebookCookie(account);
        if (cookie == null || !Regex.IsMatch(cookie, @"(?:\A|;\s*)c_user=[0-9]+(?:;|\z)"))
            throw new IOException("Sign in to Facebook and enter the browser session cookies for that account.");
        var (page, html) = await ReadFacebookPage(FacebookOrigin, cookie, token);
        if (html == null || page.AbsolutePath.StartsWith("/login", StringComparison.OrdinalIgnoreCase) ||
            page.AbsolutePath.StartsWith("/checkpoint", StringComparison.OrdinalIgnoreCase) ||
            html.IndexOf("logout_hash", StringComparison.Ordinal) < 0 || html.IndexOf("settings_dropdown_profile_picture", StringComparison.Ordinal) < 0)
            throw new IOException("Facebook did not confirm the saved session.");
        account.EngineStatus = "Signed in";
    }

    private static IReadOnlyList<(Uri Media, FileCategory Category, string Key)> ReadFacebookMedia(string html, Uri page)
    {
        var assets = new List<(Uri Media, FileCategory Category, string Key)>();
        var known = new HashSet<Uri>();
        var serializer = new JavaScriptSerializer();
        foreach (Match field in FacebookVideoField.Matches(html))
        {
            string raw;
            try { raw = serializer.Deserialize<string>("\"" + field.Groups["url"].Value + "\""); }
            catch (ArgumentException) { continue; }
            string quality = field.Groups["field"].Value.IndexOf("hd", StringComparison.OrdinalIgnoreCase) >= 0 ? "hd" : "sd";
            Add(raw, FileCategory.Video, quality);
        }
        foreach (Match meta in EasyuploadMeta.Matches(html))
        {
            string attributes = meta.Groups["attrs"].Value;
            string property = ReadHtmlAttribute(attributes, "property");
            if (property is "og:video" or "og:video:secure_url") Add(ReadHtmlAttribute(attributes, "content"), FileCategory.Video, "video");
            else if (property == "og:image") Add(ReadHtmlAttribute(attributes, "content"), FileCategory.Images, "photo");
        }
        foreach (Match tag in PostMediaTags.Matches(html))
            if (tag.Groups["tag"].Value is "source" or "video") Add(ReadHtmlAttribute(tag.Groups["attributes"].Value, "src"), FileCategory.Video, "video");
        return assets;

        void Add(string raw, FileCategory category, string key)
        {
            if (!string.IsNullOrWhiteSpace(raw) && Uri.TryCreate(page, WebUtility.HtmlDecode(raw), out var asset) && IsFacebookDelivery(asset) && known.Add(asset))
                assets.Add((asset, category, key));
        }
    }

    private async Task<Package> DiscoverFacebook(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsFacebookMediaPage(source) || account != null && account is not { Enabled: true, Provider: Facebook }) return null;
        string path = source.AbsolutePath.TrimEnd('/');
        string cookie = FacebookCookie(account);
        var start = new Uri(FacebookOrigin, source.PathAndQuery);
        var (page, html) = await ReadFacebookPage(start, cookie, token);
        if (html == null || page.AbsolutePath.StartsWith("/login", StringComparison.OrdinalIgnoreCase)) return null;
        var package = new Package { Source = source, Destination = destination, Account = account, Name = EGalleryTitle(page, html) };
        var assets = ReadFacebookMedia(html, page);
        var video = assets.Where(asset => asset.Category == FileCategory.Video).OrderByDescending(asset => asset.Key == "hd").FirstOrDefault();
        if (video.Media != null) AddFacebookAsset(package, page, video.Media, video.Category, video.Key, package.Name + ".mp4", account);
        else
        {
            var photos = new HashSet<Uri>();
            if (path == "/media/set")
            {
                foreach (Match link in AlphaEpisodeAnchors.Matches(html))
                {
                    string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                    if (Uri.TryCreate(page, href, out var photo) && IsFacebookPage(photo) &&
                        (photo.AbsolutePath.StartsWith("/photo", StringComparison.Ordinal) || photo.AbsolutePath.IndexOf("/photos/", StringComparison.Ordinal) >= 0))
                        photos.Add(new Uri(FacebookOrigin, photo.PathAndQuery));
                }
            }
            else photos.Add(page);
            foreach (var photo in photos.Take(300))
            {
                var image = photo == page ? assets.FirstOrDefault(asset => asset.Category == FileCategory.Images) :
                    await ReadFacebookPhoto(photo, cookie, token);
                if (image.Media == null || package.Files.Any(file => file.Url == image.Media)) continue;
                string extension = FileNames.Extension(image.Media.AbsolutePath);
                AddFacebookAsset(package, photo, image.Media, FileCategory.Images, image.Key,
                    package.Name + $"-{package.Files.Count + 1:D3}" + (extension.Length > 0 ? extension : ".jpg"), account);
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<(Uri Media, FileCategory Category, string Key)> ReadFacebookPhoto(Uri photo, string cookie, CancellationToken token)
    {
        var (page, html) = await ReadFacebookPage(photo, cookie, token);
        return html == null ? default : ReadFacebookMedia(html, page).FirstOrDefault(asset => asset.Category == FileCategory.Images);
    }

    private static void AddFacebookAsset(Package package, Uri page, Uri asset, FileCategory category, string key, string name, SavedAccount account)
    {
        package.Files.Add(new DownloadFile { Url = asset, Name = name, Category = category, FacebookPage = page, FacebookQuality = key,
            FacebookAccountName = account?.Name, RequiresAccount = account != null, HttpPolicy = new SavedHttpPolicy(true, false, 0) });
    }

    private async Task<DownloadFile> ResolveQueuedFacebook(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (file.Size is not > 0 || file.HasEstimatedSize || file.RequiresAccount && account == null ||
            file.FacebookAccountName != null && !string.Equals(file.FacebookAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var start = IsFacebookMediaPage(file.FacebookPage) ? file.FacebookPage :
            IsFacebookMediaPage(file.Url) ? file.Url : IsFacebookMediaPage(source) ? source : null;
        if (start == null) return null;
        var package = await DiscoverFacebook(start, destination, account, token);
        if (package == null) return null;
        var matches = package.Files.Where(candidate =>
            (file.FacebookQuality == null || candidate.FacebookQuality == file.FacebookQuality) &&
            (IsFacebookDelivery(file.Url) ? candidate.Url.AbsolutePath == file.Url.AbsolutePath :
                string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var current = matches[0];
        using var response = await RequestFacebookMedia(current.Url, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        if (response.StatusCode != HttpStatusCode.PartialContent || IsUnexpectedHtml(response, current) ||
            response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range || range.Length != file.Size ||
            response.Content.Headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return null;
        current.Size = range.Length;
        return RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file));
    }

    private async Task<HttpResponseMessage> OpenFacebookAsset(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string cookie = file.RequiresAccount ? FacebookCookie(account) : null;
        if (!IsFacebookPage(file.FacebookPage) || file.RequiresAccount && (cookie == null ||
            !string.Equals(account.Name, file.FacebookAccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved Facebook page or session is unavailable.");
        var response = await RequestFacebookMedia(file.Url, range, token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.Gone or HttpStatusCode.NotFound)
        {
            response.Dispose();
            var (page, html) = await ReadFacebookPage(file.FacebookPage, cookie, token);
            var matches = html == null ? null : ReadFacebookMedia(html, page)
                .Where(asset => asset.Key == file.FacebookQuality && asset.Media.AbsolutePath == file.Url.AbsolutePath)
                .Take(2).ToArray();
            if (matches?.Length != 1) throw new IOException("Facebook no longer publishes the selected media.");
            response = await RequestFacebookMedia(matches[0].Media, range, token);
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Facebook returned a page instead of the file.");
        }
        return RequireSavedDeliverySize(response, file, "Facebook");
    }

    private Task<HttpResponseMessage> RequestFacebookMedia(Uri uri, Action<HttpRequestMessage, Uri> range, CancellationToken token) =>
        GetFollowing(uri, token, (request, target) =>
        {
            if (!IsFacebookDelivery(target)) throw new InvalidDataException("Facebook redirected outside its media service.");
            request.Headers.Referrer = FacebookOrigin;
            range(request, target);
        });
}
