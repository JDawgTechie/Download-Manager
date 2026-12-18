using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Hanime = "hanime.tv";
    private const string HotPornFile = "hotpornfile.org";
    private static readonly Uri HanimeOrigin = new("https://hanime.tv/");
    private static readonly Regex HanimePage = new(@"\A/videos/hentai/[a-z0-9_-]{1,160}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HqqId = new(@"\A[a-z0-9_-]{1,160}\z", RegexOptions.IgnoreCase);
    private static readonly Regex HotPornFilePost = new(@"\A/(?!page/)[a-z0-9_-]+/[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HDEncodePost = new(@"\A/[a-z0-9][a-z0-9_-]{2,260}/?\z", RegexOptions.IgnoreCase);

    private static string HqqVideoIdentity(Uri address)
    {
        var page = HqqPage(address);
        if (page == null) return null;
        var query = HttpUtility.ParseQueryString(page.Query);
        string vid = query["vid"] ?? query["v"];
        return HqqId.IsMatch(vid ?? "") ? vid : page.Host + page.PathAndQuery.TrimEnd('/');
    }

    private static Uri HqqPage(Uri source)
    {
        if (IsPostVideoAddress(source, "waaw.tv") && source.AbsolutePath.Equals("/watch_video.php", StringComparison.OrdinalIgnoreCase))
        {
            string id = HttpUtility.ParseQueryString(source.Query)["v"];
            return HqqId.IsMatch(id ?? "") ? new Uri("https://hqq.watch/player/embed_player.php?vid=" + id) : null;
        }
        if (!(IsPostVideoAddress(source, "hqq.tv") || IsPostVideoAddress(source, "hqq.watch")) || source.AbsolutePath == "/") return null;
        return new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
    }

    private static CookieContainer HanimeBrowserSession(SavedAccount account)
    {
        if (account == null) return new CookieContainer();
        if (account is not { Enabled: true, Provider: Hanime }) throw new IOException("Select an enabled Hanime account.");
        return ReadHanimeBrowserSession(account.Secret());
    }

    private static CookieContainer ReadHanimeBrowserSession(string credential)
    {
        var jar = new CookieContainer();
        string secret = ReadAbbyWintersCookieHeader(credential);
        if (string.IsNullOrWhiteSpace(secret) || !IsAbbyWintersCookie(secret) && !secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            throw new IOException("Sign in to Hanime in your browser and enter the session cookies.");
        ImportTakefileSession(jar, HanimeOrigin, secret, Hanime);
        if (jar.GetCookies(HanimeOrigin).Count == 0) throw new IOException("The Hanime browser session does not contain usable cookies.");
        return jar;
    }

    internal static bool HasHanimeBrowserSession(string credential)
    {
        try { return ReadHanimeBrowserSession(credential).Count > 0; }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or InvalidOperationException or CookieException)
        {
            return false;
        }
    }

    private static readonly Regex HanimeSignedIn = new(
        """(?:\b(?:href|action)\s*=\s*["'](?:https://hanime\.tv)?/logout(?:[/?#][^"']*)?["']|["'](?:isLoggedIn|isAuthenticated)["']\s*:\s*true\b)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task CheckHanimeAccount(SavedAccount account, CancellationToken token)
    {
        var (_, html) = await ReadScopedMemberPage(HanimeOrigin, HanimeOrigin, HanimeBrowserSession(account), token, siteName: Hanime);
        if (!HanimeSignedIn.IsMatch(html)) throw new IOException("Hanime did not confirm the saved browser session.");
        account.EngineStatus = "Browser session";
    }

    private static void BindHanimeAsset(DownloadFile file, Uri page, Uri address, SavedAccount account, bool browserDelivery)
    {
        file.Url = page;
        file.RequiresAccount = true;
        BindFileToAccount(file, account);
        file.FFilePage = new PublishedFilePage(Hanime, page, account.Name, null) { BrowserDelivery = browserDelivery };
        file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
    }

    private async Task<Uri> RenewHanimeMedia(DownloadFile file, SavedAccount account, CancellationToken token,
        bool refreshBrowserDelivery = false)
    {
        if (account is not { Enabled: true, Provider: Hanime } || !IsTakefileOrigin(HanimeOrigin, file.Url) ||
            !HanimePage.IsMatch(file.Url.AbsolutePath) || !string.Equals(file.FFilePage?.AccountName, account.Name, StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var saved) ||
            !IsPublishedFileDelivery(saved))
            throw new IOException("Select the saved Hanime session for this file.");
        var session = HanimeBrowserSession(account);
        if (file.FFilePage.BrowserDelivery && !refreshBrowserDelivery) return saved;
        var (page, html) = await ReadScopedMemberPage(HanimeOrigin, file.Url, session, token, siteName: Hanime);
        if (!HanimePage.IsMatch(page.AbsolutePath) || page.AbsolutePath.TrimEnd('/') != file.Url.AbsolutePath.TrimEnd('/'))
            throw new IOException("Hanime did not return the selected video page.");
        var candidates = HPublishedVideo(page, html).Where(address => IsPublishedFileDelivery(address) &&
            address.Host == saved.Host && address.AbsolutePath.Equals(saved.AbsolutePath, StringComparison.Ordinal) &&
            (!refreshBrowserDelivery || address != saved)).Distinct().Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] :
            throw new IOException("Hanime did not renew the selected rendition. Open the original page to get a fresh download link.");
    }

    private async Task<HttpResponseMessage> OpenHanimeFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var address = await RenewHanimeMedia(file, account, token);
        var response = await OpenKFileDelivery(file, address, range, token, file.Url);
        if (file.FFilePage.BrowserDelivery &&
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            response.Dispose();
            address = await RenewHanimeMedia(file, account, token, refreshBrowserDelivery: true);
            response = await OpenKFileDelivery(file, address, range, token, file.Url);
        }
        response = RequireSavedDeliverySize(response, file, "Hanime");
        if (response.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedHBrowserMedia(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        bool hanime = saved.EngineHost is Hanime or "hanimetvcrawler";
        bool IsVideoPage(Uri address) => hanime
            ? IsPostVideoAddress(address, Hanime) && HanimePage.IsMatch(address.AbsolutePath)
            : HqqPage(address) != null && FileNames.Category(address.AbsolutePath) != FileCategory.Video && !IsPlaylist(address);
        if (saved.RequiresAccount && account == null || account != null && (!hanime || account is not { Enabled: true, Provider: Hanime }) ||
            saved.FileAccount?.Matches(account) == false ||
            saved.FFilePage?.AccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var retained = saved.Hls == null ? ReadRetainedLegacyHls(saved) : Array.Empty<(Uri Playlist, Uri Referrer)>();
        if (retained.Length > 1) return null;
        var pages = ReadQueuedStreamPages(saved, source, IsVideoPage).Prepend(saved.FFilePage?.Page)
            .Concat(ReadQueuedDescriptorPages(saved, IsVideoPage))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")))
            .Append(DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink")))
            .Concat(retained.Select(item => item.Referrer)).Where(IsVideoPage).ToArray();
        if (pages.Length == 0 || pages.Select(address => hanime ? address.AbsolutePath.TrimEnd('/') : HqqVideoIdentity(address))
                .Distinct(StringComparer.Ordinal).Skip(1).Any()) return null;
        var previous = saved.Hls?.Playlist ?? DirectHttpAddress(SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery)) ??
            retained.SingleOrDefault().Playlist ?? DirectHttpAddress(saved.Url?.OriginalString);
        var storedBrowserLink = hanime && account != null && saved.FFilePage is { Provider: Hanime, BrowserDelivery: true, AccountName: not null } &&
            IsPublishedFileDelivery(previous) && !IsVideoPage(previous) ? previous : null;
        Package package;
        try
        {
            package = await DiscoverHBrowserMedia(pages[0], destination, account, token, allowBrowser: false,
                expectedDelivery: IsVideoPage(previous) ? null : previous, savedBrowserDelivery: storedBrowserLink,
                allowRetainedRendition: retained.Length == 1);
        }
        catch (Exception error) when (!token.IsCancellationRequested && storedBrowserLink != null &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException) { package = null; }
        if (package == null && storedBrowserLink != null)
            package = await DiscoverHBrowserMedia(pages[0], destination, account, token, allowBrowser: false,
                expectedDelivery: previous, allowRetainedRendition: retained.Length == 1);
        if (package?.Files.Any(file => file.Hls != null) == true)
        {
            if (TryRestoreRetainedHls(saved, package, out var rendition) && (rendition != null || retained.Length == 1 &&
                !package.Files.Any(file => file.Hls?.Playlist == previous))) return rendition;
            return MatchQueuedHlsVariant(saved, package);
        }
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase)) return null;
        if (IsPublishedFileDelivery(previous) && !IsVideoPage(previous))
        {
            var delivery = current.Url;
            if (account != null && !Uri.TryCreate(SavedAccount.ReadProtectedValue(current.GeneratedLinkProtectedDelivery),
                UriKind.Absolute, out delivery)) return null;
            if (!IsPublishedFileDelivery(delivery) || delivery.Host != previous.Host ||
                delivery.AbsolutePath != previous.AbsolutePath) return null;
        }
        var restored = RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        if (restored != null) restored.RelativeFolder = saved.RelativeFolder;
        return restored;
    }

    private async Task<Package> DiscoverHBrowserMedia(Uri source, string destination, SavedAccount account, CancellationToken token,
        bool allowBrowser = true, Uri expectedDelivery = null, Uri savedBrowserDelivery = null, bool allowRetainedRendition = false)
    {
        bool hanime = IsPostVideoAddress(source, Hanime) && HanimePage.IsMatch(source.AbsolutePath);
        Uri start = hanime ? new Uri(HanimeOrigin, source.AbsolutePath) : HqqPage(source);
        if (start == null || account != null && (!hanime || account.Provider != Hanime)) return null;
        string site = hanime ? Hanime : start.Host;
        string title = FileNames.Safe(start.Segments.Last().Trim('/').Replace('-', ' '));
        Uri address = savedBrowserDelivery;
        Uri page = start;
        bool browserDelivery = savedBrowserDelivery != null;
        try
        {
            var jar = hanime ? HanimeBrowserSession(account) : new CookieContainer();
            if (address == null)
            {
                var result = await ReadScopedMemberPage(start, start, jar, token, siteName: site);
                page = result.Page;
                if (hanime && page.AbsolutePath.TrimEnd('/') != start.AbsolutePath.TrimEnd('/') ||
                    !hanime && HqqVideoIdentity(page) != HqqVideoIdentity(start)) return null;
                title = EGalleryTitle(page, result.Html);
                address = ReadPublishedHBrowserAsset(page, result.Html, expectedDelivery, allowRetainedRendition);
                if (!hanime && address == null && !ShareChallenge.IsMatch(result.Html))
                {
                    var player = FileCryptFrame.Matches(result.Html).Cast<Match>()
                        .Select(frame => ReadMediaLink(page, ReadHtmlAttribute(frame.Groups["attrs"].Value, "src")))
                        .Select(HqqPage).FirstOrDefault(item => item != null && item != page &&
                            HqqVideoIdentity(item) == HqqVideoIdentity(page));
                    if (player != null)
                    {
                        var details = await ReadScopedMemberPage(player, player, jar, token, siteName: site);
                        page = details.Page;
                        if (HqqVideoIdentity(page) != HqqVideoIdentity(player)) return null;
                        address = ReadPublishedHBrowserAsset(page, details.Html, expectedDelivery, allowRetainedRendition);
                    }
                }
            }
        }
        catch (IOException) when (!token.IsCancellationRequested && allowBrowser && RequestBrowserLink != null && account == null) { }
        if (address == null && allowBrowser && RequestBrowserLink != null)
        {
            var (published, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(published) && published != page)
            {
                address = published;
                browserDelivery = true;
            }
        }
        if (!IsPublishedFileDelivery(address)) return null;
        if (IsPlaylist(address))
        {
            var stream = await DiscoverHlsPackage(page, address, title, destination, token, new Uri(page.GetLeftPart(UriPartial.Authority) + "/"));
            if (stream != null && hanime && account != null)
            {
                stream.Account = account;
                foreach (var file in stream.Files) BindHanimeAsset(file, page, address, account, browserDelivery);
            }
            return stream;
        }
        var package = await DiscoverHttpAttachment(source, address, destination, token, IsPublishedFileDelivery,
            getOnUnsupportedHead: true, allowInline: true, savedHeaders: new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri });
        if (package != null)
        {
            package.Name = title;
            if (hanime && account != null)
            {
                package.Account = account;
                BindHanimeAsset(package.Files[0], page, address, account, browserDelivery);
                return package;
            }
            package.Files[0].ProtectedHttpHeaders = ProtectSavedHttpRequest(address,
                new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, null);
        }
        return package;
    }

    private static Uri ReadPublishedHBrowserAsset(Uri page, string html, Uri expected, bool allowRetainedRendition)
    {
        var assets = HPublishedVideo(page, html).ToArray();
        if (expected == null) return assets.FirstOrDefault();
        var matches = assets.Where(address => address.Host == expected.Host && address.AbsolutePath == expected.AbsolutePath)
            .Distinct().Take(2).ToArray();
        if (matches.Length != 0 || !allowRetainedRendition) return matches.Length == 1 ? matches[0] : null;
        var playlists = assets.Where(IsPlaylist).Distinct().Take(2).ToArray();
        return playlists.Length == 1 ? playlists[0] : null;
    }

    private async Task<Uri> RenewHqqPlaylist(DownloadFile saved, CancellationToken token)
    {
        try
        {
            var package = await DiscoverHBrowserMedia(saved.Url, "", null, token, allowBrowser: false,
                expectedDelivery: saved.Hls.Playlist, allowRetainedRendition: true);
            if (MatchQueuedHlsVariant(saved, package) is { } match)
            {
                saved.Hls = saved.Hls with { Referrer = match.Hls.Referrer };
                return match.Hls.Playlist;
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException) { }
        return saved.Hls.Playlist;
    }

    private async Task<IReadOnlyList<Package>> DiscoverHBrowserLinks(Uri source, string destination, CancellationToken token,
        Uri savedTarget = null, bool allowRefreshedTarget = false)
    {
        bool hot = IsPostVideoAddress(source, HotPornFile) && HotPornFilePost.IsMatch(source.AbsolutePath);
        bool hd = (IsPostVideoAddress(source, "hdencode.org") || IsPostVideoAddress(source, "hdencode.com") ||
            IsPostVideoAddress(source, "hdencode.ro")) && HDEncodePost.IsMatch(source.AbsolutePath);
        if (!hot && !hd) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var targets = new HashSet<Uri>();
        try
        {
            var (page, html) = await ReadPublicVideoPost(start, start.Host, token);
            if (html != null)
            {
                foreach (Match item in AlphaEpisodeAnchors.Matches(html))
                {
                    var link = ReadMediaLink(page, ReadHtmlAttribute(item.Groups["attributes"].Value, "href"));
                    if (link != null && link != page && IsHBrowserFileHost(link)) targets.Add(link);
                }
            }
        }
        catch (IOException) when (!token.IsCancellationRequested && (RequestBrowserLink != null || savedTarget != null)) { }
        if (savedTarget != null)
        {
            if (targets.Contains(savedTarget) || !allowRefreshedTarget)
                targets.IntersectWith(new[] { savedTarget });
            else
                targets.RemoveWhere(address => address.Host != savedTarget.Host ||
                    address.AbsolutePath != savedTarget.AbsolutePath);
        }
        else if (targets.Count == 0 && RequestBrowserLink != null)
        {
            var (target, _) = await RequestBrowserLink(start, token);
            if (IsPublishedFileDelivery(target) && target != start && !IsPostVideoAddress(target, start.Host)) targets.Add(target);
        }
        return targets.Count == 0 ? null : await DiscoverBundleTargets(targets, destination, token);
    }

    private async Task<DownloadFile> ResolveQueuedHotPornFile(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.FileAccount != null) return null;
        bool IsArticle(Uri address) => IsPostVideoAddress(address, HotPornFile) && HotPornFilePost.IsMatch(address.AbsolutePath);
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var targets = new[] { saved.Url?.OriginalString, Get(descriptor, "URL"), Get(properties, "URL"),
            Get(descriptor, "directurl"), Get(properties, "directurl") }
            .Select(DirectHttpAddress).Where(address => IsPublishedFileDelivery(address) && IsHBrowserFileHost(address))
            .GroupBy(address => address.GetLeftPart(UriPartial.Path), StringComparer.Ordinal).Take(2).ToArray();
        if (targets.Length != 1) return null;
        var target = targets[0].First();
        var pages = ReadQueuedStreamPages(saved, source, IsArticle)
            .Concat(ReadQueuedDescriptorPages(saved, IsArticle))
            .Append(DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink")))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"))).Where(IsArticle).ToArray();
        if (pages.Length == 0 || pages.Select(page => page.AbsolutePath.TrimEnd('/')).Distinct(StringComparer.Ordinal).Skip(1).Any())
            return null;
        string checksum = ReadQueuedChecksum(saved);
        var packages = await DiscoverHBrowserLinks(pages[0], destination, token, target,
            allowRefreshedTarget: checksum != null && saved.Size is > 0 && !saved.HasEstimatedSize);
        var matches = packages?.SelectMany(package => package.Files).Where(file => !file.RequiresAccount &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length > 1) return null;
        var current = matches?.Length == 1 ? RestoreIdentifiedQueuedFile(saved, matches[0], checksum) : null;
        if (current == null && saved.Size is > 0 && !saved.HasEstimatedSize)
        {
            foreach (var retained in targets[0].Distinct())
            {
                Package attachment;
                try
                {
                    attachment = await DiscoverHttpAttachment(pages[0], retained, destination, token,
                        address => IsPublishedFileDelivery(address) && address.GetLeftPart(UriPartial.Path) == retained.GetLeftPart(UriPartial.Path),
                        getOnUnsupportedHead: true, allowInline: true,
                        savedHeaders: new Dictionary<string, string> { ["Referer"] = pages[0].AbsoluteUri });
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is IOException or HttpRequestException or InvalidDataException or TimeoutException) { continue; }
                var file = attachment?.Files.SingleOrDefault();
                if (!string.Equals(file?.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) continue;
                current = RestoreIdentifiedQueuedFile(saved, file, checksum);
                if (current != null)
                {
                    current.ProtectedHttpHeaders = ProtectSavedHttpRequest(current.Url,
                        new Dictionary<string, string> { ["Referer"] = pages[0].AbsoluteUri }, null);
                    break;
                }
            }
        }
        if (current != null) current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        return current;
    }

    private static bool IsHBrowserFileHost(Uri address) => IsRapidGatorHost(address) || IsHost(address, "ddownload.com") ||
        IsHost(address, "nitroflare.com") || IsHost(address, "katfile.com") || IsHost(address, "filecrypt.cc") ||
        IsHost(address, "keeplinks.org") || IsHost(address, "1fichier.com") || IsHost(address, "gofile.io");
}
