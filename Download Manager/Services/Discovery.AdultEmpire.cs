using System.Globalization;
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
    internal const string AdultEmpire = "adultempire.com";
    private static readonly Uri AdultEmpireOrigin = new("https://www.adultempire.com/");
    private const string AdultEmpireSignInPath = "/Subscription/SubscriptionSignIn";
    private static readonly Uri AdultEmpirePlayer = new("https://player.digiflix.video/verify");
    private static readonly Regex AdultEmpireProduct = new(
        @"\A/(?:unlimited/)?(?<id>[0-9]{1,10})/[a-z0-9-]{1,180}\.html\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AdultEmpireScene = new(
        @"\bShowMoreScreens2017\(\s*(?<item>[0-9]{1,10})\s*,\s*(?<start>[0-9]{1,10})\s*,\s*(?<end>[0-9]{1,10})\s*,\s*(?<scene>[0-9]{1,10})",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex AdultEmpireAnchors = new(
        @"<a\b(?<attributes>[^>]*)>(?<label>[^<]*)</a\s*>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AdultEmpireBilling = new(
        @"Next Billing Date\s*</h2>\s*(?<date>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string AdultEmpireCookie(SavedAccount account)
    {
        if (account?.Provider != AdultEmpire || !account.Enabled) return null;
        string cookie = ReadAbbyWintersCookieHeader(SavedAccount.ReadProtectedValue(account.ProtectedAdultEmpireSession));
        if (cookie.Length == 0 && account.Secret() is { } legacy &&
            legacy.TrimStart().StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
            cookie = ReadAbbyWintersCookieHeader(legacy);
        return IsAbbyWintersCookie(cookie) ? cookie : null;
    }

    private static bool IsAdultEmpireWeb(Uri uri) => uri != null && IsWeb(uri) && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Host is (AdultEmpire or "www.adultempire.com");

    private async Task<string> ReadAdultEmpirePage(Uri page, CancellationToken token, string cookie = null, bool ajax = false)
    {
        using var response = await GetFollowing(page, token, (request, uri) =>
        {
            if (!IsAdultEmpireWeb(uri) || uri.Scheme != "https" || cookie != null && uri.Host != AdultEmpireOrigin.Host)
                throw new IOException("Adult Empire redirected outside its site.");
            if (cookie != null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            if (ajax) request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        });
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new FileNotFoundException("This Adult Empire page is unavailable.");
        return response.IsSuccessStatusCode ? await ReadText(response.Content, token) : null;
    }

    private static bool IsAdultEmpireSignedIn(string html) => html != null &&
        AdultEmpireAnchors.Matches(html).Cast<Match>().Any(link =>
            link.Groups["label"].Value.Trim().Equals("Sign Out", StringComparison.OrdinalIgnoreCase));

    private async Task CheckAdultEmpireAccount(SavedAccount account, CancellationToken token)
    {
        var profile = new Uri(AdultEmpireOrigin, "unlimited/account");
        string cookie = AdultEmpireCookie(account);
        string html = cookie == null ? null : await ReadAdultEmpirePage(profile, token, cookie);
        if (!IsAdultEmpireSignedIn(html))
        {
            const string browserSignIn = "Sign in to Adult Empire in your browser and paste the Cookie header into the saved account.";
            string password = account.Secret();
            if (password.Length == 0 || password.TrimStart().StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(browserSignIn);
            var session = new CookieContainer();
            var login = new Uri(AdultEmpireOrigin, "unlimited/account/signin");
            var (page, form) = await ReadScopedMemberPage(AdultEmpireOrigin, login, session, token, siteName: "Adult Empire");
            if (ShareChallenge.IsMatch(form) || form.IndexOf("SITEKEY", StringComparison.OrdinalIgnoreCase) >= 0 ||
                form.IndexOf("ageConfirmationButton", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new InvalidDataException(browserSignIn);
            var (action, fields) = TakefileLoginForm(AdultEmpireOrigin, page, form, account.Name, password,
                exactLoginPath: AdultEmpireSignInPath);
            if (action?.AbsolutePath != AdultEmpireSignInPath) throw new InvalidDataException(browserSignIn);
            await ReadScopedMemberPage(AdultEmpireOrigin, action, session, token, fields, "Adult Empire",
                request => request.Headers.Referrer = page);
            (_, html) = await ReadScopedMemberPage(AdultEmpireOrigin, profile, session, token, siteName: "Adult Empire");
            cookie = session.GetCookieHeader(profile);
            if (!IsAdultEmpireSignedIn(html) || !IsAbbyWintersCookie(cookie)) throw new InvalidDataException(browserSignIn);
            account.ProtectedAdultEmpireSession = SavedAccount.ProtectValue(cookie);
        }
        string date = WebUtility.HtmlDecode(AdultEmpireBilling.Match(html).Groups["date"].Value).Trim();
        account.EngineStatus = DateTime.TryParse(date, CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.None, out var billing)
            && billing.Date >= DateTime.Today ? "Premium account" : "Member session";
        account.EngineUnlimitedTraffic = true;
    }

    private static bool IsAdultEmpireAsset(Uri address) => address.Scheme == "https" && address.IsDefaultPort &&
        address.UserInfo.Length == 0 && (IsHost(address, AdultEmpire) || IsHost(address, "digiflix.video") ||
            IsHost(address, "adultemart.com"));

    private static Uri AdultEmpireAsset(Uri page, string address, params string[] extensions)
    {
        if (string.IsNullOrWhiteSpace(address) || !Uri.TryCreate(page, WebUtility.HtmlDecode(address), out var uri) ||
            !IsAdultEmpireAsset(uri) || !extensions.Contains(FileNames.Extension(uri.AbsolutePath), StringComparer.OrdinalIgnoreCase))
            return null;
        return uri;
    }

    private async Task<Package> DiscoverAdultEmpire(Uri source, string destination, CancellationToken token)
    {
        if (!IsAdultEmpireWeb(source)) return null;
        var page = new UriBuilder(source) { Scheme = "https", Host = AdultEmpireOrigin.Host, Port = -1, Fragment = "" }.Uri;
        var productMatch = AdultEmpireProduct.Match(page.AbsolutePath);
        bool isProduct = productMatch.Success;
        string itemText = isProduct ? productMatch.Groups["id"].Value : HttpUtility.ParseQueryString(page.Query)["item_id"];
        if (!isProduct && (page.AbsolutePath.TrimEnd('/') != "/gw/player" ||
            HttpUtility.ParseQueryString(page.Query)["type"] is not (null or "trailer"))) return null;
        string product = isProduct ? await ReadAdultEmpirePage(page, token) : null;
        if (isProduct && product == null) return null;
        if (!int.TryParse(itemText, NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id <= 0) return null;

        var listing = new Package { Source = page, Destination = destination, Name = "Adult Empire preview " + id };
        var known = new HashSet<Uri>();
        var player = new Uri(AdultEmpireOrigin, "/gw/player/?type=trailer&item_id=" + id.ToString(CultureInfo.InvariantCulture));
        string playerHtml = await ReadAdultEmpirePage(player, token);
        if (playerHtml != null)
        {
            AddPublishedMedia(listing, playerHtml, player, known);
            listing.Files.RemoveAll(file => !IsAdultEmpireAsset(file.Url));
        }
        await AddAdultEmpirePreview(listing, known, player, id, null, token);
        if (product != null)
        {
            var seen = new HashSet<int>();
            foreach (Match scene in AdultEmpireScene.Matches(product))
            {
                token.ThrowIfCancellationRequested();
                if (!int.TryParse(scene.Groups["item"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int sceneItem) ||
                    sceneItem != id || !int.TryParse(scene.Groups["scene"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int sceneId) ||
                    sceneId <= 0 || !seen.Add(sceneId) || seen.Count > 50)
                    continue;
                string suffix = "Scene " + seen.Count.ToString(CultureInfo.InvariantCulture);
                if (product.IndexOf("data-video=\"scenePreview_" + sceneId + "\"", StringComparison.OrdinalIgnoreCase) >= 0)
                    await AddAdultEmpirePreview(listing, known, player, id, sceneId, token, suffix);
                string query = "item=" + scene.Groups["item"].Value + "&start=" + scene.Groups["start"].Value +
                    "&end=" + scene.Groups["end"].Value + "&sceneID=" + scene.Groups["scene"].Value;
                var images = new Uri(AdultEmpireOrigin, "Item/LoadSceneScreenshots?" + query);
                string imageLinks = await ReadAdultEmpirePage(images, token, ajax: true);
                if (imageLinks == null) continue;
                int sequence = 1;
                foreach (Match match in AdultEmpireAnchors.Matches(imageLinks))
                {
                    string attrs = match.Groups["attributes"].Value;
                    if (ReadHtmlAttribute(attrs, "rel") is not ("scenescreenshots" or "morescreenshots")) continue;
                    AddAdultEmpireImage(listing, known, images, ReadHtmlAttribute(attrs, "href"), suffix + " " + sequence++);
                }
            }
        }
        return listing.Files.Count > 0 ? listing : null;
    }

    private async Task AddAdultEmpirePreview(Package package, HashSet<Uri> known, Uri page, int id, int? sceneId,
        CancellationToken token, string suffix = "Trailer")
    {
        var settings = await ReadAdultEmpirePreview(page, id, sceneId, token);
        if (settings == null) return;
        var metadata = Map(settings, "item_detail");
        if (!sceneId.HasValue)
        {
            package.Name = Get(metadata, "title") ?? package.Name;
            foreach (string art in new[] { "front_cover", "back_cover", "poster" })
                AddAdultEmpireImage(package, known, page, Get(metadata, art), art.Replace('_', ' '));
        }
        var address = AdultEmpireAsset(page, Get(settings, "playlist_url"), ".m3u8");
        if (address == null || !known.Add(address)) return;
        try
        {
            var source = new UriBuilder(page) { Fragment = "preview=" + (sceneId?.ToString(CultureInfo.InvariantCulture) ?? "trailer") }.Uri;
            var preview = await DiscoverHlsPackage(source, address, FileNames.Safe(package.Name + " - " + suffix),
                package.Destination, token, page);
            if (preview != null) package.Files.AddRange(preview.Files);
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or
            InvalidDataException or TimeoutException or ArgumentException)
        {
        }
    }

    private async Task<Dictionary<string, object>> ReadAdultEmpirePreview(Uri page, int id, int? sceneId, CancellationToken token)
    {
        var fields = new Dictionary<string, object> { ["item_id"] = id, ["stream_type"] = sceneId.HasValue ? "preview" : "trailer" };
        if (sceneId.HasValue) fields["scene_id"] = sceneId.Value;
        using var request = new HttpRequestMessage(HttpMethod.Post, AdultEmpirePlayer);
        request.Headers.Referrer = page;
        request.Headers.TryAddWithoutValidation("Origin", AdultEmpireOrigin.GetLeftPart(UriPartial.Authority));
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = new StringContent(new JavaScriptSerializer().Serialize(fields), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        Dictionary<string, object> settings;
        try { settings = Parse(await ReadText(response.Content, token)); }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        return settings != null && !SavedHttpFlag(settings, "drm") && !SavedHttpFlag(settings, "drm_protected")
            ? settings : null;
    }

    private static bool IsAdultEmpireSavedPreview(Uri source) => IsAdultEmpireWeb(source) &&
        source.AbsolutePath.TrimEnd('/') == "/gw/player" && source.Fragment.StartsWith("#preview=", StringComparison.Ordinal);

    private static (Uri Page, Uri Asset) ReadSavedAdultEmpirePreview(DownloadFile saved, Uri source)
    {
        if (saved.RequiresAccount) return default;
        bool IsPreviewPage(Uri address) => IsAdultEmpireWeb(address) &&
            (AdultEmpireProduct.IsMatch(address.AbsolutePath) || address.AbsolutePath.TrimEnd('/') == "/gw/player");
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var pages = new[] { "URL", "url", "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER", "mainlink" }
            .SelectMany(key => new[] { Get(descriptor, key), Get(properties, key) }).Select(DirectHttpAddress)
            .Prepend(saved.Url).Prepend(source).Where(IsPreviewPage).ToArray();
        string ItemId(Uri address) => AdultEmpireProduct.Match(address.AbsolutePath) is { Success: true } product
            ? product.Groups["id"].Value : HttpUtility.ParseQueryString(address.Query)["item_id"];
        var ids = pages.Select(ItemId).Where(id => int.TryParse(id, out int item) && item > 0)
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (ids.Length != 1) return default;
        pages = pages.Where(address => ItemId(address) == ids[0]).ToArray();
        var explicitPreviews = pages.Where(IsAdultEmpireSavedPreview).Select(address => address.Fragment)
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (explicitPreviews.Length > 1) return default;
        var page = pages.FirstOrDefault(IsAdultEmpireSavedPreview) ?? pages.FirstOrDefault();
        Uri Asset(Uri address)
        {
            if (address != null && TryParseHlsInput(address.OriginalString, out var normalized)) address = normalized;
            return HlsInput(address).Playlist;
        }
        var assets = new[] { "URL", "url" }.SelectMany(key => new[] { Get(descriptor, key), Get(properties, key) })
            .Select(value => Uri.TryCreate(value, UriKind.Absolute, out var address) ? address : null)
            .Prepend(saved.Url).Select(Asset).Prepend(saved.Hls?.Playlist)
            .Where(address => address != null && IsAdultEmpireAsset(address) && !IsPreviewPage(address))
            .GroupBy(address => address.GetLeftPart(UriPartial.Path), StringComparer.Ordinal).Take(2).ToArray();
        return assets.Length == 1 ? (page, assets[0].First()) : default;
    }

    internal static Uri ReadSavedAdultEmpireJobAddress(DownloadFile saved, Uri source)
    {
        if (saved.Offline || saved.DisabledByCrawler ||
            saved.EngineHost is not (AdultEmpire or "adultempirecom" or "adultempirecomcrawler")) return null;
        return ReadSavedAdultEmpirePreview(saved, source).Page;
    }

    private async Task<DownloadFile> ResolveQueuedAdultEmpirePreview(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        var (page, original) = ReadSavedAdultEmpirePreview(saved, source);
        if (page == null || original == null) return null;
        try
        {
            var package = await DiscoverAdultEmpire(page, destination, token);
            if (saved.Hls == null && !IsPlaylist(original))
            {
                var assets = package?.Files.Where(file => !file.HasSegmentedMedia &&
                    SamePlaylist(original, file.Url)).Take(2).ToArray();
                if (assets?.Length != 1 || !FileNames.Extension(assets[0].Name).Equals(
                    FileNames.Extension(saved.Name), StringComparison.OrdinalIgnoreCase)) return null;
                var direct = assets[0];
                direct.Name = saved.Name;
                direct.RelativeFolder = saved.RelativeFolder;
                return await ProbeQueuedFile(saved, direct, (file, range, cancel) =>
                    OpenAdditionalUFile(file, page, file.Url, IsAdultEmpireAsset, range, cancel), token);
            }
            var candidates = package?.Files.Where(file => IsAdultEmpireSavedPreview(file.Url) && file.Hls is { } hls &&
                (!IsAdultEmpireSavedPreview(page) || file.Url.Fragment == page.Fragment) &&
                (saved.Hls?.Variant is { } variant
                    ? variant == hls.Variant && SamePlaylist(original, hls.Playlist)
                    : MatchesLegacyTrack(original, hls)))
                .Take(2).ToArray();
            if (candidates?.Length != 1) return null;
            candidates[0].Name = saved.Name;
            candidates[0].RelativeFolder = saved.RelativeFolder;
            candidates[0].Checksum = ReadQueuedChecksum(saved);
            return candidates[0];
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or
            InvalidDataException or TimeoutException or ArgumentException)
        {
            return null;
        }

        static bool SamePlaylist(Uri original, Uri current) => current != null &&
            original.GetLeftPart(UriPartial.Path).Equals(current.GetLeftPart(UriPartial.Path), StringComparison.Ordinal);

        static bool MatchesLegacyTrack(Uri original, HlsFile current)
        {
            if (string.IsNullOrEmpty(current.Variant)) return SamePlaylist(original, current.Playlist);
            var fields = current.Variant.Split(new[] { '|' }, 5);
            return fields.Length == 4 && original.IdnHost == current.Playlist.IdnHost &&
                original.AbsolutePath.Equals(fields[3], StringComparison.Ordinal);
        }
    }

    private async Task<Uri> RenewAdultEmpirePreview(Uri source, CancellationToken token)
    {
        var query = HttpUtility.ParseQueryString(source.Query);
        string selection = source.Fragment.Substring("#preview=".Length);
        if (query["type"] != "trailer" || !int.TryParse(query["item_id"], NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id <= 0)
            throw new IOException("The saved Adult Empire preview is invalid.");
        int? scene = null;
        if (selection != "trailer")
        {
            if (!int.TryParse(selection, NumberStyles.None, CultureInfo.InvariantCulture, out int sceneId) || sceneId <= 0)
                throw new IOException("The saved Adult Empire scene is invalid.");
            scene = sceneId;
        }
        var page = new Uri(AdultEmpireOrigin, "/gw/player/?type=trailer&item_id=" + id.ToString(CultureInfo.InvariantCulture));
        var settings = await ReadAdultEmpirePreview(page, id, scene, token);
        return AdultEmpireAsset(page, Get(settings, "playlist_url"), ".m3u8") ??
            throw new IOException("Adult Empire no longer publishes the selected preview.");
    }

    private static void AddAdultEmpireImage(Package package, HashSet<Uri> known, Uri page, string link, string label)
    {
        var address = AdultEmpireAsset(page, link, ".jpg", ".jpeg", ".png", ".webp");
        if (address == null || !known.Add(address) || address.AbsolutePath.IndexOf("/nophoto_", StringComparison.OrdinalIgnoreCase) >= 0)
            return;
        string name = FileNames.Safe(package.Name + " - " + label) + FileNames.Extension(address.AbsolutePath);
        package.Files.Add(new DownloadFile { Name = name, Url = address, Category = FileCategory.Images });
    }
}
