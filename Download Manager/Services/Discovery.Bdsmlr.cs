using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Bdsmlr = "bdsmlr.com";
    private static readonly Uri BdsmlrOrigin = new("https://bdsmlr.com/");
    private static readonly Uri BdsmlrApi = new("https://api-prod.bdsmlr.com/v2/api/");
    private static readonly Regex BdsmlrPost = new(
        @"\A/(?:blog/(?<blog>[a-z0-9_-]+)/)?post/(?<id>[0-9]+)(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BdsmlrBlog = new(
        @"\A/blog/(?<name>[a-z0-9_-]{1,64})/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BdsmlrSearch = new(
        @"\A/(?:blog/(?<name>[a-z0-9_-]{1,64})/)?search/(?<keyword>[^/]{1,240})/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BdsmlrSearchCursor = new(
        """<[^>]+class\s*=\s*["'][^"']*\binfinitescroll\b[^"']*["'][^>]*>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BdsmlrPostCursor = new(
        """\bwrap-post\s+del(?<id>[0-9]{1,18})\b""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BdsmlrName = new(@"\A[a-z0-9_-]{1,64}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BdsmlrLogout = new(@"\bli\.logoutbutton\s*\{", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex BdsmlrMediaTag = new(@"<(?:video|audio|source|img)\b(?<attrs>[^>]*)>",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task CheckBdsmlrAccount(SavedAccount account, CancellationToken token)
    {
        var jar = await OpenBdsmlrSession(account, BdsmlrOrigin, token);
        var (_, profile) = await ReadScopedMemberPage(BdsmlrOrigin, BdsmlrOrigin, jar, token, siteName: Bdsmlr);
        if (!BdsmlrLogout.IsMatch(profile) && !MemberLogoutLink.IsMatch(profile))
            throw new IOException("Bdsmlr did not accept the saved account.");
        account.EngineStatus = "Signed in";
    }

    private async Task<CookieContainer> OpenBdsmlrSession(SavedAccount account, Uri memberOrigin, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Bdsmlr }) throw new IOException("Select an enabled Bdsmlr account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the Bdsmlr credentials or browser session.");
        string cookies = ReadSiteCookieHeader(secret, Bdsmlr, memberOrigin.Host);
        var jar = new CookieContainer();
        if (cookies != null)
        {
            ImportTakefileSession(jar, memberOrigin, cookies, Bdsmlr);
        }
        else
        {
            if (secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
                throw new IOException("Save the browser session for the Bdsmlr blog you are opening.");
            var (page, html) = await ReadScopedMemberPage(BdsmlrOrigin, new Uri(BdsmlrOrigin, "login"), jar, token, siteName: Bdsmlr);
            if (ShareChallenge.IsMatch(html) || ConexaoChallenge.IsMatch(html))
                throw new IOException("Sign in to Bdsmlr in your browser and enter the session cookies.");
            var (action, fields) = TakefileLoginForm(BdsmlrOrigin, page, html, account.Name, secret);
            if (action == null) throw new IOException("Bdsmlr did not publish a supported login form.");
            await ReadScopedMemberPage(BdsmlrOrigin, action, jar, token, fields, Bdsmlr);
        }
        return jar;
    }

    private async Task<Dictionary<string, object>> ReadBdsmlr(string path, object parameters, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BdsmlrApi, path));
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = new StringContent(new JavaScriptSerializer().Serialize(parameters), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        string text = await ReadText(response.Content, token);
        return text.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(text) : null;
    }

    private static bool IsBdsmlrAsset(Uri uri) => IsPostVideoAddress(uri, Bdsmlr) && uri.Scheme == "https" &&
        uri.AbsolutePath.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase);

    private async Task<Package> DiscoverBdsmlr(Uri source, string destination, CancellationToken token, SavedAccount account = null,
        bool expandDestinations = false)
    {
        if (!IsPostVideoAddress(source, Bdsmlr)) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var package = new Package { Source = page, Destination = destination, Name = "Bdsmlr" };
        var media = new HashSet<Uri>();
        var linked = expandDestinations ? new HashSet<Uri>() : null;
        if (BdsmlrSearch.Match(page.AbsolutePath) is { Success: true } search)
            return await ReadBdsmlrSearch(page, search, destination, account, token);
        if (IsBdsmlrAsset(page))
        {
            AddBdsmlrAsset(package, media, page, null);
            if (package.Files.Count == 0) return null;
            package.Name = package.Files[0].Name;
            return package;
        }

        var post = BdsmlrPost.Match(page.AbsolutePath);
        if (long.TryParse(post.Groups["id"].Value, out long id) && id > 0)
        {
            var data = await ReadBdsmlr("get-post-detail", new { post_id = id }, token);
            var entry = Map(data, "post");
            string name = Get(entry, "blogName");
            package.Name = FileNames.Safe(string.IsNullOrEmpty(name) ? $"Bdsmlr {id}" : $"{name} {id}");
            long? publishedId = Number(entry, "id");
            if (publishedId == id)
            {
                ReadBdsmlrPost(package, media, entry, linked);
                await AddBdsmlrDestinations(package, linked, token);
            }
            return package.Files.Count > 0 ? package : await ReadBdsmlrPublishedPost(page, destination, token, account);
        }

        string user = BdsmlrBlog.Match(page.AbsolutePath).Groups["name"].Value;
        if (user.Length == 0 && page.AbsolutePath == "/" && page.Host is not (Bdsmlr or "www.bdsmlr.com"))
            user = page.Host.Substring(0, page.Host.Length - Bdsmlr.Length - 1);
        if (!BdsmlrName.IsMatch(user) || user is "www" or "api-prod" or "static" or "media") return null;
        string selection = System.Web.HttpUtility.ParseQueryString(page.Query)["activity"];
        var activities = selection == null ? new[] { "post", "reblog", "like", "comment" } : selection.Split(',')
            .Select(activity => activity.Trim().ToLowerInvariant()).Distinct().ToArray();
        if (activities.Any(activity => activity is not ("post" or "reblog" or "like" or "comment"))) return null;
        var blog = await ReadBdsmlr("blog-tag-affinity", new { blog_name = user }, token);
        string blogId = Get(blog, "blogId");
        if (string.IsNullOrWhiteSpace(blogId))
            return account == null ? null : await ReadBdsmlrMemberListing(page, destination, account, token);
        package.Name = FileNames.Safe(Get(blog, "blogName") ?? user);

        var history = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pagination = new Dictionary<string, object> { ["page_size"] = 15 };
        while (true)
        {
            var listing = await ReadBdsmlr("list-blog-activity", new
            {
                blog_id = blog["blogId"], sort_field = 1, order = 2, post_types = new[] { 1, 2, 3, 4, 5, 6, 7 },
                activity_kinds = activities, page = pagination, page_size = 15
            }, token);
            foreach (var item in ArdObjects(listing, "timelineItems"))
            {
                var itemPost = Map(item, "post");
                string postId = Get(itemPost, "id");
                if (postId != null && visited.Add(postId)) ReadBdsmlrPost(package, media, itemPost, linked);
            }
            string next = Get(Map(listing, "page"), "nextPageToken");
            if (string.IsNullOrEmpty(next) || !history.Add(next)) break;
            pagination["page_token"] = next;
        }
        await AddBdsmlrDestinations(package, linked, token);
        return package.Files.Count > 0 ? package : account == null ? null :
            await ReadBdsmlrMemberListing(page, destination, account, token);
    }

    private async Task<Package> ReadBdsmlrSearch(Uri source, Match search, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account == null) throw new IOException("Select a Bdsmlr account to open this blog search.");
        string user = search.Groups["name"].Value;
        if (user.Length == 0 && source.Host.EndsWith("." + Bdsmlr, StringComparison.OrdinalIgnoreCase))
            user = source.Host.Substring(0, source.Host.Length - Bdsmlr.Length - 1);
        if (!BdsmlrName.IsMatch(user) || user is "www" or "api-prod" or "static" or "media") return null;
        string keyword = Uri.UnescapeDataString(search.Groups["keyword"].Value);
        if (string.IsNullOrWhiteSpace(keyword) || keyword.Any(char.IsControl)) return null;

        var origin = new Uri(source.GetLeftPart(UriPartial.Authority) + "/");
        var jar = await OpenBdsmlrSession(account, origin, token);
        var (page, html) = await ReadScopedMemberPage(origin, source, jar, token, siteName: Bdsmlr);
        if (!BdsmlrSearch.IsMatch(page.AbsolutePath)) throw new IOException("Bdsmlr did not open the saved blog search.");
        var package = new Package
        {
            Source = page, Destination = destination, Account = account, Name = FileNames.Safe($"{user} - {keyword}")
        };
        var known = new HashSet<Uri>();
        AddBdsmlrMarkup(package, page, html, known, user);
        string csrf = JpgMetaLink.Matches(html).Cast<Match>().Select(match => match.Groups["attrs"].Value)
            .Where(attrs => ReadHtmlAttribute(attrs, "name") == "csrf-token")
            .Select(attrs => WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "content"))).FirstOrDefault();
        string cursorTag = BdsmlrSearchCursor.Match(html).Value;
        string time = WebUtility.HtmlDecode(ReadHtmlAttribute(cursorTag, "data-time"));
        string last = BdsmlrPostCursor.Matches(html).Cast<Match>().LastOrDefault()?.Groups["id"].Value;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        if (last != null && csrf is { Length: > 0 and <= 1024 } && HttpToken68.IsMatch(csrf) && time.Length > 0 && time.Length <= 100)
        {
            var endpoint = new Uri(origin, "infinitesearch");
            int offset = 0;
            while (last != null && visited.Add(last))
            {
                var body = new Dictionary<string, string>
                {
                    ["scroll"] = offset.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["timenow"] = time, ["blogname"] = user, ["keyword"] = keyword, ["last"] = last
                };
                var (_, listing) = await ReadScopedMemberPage(origin, endpoint, jar, token, body, Bdsmlr, request =>
                {
                    request.Headers.Referrer = page;
                    request.Headers.TryAddWithoutValidation("Origin", origin.GetLeftPart(UriPartial.Authority));
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                    request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrf);
                }, allowMissing: true);
                if (listing == null) break;
                AddBdsmlrMarkup(package, page, listing, known, user);
                last = BdsmlrPostCursor.Matches(listing).Cast<Match>().LastOrDefault()?.Groups["id"].Value;
                offset += 20;
            }
        }
        else
        {
            var seenPages = new HashSet<Uri> { page };
            var listing = page;
            while (true)
            {
                var next = AlphaEpisodeAnchors.Matches(html).Cast<Match>()
                    .Select(link => link.Groups["attributes"].Value)
                    .Where(attrs => ReadHtmlAttribute(attrs, "rel").Split(' ').Contains("next", StringComparer.OrdinalIgnoreCase))
                    .Select(attrs => ReadMediaLink(listing, ReadHtmlAttribute(attrs, "href")))
                    .FirstOrDefault(address => address != null && IsTakefileOrigin(origin, address) &&
                        address.AbsolutePath.TrimEnd('/') == page.AbsolutePath.TrimEnd('/') && address.Query != listing.Query);
                if (next == null || !seenPages.Add(next)) break;
                (listing, html) = await ReadScopedMemberPage(origin, next, jar, token, siteName: Bdsmlr, allowMissing: true);
                if (html == null || listing.AbsolutePath.TrimEnd('/') != page.AbsolutePath.TrimEnd('/')) break;
                AddBdsmlrMarkup(package, listing, html, known, user);
            }
        }
        BindBdsmlrFiles(package, account);
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<Package> ReadBdsmlrMemberListing(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var origin = new Uri(source.GetLeftPart(UriPartial.Authority) + "/");
        var jar = await OpenBdsmlrSession(account, origin, token);
        var (page, html) = await ReadScopedMemberPage(origin, source, jar, token, siteName: Bdsmlr);
        if (!BdsmlrBlog.IsMatch(page.AbsolutePath) && page.AbsolutePath != "/") return null;
        string title = EGalleryTitle(page, html);
        var package = new Package { Source = page, Destination = destination, Account = account, Name = FileNames.Safe(title) };
        var known = new HashSet<Uri>();
        AddBdsmlrMarkup(package, page, html, known, BdsmlrBlog.Match(page.AbsolutePath).Groups["name"].Value);
        BindBdsmlrFiles(package, account);
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<Package> ReadBdsmlrPublishedPost(Uri source, string destination, CancellationToken token,
        SavedAccount account = null)
    {
        if (!IsPostVideoAddress(source, Bdsmlr) || !BdsmlrPost.IsMatch(source.AbsolutePath)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var origin = new Uri(address.GetLeftPart(UriPartial.Authority) + "/");
        var (page, html) = account == null ? await ReadPublicVideoPost(address, Bdsmlr, token) :
            await ReadScopedMemberPage(origin, address, await OpenBdsmlrSession(account, origin, token), token, siteName: Bdsmlr);
        if (html == null) return null;
        if (BdsmlrPost.Match(page.AbsolutePath).Groups["id"].Value != BdsmlrPost.Match(source.AbsolutePath).Groups["id"].Value)
            return null;
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        var package = new Package { Source = page, Destination = destination, Account = account, Name = FileNames.Safe(title.Length == 0 ? "Bdsmlr" : title) };
        var known = new HashSet<Uri>();
        string blog = BdsmlrPost.Match(page.AbsolutePath).Groups["blog"].Value;
        AddBdsmlrMarkup(package, page, html, known, blog);
        if (account != null) BindBdsmlrFiles(package, account);
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddBdsmlrMarkup(Package package, Uri page, string html, HashSet<Uri> known, string blog)
    {
        var published = new Package();
        AddPublishedMedia(published, html, page, new HashSet<Uri>());
        foreach (var file in published.Files)
            AddBdsmlrAsset(package, known, file.Url, blog);
        foreach (Match media in BdsmlrMediaTag.Matches(html))
        {
            string src = WebUtility.HtmlDecode(ReadHtmlAttribute(media.Groups["attrs"].Value, "src"));
            if (src.Length == 0)
                src = WebUtility.HtmlDecode(ReadHtmlAttribute(media.Groups["attrs"].Value, "data-src"));
            if (Uri.TryCreate(page, src, out var asset)) AddBdsmlrAsset(package, known, asset, blog);
        }
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (Uri.TryCreate(page, href, out var asset)) AddBdsmlrAsset(package, known, asset, blog);
        }
    }

    private static void BindBdsmlrFiles(Package package, SavedAccount account)
    {
        foreach (var file in package.Files)
        {
            file.RequiresAccount = true;
            file.FileAccount = new DownloadAccount(account.Provider, account.Name);
        }
    }

    private async Task<DownloadFile> ResolveQueuedBdsmlr(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (file.RequiresAccount && (account?.Provider != Bdsmlr || file.Size is not > 0 || file.HasEstimatedSize) ||
            file.FileAccount?.Matches(account) == false) return null;
        bool IsPost(Uri address) => IsPostVideoAddress(address, Bdsmlr) && BdsmlrPost.IsMatch(address.AbsolutePath);
        var properties = ReadQueuedProperties(file);
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var originals = ReadQueuedStreamPages(file, source, IsPost)
            .Concat(ReadQueuedDescriptorPages(file, IsPost))
            .GroupBy(address => BdsmlrPost.Match(address.AbsolutePath).Groups["id"].Value, StringComparer.Ordinal).Take(2).ToArray();
        var ids = new[] { Number(properties, "post_id"), Number(descriptor, "post_id") }
            .Where(id => id is > 0).Distinct().Take(2).ToArray();
        if (originals.Length > 1 || ids.Length > 1 ||
            originals.Length == 1 && ids.Length == 1 && originals[0].Key !=
                ids[0].Value.ToString(System.Globalization.CultureInfo.InvariantCulture)) return null;
        var post = originals.SingleOrDefault()?.First();
        if (post == null && ids.SingleOrDefault() is long id)
            post = new Uri(BdsmlrOrigin, "post/" + id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var deliveries = new[] { file.Url, DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")) }
            .Where(IsBdsmlrAsset).GroupBy(address => address.AbsolutePath, StringComparer.Ordinal).Take(2).ToArray();
        if (deliveries.Length > 1) return null;
        var original = deliveries.SingleOrDefault()?.First();
        try
        {
            if (original != null)
            {
                var direct = new Package { Source = post ?? original, Destination = destination };
                string blog = post == null ? null : BdsmlrPost.Match(post.AbsolutePath).Groups["blog"].Value;
                AddBdsmlrAsset(direct, new HashSet<Uri>(), original, blog);
                if (await MatchQueuedPublishedMedia(file, direct, IsBdsmlrAsset, token,
                    allowUnknownSize: !file.RequiresAccount) is { } matched)
                {
                    if (file.RequiresAccount)
                    {
                        matched.RequiresAccount = true;
                        matched.FileAccount = new DownloadAccount(account.Provider, account.Name);
                    }
                    matched.RelativeFolder = file.RelativeFolder;
                    return matched;
                }
            }
            if (post == null) return null;
            var package = await ReadBdsmlrPublishedPost(post, destination, token, file.RequiresAccount ? account : null) ??
                await DiscoverBdsmlr(post, destination, token, account);
            if (original != null)
                package?.Files.RemoveAll(candidate => candidate.Url?.AbsolutePath != original.AbsolutePath);
            var replacement = await MatchQueuedPublishedMedia(file, package, IsBdsmlrAsset, token, requireName: original == null,
                allowUnknownSize: original != null && !file.RequiresAccount);
            if (replacement == null && file.RequiresAccount && package != null)
            {
                var candidates = package.Files.Where(candidate => IsBdsmlrAsset(candidate.Url) &&
                    (original != null || string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
                if (candidates.Length == 1)
                {
                    BindFileToAccount(candidates[0], account);
                    replacement = await ProbeQueuedFile(file, candidates[0],
                        (item, range, cancel) => OpenBdsmlrMemberAsset(item, account, range, cancel), token);
                }
            }
            if (replacement != null && file.RequiresAccount)
            {
                replacement.RequiresAccount = true;
                replacement.FileAccount = new DownloadAccount(account.Provider, account.Name);
            }
            if (replacement != null) replacement.RelativeFolder = file.RelativeFolder;
            return replacement;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> OpenBdsmlrMemberAsset(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) != true)
            throw new IOException("Select the saved Bdsmlr account for this file.");
        Uri referrer = file.SavedHttpHeaders?.TryGetValue("Referer", out string value) == true
            ? DirectHttpAddress(value) : null;
        CookieContainer jar = null;
        if (referrer?.Scheme == "https" && IsPostVideoAddress(referrer, Bdsmlr))
            jar = await OpenBdsmlrSession(account, new Uri(referrer.GetLeftPart(UriPartial.Authority) + "/"), token);
        var response = await GetFollowing(file.Url, token, (request, address) =>
        {
            if (!IsBdsmlrAsset(address)) throw new InvalidDataException("The file redirected outside Bdsmlr.");
            if (jar != null)
            {
                request.Headers.Referrer = referrer;
                string cookie = jar.GetCookieHeader(address);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range?.Invoke(request, address);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Bdsmlr returned a page instead of the saved file.");
        }
        return RequireSavedDeliverySize(response, file, Bdsmlr);
    }

    private static void ReadBdsmlrPost(Package package, HashSet<Uri> found, Dictionary<string, object> entry, HashSet<Uri> linked)
    {
        string name = Get(entry, "blogName");
        bool hasMedia = false;
        foreach (var item in ArdObjects(Map(entry, "mediaRepresentation"), "items"))
            if (Uri.TryCreate(Get(Map(item, "original"), "url"), UriKind.Absolute, out var address) && IsBdsmlrAsset(address))
            {
                hasMedia = true;
                AddBdsmlrAsset(package, found, address, name);
            }
        if (!hasMedia && linked != null &&
            Uri.TryCreate(Get(Map(entry, "content"), "url"), UriKind.Absolute, out var destination) &&
            IsDebridPublicLink(destination) && !IsPostVideoAddress(destination, Bdsmlr))
            linked.Add(destination);
    }

    private async Task AddBdsmlrDestinations(Package package, HashSet<Uri> linked, CancellationToken token)
    {
        if (linked == null) return;
        foreach (var address in linked)
        {
            try
            {
                var packages = await DiscoverPackagesCore(address, package.Destination, null, null, token, expandModSources: false);
                foreach (var destination in packages)
                    foreach (var file in destination.Files)
                    {
                        file.SourceOverride ??= destination.Source;
                        package.Files.Add(file);
                    }
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
            { }
        }
    }

    private static void AddBdsmlrAsset(Package package, HashSet<Uri> found, Uri address, string user)
    {
        if (!IsBdsmlrAsset(address) || !found.Add(address)) return;
        string name = FileNames.Safe(Uri.UnescapeDataString(address.Segments.Last()));
        var category = FileNames.Category(name);
        if (category is not (FileCategory.Video or FileCategory.Images or FileCategory.Audio)) return;
        string referringPage = user != null && BdsmlrName.IsMatch(user) ? "https://" + user + "." + Bdsmlr + "/" :
            package.Source.GetLeftPart(UriPartial.Authority) + "/";
        package.Files.Add(new DownloadFile
        {
            Name = name, Url = address, Category = category,
            SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = referringPage }
        });
    }
}
