using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Tumblr = "tumblr.com";
    private static readonly Uri TumblrWeb = new("https://www.tumblr.com/");
    private static readonly Uri TumblrApi = new("https://api.tumblr.com/");
    private static readonly Regex TumblrBlog = new(@"\A[a-z0-9][a-z0-9-]{0,63}\z", RegexOptions.IgnoreCase);
    private static readonly Regex TumblrPostPath = Route(@"/(?:post|image)/(?<id>[0-9]{1,20})(?:/[^/]+)?");
    private static readonly Regex TumblrModernPath = Route(@"/(?:blog/view/)?(?<blog>[a-z0-9][a-z0-9-]{0,63})(?:/(?<id>[0-9]{1,20})(?:/[^/]+)?)?");
    private static readonly Regex TumblrBlogPage = Route(@"/(?:page/[0-9]+)?");
    private static readonly Regex TumblrAssetHost = new(@"\A(?:[a-z0-9]+\.media|vt|vtt|va|at)\.tumblr\.com\z", RegexOptions.IgnoreCase);
    private static readonly Regex TumblrSignedIn = new("""
        \bhref\s*=\s*["'][^"']*/logout(?:[?/"']|$)|["'](?:isLoggedIn|is_logged_in)["']\s*:\s*true\b
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly HashSet<string> TumblrReserved = new(StringComparer.OrdinalIgnoreCase)
        { "www", "api", "assets", "embed", "platform", "dashboard", "explore", "login", "register", "settings", "search", "likes", "help", "staff-picks" };

    private static bool IsTumblrAsset(Uri address) =>
        IsPostVideoAddress(address, Tumblr) && IsPublishedFileDelivery(address) &&
        TumblrAssetHost.IsMatch(address.Host) && address.Segments.Length > 1;

    private static (string Blog, string Post, bool Likes) ReadTumblrRoute(Uri address)
    {
        if (!IsPostVideoAddress(address, Tumblr)) return default;
        if (address.Host is Tumblr or "www.tumblr.com")
        {
            if (address.AbsolutePath.TrimEnd('/').Equals("/likes", StringComparison.OrdinalIgnoreCase))
                return (null, null, true);
            var modern = TumblrModernPath.Match(address.AbsolutePath);
            string name = modern.Groups["blog"].Value;
            return modern.Success && !TumblrReserved.Contains(name) ? (name, modern.Groups["id"].Value, false) : default;
        }

        string blog = address.Host.Substring(0, address.Host.Length - Tumblr.Length - 1);
        if (!TumblrBlog.IsMatch(blog) || TumblrReserved.Contains(blog)) return default;
        var post = TumblrPostPath.Match(address.AbsolutePath);
        if (post.Success) return (blog, post.Groups["id"].Value, false);
        return TumblrBlogPage.IsMatch(address.AbsolutePath) ? (blog, "", false) : default;
    }

    private static string TumblrAccessToken(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: Tumblr }) return null;
        string secret = account.Secret().Trim();
        if (!secret.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        string value = secret.Substring(7).Trim();
        return Regex.IsMatch(value, @"\A[a-zA-Z0-9_.~+/\-=]{12,4096}\z") ? value : null;
    }

    private async Task<Dictionary<string, object>> ReadTumblrApi(Uri address, string access, CancellationToken token)
    {
        if (!IsTakefileOrigin(TumblrApi, address)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        return Map(Parse(await ReadText(response.Content, token)), "response");
    }

    private async Task CheckTumblr(SavedAccount account, CancellationToken token)
    {
        if (TumblrAccessToken(account) is { } access)
        {
            var result = await ReadTumblrApi(new Uri(TumblrApi, "v2/user/info"), access, token);
            if (string.IsNullOrWhiteSpace(Get(Map(result, "user"), "name")))
                throw new IOException("Tumblr did not accept the authorized access token.");
        }
        else
        {
            var cookies = SCookies(account, TumblrWeb, Tumblr);
            if (cookies.Count == 0) throw new IOException("Enter a saved Tumblr browser session or an authorized Bearer access token.");
            var (page, html) = await ReadScopedMemberPage(TumblrWeb, new Uri(TumblrWeb, "dashboard"), cookies, token, siteName: "Tumblr");
            if (page.AbsolutePath.TrimEnd('/') != "/dashboard" || !TumblrSignedIn.IsMatch(html))
                throw new IOException("Tumblr did not confirm the saved browser session.");
        }
        account.EngineStatus = "Signed in";
    }

    private static IEnumerable<Uri> TumblrPostMedia(Dictionary<string, object> post)
    {
        foreach (var item in ArdObjects(post, "content").Concat(ArdObjects(post, "trail").SelectMany(part => ArdObjects(part, "content"))))
        {
            if (Get(item, "type") is not ("image" or "video" or "audio")) continue;
            var representations = ArdObjects(item, "media").AsEnumerable();
            if (Map(item, "media") is { } media) representations = representations.Append(media);
            var best = representations.OrderByDescending(file => Number(file, "width") ?? 0)
                .Select(file => ReadMediaLink(TumblrWeb, Get(file, "url"))).FirstOrDefault(IsTumblrAsset);
            if (best == null)
                best = ReadMediaLink(TumblrWeb, Get(item, "url"));
            if (IsTumblrAsset(best)) yield return best;
        }
        foreach (var photo in ArdObjects(post, "photos"))
        {
            var asset = ReadMediaLink(TumblrWeb, Get(Map(photo, "original_size"), "url"));
            if (IsTumblrAsset(asset)) yield return asset;
        }
        foreach (var field in new[] { "video_url", "audio_url" })
        {
            var asset = ReadMediaLink(TumblrWeb, Get(post, field));
            if (IsTumblrAsset(asset)) yield return asset;
        }
    }

    private static void AddTumblrAssets(Package package, IEnumerable<Uri> assets, HashSet<Uri> seen)
    {
        foreach (var asset in assets.Where(IsTumblrAsset))
        {
            if (!seen.Add(asset)) continue;
            AddEGalleryFile(package, asset);
            package.Files[package.Files.Count - 1].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        }
    }

    private async Task<Package> DiscoverTumblr(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (account != null && account.Provider != Tumblr || !IsPostVideoAddress(source, Tumblr)) return null;
        var package = new Package { Source = source, Destination = destination };
        var files = new HashSet<Uri>();
        if (IsTumblrAsset(JPublicAddress(source)))
        {
            AddTumblrAssets(package, new[] { JPublicAddress(source) }, files);
            package.Name = package.Files[0].Name;
            return package;
        }

        var (blog, post, likes) = ReadTumblrRoute(source);
        if (blog == null && !likes || !expand && string.IsNullOrEmpty(post)) return null;
        package.Name = blog ?? "Tumblr likes";
        string access = TumblrAccessToken(account);
        if (access != null)
        {
            string route = likes ? "v2/user/likes" : "v2/blog/" + blog + ".tumblr.com/posts";
            string query = "?npf=true&limit=20" + (string.IsNullOrEmpty(post) ? "" : "&id=" + post);
            var address = new Uri(TumblrApi, route + query);
            var visited = new HashSet<Uri>();
            while (address != null && visited.Count < 1000 && visited.Add(address))
            {
                var result = await ReadTumblrApi(address, access, token);
                if (result == null) break;
                foreach (var item in ArdObjects(result, likes ? "liked_posts" : "posts"))
                {
                    if (!string.IsNullOrEmpty(post) && Get(item, "id_string") != post && Get(item, "id") != post) continue;
                    AddTumblrAssets(package, TumblrPostMedia(item), files);
                }
                if (!string.IsNullOrEmpty(post)) break;
                string next = Get(Map(Map(result, "_links"), "next"), "href");
                address = !string.IsNullOrWhiteSpace(next) && Uri.TryCreate(TumblrApi, next, out var candidate) &&
                    IsTakefileOrigin(TumblrApi, candidate) && candidate.AbsolutePath == "/" + route ? candidate : null;
            }
            if (package.Files.Count > 0) return package;
        }
        if (likes) return null;

        var cookies = SCookies(account, TumblrWeb, Tumblr);
        var pageAddress = cookies.Count > 0 && !string.IsNullOrEmpty(post)
            ? new Uri(TumblrWeb, blog + "/" + post) : JPublicAddress(source);
        var pages = new HashSet<Uri>();
        while (pageAddress != null && pages.Count < 1000 && pages.Add(pageAddress))
        {
            var (page, html) = cookies.Count > 0 && pageAddress.Host == TumblrWeb.Host
                ? await ReadScopedMemberPage(TumblrWeb, pageAddress, cookies, token, siteName: "Tumblr")
                : await ReadPublicVideoPost(pageAddress, Tumblr, token);
            if (html == null || ShareChallenge.IsMatch(html) ||
                !string.Equals(ReadTumblrRoute(page).Blog, blog, StringComparison.OrdinalIgnoreCase)) break;
            if (pages.Count == 1) package.Name = EGalleryTitle(page, html);
            AddTumblrAssets(package, SMediaCandidates(page, html, true, true).Select(item => item.Address), files);
            var links = SPageLinks(page, html).ToList();
            AddTumblrAssets(package, links, files);
            if (!string.IsNullOrEmpty(post)) break;
            pageAddress = links.FirstOrDefault(link => link.Host == page.Host && link.AbsolutePath.StartsWith("/page/", StringComparison.Ordinal) &&
                TumblrBlogPage.IsMatch(link.AbsolutePath) && !pages.Contains(link));
            if (pageAddress != null) pageAddress = JPublicAddress(pageAddress);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenTumblrAsset(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await GetFollowing(file.Url, token, (request, target) =>
        {
            if (!IsTumblrAsset(target)) throw new InvalidDataException("Tumblr redirected outside its media service.");
            request.Headers.Referrer = file.Url;
            request.Headers.Accept.ParseAdd("image/avif,image/webp,image/*,*/*;q=0.8");
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            response.Dispose();
            throw new IOException("Tumblr returned a page instead of the requested media.");
        }
        return response;
    }

    private static DownloadFile ResolveQueuedTumblr(DownloadFile file)
    {
        var address = JPublicAddress(file.Url);
        if (!IsTumblrAsset(address) || string.IsNullOrWhiteSpace(file.Name)) return null;
        return new DownloadFile
        {
            Url = address, Name = file.Name, Category = file.Category, Size = file.Size,
            Checksum = QueuedChecksum(file, ReadQueuedProperties(file)),
            HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1)
        };
    }
}
