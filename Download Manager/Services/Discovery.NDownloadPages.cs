using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string NicoVideo = "nicovideo.jp";
    private const string Nima4k = "nima4k.org";
    private const string NineCloud = "9cloud.us";
    private const string NineGag = "9gag.com";
    private static readonly Uri NicoOrigin = new("https://www.nicovideo.jp/");
    private static readonly Uri NicoAccount = new("https://account.nicovideo.jp/");
    private static readonly Uri NicoApi = new("https://nvapi.nicovideo.jp/");
    private static readonly Regex NicoWatch = new(@"\A/watch/(?:sm|so|nm)?[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NicoData = new("""data-(?:api|initial)-data\s*=\s*["'](?<value>\{[^"']+\})["']""", RegexOptions.IgnoreCase);
    private static readonly Regex NimaPath = new(@"\A/(release|go)/[0-9]+(?:/[^/]+)*/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NimaArchivePassword = new("""<strong\b[^>]*>\s*(?:Passwort|Password):\s*</strong>\s*(?<value>[^<\r\n]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex NineCloudPage = new(@"\A/download/[0-9]+(?:/[0-9]+)?/?\z");
    private static readonly Regex NineCloudButtons = new("""["'](?<value>/download/fetch-buttons/[^"'<>]+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex NineCloudName = new(@">\s*Filename\s*:\s*(?<value>[^<>]+)<", RegexOptions.IgnoreCase);
    private static readonly Regex NineCloudSize = new(@">\s*Size\s*:\s*(?<value>[^<>]+)<|would make a zip of (?<value>[\d.,]+\s*[a-z]+)\b", RegexOptions.IgnoreCase);
    private static readonly Regex NineCloudSlow = new("""<a\b(?<attrs>[^>]*)>\s*Download Slow\b""", RegexOptions.IgnoreCase);
    private static readonly Regex NineCloudCdn = new("""["'](?<value>https://(?:downloads|slow)\.[^/"'<>]+/[^"'<>]+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex NineCloudWait = new(@"You cannot download until\s+(?<value>[0-9]+)\s+minutes?", RegexOptions.IgnoreCase);
    private static readonly Regex NineGagPost = new(@"\A/[\w-]+/(?<id>[\w-]{5,24})/?\z");
    private static readonly Regex NineGagConfig = new("""window\._config\s*=\s*JSON\.parse\(\s*(?<value>"(?:[^"\\]|\\.)*")\s*\)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex NineGagLink = new("""<link\b(?<attrs>[^>]*)>""", RegexOptions.IgnoreCase);

    private static bool IsNicoWatch(Uri address) => IsPostVideoAddress(address, NicoVideo) && NicoWatch.IsMatch(address.AbsolutePath);
    private static bool IsNineCloudPage(Uri address) => IsPostVideoAddress(address, NineCloud) && NineCloudPage.IsMatch(address.AbsolutePath);
    private static bool IsNineGagPost(Uri address) => IsPostVideoAddress(address, NineGag) && NineGagPost.IsMatch(address.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedNPublishedMedia(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        string provider = saved.EngineHost;
        Func<Uri, bool> isPage = provider switch
        {
            "ninecloudus" => IsNineCloudPage,
            "ninegagcom" => IsNineGagPost,
            "nonktubecom" => IsNonkWatch,
            "ntvde" => address => NVideoProvider(address) == Ntv,
            _ => address => NVideoProvider(address) == NubileFilms
        };
        var page = isPage(saved.Url) ? saved.Url : isPage(source) ? source : null;
        if (page == null) return null;
        var package = provider switch
        {
            "ninecloudus" => await DiscoverNineCloud(page, destination, token),
            "ninegagcom" => await DiscoverNineGag(page, destination, token),
            "nonktubecom" => await DiscoverNonkTube(page, destination, token),
            _ => await DiscoverNVideo(page, destination, token)
        };
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        Func<DownloadFile, Action<HttpRequestMessage, Uri>, CancellationToken, Task<HttpResponseMessage>> open = provider switch
        {
            "ninecloudus" => OpenNineCloud,
            "ninegagcom" => OpenNineGag,
            "nonktubecom" => OpenNonkTube,
            _ => (file, range, cancellation) => OpenNVideo(file, NVideoProvider(page), range, cancellation)
        };
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(), open, token,
            !isPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private static CookieContainer NicoCookies(SavedAccount account)
    {
        var jar = new CookieContainer();
        if (account?.Provider != NicoVideo) return jar;
        string secret = account.Secret();
        ImportTakefileSession(jar, NicoOrigin, secret, NicoVideo);
        ImportTakefileSession(jar, NicoAccount, secret, NicoVideo);
        return jar;
    }

    private async Task CheckNicoAccount(SavedAccount account, CancellationToken token)
    {
        var (_, html) = await ReadScopedMemberPage(NicoAccount, new Uri(NicoAccount, "my/account"),
            NicoCookies(account), token, siteName: "Niconico");
        if ((html ?? "").IndexOf("/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("Niconico did not accept the saved session cookies.");
        account.EngineStatus = "Browser session verified";
    }

    private async Task<(Uri Page, Uri Media, string Title, Action<HttpRequestMessage, Uri> Configure)> ReadNicoWatch(
        Uri source, SavedAccount account, CancellationToken token, bool requireSameWatch = false)
    {
        var jar = NicoCookies(account);
        var (page, html) = await ReadScopedMemberPage(NicoOrigin, new Uri(NicoOrigin, source.PathAndQuery),
            jar, token, siteName: "Niconico");
        if (html == null || !IsNicoWatch(page) || requireSameWatch &&
            !string.Equals(page.AbsolutePath.TrimEnd('/'), source.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return default;
        string payload = FilePageValue(NicoData, html);
        var data = payload.Length > 0 ? Parse(payload) : null;
        data = Map(Map(data, "data"), "response") ?? Map(data, "response") ?? data;
        if (Map(data, "media") == null)
        {
            string watch = page.AbsolutePath.TrimEnd('/').Split('/').Last();
            string variant = account == null ? "v3_guest" : "v3";
            var (_, json) = await ReadScopedMemberPage(NicoOrigin, new Uri(NicoOrigin, "api/watch/" + variant + "/" + watch),
                jar, token, siteName: "Niconico", headers: ConfigureNicoApi, allowMissing: true);
            if (json?.TrimStart().StartsWith("{", StringComparison.Ordinal) == true)
                data = Map(Map(Parse(json), "data"), "response") ?? data;
        }
        var video = Map(data, "video");
        string reportedId = Get(video, "id");
        if (requireSameWatch && reportedId != null &&
            !string.Equals(reportedId, page.Segments.Last().TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return default;
        var delivery = Map(Map(data, "media"), "delivery");
        var media = ReadMediaLink(page, Get(video, "contentUrl") ?? Get(delivery, "contentUri") ?? Get(delivery, "url")) ??
            HPublishedVideo(page, html).FirstOrDefault();
        string title = FileNames.Safe(Get(video, "title") ?? EGalleryTitle(page, html));
        if (media != null) return (page, media, title, null);
        var (playlist, configure) = await ReadNicoAccessPlaylist(page, data, account, token);
        return (page, playlist, title, configure);
    }

    private static void ConfigureNicoApi(HttpRequestMessage request)
    {
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-Frontend-Id", "6");
        request.Headers.TryAddWithoutValidation("X-Frontend-Version", "0");
        request.Headers.TryAddWithoutValidation("X-Niconico-Language", "ja-jp");
    }

    private async Task<(Uri Playlist, Action<HttpRequestMessage, Uri> Configure)> ReadNicoAccessPlaylist(Uri page,
        Dictionary<string, object> data, SavedAccount account, CancellationToken token)
    {
        var domand = Map(Map(data, "media"), "domand");
        string access = Get(domand, "accessRightKey");
        string tracking = Get(Map(data, "client"), "watchTrackId");
        string id = Get(Map(data, "video"), "id");
        string expectedId = page.AbsolutePath.TrimEnd('/').Split('/').Last();
        if (!string.Equals(expectedId, id, StringComparison.OrdinalIgnoreCase) ||
            access is not { Length: > 0 and <= 8192 } || access.Any(char.IsControl) || string.IsNullOrEmpty(tracking)) return default;
        var videoIds = ArdObjects(domand, "videos").Where(row => KFileTrue(row, "isAvailable"))
            .Select(row => Get(row, "id")).Where(IsNicoRendition).Distinct().Take(32).ToArray();
        string audio = ArdObjects(domand, "audios").Where(row => KFileTrue(row, "isAvailable"))
            .OrderByDescending(row => Number(row, "bitRate") ?? 0)
            .Select(row => Get(row, "id")).FirstOrDefault(IsNicoRendition);
        if (videoIds.Length == 0 || audio == null) return default;

        var endpoint = new Uri(NicoApi, "v1/watch/" + id + "/access-rights/hls?actionTrackId=" + Uri.EscapeDataString(tracking));
        var jar = new CookieContainer();
        if (account?.Provider == NicoVideo) ImportTakefileSession(jar, NicoApi, account.Secret(), NicoVideo);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Content = new StringContent(new JavaScriptSerializer().Serialize(new
        {
            outputs = videoIds.Select(videoId => new[] { videoId, audio }).ToArray()
        }), Encoding.UTF8, "application/json");
        ConfigureNicoApi(request);
        request.Headers.Referrer = page;
        request.Headers.TryAddWithoutValidation("Origin", NicoOrigin.GetLeftPart(UriPartial.Authority));
        request.Headers.TryAddWithoutValidation("X-Request-With", NicoOrigin.GetLeftPart(UriPartial.Authority));
        request.Headers.TryAddWithoutValidation("X-Access-Right-Key", access);
        string session = jar.GetCookieHeader(endpoint);
        if (session.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", session);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return default;
        string json = await ReadText(response.Content, token);
        if (!json.TrimStart().StartsWith("{", StringComparison.Ordinal)) return default;
        var playlist = ReadMediaLink(page, Get(Map(Parse(json), "data"), "contentUrl"));
        if (!IsNicoDelivery(playlist)) return default;
        var deliveryCookies = new CookieContainer();
        if (response.Headers.TryGetValues("Set-Cookie", out var updates))
            foreach (string update in updates)
                try { deliveryCookies.SetCookies(endpoint, update); }
                catch (CookieException) { }
        return (playlist, (part, target) =>
        {
            if (!IsNicoDelivery(target)) throw new InvalidDataException("Niconico redirected outside its delivery service.");
            var cookie = deliveryCookies.GetCookies(target)["domand_bid"];
            if (cookie != null) part.Headers.TryAddWithoutValidation("Cookie", cookie.Name + "=" + cookie.Value);
        });
    }

    private static bool IsNicoRendition(string value) => value is { Length: > 0 and <= 80 } &&
        value.All(character => char.IsLetterOrDigit(character) || character is '-' or '_');

    private static bool IsNicoDelivery(Uri address) =>
        IsPublishedFileDelivery(address) && IsHost(address, "domand.nicovideo.jp");

    private async Task<Package> DiscoverNicoVideo(Uri source, string destination, SavedAccount account, CancellationToken token,
        bool requireSameWatch = false)
    {
        if (!IsNicoWatch(source) || account != null && account.Provider != NicoVideo) return null;
        var (page, media, title, configure) = await ReadNicoWatch(source, account, token, requireSameWatch);
        if (media == null) return null;
        bool playlist = configure != null || IsPlaylist(media);
        var package = playlist ? await DiscoverHlsPackage(source, media, title, destination, token, page, configure) :
            new Package { Source = source, Name = title, Destination = destination };
        if (package == null) return null;
        package.Account = account;
        if (!playlist)
        {
            var extension = FileNames.Extension(media.AbsolutePath);
            AddEGalleryFile(package, source, title + (extension.Length == 0 ? ".mp4" : extension));
        }
        foreach (var file in package.Files) BindFileToAccount(file, account);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedNico(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != NicoVideo) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        if ((ArdFlag(properties, "account_required") || ArdFlag(descriptor, "account_required")) &&
            account is not { Enabled: true, Provider: NicoVideo }) return null;
        var retainedPages = ReadSavedCrawlerValues(descriptor, properties, "URL", "url", "mainlink", "URL_CONTENT",
            "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER").Select(DirectHttpAddress).Where(IsNicoWatch);
        var pages = ReadQueuedStreamPages(saved, source, IsNicoWatch).Concat(retainedPages).ToArray();
        var paths = pages.Select(address => address.AbsolutePath.TrimEnd('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (paths.Length != 1) return null;
        var page = pages[0];
        var package = await DiscoverNicoVideo(page, destination, account, token, requireSameWatch: true);
        if (package == null) return null;
        var legacyHls = saved.Hls == null ? ReadRetainedLegacyHls(saved) : Array.Empty<(Uri Playlist, Uri Referrer)>();
        if (legacyHls.Length > 1) return null;
        if (package.Files.Any(file => file.Hls != null))
        {
            if (TryRestoreRetainedHls(saved, package, out var rendition)) return rendition;
            return MatchQueuedHlsVariant(saved, package);
        }
        if (saved.Hls != null || saved.Dash != null || legacyHls.Length != 0) return null;
        var expected = !IsNicoWatch(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenNicoVideo(file, account, range, cancellation), token,
            expected, allowUnknownSize: expected != null && ReadQueuedChecksum(saved) != null);
    }

    private async Task<(Uri Playlist, Action<HttpRequestMessage, Uri> Configure)> RenewNicoPlaylist(
        DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var (_, media, _, configure) = await ReadNicoWatch(file.Url, SelectBoundProviderAccount(file, account, NicoVideo), token, requireSameWatch: true);
        if (media == null || configure == null && !IsPlaylist(media)) throw new IOException("Niconico did not renew the published playlist.");
        return (media, configure);
    }

    private async Task<HttpResponseMessage> OpenNicoVideo(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _, configure) = await ReadNicoWatch(file.Url, SelectBoundProviderAccount(file, account, NicoVideo), token, requireSameWatch: true);
        if (media == null || configure != null || IsPlaylist(media)) throw new IOException("Niconico did not publish a progressive video file.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private async Task<IReadOnlyList<Package>> DiscoverNima4k(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Nima4k) || !NimaPath.IsMatch(source.AbsolutePath)) return null;
        var (page, redirect, html) = await ReadPublishedRelay(source, Nima4k, token);
        if (redirect != null) return await DiscoverBundleTargets(new[] { redirect }, destination, token);
        if (html == null) return null;
        var links = MirrorAnchors.Matches(html).Cast<Match>()
            .Select(match => match.Groups["attrs"].Value)
            .Where(attrs => ReadHtmlAttribute(attrs, "class").Split(' ').Contains("dl-button"))
            .Select(attrs => ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"))).Where(address => address != null).Distinct();
        var targets = new List<Uri>();
        foreach (var link in links)
        {
            if (IsPostVideoAddress(link, Nima4k) && link.AbsolutePath.StartsWith("/go/", StringComparison.OrdinalIgnoreCase))
            {
                var (_, target, _) = await ReadPublishedRelay(link, Nima4k, token);
                if (target != null) targets.Add(target);
            }
            else if (!IsPostVideoAddress(link, Nima4k)) targets.Add(link);
        }
        var packages = await DiscoverBundleTargets(targets, destination, token);
        string password = FilePageValue(NimaArchivePassword, html);
        if (password is { Length: > 0 and <= 256 } && !password.Any(char.IsControl))
        {
            string protectedPassword = SavedAccount.ProtectValue(password);
            foreach (var file in packages.SelectMany(package => package.Files))
                file.ProtectedArchivePassword = protectedPassword;
        }
        return packages;
    }

    internal static string ReadNimaArchivePassword(DownloadFile file, Uri source)
    {
        string current = SavedAccount.ReadProtectedValue(file.ProtectedArchivePassword);
        if (!string.IsNullOrEmpty(current)) return current;
        if (file.EngineLink == null) return null;
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        bool IsRelease(Uri address) => IsPostVideoAddress(address, Nima4k) && NimaPath.IsMatch(address.AbsolutePath);
        var retained = ReadSavedCrawlerValues(descriptor, properties, "URL", "url", "mainlink", "URL_CONTENT",
            "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER").Select(DirectHttpAddress).Where(IsRelease);
        var releases = ReadQueuedStreamPages(file, source, IsRelease).Concat(retained).ToArray();
        if (releases.Length == 0 || releases.Where(address => address.AbsolutePath.StartsWith("/release/", StringComparison.OrdinalIgnoreCase))
            .Select(address => address.AbsolutePath.Split('/')[2]).Distinct(StringComparer.Ordinal).Skip(1).Any()) return null;
        var passwords = new[] { descriptor, properties }
            .SelectMany(fields => fields?.TryGetValue("PWLIST", out object raw) == true ? raw switch
            {
                string password => new[] { password },
                System.Collections.IList values => values.OfType<string>(),
                _ => Enumerable.Empty<string>()
            } : Enumerable.Empty<string>())
            .Where(password => password is { Length: > 0 and <= 256 } &&
            !password.Any(char.IsControl)).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return passwords.Length == 1 ? passwords[0] : null;
    }

    private async Task<Package> DiscoverNineCloud(Uri source, string destination, CancellationToken token)
    {
        if (!IsNineCloudPage(source)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), NineCloud, token);
        if (html == null || !NineCloudButtons.IsMatch(html)) return null;
        string name = FilePageValue(NineCloudName, html);
        if (name.Length == 0) name = "9cloud-" + source.AbsolutePath.Split('/')[2] + ".zip";
        var package = new Package { Source = source, Name = FileNames.Safe(name), Destination = destination };
        AddEGalleryFile(package, page, name);
        package.Files[0].Size = ParseDataHuSize(FilePageValue(NineCloudSize, html));
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenNineCloud(DownloadFile file,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var origin = new Uri("https://" + file.Url.Host + "/");
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, JPublicAddress(file.Url), jar, token, siteName: "9cloud");
        html ??= "";
        string wait = FilePageValue(NineCloudWait, html);
        if (wait.Length > 0) throw new IOException("9cloud requests a wait of " + wait + " minute(s) before downloading.");
        if (html.IndexOf("cannot download it without a subscription", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new IOException("9cloud requires a subscription for this download.");
        var next = ReadMediaLink(page, FilePageValue(NineCloudButtons, html));
        if (next == null || next.Host != origin.Host || !next.AbsolutePath.StartsWith("/download/fetch-buttons/", StringComparison.Ordinal))
            throw new IOException("9cloud did not publish its download button.");
        var (buttons, markup) = await ReadScopedMemberPage(origin, next, jar, token, siteName: "9cloud",
            headers: request => request.Headers.Referrer = page);
        markup ??= "";
        var media = ReadMediaLink(buttons, ReadHtmlAttribute(NineCloudSlow.Match(markup).Groups["attrs"].Value, "href")) ??
            ReadMediaLink(buttons, FilePageValue(NineCloudCdn, markup));
        if (media == null)
            throw new IOException("9cloud did not offer a free download for this file.");
        return await OpenKFileDelivery(file, media, range, token, buttons);
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadNineGag(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), NineGag, token);
        if (html == null) return default;
        string json = NineGagConfig.Match(html).Groups["value"].Value;
        var data = json.Length == 0 ? null : Map(Parse(new JavaScriptSerializer().Deserialize<string>(json)), "data");
        string id = NineGagPost.Match(source.AbsolutePath).Groups["id"].Value;
        var post = Map(data, "post") ?? ArdObjects(data, "posts").FirstOrDefault(item => Get(item, "id") == id);
        var images = Map(post, "images");
        Uri media = new[] { "image460sv", "image460svwm", "image700b", "image460" }
            .Select(key => ReadMediaLink(page, Get(Map(images, key), "url"))).FirstOrDefault(address => address != null);
        media ??= HPublishedVideo(page, html).FirstOrDefault();
        media ??= NineGagLink.Matches(html).Cast<Match>().Select(link => link.Groups["attrs"].Value)
            .Where(attrs => ReadHtmlAttribute(attrs, "rel").Equals("image_src", StringComparison.OrdinalIgnoreCase))
            .Select(attrs => ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"))).FirstOrDefault(address => address != null);
        return (page, media, FileNames.Safe(Get(post, "title") ?? EGalleryTitle(page, html)));
    }

    private async Task<Package> DiscoverNineGag(Uri source, string destination, CancellationToken token)
    {
        if (!IsNineGagPost(source)) return null;
        var (page, media, title) = await ReadNineGag(source, token);
        if (media == null) return null;
        string extension = FileNames.Extension(media.AbsolutePath);
        var package = new Package { Source = source, Name = title, Destination = destination };
        AddEGalleryFile(package, page, title + (extension.Length == 0 ? ".jpg" : extension));
        return package;
    }

    private async Task<HttpResponseMessage> OpenNineGag(DownloadFile file,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _) = await ReadNineGag(file.Url, token);
        if (media == null) throw new IOException("9GAG did not publish media for this post.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
