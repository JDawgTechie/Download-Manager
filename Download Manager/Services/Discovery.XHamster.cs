using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string XHamster = "xhamster.com";
    private static readonly Uri XHamsterOrigin = new("https://xhamster.com/");
    private readonly ConditionalWeakTable<SavedAccount, XHamsterSession> xHamsterSessions = new();

    private sealed class XHamsterSession
    {
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal CookieContainer Cookies { get; set; }
        internal string Credential { get; set; }
        internal DateTimeOffset Expires { get; set; }
    }
    private static readonly string[] XHamsterSites =
    {
        XHamster, "xhamster.xxx", "xhamster.desi", "xhamster.one", "xhamster1.desi", "xhamster2.desi", "xhamster3.desi",
        "xhamster46.desi", "openxh.com", "openxh1.com", "openxh2.com", "megaxh.com", "xhvid.com", "xhbranch5.com",
        "xhamster.tv", "airportxh.life", "xhsay.life", "xhaccess.com", "xhopen.com", "zbnu.live", "faphouse.com", "faphouse2.com", "ter.onl"
    };
    private static readonly Regex XHamsterVideo = Route(@"/(?:(?:[a-z]{2}/)?(?:videos|shorts)/[a-z0-9_-]+|moments/[a-z0-9_-]+|movies/[0-9]+/[^/]+\.html|embed/[a-z0-9-]+)");
    private static readonly Regex XHamsterVideoKey = new(@"\A[a-z0-9-]{1,100}\z", RegexOptions.IgnoreCase);
    private static readonly Regex XHamsterGallery = Route(@"/photos/gallery/(?:[a-z0-9_-]+/)*[a-z0-9_-]+-[0-9]+");
    private static readonly Regex XHamsterCatalog = Route(@"/(?:(?:users|creators|pornstars)/[a-z0-9_-]+/(?:videos|favorites|photo(?:s)?|shorts|moments)|(?:creators|pornstars|celebrities|channels|playlists)/[a-z0-9_-]+)");
    private static readonly Regex XHamsterShortLink = Route(@"/(?:embed|[a-z])/[a-z0-9]+");
    private static readonly Regex XHamsterSessionMarker = new("""\bclass\s*=\s*["'][^"']*\buser-section-row\b[^"']*["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex XHamsterInitialState = new(@"\bwindow\.initials\s*=\s*(?<start>\{)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex XHamsterPhotosState = new("""["']photos["']\s*:\s*(?<value>\[\s*(?:\{[\s\S]*?\}\s*,?\s*)+\])""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string XHamsterSite(Uri address) => XHamsterSites.FirstOrDefault(domain => IsPostVideoAddress(address, domain));

    private static bool IsXHamsterVideo(Uri source) => XHamsterSite(source) != null &&
        (XHamsterVideo.IsMatch(source.AbsolutePath) || source.AbsolutePath is "/embed.php" or "/xembed.php" &&
            XHamsterVideoKey.IsMatch(HttpUtility.ParseQueryString(source.Query)["video"] ?? ""));

    internal static bool IsXHamsterShort(Uri source) => IsPostVideoAddress(source, "xh.video") && XHamsterShortLink.IsMatch(source.AbsolutePath);

    internal static bool IsXHamsterSource(Uri source) => XHamsterSite(source) != null &&
        (IsXHamsterVideo(source) || XHamsterGallery.IsMatch(source.AbsolutePath) || XHamsterCatalog.IsMatch(source.AbsolutePath));

    private static string XHamsterVideoAddressKey(Uri page)
    {
        string path = page.AbsolutePath.TrimEnd('/');
        if (path is "/embed.php" or "/xembed.php") return "embed/" + HttpUtility.ParseQueryString(page.Query)["video"];
        return path;
    }

    private async Task<CookieContainer> OpenXHamsterSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: XHamster }) throw new IOException("Select a saved xHamster account.");
        var session = xHamsterSessions.GetValue(account, _ => new XHamsterSession());
        await session.Gate.WaitAsync(token);
        try
        {
            if (!account.Enabled) throw new IOException("Select an enabled xHamster account.");
            string credential = account.ProtectedSecret;
            string name = account.Name;
            if (session.Credential == credential && session.Expires > DateTimeOffset.UtcNow) return session.Cookies;
            var jar = SCookies(account, XHamsterOrigin, XHamster);
            var (page, markup) = await ReadScopedMemberPage(XHamsterOrigin, XHamsterOrigin, jar, token, siteName: XHamster);
            if (jar.Count == 0 || !XHamsterSessionMarker.IsMatch(markup) && !MemberLogoutLink.IsMatch(markup))
            {
                string secret = SavedAccount.ReadProtectedValue(credential);
                if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal) ||
                    ShareChallenge.IsMatch(markup) || Regex.IsMatch(markup, @"\bdata-sitekey\s*=", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
                    throw new IOException("Sign in to xHamster in your browser and provide the resulting session cookies.");
                var (action, fields) = TakefileLoginForm(XHamsterOrigin, page, markup, name, secret,
                    exactLoginPath: "/auth/login");
                if (action == null || action.AbsolutePath is not ("/login" or "/auth/login"))
                    throw new IOException("Complete xHamster sign-in in your browser and provide the resulting session cookies.");
                (_, markup) = await ReadScopedMemberPage(XHamsterOrigin, action, jar, token, fields, XHamster,
                    request => request.Headers.Referrer = page);
            }
            if (ShareChallenge.IsMatch(markup) || !XHamsterSessionMarker.IsMatch(markup) && !MemberLogoutLink.IsMatch(markup))
                throw new IOException("xHamster did not confirm sign-in. Complete any verification in your browser.");
            if (credential != account.ProtectedSecret || name != account.Name || !account.Enabled)
                throw new IOException("The xHamster authorization changed. Retry with the saved credential.");
            account.EngineStatus = "Member session";
            session.Credential = credential;
            session.Cookies = jar;
            session.Expires = DateTimeOffset.UtcNow.AddMinutes(15);
            return jar;
        }
        finally { session.Gate.Release(); }
    }

    private async Task<(Uri Page, string Html)> ReadXHamsterPage(Uri source, SavedAccount account, CancellationToken token)
    {
        string domain = XHamsterSite(source);
        if (domain == null) return default;
        if (account == null) return await ReadPublicVideoPost(JPublicAddress(source), domain, token);
        if (domain != XHamster) return default;
        return await ReadScopedMemberPage(XHamsterOrigin, new Uri(XHamsterOrigin, source.PathAndQuery),
            await OpenXHamsterSession(account, token), token, siteName: XHamster);
    }

    private async Task<(Uri Page, Uri Asset, string Title, string Password)> ReadXHamsterVideo(Uri source, SavedAccount account,
        CancellationToken token, string password = null, bool allowPrompt = false, bool? playlist = null)
    {
        var jar = account == null ? new CookieContainer() : await OpenXHamsterSession(account, token);
        var (page, markup) = (source.Host == XHamsterOrigin.Host || account != null && XHamsterSite(source) == XHamster) ? await ReadScopedMemberPage(XHamsterOrigin,
            new Uri(XHamsterOrigin, source.PathAndQuery), jar, token, siteName: XHamster) : await ReadXHamsterPage(source, account, token);
        if (markup == null || !IsXHamsterVideo(page) || ShareChallenge.IsMatch(markup)) return default;
        if (IsTakefileOrigin(XHamsterOrigin, page))
        {
            string key = XHamsterVideoAddressKey(page);
            if (!string.IsNullOrEmpty(password) && XHamsterVideoAddressKey(source) != key) return default;
            var (action, fields) = ReadRegionalForm(XHamsterOrigin, page, markup, (target, body) =>
                IsXHamsterVideo(target) && XHamsterVideoAddressKey(target) == key && HasPublishedFormField(body, "password"));
            if (action != null)
            {
                if (string.IsNullOrEmpty(password) && allowPrompt && RequestPastePassword != null)
                    password = await RequestPastePassword("xHamster video", token);
                if (string.IsNullOrEmpty(password)) return default;
                fields["password"] = password;
                (page, markup) = await ReadScopedMemberPage(XHamsterOrigin, action, jar, token, fields, XHamster,
                    request => request.Headers.Referrer = source);
                if (ShareChallenge.IsMatch(markup) || !IsXHamsterVideo(page) ||
                    XHamsterVideoAddressKey(page) != key) return default;
            }
        }
        var candidates = SMediaCandidates(page, markup, false, false).ToList();
        var state = ReadScriptObject(markup, XHamsterInitialState);
        var sources = Map(Map(state, "videoModel"), "sources");
        var progressive = Map(sources, "mp4");
        if (progressive != null)
        {
            foreach (var field in progressive)
            {
                var address = ReadMediaLink(page, field.Value as string);
                if (IsSMediaDelivery(address, false, false)) candidates.Add((address, SMediaHeight(field.Key)));
            }
        }
        var publishedHls = ReadMediaLink(page, Get(sources, "hls") ?? Get(Map(sources, "hls"), "url"));
        if (IsPublishedFileDelivery(publishedHls) && IsPlaylist(publishedHls)) candidates.Add((publishedHls, 0));
        foreach (string player in new[] { "xplayerSettings2", "xplayerSettings" })
        {
            var standard = Map(Map(Map(state, player), "sources"), "standard");
            if (standard == null) continue;
            foreach (var row in standard.Values.SelectMany(SProviderRows))
            {
                var address = ReadMediaLink(page, Get(row, "url"));
                if (IsSMediaDelivery(address, false, false)) candidates.Add((address, SMediaHeight(Get(row, "quality"))));
            }
        }
        var asset = candidates.Where(item => !playlist.HasValue || IsPlaylist(item.Address) == playlist.Value)
            .OrderByDescending(item => item.Height).ThenBy(item => IsPlaylist(item.Address)).FirstOrDefault().Address;
        return (page, asset, EGalleryTitle(page, markup), password);
    }

    private async Task<IReadOnlyList<Package>> DiscoverXHamster(Uri source, string destination, SavedAccount account, bool expand,
        CancellationToken token, string savedPassword = null, bool? playlist = null)
    {
        if (!IsXHamsterSource(source) && !IsXHamsterShort(source)) return null;
        if (account != null && account is not { Enabled: true, Provider: XHamster }) return null;
        if (IsXHamsterShort(source))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, JPublicAddress(source));
            using var response = await SendForHeaders(request, token);
            var target = ReadMediaLink(source, response.Headers.Location?.OriginalString);
            if ((int)response.StatusCode is < 300 or >= 400 || !IsXHamsterSource(target)) return null;
            return await DiscoverXHamster(target, destination, account, expand, token, savedPassword, playlist);
        }
        if (IsXHamsterVideo(source))
        {
            var (page, asset, title, password) = await ReadXHamsterVideo(source, account, token, savedPassword,
                allowPrompt: expand, playlist: playlist);
            if (asset == null) return null;
            Package package;
            if (IsPlaylist(asset)) package = await DiscoverHlsPackage(page, asset, title, destination, token, page);
            else
            {
                package = new Package { Name = FileNames.Safe(title), Destination = destination, Source = source };
                string extension = FileNames.Extension(asset.AbsolutePath);
                AddEGalleryFile(package, page, title.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? title : title + extension);
            }
            if (package == null) return null;
            package.Account = account;
            foreach (var file in package.Files)
            {
                file.RequiresAccount = account != null;
                file.FFilePage = new PublishedFilePage(XHamster, page, account?.Name,
                    string.IsNullOrEmpty(password) ? null : SavedAccount.ProtectValue(password));
            }
            return new[] { package };
        }
        if (!expand) return null;
        bool gallery = XHamsterGallery.IsMatch(source.AbsolutePath);
        var visited = new HashSet<Uri>();
        var found = new HashSet<Uri>();
        var result = new List<Package>();
        var pictures = new Package { Source = source, Destination = destination };
        for (Uri next = source; next != null && visited.Count < 60 && found.Count < 1200 && visited.Add(next);)
        {
            var (page, markup) = await ReadXHamsterPage(next, account, token);
            if (markup == null || ShareChallenge.IsMatch(markup)) break;
            if (gallery)
            {
                pictures.Name ??= EGalleryTitle(page, markup);
                string encoded = XHamsterPhotosState.Match(markup).Groups["value"].Value;
                object data = encoded.Length == 0 ? null : ParseSProviderBody(encoded);
                foreach (var row in SProviderRows(data))
                {
                    var image = ReadMediaLink(page, Get(row, "imageURL"));
                    if (found.Count < 1200 && IsPublishedFileDelivery(image) &&
                        FileNames.Extension(image.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" && found.Add(image))
                        AddEGalleryFile(pictures, image);
                }
            }
            else
            {
                foreach (var linked in SPageLinks(page, markup).Where(address => IsXHamsterVideo(address) ||
                    XHamsterSite(address) == XHamsterSite(page) && XHamsterGallery.IsMatch(address.AbsolutePath)).Distinct().Take(180))
                    if (found.Count < 1200 && found.Add(linked))
                    {
                        var child = await DiscoverXHamster(linked, destination, account, XHamsterGallery.IsMatch(linked.AbsolutePath), token);
                        if (child != null) result.AddRange(child);
                    }
            }
            next = AlphaEpisodeAnchors.Matches(markup).Cast<Match>()
                .Where(match => ReadHtmlAttribute(match.Groups["attributes"].Value, "rel").Equals("next", StringComparison.OrdinalIgnoreCase))
                .Select(match => ReadMediaLink(page, ReadHtmlAttribute(match.Groups["attributes"].Value, "href")))
                .FirstOrDefault(address => IsPublishedFileDelivery(address) && address.Host == page.Host && address.AbsolutePath == page.AbsolutePath);
        }
        if (pictures.Files.Count > 0) result.Add(pictures);
        return result.Count == 0 ? null : result;
    }

    private async Task<(Uri Page, Uri Asset)> RenewXHamsterVideo(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && (account is not { Enabled: true, Provider: XHamster } ||
            !string.Equals(file.FFilePage?.AccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved xHamster account for this file.");
        var (page, asset, _, _) = await ReadXHamsterVideo(file.Url, file.RequiresAccount ? account : null, token,
            SavedAccount.ReadProtectedValue(file.FFilePage?.ProtectedPassword), playlist: file.Hls != null);
        if (asset == null || (file.Hls != null) != IsPlaylist(asset) || file.Hls == null &&
            !string.Equals(FileNames.Extension(asset.AbsolutePath), FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
            throw new IOException("xHamster did not renew the selected format.");
        return (page, asset);
    }

    private async Task<HttpResponseMessage> OpenXHamsterVideo(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, asset) = await RenewXHamsterVideo(file, account, token);
        return RequireSavedDeliverySize(await OpenKFileDelivery(file, asset, range, token, page), file, "xHamster");
    }

    private async Task<DownloadFile> ResolveQueuedXHamster(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (file.Dash != null || file.Hds != null || file.FileAccount?.Matches(account) == false ||
            file.RequiresAccount && account is not { Enabled: true, Provider: XHamster } ||
            file.FFilePage?.AccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var page = IsXHamsterVideo(file.Url) ? file.Url : IsXHamsterSource(source) || IsXHamsterShort(source) ? source : null;
        var retained = ReadQueuedStreamPages(file, source, IsXHamsterVideo)
            .Concat(ReadQueuedDescriptorPages(file, IsXHamsterVideo))
            .GroupBy(XHamsterVideoAddressKey, StringComparer.Ordinal).Take(2).ToArray();
        if (retained.Length > 1) return null;
        if (retained.Length == 1) page = retained[0].First();
        if (page == null) return null;
        string password = SavedAccount.ReadProtectedValue(file.FFilePage?.ProtectedPassword);
        if (password.Length > 0 && file.FFilePage?.Page is { } storedPage &&
            (!IsXHamsterVideo(page) || !IsXHamsterVideo(storedPage) ||
                XHamsterVideoAddressKey(page) != XHamsterVideoAddressKey(storedPage))) return null;
        if (password.Length == 0 && IsXHamsterVideo(page))
            password = Get(ReadQueuedProperties(file), "pass") ?? Get(ReadProviderJsonObject(file.EngineLink), "pass");
        bool canRestorePlaylist = file.Hls != null || ReadRetainedLegacyHls(file).Length > 0;
        bool? playlist = canRestorePlaylist ? true : file.Size is > 0 && !file.HasEstimatedSize ? false : null;
        var packages = await DiscoverXHamster(page, destination, account, file.EngineHost == "xhamstergallery", token, password, playlist);
        if (packages == null) return null;
        var videos = packages.Where(package => package.Files.All(item => item.FFilePage?.Provider == XHamster) &&
            package.Files.Any(item => IsXHamsterVideo(item.Url))).Take(2).ToArray();
        var video = videos.Length == 1 ? videos[0] : null;
        if (video == null) return await MatchQueuedSCollection(file, page, packages, probeDirect: true, token);
        if (file.Hls == null && TryRestoreRetainedHls(file, video, out var restoredStream)) return restoredStream;
        if (file.Hls != null || file.Size is not > 0 && video.Files.Any(item => item.Hls != null))
            return MatchQueuedHlsVariant(file, video);
        var candidate = video.Files.SingleOrDefault(item => !item.HasSegmentedMedia);
        if (candidate == null || file.RequiresAccount && !candidate.RequiresAccount) return null;
        if (page == file.Url && string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
            RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file)) is { } restored)
        {
            restored.RelativeFolder = file.RelativeFolder;
            return restored;
        }
        return await ProbeQueuedFile(file, candidate, (item, range, cancel) => OpenXHamsterVideo(item, account, range, cancel), token,
            page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
    }
}
