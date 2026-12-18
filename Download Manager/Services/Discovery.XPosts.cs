using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string XPosts = "x.com";
    private static readonly Uri XApi = new("https://api.x.com/");
    private static readonly Uri XWeb = new("https://x.com/");
    private const string XFields = "expansions=attachments.media_keys&media.fields=media_key,type,url,variants";
    private static readonly Regex XPostPath = Route(@"/(?:(?:i/web|[a-z0-9_]+)/(?:status|statuses)|i/broadcasts)/(?<value>[0-9]{1,20})(?:/(?:video|photo)/[0-9]+)?");
    private static readonly Regex XTimelinePath = Route(@"/(?<user>[a-z0-9_]{1,15})(?:/(?<kind>media|likes))?");
    private static readonly Regex XVideoEmbedPath = Route(@"/i/videos/(?<value>[0-9]{1,20})");
    private static readonly Regex XAccountId = new(@"\A[0-9]{1,20}\z");
    private static readonly Regex XBrowserSignedIn = new("""(?:data-testid\s*=\s*["'](?:SideNav_AccountSwitcher_Button|AppTabBar_Profile_Link)["']|["']isLoggedIn["']\s*:\s*true\b|href\s*=\s*["']/logout["'])""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly HashSet<string> XReservedPaths = new(StringComparer.OrdinalIgnoreCase)
        { "i", "home", "explore", "settings", "login", "search", "signup", "messages", "notifications", "compose" };

    internal static bool IsXPostSource(Uri source) =>
        IsPostVideoAddress(source, XPosts) || IsPostVideoAddress(source, "twitter.com");

    private static bool IsXMedia(Uri address) => IsPublishedFileDelivery(address) &&
        (address.Host == "pbs.twimg.com" && address.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal) ||
            address.Host == "video.twimg.com");

    private async Task<DownloadFile> ResolveQueuedXPost(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.FileAccount?.Matches(account) == false) return null;
        var properties = ReadQueuedProperties(saved);
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var retained = ReadRetainedLegacyHls(saved);
        bool isMedia = IsXMedia(saved.Url) || retained.Length == 1 && IsXMedia(retained[0].Playlist);
        if (IsPostVideoAddress(source, "t.co"))
        {
            if (!isMedia)
                return account == null ? await ResolveQueuedShortFile(saved, source, destination, token) : null;
            source = await ResolveShortLinks(source, token);
        }
        bool IsPost(Uri address) => IsXPostSource(address) &&
            (XPostPath.IsMatch(address.AbsolutePath) || XVideoEmbedPath.IsMatch(address.AbsolutePath));
        string PostId(Uri address)
        {
            string id = FilePageValue(XPostPath, address.AbsolutePath);
            return id.Length > 0 ? id : FilePageValue(XVideoEmbedPath, address.AbsolutePath);
        }
        var posts = ReadQueuedStreamPages(saved, source, IsPost).Concat(ReadQueuedDescriptorPages(saved, IsPost))
            .Select(PostId).Concat(new[] { Get(properties, "tweetid"), Get(descriptor, "tweetid") }
                .Where(value => XAccountId.IsMatch(value ?? ""))).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (posts.Length > 1) return null;
        if ((Get(properties, "type") ?? Get(descriptor, "type")) == "text" &&
            FileNames.Extension(saved.Name).Equals(".txt", StringComparison.OrdinalIgnoreCase))
        {
            if (posts.Length != 1 || (Get(properties, "tweet_text") ?? Get(descriptor, "tweet_text")) is not { Length: > 0 } body)
                return null;
            var page = new Uri(XWeb, "i/web/status/" + posts[0]);
            var current = CreateXPostText(page, saved.Name, body);
            current.RelativeFolder = saved.RelativeFolder;
            return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        }
        if (!isMedia) return null;
        if (posts.Length == 1)
        {
            var page = new Uri(XWeb, "i/web/status/" + posts[0]);
            var packages = await DiscoverXPosts(page, destination, account, false, token);
            if (saved.Hls == null && retained.Length > 0)
            {
                var candidates = new Package();
                foreach (var package in packages ?? Array.Empty<Package>()) candidates.Files.AddRange(package.Files);
                TryRestoreRetainedHls(saved, candidates, out var stream);
                return stream;
            }
            return await MatchQueuedSCollection(saved, page, packages, probeDirect: true, token);
        }
        if (saved.HasSegmentedMedia || retained.Length > 0) return null;
        var direct = new Package { Source = XWeb, Destination = destination };
        AddEGalleryFile(direct, saved.Url, XMediaFileName(saved.Url));
        return await MatchQueuedPublishedMedia(saved, direct, IsXMedia, token, requireName: true);
    }

    private static string XMediaFileName(Uri media)
    {
        string name = Uri.UnescapeDataString(media.Segments.Last());
        if (FileNames.Extension(name).Length == 0 && media.Host == "pbs.twimg.com")
        {
            string format = HttpUtility.ParseQueryString(media.Query)["format"];
            if (format is "jpg" or "jpeg" or "png" or "gif" or "webp") name += "." + format;
        }
        return name;
    }

    private static DownloadFile CreateXPostText(Uri page, string name, string body)
    {
        var address = new UriBuilder(page) { Fragment = "x-post-text" }.Uri;
        var package = new Package();
        AddEGalleryFile(package, address, name, Encoding.UTF8.GetByteCount(body));
        var file = package.Files[0];
        file.FFilePage = new PublishedFilePage(XPosts, address, null, SavedAccount.ProtectValue(body));
        file.HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
        return file;
    }

    private static HttpResponseMessage OpenXPostText(DownloadFile file)
    {
        string body = SavedAccount.ReadProtectedValue(file.FFilePage?.ProtectedPassword);
        if (body.Length == 0) throw new IOException("The saved X post has no text to download.");
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, file.Url),
            Content = new StringContent(body, Encoding.UTF8, "text/plain")
        };
    }

    private static string XToken(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: XPosts }) return null;
        string value = account.Secret().Trim();
        if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) value = value.Substring(7).Trim();
        if (!Regex.IsMatch(value, @"\A[a-zA-Z0-9_.%~+/\-=]{12,4096}\z"))
            throw new IOException("Enter an authorized X API bearer token.");
        return value;
    }

    private static string XBrowserCookie(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: XPosts }) return null;
        string value = account.Secret()?.Trim();
        if (value?.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) == true) value = value.Substring(7).Trim();
        string cookie = ReadSiteCookieHeader(value, XPosts, XWeb.Host);
        return cookie?.Split(';').Select(pair => pair.Trim())
            .Any(pair => pair.StartsWith("auth_token=", StringComparison.Ordinal) && pair.Length > "auth_token=".Length) == true ? cookie : null;
    }

    private async Task<(Uri Page, string Html)> ReadXPostPage(Uri page, string cookie, CancellationToken token)
    {
        if (cookie == null) return await ReadPublicVideoPost(page, XPosts, token);
        using var response = await GetFollowing(page, token, (request, target) =>
        {
            if (!IsTakefileOrigin(XWeb, target)) throw new InvalidDataException("X redirected outside the signed-in website.");
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        });
        return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"
            ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
    }

    private async Task<Dictionary<string, object>> ReadXApi(string route, string access, CancellationToken token)
    {
        var address = new Uri(XApi, route);
        if (!IsTakefileOrigin(XApi, address)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        return ReadProviderJsonObject(await ReadText(response.Content, token));
    }

    private async Task CheckXAccount(SavedAccount account, CancellationToken token)
    {
        if (XBrowserCookie(account) is { } cookie)
        {
            var (page, html) = await ReadXPostPage(new Uri(XWeb, "home"), cookie, token);
            if (html == null || page.AbsolutePath.TrimEnd('/') != "/home" || ShareChallenge.IsMatch(html) || !XBrowserSignedIn.IsMatch(html))
                throw new IOException("X did not confirm the saved browser session.");
            account.EngineStatus = "Browser session";
            return;
        }
        string access = XToken(account);
        var result = access == null ? null : await ReadXApi("2/users/by/username/X", access, token);
        if (!XAccountId.IsMatch(Get(Map(result, "data"), "id") ?? ""))
            throw new IOException("X did not accept the token for user lookup.");
        account.EngineStatus = "API access verified";
    }

    private static IEnumerable<Uri> XMediaFromApi(Dictionary<string, object> response, Dictionary<string, object> post)
    {
        if (Map(post, "attachments") is not { } attachments || !attachments.TryGetValue("media_keys", out var keys) ||
            keys is not System.Collections.IList list) yield break;
        var expected = new HashSet<string>(list.OfType<string>(), StringComparer.Ordinal);
        foreach (var media in ArdObjects(Map(response, "includes"), "media").Where(row => expected.Contains(Get(row, "media_key"))))
        {
            var address = ReadMediaLink(XWeb, Get(media, "url"));
            if (Get(media, "type") is "video" or "animated_gif")
            {
                var formats = ArdObjects(media, "variants")
                    .Select(format => (Address: ReadMediaLink(XWeb, Get(format, "url")), Bitrate: Number(format, "bit_rate") ?? 0))
                    .Where(format => IsXMedia(format.Address)).OrderByDescending(format => format.Bitrate).ToList();
                address = formats.Select(format => format.Address).FirstOrDefault(uri => !IsPlaylist(uri)) ??
                    formats.Select(format => format.Address).FirstOrDefault();
            }
            if (IsXMedia(address)) yield return address;
        }
    }

    private async Task AddXMedia(List<Package> packages, Uri page, string title, IEnumerable<Uri> addresses,
        string destination, CancellationToken token)
    {
        var picked = addresses.Where(IsXMedia).Distinct().ToList();
        if (picked.Count == 0) return;
        var package = new Package { Source = page, Destination = destination, Name = title };
        foreach (var media in picked)
        {
            if (IsPlaylist(media))
            {
                if (await DiscoverHlsPackage(media, media, title, destination, token, page) is { } stream) packages.Add(stream);
                continue;
            }
            AddEGalleryFile(package, media, XMediaFileName(media));
        }
        if (package.Files.Count > 0) packages.Add(package);
    }

    private async Task<IReadOnlyList<Package>> DiscoverXPosts(Uri source, string destination, SavedAccount account, bool expand,
        CancellationToken token)
    {
        if (!IsXPostSource(source) || account != null && account.Provider != XPosts) return null;
        string id = FilePageValue(XPostPath, source.AbsolutePath);
        if (id.Length == 0) id = FilePageValue(XVideoEmbedPath, source.AbsolutePath);
        var profile = XTimelinePath.Match(source.AbsolutePath);
        string user = profile.Groups["user"].Value;
        if (id.Length == 0 && (!expand || !profile.Success || XReservedPaths.Contains(user))) return null;
        string cookie = XBrowserCookie(account);
        string access = cookie == null ? XToken(account) : null;
        var packages = new List<Package>();

        if (id.Length > 0)
        {
            var page = new Uri(XWeb, "i/web/status/" + id);
            if (access != null)
            {
                var result = await ReadXApi("2/tweets/" + id + "?" + XFields, access, token);
                var post = Map(result, "data");
                if (Get(post, "id") == id)
                    await AddXMedia(packages, page, "X post " + id, XMediaFromApi(result, post), destination, token);
                if (packages.Count > 0) return packages;
            }

            var (publication, html) = await ReadXPostPage(page, cookie, token);
            if (html == null || ShareChallenge.IsMatch(html) || FilePageValue(XPostPath, publication.AbsolutePath) != id) return null;
            var media = SMediaCandidates(publication, html, true, false).Select(item => item.Address)
                .Concat(SMediaTag.Matches(html).Cast<Match>().Where(tag =>
                    tag.Groups["kind"].Value.Equals("meta", StringComparison.OrdinalIgnoreCase) &&
                    ReadHtmlAttribute(tag.Groups["value"].Value, "property") == "og:image")
                    .Select(tag => ReadMediaLink(publication, ReadHtmlAttribute(tag.Groups["value"].Value, "content"))));
            await AddXMedia(packages, page, EGalleryTitle(publication, html), media, destination, token);
            return packages.Count > 0 ? packages : null;
        }

        if (cookie != null)
        {
            var path = "/" + user + (profile.Groups["kind"].Success ? "/" + profile.Groups["kind"].Value : "");
            var next = new Uri(XWeb, path);
            var pages = new HashSet<Uri>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            bool likes = profile.Groups["kind"].Value.Equals("likes", StringComparison.OrdinalIgnoreCase);
            while (next != null && pages.Count < 20 && pages.Add(next) && ids.Count < 300)
            {
                var (publication, html) = await ReadXPostPage(next, cookie, token);
                if (html == null || ShareChallenge.IsMatch(html) || !string.Equals(publication.AbsolutePath.TrimEnd('/'), path, StringComparison.OrdinalIgnoreCase)) break;
                foreach (var link in SPageLinks(publication, html).Where(link => IsTakefileOrigin(XWeb, link) && XPostPath.IsMatch(link.AbsolutePath) &&
                    (likes || link.AbsolutePath.StartsWith("/" + user + "/", StringComparison.OrdinalIgnoreCase))))
                {
                    if (ids.Count >= 300) break;
                    if (!ids.Add(FilePageValue(XPostPath, link.AbsolutePath))) continue;
                    var posts = await DiscoverXPosts(link, destination, account, false, token);
                    if (posts != null) packages.AddRange(posts);
                }
                next = ThingLinks.Matches(html).Cast<Match>().Where(tag => ReadHtmlAttribute(tag.Groups["attrs"].Value, "rel") == "next")
                    .Select(tag => ReadMediaLink(publication, ReadHtmlAttribute(tag.Groups["attrs"].Value, "href")))
                    .FirstOrDefault(link => IsTakefileOrigin(XWeb, link) && string.Equals(link.AbsolutePath.TrimEnd('/'), path, StringComparison.OrdinalIgnoreCase) &&
                        link.Query.Length > 0 && !pages.Contains(link));
            }
            return packages.Count > 0 ? packages : null;
        }
        if (access == null) return null;
        var lookup = await ReadXApi("2/users/by/username/" + Uri.EscapeDataString(user), access, token);
        string uid = Get(Map(lookup, "data"), "id") ?? "";
        if (!XAccountId.IsMatch(uid)) return null;
        string kind = profile.Groups["kind"].Value;
        string route = "2/users/" + uid + (kind.Equals("likes", StringComparison.OrdinalIgnoreCase) ? "/liked_tweets" : "/tweets");
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var postIds = new HashSet<string>(StringComparer.Ordinal);
        string cursor = "";
        while (cursors.Add(cursor))
        {
            var data = await ReadXApi(route + "?max_results=100&" + XFields +
                (cursor.Length == 0 ? "" : "&pagination_token=" + Uri.EscapeDataString(cursor)), access, token);
            foreach (var item in ArdObjects(data, "data"))
            {
                string postId = Get(item, "id") ?? "";
                if (!XAccountId.IsMatch(postId) || !postIds.Add(postId)) continue;
                await AddXMedia(packages, new Uri(XWeb, "i/web/status/" + postId), user + " - " + postId,
                    XMediaFromApi(data, item), destination, token);
            }
            cursor = Get(Map(data, "meta"), "next_token") ?? "";
            if (cursor.Length == 0) break;
        }
        return packages.Count > 0 ? packages : null;
    }
}
