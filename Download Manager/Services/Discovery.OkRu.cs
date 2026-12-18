using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string OkRu = "ok.ru";
    private const string OkPrime = "okprime.site";
    private const string OkStream = "okstream.im";
    private static readonly Uri OkOrigin = new("https://ok.ru/");
    private static readonly Regex OkVideo = new(@"\A/(?:video|videoembed|web-api/video/moviePlayer|live)/(?<id>[0-9]+(?:-[0-9]+)?)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OkCollection = new(@"\A/(?:(?:profile/[0-9]+/)?video)/c(?<id>[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OkPlayerTag = new("""<[^>]+\bdata-options\s*=\s*["'][^>]+>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex OkAccountToolbar = new("""\bclass\s*=\s*["'][^"']*\btoolbar_accounts\b""", RegexOptions.IgnoreCase);
    private static readonly Regex OkLastElement = new("""\bdata-last-element\s*=\s*["'](?<value>-?[0-9]+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex OkPageHash = new("""["']gwtHash["']\s*:\s*["'](?<value>[a-z0-9_.-]+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex OkRelated = new("""\bid\s*=\s*["']vp_rel_list["']""", RegexOptions.IgnoreCase);
    private static readonly Regex OkCoub = new(@"(?:coubID=|coub\.com%2Fview%2F)(?<value>[a-z0-9]+)", RegexOptions.IgnoreCase);

    internal static bool IsOkRuAddress(Uri address) => IsPostVideoAddress(address, OkRu) || IsPostVideoAddress(address, "odnoklassniki.ru");
    private static string OkVideoId(Uri address) => IsOkRuAddress(address) ? OkVideo.Match(address.AbsolutePath).Groups["id"].Value : "";

    private static CookieContainer OkCookies(SavedAccount account)
    {
        var cookies = new CookieContainer();
        if (account is { Provider: OkRu, Enabled: true })
        {
            string secret = account.Secret();
            if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter a valid OK.ru browser session.");
            ImportTakefileSession(cookies, OkOrigin, secret, OkRu);
        }
        return cookies;
    }

    private async Task CheckOkRuAccount(SavedAccount account, CancellationToken token)
    {
        var (_, html) = await ReadScopedMemberPage(OkOrigin, OkOrigin, OkCookies(account), token, siteName: "OK.ru");
        if (!OkAccountToolbar.IsMatch(html ?? "")) throw new IOException("OK.ru did not accept the saved browser session.");
        account.EngineStatus = "Browser session verified";
    }

    private static Dictionary<string, object> ReadProviderJsonObject(string value)
    {
        value = value?.TrimStart();
        if (value == null || !value.StartsWith("{", StringComparison.Ordinal)) return null;
        try { return Parse(value); }
        catch (ArgumentException) { return null; }
    }

    private async Task<(string Body, string LastElement)> PostOk(Uri address, Uri page, CookieContainer cookies,
        Dictionary<string, string> form, CancellationToken token)
    {
        if (!IsTakefileOrigin(OkOrigin, address)) throw new IOException("OK.ru returned a form outside its account site.");
        using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Referrer = page;
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        string cookie = cookies.GetCookieHeader(address);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("OK.ru is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) return default;
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (string value in values)
                try { cookies.SetCookies(address, value); }
                catch (CookieException) { }
        string body = await ReadText(response.Content, token);
        string next = response.Headers.TryGetValues("lastelem", out var elements) ? elements.FirstOrDefault() : null;
        return (body, next);
    }

    private async Task<(Uri Page, Uri Media, Uri External, string Title)> ReadOkVideo(Uri source, CookieContainer cookies, CancellationToken token)
    {
        string id = OkVideoId(source);
        if (id.Length == 0) return default;
        var address = new Uri(OkOrigin, "video/" + id);
        var (page, html) = await ReadScopedMemberPage(OkOrigin, address, cookies, token, siteName: "OK.ru",
            headers: request => request.Headers.AcceptLanguage.ParseAdd("en"));
        if (html == null) return default;
        Dictionary<string, object> metadata = null;
        foreach (Match tag in OkPlayerTag.Matches(html))
        {
            var player = Map(ReadProviderJsonObject(WebUtility.HtmlDecode(ReadHtmlAttribute(tag.Value, "data-options"))), "flashvars");
            if (player == null) continue;
            metadata = Map(player, "metadata") ?? ReadProviderJsonObject(Get(player, "metadata"));
            var endpoint = ReadMediaLink(page, Get(player, "metadataUrl"));
            if (metadata == null && IsTakefileOrigin(OkOrigin, endpoint) &&
                (endpoint.AbsolutePath == "/dk" || endpoint.AbsolutePath.StartsWith("/web-api/video/", StringComparison.OrdinalIgnoreCase)))
            {
                var (body, _) = await PostOk(endpoint, page, cookies, new() { ["st.location"] = "AutoplayLayerMovieRBlock/anonymVideo/anonym" }, token);
                metadata = ReadProviderJsonObject(body);
            }
            if (metadata != null) break;
        }

        var movie = Map(metadata, "movie");
        string title = FileNames.Safe(WebUtility.HtmlDecode(Get(movie, "title") ?? EGalleryTitle(page, html)));
        string external = Get(movie, "contentId");
        if (Get(metadata, "provider") == "USER_YOUTUBE" && Regex.IsMatch(external ?? "", @"\A[a-z0-9_-]{11}\z", RegexOptions.IgnoreCase))
            return (page, null, new Uri("https://www.youtube.com/watch?v=" + external), title);
        string coub = FilePageValue(OkCoub, html);
        if (coub.Length > 0) return (page, null, new Uri("https://coub.com/view/" + coub), title);
        if (metadata != null && metadata.TryGetValue("paymentInfo", out var payment) && payment != null)
            return (page, null, null, title);
        var delivery = ArdObjects(metadata, "videos").OrderByDescending(item => OkQuality(Get(item, "name")))
            .Select(item => ReadMediaLink(page, Get(item, "url"))).FirstOrDefault(item => item != null) ??
            ReadMediaLink(page, Get(metadata, "ondemandHls") ?? Get(metadata, "hlsManifestUrl")) ??
            HPublishedVideo(page, html).FirstOrDefault();
        return (page, delivery, null, title);
    }

    private static int OkQuality(string value) => value?.ToLowerInvariant() switch
    {
        "full" => 1080, "hd" => 720, "sd" => 480, "low" => 360, "lowest" => 240, "mobile" => 144,
        _ => 0
    };

    private static IEnumerable<string> OkCollectionVideos(Uri page, string html) =>
        MirrorAnchors.Matches(html ?? "").Cast<Match>()
            .Select(anchor => ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attrs"].Value, "href")))
            .Select(OkVideoId).Where(id => id.Length != 0).Distinct();

    private async Task<IReadOnlyList<Package>> DiscoverOkRu(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsOkRuAddress(source) || account != null && account.Provider != OkRu) return null;
        string id = OkVideoId(source);
        var collection = OkCollection.Match(source.AbsolutePath);
        if (id.Length == 0 && !collection.Success) return null;
        var cookies = OkCookies(account);
        if (id.Length > 0)
            return await DiscoverOkVideo(source, destination, account, cookies, token);

        var address = new Uri(OkOrigin, source.AbsolutePath);
        var (page, html) = await ReadScopedMemberPage(OkOrigin, address, cookies, token, siteName: "OK.ru");
        string album = "c" + collection.Groups["id"].Value;
        var ids = new HashSet<string>(OkCollectionVideos(page, html), StringComparer.Ordinal);
        string hash = FilePageValue(OkPageHash, html);
        if (source.AbsolutePath.StartsWith("/profile/", StringComparison.OrdinalIgnoreCase) && hash.Length > 0 && ids.Count > 0)
        {
            var (overlay, _) = await PostOk(new Uri(OkOrigin, "dk?cmd=PopLayerVideo"), page, cookies, new()
            {
                ["st.vpl.id"] = ids.First(), ["st._aid"] = "FriendVideo_open_album", ["st.vpl.vs"] = "album",
                ["st.vpl.albumId"] = album, ["gwt.requested"] = hash
            }, token);
            if (overlay != null)
            {
                var related = OkRelated.Match(overlay);
                if (related.Success) overlay = overlay.Substring(0, related.Index);
                ids.UnionWith(OkCollectionVideos(page, overlay));
            }
        }
        else if (hash.Length > 0)
        {
            string last = FilePageValue(OkLastElement, html);
            var endpoint = new Uri(OkOrigin, "video/" + album + "?st.cmd=anonymVideo&st.m=ALBUM&st.aid=" + album + "&st.ft=album&cmd=VideoAlbumBlock");
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 2; long.TryParse(last, out _) && cursors.Add(last); index++)
            {
                var (markup, next) = await PostOk(endpoint, page, cookies, new()
                {
                    ["fetch"] = "false", ["st.page"] = index.ToString(CultureInfo.InvariantCulture),
                    ["st.lastelem"] = last, ["gwt.requested"] = hash
                }, token);
                int count = ids.Count;
                ids.UnionWith(OkCollectionVideos(page, markup));
                if (ids.Count == count) break;
                last = next;
            }
        }
        var albumPackage = new Package { Name = EGalleryTitle(page, html), Source = source, Destination = destination, Account = account };
        foreach (string video in ids)
        {
            token.ThrowIfCancellationRequested();
            var clips = await DiscoverOkVideo(new Uri(OkOrigin, "video/" + video), destination, account, cookies, token);
            if (clips == null) continue;
            foreach (var clip in clips) albumPackage.Files.AddRange(clip.Files);
        }
        return albumPackage.Files.Count > 0 ? new[] { albumPackage } : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverOkVideo(Uri source, string destination, SavedAccount account,
        CookieContainer cookies, CancellationToken token, bool expandExternal = true)
    {
        var (page, media, external, title) = await ReadOkVideo(source, cookies, token);
        if (external != null) return expandExternal ? await DiscoverBundleTargets(new[] { external }, destination, token) : null;
        if (media == null) return null;
        bool segmented = FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase);
        var package = segmented ? await DiscoverHlsPackage(page, media, title, destination, token, page) :
            new Package { Source = page, Name = title, Destination = destination };
        if (package == null) return null;
        package.Account = account;
        if (!segmented) AddEGalleryFile(package, page, title.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? title : title + ".mp4");
        foreach (var file in package.Files) BindFileToAccount(file, account);
        return new[] { package };
    }

    private async Task<DownloadFile> ResolveQueuedOkVideo(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account != null && account.Provider != OkRu || saved.FileAccount?.Matches(account) == false ||
            saved.RequiresAccount && account == null) return null;
        var page = OkVideoId(saved.Url).Length > 0 ? saved.Url : OkVideoId(source).Length > 0 ? source : null;
        if (page == null) return null;
        var package = (await DiscoverOkVideo(page, destination, account, OkCookies(account), token, expandExternal: false))?.SingleOrDefault();
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        var previous = OkVideoId(saved.Url).Length == 0 && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenOkVideo(file, account, range, cancellation), token, previous);
    }

    private async Task<Uri> RenewOkPlaylist(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var (_, media, _, _) = await ReadOkVideo(file.Url, OkCookies(SelectBoundProviderAccount(file, account, OkRu)), token);
        if (!IsPlaylist(media)) throw new IOException("OK.ru did not renew its playlist.");
        return media;
    }

    private async Task<HttpResponseMessage> OpenOkVideo(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _, _) = await ReadOkVideo(file.Url, OkCookies(SelectBoundProviderAccount(file, account, OkRu)), token);
        if (media == null) throw new IOException("OK.ru did not publish the requested video for this session.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
