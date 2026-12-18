using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Instagram = "instagram.com";
    private static readonly Uri InstagramHome = new("https://www.instagram.com/");
    private static readonly Regex InstagramPost = new(@"\A/(?:(?:p|reel|tv)/[a-z0-9_-]{3,110}|stories/[a-z0-9_.]+/[0-9]{1,22})/?\z",
        RegexOptions.IgnoreCase);
    private static readonly Regex InstagramProfile = new(@"\A/(?!accounts/|explore/|about/|direct/|privacy/|developer/)[a-z0-9_.]{2,40}/?\z",
        RegexOptions.IgnoreCase);
    private static readonly Regex InstagramJson = new("""<script\b[^>]*(?:type\s*=\s*["']application/(?:ld\+)?json["']|id\s*=\s*["']__NEXT_DATA__["'])[^>]*>\s*(?<value>.*?)</script>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex InstagramAssetKey = new(@"\A[a-z0-9_.-]{1,160}\z", RegexOptions.IgnoreCase);

    private sealed record InstagramAsset(string Key, Uri Address);

    private static bool IsInstagramAsset(Uri target) => IsPublishedFileDelivery(target) &&
        (IsHost(target, "cdninstagram.com") || IsHost(target, "fbcdn.net") || IsHost(target, Instagram)) &&
        FileNames.Extension(target.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".mp4";

    private static string InstagramCookies(SavedAccount account)
    {
        if (account == null) return null;
        if (account is not { Enabled: true, Provider: Instagram }) throw new IOException("Select an enabled Instagram account.");
        return ReadSavedPublicationSession(account) ??
            throw new IOException("Sign in to Instagram in your browser and update this account with the session cookies.");
    }

    internal static string ReadPublicationSession(string value, string provider)
    {
        if (provider is not (Instagram or Issuu)) return null;
        var host = provider == Instagram ? InstagramHome.Host : IssuuOrigin.Host;
        string header = ReadSiteCookieHeader(ReadAbbyWintersCookieHeader(value), provider, host);
        if (provider == Instagram && header?.Split(';').Any(part =>
                part.TrimStart().StartsWith("sessionid=", StringComparison.Ordinal) &&
                part.Trim().Length > "sessionid=".Length) != true) return null;
        return header;
    }

    private static string ReadSavedPublicationSession(SavedAccount account)
    {
        string value = SavedAccount.ReadProtectedValue(account.ProtectedPortalSession);
        return ReadPublicationSession(string.IsNullOrWhiteSpace(value) ? account.Secret() : value, account.Provider);
    }

    private async Task CheckInstagram(SavedAccount account, CancellationToken token)
    {
        string cookie = InstagramCookies(account);
        var (_, html) = await ReadInstagram(new Uri(InstagramHome, "accounts/edit/"), cookie, token);
        if (html == null || !Regex.IsMatch(html.Replace("\\\"", "\""),
            """["']full_name["']\s*:|name\s*=\s*["']username["']|["']has_profile_pic["']\s*:""", RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(1)))
            throw new IOException("Instagram did not confirm the saved browser session.");
        account.EngineStatus = "Member session";
    }

    private async Task<(Uri Address, string Html)> ReadInstagram(Uri source, string cookie, CancellationToken token)
    {
        using var response = await GetFollowing(source, token, (request, address) =>
        {
            if (!IsPublishedFileDelivery(address) || !IsHost(address, Instagram))
                throw new InvalidDataException("Instagram redirected outside its website.");
            if (cookie != null && address.Host == InstagramHome.Host) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        });
        if (!response.IsSuccessStatusCode) return default;
        var page = response.RequestMessage.RequestUri;
        if (page.AbsolutePath.StartsWith("/accounts/login", StringComparison.OrdinalIgnoreCase)) return default;
        return (page, await ReadText(response.Content, token));
    }

    private static InstagramAsset[] ReadInstagramAssets(Uri page, string html)
    {
        string shortcode = page.AbsolutePath.TrimEnd('/').Split('/').Last();
        var output = new List<InstagramAsset>();
        foreach (Match script in InstagramJson.Matches(html))
        {
            object root;
            try { root = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                    .DeserializeObject(script.Groups["value"].Value); }
            catch (ArgumentException) { continue; }
            catch (InvalidOperationException) { continue; }
            var media = IJsonObjects(root).FirstOrDefault(item =>
                (Get(item, "shortcode") == shortcode || Get(item, "code") == shortcode || Get(item, "pk") == shortcode) &&
                (item.ContainsKey("display_url") || item.ContainsKey("image_versions2") || item.ContainsKey("video_url") ||
                 item.ContainsKey("edge_sidecar_to_children") || item.ContainsKey("carousel_media")));
            if (media != null)
            {
                var children = ArdObjects(Map(media, "edge_sidecar_to_children"), "edges").Select(item => Map(item, "node"))
                    .Concat(ArdObjects(media, "carousel_media")).Where(item => item != null).ToArray();
                if (children.Length == 0) children = new[] { media };
                foreach (var child in children)
                {
                    var candidates = ArdObjects(child, "video_versions").OrderByDescending(item => Number(item, "width") ?? 0);
                    var image = ArdObjects(Map(child, "image_versions2"), "candidates").OrderByDescending(item => Number(item, "width") ?? 0);
                    var address = ReadMediaLink(page, Get(child, "video_url") ?? Get(candidates.FirstOrDefault(), "url") ??
                        Get(child, "display_url") ?? Get(image.FirstOrDefault(), "url"));
                    if (!IsInstagramAsset(address)) continue;
                    string key = Get(child, "id") ?? Get(child, "pk");
                    if (!InstagramAssetKey.IsMatch(key ?? "")) key = (output.Count + 1).ToString();
                    if (output.All(item => item.Key != key)) output.Add(new InstagramAsset(key, address));
                }
                if (output.Count > 0) return output.ToArray();
            }
        }
        var previews = new List<(Uri Address, bool Video)>();
        foreach (Match tag in PostMediaTags.Matches(html))
        {
            if (!tag.Groups["tag"].Value.Equals("meta", StringComparison.OrdinalIgnoreCase)) continue;
            string attrs = tag.Groups["attributes"].Value;
            string property = ReadHtmlAttribute(attrs, "property");
            if (property is not ("og:video" or "og:video:secure_url" or "og:image" or "og:image:secure_url")) continue;
            var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "content"));
            if (IsInstagramAsset(address)) previews.Add((address, property.StartsWith("og:video", StringComparison.Ordinal)));
        }
        var preview = previews.OrderByDescending(item => item.Video).FirstOrDefault().Address;
        return preview == null ? Array.Empty<InstagramAsset>() : new[] { new InstagramAsset("1", preview) };
    }

    private async Task<IReadOnlyList<Package>> DiscoverInstagram(Uri source, string destination, SavedAccount account, bool expand,
        CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Instagram) || account != null && account.Provider != Instagram) return null;
        bool single = InstagramPost.IsMatch(source.AbsolutePath);
        if (!single && (!expand || !InstagramProfile.IsMatch(source.AbsolutePath))) return null;
        var start = new Uri(InstagramHome, source.AbsolutePath);
        string cookie = InstagramCookies(account);
        var (page, html) = await ReadInstagram(start, cookie, token);
        if (html == null) return null;
        var packages = new List<Package>();
        if (single)
        {
            if (IsSameInstagramPost(start, page)) AddPage(page, html);
            return packages;
        }

        var destinations = new HashSet<Uri>();
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            var link = ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (IsPostVideoAddress(link, Instagram) && InstagramPost.IsMatch(link.AbsolutePath))
                destinations.Add(new Uri(InstagramHome, link.AbsolutePath));
        }
        foreach (Match script in InstagramJson.Matches(html))
        {
            Dictionary<string, object> json;
            try { json = Parse(script.Groups["value"].Value); }
            catch (ArgumentException) { continue; }
            catch (InvalidOperationException) { continue; }
            foreach (var post in IJsonObjects(json))
            {
                string code = Get(post, "shortcode") ?? Get(post, "code");
                if (code != null && InstagramAssetKey.IsMatch(code) &&
                    (post.ContainsKey("display_url") || post.ContainsKey("image_versions2") || post.ContainsKey("video_url")))
                    destinations.Add(new Uri(InstagramHome, "p/" + code + "/"));
            }
        }
        foreach (var item in destinations.Take(200))
        {
            var (address, content) = await ReadInstagram(item, cookie, token);
            if (content != null) AddPage(address, content);
        }
        return packages;

        void AddPage(Uri address, string content)
        {
            if (!InstagramPost.IsMatch(address.AbsolutePath)) return;
            var media = ReadInstagramAssets(address, content);
            if (media.Length == 0) return;
            string title = FileNames.Safe(EGalleryTitle(address, content));
            var package = new Package { Source = address, Destination = destination, Name = title, Account = account };
            for (int index = 0; index < media.Length; index++)
            {
                var item = media[index];
                string name = title + (media.Length > 1 ? " " + (index + 1).ToString("D2") : "") + FileNames.Extension(item.Address.AbsolutePath);
                var link = new UriBuilder(address) { Fragment = "media=" + Uri.EscapeDataString(item.Key) }.Uri;
                AddEGalleryFile(package, link, name);
                var file = package.Files.Last();
                file.FFilePage = new PublishedFilePage(Instagram, link, account?.Name, null);
                file.RequiresAccount = account != null;
            }
            packages.Add(package);
        }
    }

    private static bool IsSameInstagramPost(Uri original, Uri selected)
    {
        if (!IsPostVideoAddress(selected, Instagram) || !InstagramPost.IsMatch(selected.AbsolutePath)) return false;
        string first = original.AbsolutePath.TrimEnd('/');
        string second = selected.AbsolutePath.TrimEnd('/');
        if (first.StartsWith("/stories/", StringComparison.OrdinalIgnoreCase) ||
            second.StartsWith("/stories/", StringComparison.OrdinalIgnoreCase)) return first == second;
        return first.Split('/').Last() == second.Split('/').Last();
    }

    private async Task<DownloadFile> ResolveQueuedInstagram(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        var pages = ReadQueuedStreamPages(saved, source, page => IsPostVideoAddress(page, Instagram) &&
            InstagramPost.IsMatch(page.AbsolutePath)).Prepend(saved.FFilePage?.Page)
            .Where(page => IsPostVideoAddress(page, Instagram) && InstagramPost.IsMatch(page.AbsolutePath)).ToArray();
        if (pages.Length == 0 || pages.Any(page => !IsSameInstagramPost(pages[0], page)) ||
            saved.FileAccount?.Matches(account) == false) return null;
        var selections = pages.Select(page => (Page: page, Key: HttpUtility.ParseQueryString(page.Fragment.TrimStart('#'))["media"]))
            .Where(item => InstagramAssetKey.IsMatch(item.Key ?? ""))
            .GroupBy(item => item.Key, StringComparer.Ordinal).Take(2).ToArray();
        if (selections.Length > 1) return null;
        return await ResolveQueuedPublishedFile(saved, selections.Length == 1 ? selections[0].First().Page : pages[0],
            destination, account, token);
    }

    private async Task<Uri> ResolveInstagram(Uri source, SavedAccount account, CancellationToken token)
    {
        if (!InstagramPost.IsMatch(source.AbsolutePath)) return null;
        string key = HttpUtility.ParseQueryString(source.Fragment.TrimStart('#'))["media"];
        var (page, html) = await ReadInstagram(new Uri(InstagramHome, source.AbsolutePath), InstagramCookies(account), token);
        return html == null || !IsSameInstagramPost(source, page) ? null :
            ReadInstagramAssets(page, html).FirstOrDefault(item => item.Key == key)?.Address;
    }
}
