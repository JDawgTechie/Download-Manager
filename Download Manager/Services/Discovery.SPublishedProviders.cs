using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string SpankBang = "spankbang.com";
    internal const string SqzFile = "sqzfile.com";
    private const string Spiegel = "spiegel.de";
    private static readonly Uri SpankBangWeb = new("https://www.spankbang.com/");
    private static readonly Regex SpankBangItem = Route(@"/(?<value>[a-z0-9]+)/(?:video|embed)(?:/[^/]+)?");
    private static readonly Regex SpankBangPlaylist = Route(@"/[a-z0-9-]+/playlist/[a-z0-9_-]+");
    private static readonly Regex SpankBangStream = new("""\bstream_data\s*=\s*(?<value>\{[^}]*\})""", RegexOptions.Singleline,
        TimeSpan.FromSeconds(1));
    private static readonly Regex SpankBangStreamKey = new("""\bdata-streamkey\s*=\s*["'](?<value>[a-z0-9_-]{1,300})["']""", RegexOptions.IgnoreCase);
    private static readonly Regex SpankBangQuality = new(@"\A(?:4k|[0-9]{3,4}p|m3u8)\z", RegexOptions.IgnoreCase);
    private static readonly Regex SpankBangSaved = new(@"\A#spankbang-(?<value>4k|[0-9]{3,4}p|m3u8|published)\z", RegexOptions.IgnoreCase);
    private static readonly Regex SpastePaths = Route(@"/(?:(?:site/checkPasteUrl|p)|s/[a-z0-9]{6}|r/[a-z0-9]{6})");
    private static readonly Regex SpasteSection = new("""<(?:pre|textarea|div)\b[^>]*(?:id|class)=["'][^"']*(?:paste[-_ ](?:content|links)|pasteContent|paste_body)[^"']*["'][^>]*>(?<value>[\s\S]*?)</(?:pre|textarea|div)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SpasteTextUrl = new("""https://[^\s<>"']+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SpiegelGallery = Route(@"/fotostrecke/[a-z0-9-]+-[0-9]+\.html");
    private static readonly Regex SpiegelArticle = Route(@"/(?:[^/]+/)*[^/]+\.html");
    private static readonly Regex SpiegelPicturePage = Route(@"/fotostrecke/[a-z0-9-]+-[0-9]+-bild-[0-9]+\.html");
    private static readonly Regex SpiegelOptions = new("""\bdata-settings=["'](?<value>[^"']*apiUrl[^"']*)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SpiegelMediaId = new(@"\A[a-z0-9_-]{1,100}\z", RegexOptions.IgnoreCase);
    private static readonly Regex SproutEmbed = Route(@"/embed/[a-f0-9]{18}/[a-f0-9]{16}");
    private static readonly Regex SproutWatch = Route(@"/videos/[a-f0-9]{18}");
    private static readonly Regex SproutData = new("""\b(?:var|const)\s+(?:dat|videoInfo)\s*=\s*['"](?<value>[a-zA-Z0-9+/_=-]{1,131072})['"]""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SproutToken = new(@"\A[a-z0-9_~-]{1,200}\z", RegexOptions.IgnoreCase);
    internal Func<string, CancellationToken, Task<string>> RequestSproutPassword { get; set; }

    private static bool IsSpankBang(Uri source) => IsPostVideoAddress(source, SpankBang) || IsPostVideoAddress(source, "spankbang.party");

    internal static bool IsSpankBangSource(Uri source) => IsSpankBang(source) &&
        (SpankBangItem.IsMatch(source.AbsolutePath) || SpankBangPlaylist.IsMatch(source.AbsolutePath));

    private async Task<CookieContainer> OpenSpankBangAccount(SavedAccount account, bool validate, CancellationToken token)
    {
        var jar = SCookies(account, SpankBangWeb, SpankBang);
        if (account is not { Enabled: true, Provider: SpankBang }) return jar;
        if (jar.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(account.Secret()))
                throw new IOException("Enter the SpankBang credentials or browser session.");
            var (page, html) = await ReadScopedMemberPage(SpankBangWeb, new Uri(SpankBangWeb, "users/auth?ajax=1&login=1"),
                jar, token, siteName: SpankBang);
            var login = TakefileForms.Matches(html).Cast<Match>()
                .FirstOrDefault(form => ReadHtmlAttribute(form.Groups["attributes"].Value, "id") == "auth_login_form");
            if (login == null || ShareChallenge.IsMatch(html)) throw new IOException("Sign in through the site and save the browser session.");
            var (action, fields) = ReadRegionalForm(SpankBangWeb, page, login.Value, (_, _) => true);
            if (action == null) throw new IOException("The site did not publish a compatible sign-in form.");
            fields["l_username"] = account.Name;
            fields["l_password"] = account.Secret();
            await ReadScopedMemberPage(SpankBangWeb, action, jar, token, fields, SpankBang);
            validate = true;
        }
        if (!validate) return jar;
        var (_, profile) = await ReadScopedMemberPage(SpankBangWeb, SpankBangWeb, jar, token, siteName: SpankBang);
        if (profile.IndexOf("/users/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("SpankBang did not confirm the account session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<(Uri Page, string Title, Dictionary<string, Uri> Media)> ReadSpankBang(Uri source, CookieContainer jar, CancellationToken token)
    {
        var (page, html) = await ReadScopedMemberPage(SpankBangWeb, new Uri(SpankBangWeb, source.PathAndQuery), jar, token, siteName: SpankBang);
        var media = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase);
        if (ShareChallenge.IsMatch(html)) return (page, EGalleryTitle(page, html), media);
        string published = FilePageValue(SpankBangStream, html);
        if (published.Length > 0) AddJson(ReadProviderJsonObject(published));
        if (media.Count == 0)
        {
            string key = FilePageValue(SpankBangStreamKey, html);
            string csrf = jar.GetCookies(SpankBangWeb)["sb_csrf_session"]?.Value;
            if (key.Length > 0 && !string.IsNullOrWhiteSpace(csrf))
            {
                var (_, reply) = await ReadScopedMemberPage(SpankBangWeb, new Uri(SpankBangWeb, "api/videos/stream"), jar, token,
                    new Dictionary<string, string> { ["data"] = "0", ["id"] = key, ["sb_csrf_session"] = csrf }, SpankBang, request =>
                    {
                        request.Headers.Referrer = page;
                        request.Headers.Accept.ParseAdd("application/json");
                        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                        request.Headers.TryAddWithoutValidation("X-CSRFToken", csrf);
                    });
                AddJson(ReadProviderJsonObject(reply));
            }
        }
        if (media.Count == 0)
        {
            var asset = SMediaCandidates(page, html, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
            if (asset != null) media["published"] = asset;
        }
        return (page, EGalleryTitle(page, html), media);

        void AddJson(Dictionary<string, object> data)
        {
            foreach (var item in data.Where(entry => SpankBangQuality.IsMatch(entry.Key)))
            {
                string value = item.Value as string ?? (item.Value as System.Collections.IList)?.OfType<string>().FirstOrDefault();
                var address = ReadMediaLink(page, value);
                if (IsSMediaDelivery(address, false, false)) media[item.Key] = address;
            }
        }
    }

    private async Task<IReadOnlyList<Package>> DiscoverSpankBang(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsSpankBangSource(source) || account != null && account.Provider != SpankBang) return null;
        var jar = await OpenSpankBangAccount(account, false, token);
        var packages = new List<Package>();
        if (SpankBangItem.IsMatch(source.AbsolutePath))
        {
            packages.AddRange(await ReadPackage(source));
            return packages;
        }
        if (!expand) return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<Uri>();
        for (Uri next = new(SpankBangWeb, source.PathAndQuery); next != null && visited.Add(next);)
        {
            var (page, html) = await ReadScopedMemberPage(SpankBangWeb, next, jar, token, siteName: SpankBang);
            if (ShareChallenge.IsMatch(html)) break;
            foreach (Uri address in SPageLinks(page, html).Where(IsSpankBangSource).Where(link => SpankBangItem.IsMatch(link.AbsolutePath)))
                if (seen.Add(FilePageValue(SpankBangItem, address.AbsolutePath))) packages.AddRange(await ReadPackage(address));
            next = AlphaEpisodeAnchors.Matches(html).Cast<Match>()
                .Where(tag => ReadHtmlAttribute(tag.Groups["attributes"].Value, "rel") == "next")
                .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attributes"].Value, "href")))
                .FirstOrDefault(link => IsTakefileOrigin(SpankBangWeb, link) && link.AbsolutePath == page.AbsolutePath);
        }
        return packages;

        async Task<IEnumerable<Package>> ReadPackage(Uri address)
        {
            var (page, title, media) = await ReadSpankBang(address, jar, token);
            string requested = HttpUtility.ParseQueryString(address.Query)["quality"];
            var package = new Package { Source = address, Destination = destination, Name = title, Account = account };
            foreach (var entry in media.Where(item => requested == null || item.Key.Equals(requested, StringComparison.OrdinalIgnoreCase)))
            {
                var stable = new UriBuilder(page) { Fragment = "spankbang-" + entry.Key }.Uri;
                if (IsPlaylist(entry.Value))
                {
                    var stream = await DiscoverHlsPackage(stable, entry.Value, title, destination, token, page);
                    if (stream != null) package.Files.AddRange(stream.Files);
                }
                else AddEGalleryFile(package, stable, $"{title} - {entry.Key}{FileNames.Extension(entry.Value.AbsolutePath)}");
            }
            foreach (var file in package.Files) BindFileToAccount(file, account);
            return package.Files.Count == 0 ? Enumerable.Empty<Package>() : new[] { package };
        }
    }

    private async Task<(Uri Page, Uri Delivery)> RenewSpankBang(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, SpankBang);
        var jar = await OpenSpankBangAccount(account, false, token);
        var (page, _, media) = await ReadSpankBang(file.Url, jar, token);
        string quality = FilePageValue(SpankBangSaved, file.Url.Fragment);
        if (!media.TryGetValue(quality, out var delivery)) throw new IOException("SpankBang did not renew the selected video quality.");
        return (page, delivery);
    }

    private async Task<DownloadFile> ResolveQueuedSpankBang(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != SpankBang ||
            saved.Dash != null || saved.Hds != null) return null;
        bool IsItem(Uri address) => IsSpankBangSource(address) && !SpankBangPlaylist.IsMatch(address.AbsolutePath);
        var page = IsItem(saved.Url) ? saved.Url : IsItem(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverSpankBang(page, destination, account, false, token);
        var matches = packages?.SelectMany(package => package.Files).Where(file =>
            (!SpankBangSaved.IsMatch(page.Fragment) || page.Fragment == file.Url.Fragment) &&
            (saved.Hls?.Variant is { } variant ? file.Hls?.Variant == variant :
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Hls != null)
        {
            current.Checksum = ReadQueuedChecksum(saved);
            return current;
        }
        return await ProbeQueuedFile(saved, current, async (file, range, cancel) =>
        {
            var renewed = await RenewSpankBang(file, account, cancel);
            return await OpenKFileDelivery(file, renewed.Delivery, range, cancel, renewed.Page);
        }, token, !IsItem(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private static bool IsSpaste(Uri source)
    {
        if (!IsPostVideoAddress(source, "spaste.com") || !SpastePaths.IsMatch(source.AbsolutePath)) return false;
        var query = HttpUtility.ParseQueryString(source.Query);
        return source.AbsolutePath.StartsWith("/s/", StringComparison.Ordinal) ||
            source.AbsolutePath.StartsWith("/r/", StringComparison.Ordinal) && !string.IsNullOrEmpty(query["link"]) ||
            Regex.IsMatch(query["c"] ?? "", @"\A[a-zA-Z0-9]{10}\z");
    }

    private async Task<IReadOnlyList<Package>> DiscoverSpaste(Uri source, string destination, CancellationToken token, bool allowBrowser = true)
    {
        const string site = "spaste.com";
        if (!IsSpaste(source)) return null;
        var start = JPublicAddress(source);
        var target = await ReadPRelayLocation(start, token);
        if (IsPublicRelayTarget(target, site)) return await DiscoverBundleTargets(new[] { target }, destination, token);
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        var links = new HashSet<Uri>();
        if (html != null && !ShareChallenge.IsMatch(html))
        {
            string section = FilePageValue(SpasteSection, html);
            foreach (var address in SPageLinks(page, section).Concat(SpasteTextUrl.Matches(section).Cast<Match>()
                .Select(match => ReadMediaLink(page, match.Value))))
                if (IsPublicRelayTarget(address, site)) links.Add(address);
        }
        if (links.Count == 0 && allowBrowser && RequestBrowserLink != null)
        {
            var (chosen, _) = await RequestBrowserLink(page ?? start, token);
            if (IsPublicRelayTarget(chosen, site)) links.Add(chosen);
        }
        return links.Count == 0 ? null : await DiscoverBundleTargets(links, destination, token);
    }

    private async Task<IReadOnlyList<Package>> DiscoverSpiegel(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Spiegel) || !SpiegelArticle.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Spiegel, token);
        if (html == null) return null;
        var packages = new List<Package>();
        var set = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        if (SpiegelGallery.IsMatch(page.AbsolutePath) || SpiegelPicturePage.IsMatch(page.AbsolutePath))
        {
            var pictures = new HashSet<Uri>();
            bool single = SpiegelPicturePage.IsMatch(page.AbsolutePath);
            string imagePanel = single ? Regex.Match(html, """<div\b[^>]*class=["'][^"']*\bbiga-image\b[^"']*["'][\s\S]*?<img\b(?<value>[^>]+)>""",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)).Value : html;
            foreach (Match image in SMediaTag.Matches(imagePanel))
            {
                string attrs = image.Groups["value"].Value;
                if (!image.Groups["kind"].Value.Equals("img", StringComparison.OrdinalIgnoreCase) ||
                    !single && attrs.IndexOf("data-image-el", StringComparison.OrdinalIgnoreCase) < 0) continue;
                var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "src"));
                if (!IsSDocumentImage(address) || !pictures.Add(address)) continue;
                AddEGalleryFile(set, address, $"{set.Name} - {pictures.Count:D3}{FileNames.Extension(address.AbsolutePath)}");
            }
        }
        foreach (Match settings in SpiegelOptions.Matches(html))
        {
            var options = ReadProviderJsonObject(WebUtility.HtmlDecode(settings.Groups["value"].Value));
            var api = ReadMediaLink(page, Get(options, "apiUrl"));
            string id = Get(options, "mediaId");
            if (api == null || id == null || !SpiegelMediaId.IsMatch(id)) continue;
            var endpoint = ReadMediaLink(api, api.AbsoluteUri.TrimEnd('/') + "/v2/media/" + Uri.EscapeDataString(id));
            if (!IsPublishedFileDelivery(endpoint)) continue;
            var data = await ReadSProviderJson(endpoint, token) as Dictionary<string, object>;
            if (data == null) continue;
            foreach (var video in AlfafileRows(data, "playlist"))
            {
                string title = FileNames.Safe(Get(video, "title") ?? set.Name);
                foreach (var row in AlfafileRows(video, "sources"))
                {
                    var address = ReadMediaLink(api, Get(row, "file"));
                    if (!IsSMediaDelivery(address, false, false) || IsPlaylist(address)) continue;
                    if (set.Files.Any(file => file.Url == address)) continue;
                    string quality = Get(row, "label");
                    AddEGalleryFile(set, address, title + (string.IsNullOrWhiteSpace(quality) ? "" : " - " + quality) + FileNames.Extension(address.AbsolutePath));
                }
            }
        }
        if (set.Files.Count > 0) packages.Add(set);
        return packages;
    }

    private static bool IsSproutEmbed(Uri source) => IsPostVideoAddress(source, "sproutvideo.com") && source.Host == "videos.sproutvideo.com" &&
        SproutEmbed.IsMatch(source.AbsolutePath);
    private static bool IsSproutWatch(Uri source) => IsPostVideoAddress(source, "vids.io") &&
        source.Host.EndsWith(".vids.io", StringComparison.OrdinalIgnoreCase) && SproutWatch.IsMatch(source.AbsolutePath);
    private static bool IsSproutSource(Uri source) => IsSproutEmbed(source) || IsSproutWatch(source);

    private async Task<(Uri Page, string Html)> FetchSproutPage(Uri address, CookieContainer jar, CancellationToken token,
        Dictionary<string, string> fields = null, Uri referrer = null)
    {
        if (!IsPostVideoAddress(address, "sproutvideo.com") && !IsPostVideoAddress(address, "vids.io"))
            throw new InvalidDataException("The SproutVideo page returned an invalid address.");
        var origin = new Uri(address.GetLeftPart(UriPartial.Authority));
        if (address.Scheme != "https") throw new InvalidDataException("SproutVideo requires HTTPS.");
        if (fields != null)
        {
            var session = await ReadScopedMemberPage(origin, address, jar, token, fields, "SproutVideo");
            return (session.Page, session.Html);
        }
        using var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsTakefileOrigin(origin, target)) throw new InvalidDataException("SproutVideo redirected outside the selected site.");
            if (referrer != null) request.Headers.Referrer = referrer;
        }, cookies: jar);
        return response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Forbidden
            ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
    }

    private async Task<(Uri Page, Uri Delivery, string Title, string Password)> ResolveSprout(Uri source, string password, bool allowPrompt,
        CancellationToken token)
    {
        var jar = new CookieContainer();
        var (page, html) = await FetchSproutPage(JPublicAddress(source), jar, token);
        if (html == null || ShareChallenge.IsMatch(html)) return default;

        Uri FindEmbed()
        {
            var frame = SMediaTag.Matches(html).Cast<Match>().Where(tag => tag.Groups["kind"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase))
                .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["value"].Value, "src"))).FirstOrDefault(IsSproutEmbed);
            return frame;
        }

        for (int stage = 0; stage < 4; stage++)
        {
            var form = TakefileForms.Matches(html).Cast<Match>().FirstOrDefault(match =>
                HasPublishedFormField(match.Groups["body"].Value, "password"));
            if (form != null)
            {
                if (password == null && allowPrompt && RequestSproutPassword != null)
                    password = await RequestSproutPassword(EGalleryTitle(page, html), token);
                if (string.IsNullOrEmpty(password)) return default;
                var origin = new Uri(page.GetLeftPart(UriPartial.Authority));
                var (action, fields) = ReadRegionalForm(origin, page, form.Value, (_, _) => true);
                if (action == null) return default;
                fields["password"] = password;
                (page, html) = await FetchSproutPage(action, jar, token, fields);
                if (html == null || ShareChallenge.IsMatch(html) ||
                    TakefileForms.Matches(html).Cast<Match>().Any(match => HasPublishedFormField(match.Groups["body"].Value, "password")))
                    throw new IOException("SproutVideo did not accept the video password.");
                continue;
            }
            if (!IsSproutEmbed(page) && FindEmbed() is { } embed && embed != page)
            {
                (page, html) = await FetchSproutPage(embed, jar, token, referrer: page);
                if (html == null || ShareChallenge.IsMatch(html)) return default;
                continue;
            }
            break;
        }

        var published = SMediaCandidates(page, html, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
        var download = AlphaEpisodeAnchors.Matches(html).Cast<Match>()
            .Where(tag => ReadHtmlAttribute(tag.Groups["attributes"].Value, "class").Split(' ').Contains("hd-download"))
            .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attributes"].Value, "href"))).FirstOrDefault(IsPublishedFileDelivery);
        string title = EGalleryTitle(page, html);
        string encoded = FilePageValue(SproutData, html);
        if (encoded.Length == 0) return (page, download ?? published, title, password);

        string base64 = encoded.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight((base64.Length + 3) / 4 * 4, '=');
        Dictionary<string, object> data;
        try { data = ReadProviderJsonObject(Encoding.UTF8.GetString(Convert.FromBase64String(base64))); }
        catch (FormatException) { return (page, download ?? published, title, password); }
        title = FileNames.Safe(Get(data, "title") ?? title);
        if (download != null || published != null) return (page, download ?? published, title, password);
        if (!IsArchiveFlagSet(Get(data, "hls"))) return default;
        string user = Get(data, "s3_user_hash");
        string video = Get(data, "s3_video_hash");
        string session = Get(data, "sessionID");
        if (user == null || video == null || session == null || !SproutToken.IsMatch(user) || !SproutToken.IsMatch(video) || !SproutToken.IsMatch(session))
            return default;
        var signed = Map(Map(data, "signatures"), "m");
        string policy = Get(signed, "CloudFront-Policy");
        string signature = Get(signed, "CloudFront-Signature");
        string key = Get(signed, "CloudFront-Key-Pair-Id");
        if (string.IsNullOrEmpty(policy) || string.IsNullOrEmpty(signature) || string.IsNullOrEmpty(key)) return default;
        var playlist = new Uri($"https://hls2.videos.sproutvideo.com/{user}/{video}/video/index.m3u8?Policy={Uri.EscapeDataString(policy)}" +
            $"&Signature={Uri.EscapeDataString(signature)}&Key-Pair-Id={Uri.EscapeDataString(key)}&sessionID={Uri.EscapeDataString(session)}");
        return (page, playlist, title, password);
    }

    private async Task<Package> DiscoverSprout(Uri source, string destination, CancellationToken token, bool allowPrompt = true,
        string protectedPassword = null)
    {
        if (!IsSproutSource(source)) return null;
        var (page, delivery, title, password) = await ResolveSprout(source,
            SavedAccount.ReadProtectedValue(protectedPassword), allowPrompt, token);
        if (delivery == null) return null;
        var stable = JPublicAddress(source);
        var result = IsPlaylist(delivery) ? await DiscoverHlsPackage(stable, delivery, title, destination, token, page) :
            new Package { Source = source, Destination = destination, Name = title };
        if (result == null) return null;
        if (!IsPlaylist(delivery)) AddEGalleryFile(result, stable, title + ".mp4");
        protectedPassword = password == null ? null : SavedAccount.ProtectValue(password);
        foreach (var file in result.Files) file.ProtectedSproutPassword = protectedPassword;
        return result;
    }

    private async Task<HttpResponseMessage> OpenSprout(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, delivery, _, _) = await ResolveSprout(file.Url, SavedAccount.ReadProtectedValue(file.ProtectedSproutPassword), false, token);
        if (delivery == null || IsPlaylist(delivery)) throw new IOException("SproutVideo did not renew the selected direct download.");
        return await OpenKFileDelivery(file, delivery, range, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedSprout(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null || saved.Hds != null) return null;
        var page = IsSproutSource(saved.Url) ? saved.Url : IsSproutSource(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverSprout(page, destination, token, allowPrompt: false, protectedPassword: saved.ProtectedSproutPassword);
        if (package?.Files.Any(file => file.Hls != null) == true) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null) return null;
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), OpenSprout, token,
            !IsSproutSource(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedSPublished(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || source == null || !IsPublishedFileDelivery(saved.Url)) return null;
        bool article = saved.EngineHost == "spiegelde";
        var packages = article ? await DiscoverSpiegel(source, destination, token) :
            await DiscoverSpaste(source, destination, token, allowBrowser: false);
        return await MatchQueuedSCollection(saved, source, packages, probeDirect: article, token);
    }
}
