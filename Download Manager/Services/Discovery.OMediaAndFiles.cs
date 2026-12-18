using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string OkXxx = "ok.xxx";
    private const string OldGames = "old-games.com";
    private const string Omfo = "omfo.space";
    private const string OneFootball = "onefootball.com";
    private static readonly Uri OldGamesOrigin = new("https://www.old-games.com/");
    private static readonly Uri FootballOrigin = new("https://onefootball.com/");
    private static readonly Regex OkXxxPath = new(@"\A/(?:video|embed)/(?<id>[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OldGamesPath = new(@"\A/(?:getfile|getfree)/(?<id>[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OldGamesTitle = new("""<title>\s*(?<value>[^<>]+?)\s*\(Download,\s*[\d.]+\s*(?:KB|MB|GB)\)\s*</title>""", RegexOptions.IgnoreCase);
    private static readonly Regex OldGamesBytes = new(@"\b(?<value>[0-9]+(?:\.[0-9]+)?\s*(?:KB|MB|GB))\b", RegexOptions.IgnoreCase);
    private static readonly Regex OldGamesPassword = new("""\bname\s*=\s*["']acc["']""", RegexOptions.IgnoreCase);
    private static readonly Regex OldGamesWait = new(@"\bvar\s+count\s*=\s*(?<value>[0-9]+)\s*;", RegexOptions.IgnoreCase);
    private static readonly Regex OldGamesServer = new("""["'](?<value>https://[a-z0-9-]+\.old-games\.com/[^"'<>]+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex OmfoPath = new(@"\A/(?<id>[a-z0-9]{10,100})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OmfoTitle = new("""<span\b[^>]*class=["'][^"']*\btext-break\b[^"']*\bh3\b[^"']*["'][^>]*>(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex OmfoBytes = new("""<span>\s*\((?<value>[0-9][^<()]+)\)\s*</span>""", RegexOptions.IgnoreCase);
    private static readonly Regex OmfoFormMethod = new("""\bname\s*=\s*["']method["'][^>]*\bvalue\s*=\s*["']free["']""", RegexOptions.IgnoreCase);
    private static readonly Regex OmfoCsrf = new("""\bname\s*=\s*["']csrf-token["'][^>]*\bcontent\s*=\s*["'](?<value>[^"'<>]+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex OmfoTimer = new(@"(?<value>[0-9]{1,3})\s*</span>\s*Seconds", RegexOptions.IgnoreCase);
    private static readonly Regex FootballClip = new(@"\A/(?:(?<language>[a-z]{2})/)?clips/(?<id>[a-z0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FootballItem = new(@"\A#item=(?<index>[0-9]+)\z");

    private static string OldGamesId(Uri address) => IsPostVideoAddress(address, OldGames)
        ? OldGamesPath.Match(address.AbsolutePath).Groups["id"].Value : "";

    private static string OmfoId(Uri address) => (IsPostVideoAddress(address, Omfo) || IsPostVideoAddress(address, "365file.me") ||
        IsPostVideoAddress(address, "365file.net")) ? OmfoPath.Match(address.AbsolutePath).Groups["id"].Value : "";

    private static string OkXxxId(Uri address) => IsPostVideoAddress(address, OkXxx)
        ? OkXxxPath.Match(address.AbsolutePath).Groups["id"].Value : "";

    private async Task<(Uri Page, Uri Media, string Title)> ReadOkXxx(Uri source, CancellationToken token)
    {
        string id = OkXxxId(source);
        var watch = new Uri("https://ok.xxx/video/" + id + "/");
        var (page, html) = await ReadPublicVideoPost(watch, OkXxx, token);
        if (html == null || OkXxxId(page) != id) return default;
        var media = HPublishedVideo(page, html).FirstOrDefault();
        string title = EGalleryTitle(page, html).Replace(" - OK.XXX", "").Replace("Video 🌶️", "").Trim();
        return (page, media, title.Length == 0 ? id : title);
    }

    private async Task<Package> DiscoverOkXxx(Uri source, string destination, CancellationToken token)
    {
        if (OkXxxId(source).Length == 0) return null;
        var (page, media, title) = await ReadOkXxx(source, token);
        if (media == null) return null;
        string extension = FileNames.Extension(media.AbsolutePath);
        if (extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            return await DiscoverHlsPackage(page, media, title, destination, token, page);
        var package = new Package { Source = page, Destination = destination, Name = title };
        AddEGalleryFile(package, page, title + extension);
        return package;
    }

    private async Task<HttpResponseMessage> OpenOkXxx(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _) = await ReadOkXxx(file.Url, token);
        if (media == null) throw new IOException("OK.XXX did not publish the requested video.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedOHostedFile(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        bool video = saved.EngineHost == "okxxx";
        bool IsPage(Uri address) => (video ? OkXxxId(address) : OmfoId(address)).Length > 0;
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = video ? await DiscoverOkXxx(page, destination, token) : await DiscoverOmfo(page, destination, token);
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        Func<DownloadFile, Action<HttpRequestMessage, Uri>, CancellationToken, Task<HttpResponseMessage>> opener =
            video ? OpenOkXxx : (file, range, cancellation) => OpenOmfo(file, range, cancellation, allowWait: false);
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(), opener, token,
            !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private static CookieContainer OldGamesCookies(SavedAccount account)
    {
        var cookies = new CookieContainer();
        if (account is not { Enabled: true, Provider: OldGames }) return cookies;
        string code = account.Secret()?.Trim();
        if (string.IsNullOrEmpty(code) || code.Any(character => char.IsControl(character) || character is ';' or ',' or '"'))
            throw new IOException("Enter the Old Games account access code.");
        cookies.Add(OldGamesOrigin, new Cookie("acc", code, "/"));
        return cookies;
    }

    private async Task CheckOldGamesAccount(SavedAccount account, CancellationToken token)
    {
        var (_, html) = await ReadScopedMemberPage(OldGamesOrigin, new Uri(OldGamesOrigin, "getfile/10"),
            OldGamesCookies(account), token, siteName: "Old Games");
        if (string.IsNullOrEmpty(html) || OldGamesPassword.IsMatch(html))
            throw new IOException("Old Games did not accept the saved access code.");
        account.EngineStatus = "Premium account";
        account.EngineUnlimitedTraffic = true;
    }

    private async Task<Package> DiscoverOldGames(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string id = OldGamesId(source);
        if (id.Length == 0 || account != null && account.Provider != OldGames) return null;
        var (page, html) = await ReadScopedMemberPage(OldGamesOrigin, new Uri(OldGamesOrigin, "getfile/" + id),
            OldGamesCookies(account), token, siteName: "Old Games");
        string title = FilePageValue(OldGamesTitle, html);
        if (title.Length == 0) title = EGalleryTitle(page, html);
        var package = new Package { Source = page, Name = FileNames.Safe(id + "_" + title), Destination = destination, Account = account };
        AddEGalleryFile(package, page, package.Name, ParseDataHuSize(FilePageValue(OldGamesBytes, html)));
        BindFileToAccount(package.Files[0], account);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: account == null ? 2 : 0, MaximumChunks: 1);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedOldGames(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != OldGames) return null;
        var page = OldGamesId(saved.Url).Length > 0 ? saved.Url : OldGamesId(source).Length > 0 ? source : null;
        if (page == null) return null;
        var package = await DiscoverOldGames(page, destination, account, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenOldGames(file, account, range, cancellation, allowWait: false), token,
            OldGamesId(saved.Url).Length == 0 && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenOldGames(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowWait = true)
    {
        account = SelectBoundProviderAccount(file, account, OldGames);
        string id = OldGamesId(file.Url);
        bool member = account?.Provider == OldGames && account.Enabled;
        var route = new Uri(OldGamesOrigin, (member ? "getfile/" : "getfree/") + id);
        var (page, html) = await ReadScopedMemberPage(OldGamesOrigin, route, OldGamesCookies(account), token, siteName: "Old Games");
        if (html == null) throw new IOException("Old Games did not return the download page.");
        if (html.IndexOf("Download limit exceeded", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new IOException("Old Games reports that its download limit has been reached.");
        if (member && OldGamesPassword.IsMatch(html)) throw new IOException("Old Games did not accept the saved access code.");
        var media = ReadMediaLink(page, FilePageValue(OldGamesServer, html));
        media ??= ReleaseLink.Matches(html).Cast<Match>()
            .Select(link => ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attrs"].Value, "href")))
            .FirstOrDefault(link => link != null && link.AbsolutePath.Length > 4 && OldGamesId(link).Length == 0);
        if (media == null) throw new IOException("Old Games did not publish a file link for this download.");
        if (!member && int.TryParse(FilePageValue(OldGamesWait, html), out int seconds) && seconds > 0)
        {
            if (!allowWait) throw new IOException("Old Games requires its download countdown.");
            if (seconds > 900) throw new IOException("Old Games requires a longer wait before downloading.");
            await Task.Delay(TimeSpan.FromSeconds(seconds), token);
        }
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private static Uri OmfoPublicPage(Uri source) => new UriBuilder(JPublicAddress(source))
    {
        Host = IsPostVideoAddress(source, "365file.net") ? Omfo : source.Host
    }.Uri;

    private async Task<Package> DiscoverOmfo(Uri source, string destination, CancellationToken token)
    {
        if (OmfoId(source).Length == 0) return null;
        source = OmfoPublicPage(source);
        var (page, html) = await ReadPublicVideoPost(source, source.Host, token);
        if (html == null) return null;
        string name = FilePageValue(OmfoTitle, html);
        if (name.Length == 0) name = EGalleryTitle(page, html);
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(name) };
        AddEGalleryFile(package, page, name, ParseDataHuSize(FilePageValue(OmfoBytes, html)));
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenOmfo(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowWait = true)
    {
        string id = OmfoId(file.Url);
        var address = OmfoPublicPage(file.Url);
        var origin = new Uri(address.GetLeftPart(UriPartial.Authority));
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, address, jar, token, siteName: Omfo);
        var (action, values) = ReadRegionalForm(origin, page, html, (_, contents) => OmfoFormMethod.IsMatch(contents));
        if (action == null) throw new IOException("Omfo did not publish the free download form.");
        values["method"] = "free";
        (page, html) = await ReadScopedMemberPage(origin, action, jar, token, values, Omfo);
        var second = TakefileForms.Matches(html).Cast<Match>()
            .FirstOrDefault(form => ReadHtmlAttribute(form.Groups["attributes"].Value, "id") == "down_2Form");
        if (second == null) throw new IOException("Omfo did not publish its download confirmation.");
        (action, values) = ReadRegionalForm(origin, page, second.Value, (_, _) => true);
        if (action == null || ShareChallenge.IsMatch(html)) throw new IOException("Complete Omfo's download confirmation in your browser.");
        (page, html) = await ReadScopedMemberPage(origin, action, jar, token, values, Omfo);
        string csrf = FilePageValue(OmfoCsrf, html);
        if (csrf.Length == 0 || ShareChallenge.IsMatch(html)) throw new IOException("Omfo did not publish a download token.");
        if (int.TryParse(FilePageValue(OmfoTimer, html), out int countdown) && countdown > 0)
        {
            if (!allowWait) throw new IOException("Omfo requires its download countdown.");
            await Task.Delay(TimeSpan.FromSeconds(countdown), token);
        }
        jar.Add(origin, new Cookie("rqf", id, "/"));
        var (_, body) = await ReadScopedMemberPage(origin, new Uri(origin, id + "/file/generate"), jar, token, new(), Omfo, request =>
        {
            request.Headers.Referrer = page;
            request.Headers.TryAddWithoutValidation("Origin", origin.GetLeftPart(UriPartial.Authority));
            request.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            request.Headers.Accept.ParseAdd("application/json");
        });
        var delivery = ReadMediaLink(page, Get(ReadProviderJsonObject(body), "download_link"));
        if (delivery == null) throw new IOException("Omfo did not publish a file link for this download.");
        return await OpenKFileDelivery(file, delivery, range, token, page);
    }

    private static Match FootballSelection(Uri source) =>
        IsPostVideoAddress(source, OneFootball) ? FootballClip.Match(source.AbsolutePath) : null;

    private async Task<(string Title, Uri[] Assets)> ReadFootball(Uri source, CancellationToken token)
    {
        if (FootballSelection(source) is not { Success: true } selection) return default;
        string language = selection.Groups["language"].Value;
        if (language.Length == 0) language = "es";
        var endpoint = new Uri(FootballOrigin, $"proxy-web-experience/{language}/tv-hub/videos/{selection.Groups["id"].Value}");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return default;
        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
        var playlist = ArdObjects(Map(data, "videojsPlayer"), "playlist");
        var assets = playlist.SelectMany(entry => new[] { Get(entry, "poster") }.Concat(
                ArdObjects(entry, "sources").Select(video => Get(video, "src"))))
            .Select(link => ReadMediaLink(FootballOrigin, link)).Where(link => link != null).Distinct().ToArray();
        return (FileNames.Safe(Get(data, "title") ?? "OneFootball clip"), assets);
    }

    private async Task<Package> DiscoverFootball(Uri source, string destination, CancellationToken token)
    {
        if (FootballSelection(source)?.Success != true) return null;
        var (title, assets) = await ReadFootball(source, token);
        if (assets == null || assets.Length == 0) return null;
        var package = new Package { Source = source, Destination = destination, Name = title };
        for (int index = 0; index < assets.Length; index++)
        {
            var media = assets[index];
            string extension = FileNames.Extension(media.AbsolutePath);
            var page = new UriBuilder(JPublicAddress(source)) { Fragment = "item=" + index }.Uri;
            string label = title + (index == 0 ? "" : " - " + (index + 1));
            if (extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var hls = await DiscoverHlsPackage(page, media, label, destination, token, FootballOrigin);
                if (hls != null) package.Files.AddRange(hls.Files);
            }
            else AddEGalleryFile(package, page, label + extension);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<Uri> ResolveFootballItem(Uri source, CancellationToken token)
    {
        if (!int.TryParse(FootballItem.Match(source.Fragment).Groups["index"].Value, out int index)) return null;
        var (_, assets) = await ReadFootball(source, token);
        return assets != null && index < assets.Length ? assets[index] : null;
    }

    private async Task<DownloadFile> ResolveQueuedFootball(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        bool IsClip(Uri address) => FootballSelection(address)?.Success == true;
        var page = IsClip(saved.Url) ? saved.Url : IsClip(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverFootball(page, destination, token);
        if (package == null) return null;
        bool sameAsset = FootballItem.IsMatch(page.Fragment);
        if (saved.Hls != null || saved.Size == null || saved.HasEstimatedSize)
        {
            var stream = new Package();
            stream.Files.AddRange(package.Files.Where(file => !sameAsset || file.Url.Fragment == page.Fragment));
            return MatchQueuedHlsVariant(saved, stream);
        }
        var matches = package.Files.Where(file => file.Hls == null && (!sameAsset || file.Url.Fragment == page.Fragment) &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1) return null;
        return await ProbeQueuedFile(saved, matches[0], OpenFootballFile, token,
            !IsClip(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenFootballFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var media = await ResolveFootballItem(file.Url, token) ?? throw new IOException("OneFootball did not renew this asset.");
        return await OpenKFileDelivery(file, media, range, token, FootballOrigin);
    }
}
