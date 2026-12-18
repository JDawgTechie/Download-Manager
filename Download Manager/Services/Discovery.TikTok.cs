using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string TikTok = "tiktok.com";
    private static readonly Uri TikTokOrigin = new("https://www.tiktok.com/");
    private static readonly Regex TikTokPostPath = Route(@"/(?:@[^/]+/(?:video|photo)/(?<id>[0-9]+)|embed(?:/v2)?/(?<id>[0-9]+)|v/(?<id>[0-9]+)\.html)");
    private static readonly Regex TikTokCollection = Route(@"/(?:@[^/]+|tag/[^/]+|music/[^/]+|share/user/[0-9]+)");
    private static readonly Regex TikTokCode = Route(@"/(?:t/)?[a-z0-9]{2,32}");
    private static readonly Regex TikTokSelection = new(@"\A#tiktok-(?<value>video|image-[0-9]+)\z", RegexOptions.CultureInvariant);
    private static readonly Regex TikTokData = new("""
        <script\b(?=[^>]*\bid\s*=\s*["'](?:__UNIVERSAL_DATA_FOR_REHYDRATION__|SIGI_STATE|__NEXT_DATA__)["'])[^>]*>\s*(?<value>\{.*?)</script\s*>
        """, RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly string[] TikTokMediaDomains =
        { "tiktok.com", "tiktokcdn.com", "tiktokcdn-us.com", "tiktokv.com", "tiktokcdn-eu.com", "byteoversea.com", "ibytedtos.com" };

    internal static bool IsTikTokSource(Uri source) => IsPostVideoAddress(source, TikTok) &&
        (TikTokPostPath.IsMatch(source.AbsolutePath) || TikTokCollection.IsMatch(source.AbsolutePath) ||
         (source.Host is "vm.tiktok.com" or "vt.tiktok.com" || source.AbsolutePath.StartsWith("/t/", StringComparison.OrdinalIgnoreCase)) &&
         TikTokCode.IsMatch(source.AbsolutePath));

    private async Task CheckTikTokAccount(SavedAccount account, CancellationToken token)
    {
        var jar = SCookies(account, TikTokOrigin, TikTok);
        if (jar.Count == 0) throw new IOException("Enter an active TikTok browser session.");
        var (_, body) = await ReadScopedMemberPage(TikTokOrigin, new Uri(TikTokOrigin, "passport/web/account/info/"),
            jar, token, siteName: "TikTok", headers: request => request.Headers.Accept.ParseAdd("application/json"));
        var result = ReadProviderJsonObject(body);
        if (!string.Equals(Get(result, "message"), "success", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(Get(Map(result, "data"), "username")))
            throw new IOException("TikTok did not confirm the signed-in session.");
        account.EngineStatus = "Signed in";
    }

    private static bool IsTikTokAsset(Uri address) => IsPublishedFileDelivery(address) &&
        TikTokMediaDomains.Any(host => IsPostVideoAddress(address, host));

    private static bool TikTokDownloadDisabled(Dictionary<string, object> row)
    {
        var control = Map(row, "videoControl") ?? Map(row, "video_control");
        string allowed = Get(control, "allowDownload") ?? Get(control, "allow_download") ?? Get(row, "allowDownload");
        return allowed is { Length: > 0 } && !IsArchiveFlagSet(allowed) ||
            IsArchiveFlagSet(Get(row, "privateItem")) || IsArchiveFlagSet(Get(row, "secret"));
    }

    private static Uri TikTokPublishedAddress(Uri page, object record)
    {
        if (record is string raw)
        {
            var address = ReadMediaLink(page, raw);
            return IsTikTokAsset(address) ? address : null;
        }
        if (record is Dictionary<string, object> map &&
            (map.TryGetValue("urlList", out var values) || map.TryGetValue("url_list", out values)) && values is IList urls)
            return urls.OfType<string>().Select(value => ReadMediaLink(page, value)).FirstOrDefault(IsTikTokAsset);
        return null;
    }

    private async Task<(Uri Page, string Html, CookieContainer Cookies)> ReadTikTokPage(Uri source, SavedAccount account, CancellationToken token)
    {
        var jar = SCookies(account, TikTokOrigin, TikTok);
        using var response = await GetFollowing(JPublicAddress(source), token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsPostVideoAddress(target, TikTok)) throw new IOException("TikTok redirected outside its website.");
            if (IsTakefileOrigin(TikTokOrigin, target) && jar.GetCookieHeader(target) is { Length: > 0 } header)
                request.Headers.TryAddWithoutValidation("Cookie", header);
        });
        return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html" ?
            (response.RequestMessage.RequestUri, await ReadText(response.Content, token), jar) : default;
    }

    private static IEnumerable<Dictionary<string, object>> TikTokEntries(string html)
    {
        foreach (Match match in TikTokData.Matches(html))
        {
            var json = ReadProviderJsonObject(match.Groups["value"].Value);
            if (json == null) continue;
            foreach (var row in IJsonObjects(json))
                if (Get(row, "id") is { } id && SaveTvId.IsMatch(id) &&
                    (Map(row, "video") != null || Map(row, "imagePost") != null)) yield return row;
        }
    }

    private static IEnumerable<(string Key, Uri Address, string Extension, long? Size)> TikTokFiles(Uri page, Dictionary<string, object> item)
    {
        if (item == null || TikTokDownloadDisabled(item)) yield break;
        var video = Map(item, "video");
        if (video != null && (video.TryGetValue("downloadAddr", out var link) || video.TryGetValue("download_addr", out link)))
        {
            var address = TikTokPublishedAddress(page, link);
            if (address != null) yield return ("video", address, ".mp4", Number(video, "size"));
        }
        var post = Map(item, "imagePost");
        if (post == null) yield break;
        var control = Map(item, "videoControl") ?? Map(item, "video_control");
        bool allowed = IsArchiveFlagSet(Get(control, "allowDownload") ?? Get(control, "allow_download") ?? Get(item, "allowDownload"));
        int index = 0;
        foreach (var image in ArdObjects(post, "images"))
        {
            index++;
            if (!image.TryGetValue("downloadImage", out var imageData) && (!allowed || !image.TryGetValue("imageURL", out imageData))) continue;
            var address = TikTokPublishedAddress(page, imageData);
            if (address == null) continue;
            string ext = FileNames.Extension(address.AbsolutePath).ToLowerInvariant();
            if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp")) ext = ".jpg";
            yield return ("image-" + index, address, ext, null);
        }
    }

    private async Task<IReadOnlyList<Package>> DiscoverTikTok(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsTikTokSource(source) || account != null && account.Provider != TikTok) return null;
        var (page, html, _) = await ReadTikTokPage(source, account, token);
        if (html == null || ShareChallenge.IsMatch(html)) return null;
        var route = TikTokPostPath.Match(page.AbsolutePath);
        var items = TikTokEntries(html).GroupBy(row => Get(row, "id")).Select(group => group.First()).ToArray();
        if (route.Success)
        {
            string id = route.Groups["id"].Value;
            var requested = TikTokPostPath.Match(source.AbsolutePath);
            if (requested.Success && requested.Groups["id"].Value != id) return null;
            string stablePath = page.AbsolutePath;
            var exact = items.FirstOrDefault(row => Get(row, "id") == id);
            if (exact != null && TikTokDownloadDisabled(exact)) return Array.Empty<Package>();
            var direct = MakePackage(exact, stablePath);
            return direct == null ? null : new[] { direct };
        }

        if (!expand || !TikTokCollection.IsMatch(page.AbsolutePath)) return null;
        var results = new List<Package>();
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var visitedPosts = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<Uri>();
        string collectionPath = page.AbsolutePath.TrimEnd('/');
        var current = page;
        string markup = html;
        while (current != null && visited.Count < 30 && emitted.Count < 500 && visited.Add(current))
        {
            foreach (var item in TikTokEntries(markup))
            {
                if (emitted.Count >= 500) break;
                string id = Get(item, "id");
                if (emitted.Contains(id)) continue;
                string author = Get(Map(item, "author"), "uniqueId") ?? Get(item, "author");
                if (collectionPath.StartsWith("/@", StringComparison.Ordinal) && !string.Equals(author, collectionPath.Substring(2), StringComparison.OrdinalIgnoreCase))
                    continue;
                string kind = Map(item, "imagePost") != null ? "photo" : "video";
                string path = author != null && Regex.IsMatch(author, @"\A[a-z0-9_.]{1,80}\z", RegexOptions.IgnoreCase) ?
                    "/@" + author + "/" + kind + "/" + id : "/embed/v2/" + id;
                var result = MakePackage(item, path, current);
                if (result != null && emitted.Add(id)) results.Add(result);
            }
            foreach (var link in SPageLinks(current, markup).Where(address => IsPostVideoAddress(address, TikTok) &&
                TikTokPostPath.IsMatch(address.AbsolutePath) && (!collectionPath.StartsWith("/@", StringComparison.Ordinal) ||
                    address.AbsolutePath.StartsWith(collectionPath + "/", StringComparison.OrdinalIgnoreCase))).Take(Math.Min(200, 500 - emitted.Count)))
            {
                string id = TikTokPostPath.Match(link.AbsolutePath).Groups["id"].Value;
                if (emitted.Contains(id) || visitedPosts.Count >= 500 || !visitedPosts.Add(id)) continue;
                var nested = await DiscoverTikTok(link, destination, account, false, token);
                if (nested?.Count > 0 && emitted.Add(id)) results.AddRange(nested);
            }
            var next = ThingLinks.Matches(markup).Cast<Match>().Where(tag =>
                    string.Equals(ReadHtmlAttribute(tag.Groups["attrs"].Value, "rel"), "next", StringComparison.OrdinalIgnoreCase))
                .Select(tag => ReadMediaLink(current, ReadHtmlAttribute(tag.Groups["attrs"].Value, "href")))
                .FirstOrDefault(address => IsTakefileOrigin(TikTokOrigin, address) && address.AbsolutePath.TrimEnd('/') == collectionPath &&
                    address.Query.Length > 0 && !visited.Contains(address));
            if (next == null || emitted.Count >= 500) break;
            (current, markup, _) = await ReadTikTokPage(next, account, token);
            if (markup == null || ShareChallenge.IsMatch(markup) || current.AbsolutePath.TrimEnd('/') != collectionPath) break;
        }
        return results;

        Package MakePackage(Dictionary<string, object> item, string path, Uri itemPage = null)
        {
            if (item == null) return null;
            string title = FileNames.Safe(Get(item, "desc") is { Length: > 0 } description ? description : "TikTok " + Get(item, "id"));
            var stable = new Uri(TikTokOrigin, path);
            var package = new Package { Name = title, Source = stable, Destination = destination, Account = account };
            foreach (var media in TikTokFiles(itemPage ?? page, item))
            {
                var address = new UriBuilder(stable) { Fragment = "tiktok-" + media.Key }.Uri;
                AddEGalleryFile(package, address, title + (media.Key == "video" ? "" : " - " + media.Key) + media.Extension, media.Size);
                BindFileToAccount(package.Files.Last(), account);
            }
            return package.Files.Count == 0 ? null : package;
        }
    }

    private async Task<HttpResponseMessage> OpenTikTokFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, TikTok);
        var (page, html, jar) = await ReadTikTokPage(file.Url, account, token);
        if (html == null) throw new IOException("TikTok did not open the saved post.");
        string key = FilePageValue(TikTokSelection, file.Url.Fragment);
        string id = TikTokPostPath.Match(file.Url.AbsolutePath).Groups["id"].Value;
        var item = TikTokEntries(html).FirstOrDefault(row => Get(row, "id") == id);
        var media = TikTokFiles(page, item).FirstOrDefault(asset => asset.Key == key);
        if (media.Address == null) throw new IOException("TikTok did not renew the downloadable media for this post.");
        return await OpenKFileDelivery(file, media.Address, (request, target) =>
        {
            if (!IsTikTokAsset(target)) throw new IOException("TikTok redirected outside its media delivery service.");
            if (IsTakefileOrigin(TikTokOrigin, target) && jar.GetCookieHeader(target) is { Length: > 0 } header)
                request.Headers.TryAddWithoutValidation("Cookie", header);
            range(request, target);
        }, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedTikTok(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != TikTok ||
            saved.HasSegmentedMedia) return null;
        bool IsItem(Uri page) => IsTikTokSource(page) && (TikTokPostPath.IsMatch(page.AbsolutePath) ||
            page.Host is "vm.tiktok.com" or "vt.tiktok.com" || page.AbsolutePath.StartsWith("/t/", StringComparison.OrdinalIgnoreCase));
        string PostId(Uri address) => TikTokPostPath.Match(address.AbsolutePath).Groups["id"].Value;
        var pages = ReadQueuedStreamPages(saved, source, IsItem).Concat(ReadQueuedDescriptorPages(saved, IsItem)).ToArray();
        var posts = pages.Where(address => PostId(address).Length > 0)
            .GroupBy(PostId, StringComparer.Ordinal).Take(2).ToArray();
        if (posts.Length > 1) return null;
        var shortLinks = pages.Select(JPublicAddress).Distinct().Take(2).ToArray();
        var page = posts.Length == 1 ? posts[0].First() : shortLinks.Length == 1 ? shortLinks[0] : null;
        if (page == null) return null;
        var selectors = pages.Select(address => address.Fragment).Where(fragment => TikTokSelection.IsMatch(fragment))
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (selectors.Length > 1) return null;
        var packages = await DiscoverTikTok(page, destination, account, false, token);
        string id = PostId(page);
        var matches = packages?.SelectMany(package => package.Files).Where(file =>
            (id.Length == 0 || PostId(file.Url) == id) &&
            (selectors.Length == 0 || file.Url.Fragment == selectors[0]) &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Size.HasValue && IsItem(saved.Url)) return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        return await ProbeQueuedFile(saved, current, (file, range, cancel) => OpenTikTokFile(file, account, range, cancel), token,
            !IsItem(saved.Url) && IsTikTokAsset(saved.Url) ? saved.Url : null);
    }
}

