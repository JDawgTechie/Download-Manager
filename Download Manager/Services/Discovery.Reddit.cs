using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Reddit = "reddit.com";
    private static readonly Uri RedditWeb = new("https://www.reddit.com/");
    private static readonly Uri RedditOAuth = new("https://oauth.reddit.com/");
    private static readonly Regex RedditPost = Route(
        @"/(?:(?:r|user|u)/[a-z0-9_.-]+/)?(?:comments|gallery)/(?<value>[a-z0-9]+)(?:/[a-z0-9_-]+)?");
    private static readonly Regex RedditListing = Route(
        @"/(?:r/[a-z0-9_]+(?:/(?:best|hot|new|top|rising))?|(?:user|u)/[a-z0-9_-]+(?:/(?:saved|submitted))?)");
    private static readonly Regex RedditListingCursor = new(@"\At3_[a-z0-9]+\z", RegexOptions.IgnoreCase);
    private static readonly Regex RedditMediaEmbed = Route(@"/mediaembed/(?<value>[a-z0-9]+)");
    private static readonly Regex RedditMediaId = Route(@"/(?<value>[a-z0-9]+)");
    private static readonly Regex RedditEmbedMedia = new(
        """\bdata-(?:hls-url|seek-preview-url)\s*=\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsRedditSource(Uri source) => IsPostVideoAddress(source, Reddit) &&
        (RedditPost.IsMatch(source.AbsolutePath) || RedditListing.IsMatch(source.AbsolutePath));

    private static string RedditAccess(SavedAccount account)
    {
        string secret = account is { Enabled: true, Provider: Reddit } ? account.Secret()?.Trim() : null;
        if (secret?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true) secret = secret.Substring(7).Trim();
        if (secret?.StartsWith("{", StringComparison.Ordinal) == true) secret = Get(ReadProviderJsonObject(secret), "access_token");
        if (!ValidPortalToken(secret)) throw new IOException("Enter a Reddit OAuth access token.");
        return secret;
    }

    private static string RedditSessionCookie(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: Reddit }) return null;
        string raw = account.Secret()?.Trim();
        if (raw?.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) == true) raw = raw.Substring(7).Trim();
        string header = ReadSiteCookieHeader(raw, Reddit, RedditWeb.Host);
        if (header == null) return null;
        var credentials = header.Split(';').Select(value => value.Trim()).Where(value =>
            value.StartsWith("reddit_session=", StringComparison.Ordinal) && value.Length > "reddit_session=".Length ||
            value.StartsWith("token_v2=", StringComparison.Ordinal) && value.Length > "token_v2=".Length).ToArray();
        return credentials.Length == 0 ? null : string.Join("; ", credentials);
    }

    private async Task<object> ReadReddit(string path, SavedAccount account, CancellationToken token)
    {
        string cookie = RedditSessionCookie(account);
        var origin = account == null || cookie != null ? RedditWeb : RedditOAuth;
        if (cookie != null)
        {
            int queryIndex = path.IndexOf('?');
            string route = queryIndex >= 0 ? path.Substring(0, queryIndex) : path;
            string query = queryIndex >= 0 ? path.Substring(queryIndex) : "";
            route = route == "/api/v1/me" ? "/api/me.json" :
                route.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? route : route.TrimEnd('/') + ".json";
            path = route + query;
        }
        var address = new Uri(origin, path);
        if (!IsTakefileOrigin(origin, address)) throw new InvalidDataException("Reddit returned an invalid account address.");
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd("DownloadManager/1.0");
        if (cookie != null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        else if (account != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", RedditAccess(account));
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (account != null && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new IOException(cookie == null ? "Reddit did not authorize this request with the saved OAuth token." :
                    "Reddit did not authorize this request with the saved browser session.");
            throw new IOException($"Reddit returned HTTP {(int)response.StatusCode}.");
        }
        try { return new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 }.DeserializeObject(await ReadText(response.Content, token)); }
        catch (ArgumentException) { throw new IOException("Reddit did not return a valid listing."); }
    }

    private async Task CheckRedditAccount(SavedAccount account, CancellationToken token)
    {
        var profile = await ReadReddit("/api/v1/me", account, token) as Dictionary<string, object>;
        if (string.IsNullOrWhiteSpace(Get(Map(profile, "data") ?? profile, "name")))
            throw new IOException("Reddit did not accept the saved account authorization.");
        account.EngineStatus = "Signed in";
    }

    private static Dictionary<string, object> RedditListingData(object body)
    {
        var list = body is IList entries && entries.Count > 0 ? entries[0] : body;
        return Map(list as Dictionary<string, object>, "data");
    }

    private static IEnumerable<Dictionary<string, object>> RedditPosts(Dictionary<string, object> data) =>
        data == null ? Enumerable.Empty<Dictionary<string, object>>() :
            AlfafileRows(data, "children").Where(child => Get(child, "kind") == "t3").Select(child => Map(child, "data")).Where(child => child != null);

    private async Task<IReadOnlyList<Package>> DiscoverReddit(Uri source, string destination, SavedAccount account, bool expand,
        CancellationToken token)
    {
        if (account != null && account.Provider != Reddit) return null;
        if (IsPostVideoAddress(source, "reddxxx.com"))
            source = new Uri(RedditWeb, source.PathAndQuery);
        if (IsPostVideoAddress(source, "redditmedia.com") && RedditMediaEmbed.IsMatch(source.AbsolutePath))
        {
            var (frame, html) = await ReadPublicVideoPost(new Uri("https://www.redditmedia.com" + source.PathAndQuery), "redditmedia.com", token);
            if (html == null) return null;
            var direct = RedditEmbedMedia.Matches(html).Cast<Match>().Select(match => ReadMediaLink(frame, match.Groups["value"].Value))
                .FirstOrDefault(address => IsPostVideoAddress(address, "v.redd.it") && IsPlaylist(address));
            if (direct != null)
            {
                var hosted = await DiscoverHlsPackage(source, direct, "Reddit video", destination, token, frame);
                return hosted == null ? null : new[] { hosted };
            }
            var targets = PPostEmbed.Matches(html).Cast<Match>().Select(tag =>
                ReadMediaLink(frame, ReadHtmlAttribute(tag.Groups["attrs"].Value, "src")))
                .Where(address => IsPublishedFileDelivery(address) && !IsPostVideoAddress(address, "redditmedia.com"));
            return expand ? await DiscoverBundleTargets(targets, destination, token) : null;
        }
        if (IsPostVideoAddress(source, "v.redd.it") && RedditMediaId.IsMatch(source.AbsolutePath))
        {
            var page = JPublicAddress(source);
            var stream = new Uri(page.AbsoluteUri.TrimEnd('/') + "/HLSPlaylist.m3u8");
            var hosted = await DiscoverHlsPackage(page, stream, FilePageValue(RedditMediaId, page.AbsolutePath), destination, token, RedditWeb);
            return hosted == null ? null : new[] { hosted };
        }
        if (!IsRedditSource(source)) return null;
        string id = FilePageValue(RedditPost, source.AbsolutePath);
        bool single = id.Length > 0;
        if (!single && !expand) return null;
        string path = single ? "/comments/" + id : source.AbsolutePath.TrimEnd('/');
        if (account == null) path += ".json";
        var query = HttpUtility.ParseQueryString(source.Query);
        query["raw_json"] = "1";
        query["limit"] = "100";
        if (!single && source.AbsolutePath.TrimEnd('/').EndsWith("/saved", StringComparison.OrdinalIgnoreCase) && account == null)
            throw new IOException("Select an authorized Reddit account for saved posts.");
        var results = new List<Package>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var data = RedditListingData(await ReadReddit(path + "?" + query, account, token));
            foreach (var post in RedditPosts(data))
            {
                string postId = Get(post, "id");
                if (postId == null || single && !string.Equals(id, postId, StringComparison.OrdinalIgnoreCase) ||
                    !seen.Add(postId)) continue;
                results.AddRange(await ReadRedditPost(post, destination, account, expand, token));
            }
            string next = Get(data, "after");
            if (single || next == null || !RedditListingCursor.IsMatch(next) || !cursors.Add(next)) break;
            query["after"] = next;
        } while (true);
        return results.Count > 0 ? results : null;
    }

    private async Task<IReadOnlyList<Package>> ReadRedditPost(Dictionary<string, object> post, string destination, SavedAccount account,
        bool expand, CancellationToken token)
    {
        string id = Get(post, "id");
        var page = ReadMediaLink(RedditWeb, Get(post, "permalink")) ?? new Uri(RedditWeb, "comments/" + Uri.EscapeDataString(id));
        if (!IsRedditSource(page)) return Array.Empty<Package>();
        string title = Get(post, "title") ?? id;
        var package = new Package { Source = page, Name = title, Destination = destination, Account = account };
        var results = new List<Package>();
        var seen = new HashSet<Uri>();
        var work = new[] { post }.Concat(AlfafileRows(post, "crosspost_parent_list"));
        foreach (var item in work)
        {
            var metadata = Map(item, "media_metadata");
            var gallery = Map(item, "gallery_data");
            if (gallery != null)
                foreach (var image in AlfafileRows(gallery, "items"))
                {
                    string key = Get(image, "media_id");
                    if (string.IsNullOrEmpty(key)) continue;
                    var info = Map(Map(metadata, key), "s");
                    AddDirectMedia(Get(info, "u") ?? Get(info, "gif") ?? Get(info, "mp4"));
                }
            var media = Map(Map(item, "secure_media"), "reddit_video") ?? Map(Map(item, "media"), "reddit_video") ??
                Map(Map(item, "preview"), "reddit_video_preview");
            var playlist = ReadMediaLink(page, Get(media, "hls_url"));
            string progressive = Get(media, "fallback_url");
            if (IsPostVideoAddress(playlist, "v.redd.it") && seen.Add(playlist))
            {
                var hls = await DiscoverHlsPackage(page, playlist, title, destination, token, RedditWeb);
                if (hls != null) results.Add(hls);
                else AddDirectMedia(progressive);
            }
            else if (playlist == null) AddDirectMedia(progressive);
            var link = ReadMediaLink(page, Get(item, "url_overridden_by_dest") ?? Get(item, "url"));
            if (IsPublishedFileDelivery(link) && !IsPostVideoAddress(link, Reddit))
            {
                if (IsPostVideoAddress(link, "redd.it") || FileNames.Category(link.AbsolutePath) is FileCategory.Images or FileCategory.Video)
                    AddDirectMedia(link.AbsoluteUri);
                else if (expand) results.AddRange(await DiscoverBundleTargets(new[] { link }, destination, token));
            }
        }
        string body = Get(post, "selftext");
        if (!string.IsNullOrWhiteSpace(body) && body is not ("[removed]" or "[deleted]"))
        {
            AddEGalleryFile(package, new UriBuilder(page) { Fragment = "reddit-text" }.Uri, title + ".txt");
            BindFileToAccount(package.Files.Last(), account);
            package.Files.Last().HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
        }
        if (package.Files.Count > 0) results.Insert(0, package);
        return results;

        void AddDirectMedia(string raw)
        {
            var delivery = ReadMediaLink(page, raw);
            if (IsPublishedFileDelivery(delivery) && FileNames.Category(delivery.AbsolutePath) is FileCategory.Images or FileCategory.Video &&
                seen.Add(delivery)) AddEGalleryFile(package, delivery);
        }
    }

    private async Task<DownloadFile> ResolveQueuedReddit(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != Reddit || saved.Dash != null)
            return null;
        bool IsItem(Uri address) =>
            (IsPostVideoAddress(address, Reddit) || IsPostVideoAddress(address, "reddxxx.com")) && RedditPost.IsMatch(address.AbsolutePath) ||
            IsPostVideoAddress(address, "redditmedia.com") && RedditMediaEmbed.IsMatch(address.AbsolutePath) ||
            IsPostVideoAddress(address, "v.redd.it") && RedditMediaId.IsMatch(address.AbsolutePath);
        string ItemIdentity(Uri address)
        {
            if (IsPostVideoAddress(address, "redditmedia.com"))
                return "embed/" + FilePageValue(RedditMediaEmbed, address.AbsolutePath);
            if (IsPostVideoAddress(address, "v.redd.it"))
                return "video/" + FilePageValue(RedditMediaId, address.AbsolutePath);
            return "post/" + FilePageValue(RedditPost, address.AbsolutePath);
        }
        var pages = ReadQueuedStreamPages(saved, source, IsItem)
            .GroupBy(ItemIdentity, StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        var page = IsItem(saved.Url) ? saved.Url : pages.Length == 1 ? pages[0].First() : null;
        if (page == null) return null;
        var packages = await DiscoverReddit(page, destination, account, false, token);
        var matches = packages?.SelectMany(package => package.Files).Where(file =>
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (file.Hls != null
                ? (saved.Hls == null || file.Hls.Variant == saved.Hls.Variant) &&
                    (IsItem(saved.Url) || saved.Url?.AbsoluteUri == file.Hls.Playlist.AbsoluteUri)
                : saved.Hls == null && (file.Url.Fragment == "#reddit-text" ? IsItem(saved.Url) : file.Url.AbsoluteUri == saved.Url?.AbsoluteUri)))
            .Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Hls != null)
        {
            current.Checksum = ReadQueuedChecksum(saved);
            return current;
        }
        if (current.Url.Fragment == "#reddit-text")
        {
            using var response = await OpenRedditText(current, account, token);
            current.Size = response.Content.Headers.ContentLength;
            return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        }
        return await ProbeQueuedFile(saved, current,
            (file, range, cancel) => OpenKFileDelivery(file, file.Url, range, cancel, page), token, saved.Url);
    }

    private async Task<HttpResponseMessage> OpenRedditText(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account is not { Enabled: true, Provider: Reddit })
            throw new IOException("Select the saved Reddit account.");
        string id = FilePageValue(RedditPost, file.Url.AbsolutePath);
        bool authenticated = file.RequiresAccount;
        var listing = RedditListingData(await ReadReddit("/comments/" + id + (authenticated ? "" : ".json") +
            "?raw_json=1", authenticated ? account : null, token));
        string body = Get(RedditPosts(listing).FirstOrDefault(post => Get(post, "id") == id), "selftext");
        if (string.IsNullOrWhiteSpace(body) || body is "[removed]" or "[deleted]")
            throw new IOException("Reddit no longer publishes the saved post text.");
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, file.Url),
            Content = new StringContent(body, Encoding.UTF8, "text/plain")
        };
    }
}
