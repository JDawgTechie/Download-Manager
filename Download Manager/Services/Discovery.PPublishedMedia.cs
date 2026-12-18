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
    private const string Porndig = "porndig.com";
    private const string Porndoe = "porndoe.com";
    private const string Pornhd = "pornhd.com";
    private const string Pornhex = "pornhex.com";
    private const string Pornhits = "pornhits.com";
    private const string Pornhost = "pornhost.com";
    private const string Pornktube = "pornktube.com";
    private const string Pornlib = "pornlib.com";
    private const string Pornxp = "pxp.news";
    private const string RealGf = "realgfporn.com";
    private static readonly Regex RealGfPage = Route(@"/videos/[a-z0-9%_.-]+-[0-9]+\.html");
    private static readonly Regex RealGfMedia = new(
        """(?:\bfile\s*:\s*["']|\(\s*["']file["']\s*,\s*["']|[?&]file=)(?<value>https?://[^"'&<> ]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    internal const string Pornone = "pornone.com";
    private const string Pornozavr = "pornozavr.net";
    private static readonly Uri POneOrigin = new("https://pornone.com/");
    private static readonly string[] PKtubeDomains = { Pornktube, "pornktube.club", "pornktube.tv", "pornktube.vip", "pornktu.be" };
    private static readonly string[] POsDomains = { "pornos.cc", "sexmovieporn.com", "porno-austria.at", "omapornos.com" };
    private static readonly string[] PXpDomains = { Pornxp, "pornxp.net", "pornxp.cc", "pornxp.org", "pornxp.com" };
    private static readonly Regex PKtubePath = Route(@"/(?:vid|view)/(?<value>[0-9]{1,18})(?:/[\w-]+)?");
    private static readonly Regex PLibPath = Route(@"/video/[a-z0-9-]+-(?<value>[0-9]{1,18})");
    private static readonly Regex POnePath = Route(@"/(?:[a-z0-9_-]+/)+(?<value>[0-9]{1,18})");
    private static readonly Regex POsPath = Route(@"/(?:[a-z0-9-]+/[a-z0-9-]+|[0-9]+-[a-z0-9-]+)\.html");
    private static readonly Regex PZavrPath = Route(@"/video-[0-9]+-[a-z0-9-]+\.html");
    private static readonly Regex PSePath = Route(@"/videos/[a-z0-9-]+-[0-9]+\.html");
    private static readonly Regex PXpPath = Route(@"/videos/[0-9]+");
    private static readonly Regex PXpQuality = new(@"(?<value>[0-9]{3,4})\.mp4$", RegexOptions.IgnoreCase);
    private static readonly Regex PKtubeNode = new("""\bdata-n\s*=\s*["'](?<value>[a-z0-9-]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PKtubeSource = new("""\bdata-c\s*=\s*["'](?<value>[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PKtubeSegments = new(@"\A[0-9]+/[a-z0-9_-]+/[0-9]+\z", RegexOptions.IgnoreCase);
    private static readonly Regex PVideoMetaTag = new(@"<meta\b(?<attrs>[^>]+)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex POneMedia = new(
        """\bflashvars\.(?<quality>videoUrl(?:HD|Medium|Low)2?|downloadUrl)\s*=\s*["'](?<value>[^"'<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex POneSession = new(@"(?:\A|;\s*)ual=[^;\s]+", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PDigPath = Route(@"/videos/[0-9]+/[a-z0-9-]+\.html");
    private static readonly Regex PDoePath = Route(@"/(?:video(?:/embed)?/(?<value>[0-9]+)(?:/[a-z0-9-]+)?|watch/[a-z0-9-]+)");
    private static readonly Regex PHdPath = Route(@"/(?:videos/[0-9]+/[a-z0-9-]+|video/embed/[0-9]+)");
    private static readonly Regex PHexPath = Route(@"/video/(?:embed/)?[a-z0-9_-]+");
    private static readonly Regex PHitsPath = Route(@"/video/[0-9]+/[a-z0-9_-]+");
    private static readonly Regex PHostPath = Route(@"/(?:[0-9]+(?:/[0-9]+\.html)?|embed/[0-9]+)");
    private static readonly Regex PVideoId = new("""["']id["']\s*:\s*["']?(?<value>[0-9]{1,18})\b""", RegexOptions.IgnoreCase);
    private static readonly Regex PQualityMap = new(
        """["'](?<height>[0-9]{3,4})p?["']\s*:\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PPlayerSources = new(
        """(?:["']?sources["']?\s*:|videoSources\s*=)\s*(?<value>\[[^\]]{1,100000}\])""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PPlayerField = new(
        """\b(?:src|file|link|url)\s*:\s*["'](?<value>[^"'<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PHitsPayload = new(
        """(?:invideo_class\}\}\},\s*'(?<value>[^']+)'|'(?<value>[^']+)',\s*null\);\s*\}\s*else\s*\{setTimeout)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PHeight = new(@"(?<value>[0-9]{3,4})p?\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PEncodedUnicode = new(@"%u(?<value>[a-f0-9]{4})", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private sealed record PMedia(Uri Address, int Height, bool Official, long? Size);

    private static string PPublishedProvider(Uri source) =>
        IsPostVideoAddress(source, Porndig) && PDigPath.IsMatch(source.AbsolutePath) ? Porndig :
        IsPostVideoAddress(source, Porndoe) && PDoePath.IsMatch(source.AbsolutePath) ? Porndoe :
        IsPostVideoAddress(source, Pornhd) && PHdPath.IsMatch(source.AbsolutePath) ? Pornhd :
        IsPostVideoAddress(source, Pornhex) && PHexPath.IsMatch(source.AbsolutePath) ? Pornhex :
        IsPostVideoAddress(source, Pornhits) && (PHitsPath.IsMatch(source.AbsolutePath) ||
            source.AbsolutePath == "/embed.php" && PixivId.IsMatch(HttpUtility.ParseQueryString(source.Query)["id"] ?? "")) ? Pornhits :
        IsPostVideoAddress(source, Pornhost) && PHostPath.IsMatch(source.AbsolutePath) ? Pornhost :
        PKtubePath.IsMatch(source.AbsolutePath) && PKtubeDomains.Any(domain => IsPostVideoAddress(source, domain)) ? Pornktube :
        IsPostVideoAddress(source, Pornlib) && PLibPath.IsMatch(source.AbsolutePath) ? Pornlib :
        IsPornoneVideo(source) ? Pornone :
        IsPostVideoAddress(source, RealGf) && RealGfPage.IsMatch(source.AbsolutePath) ? RealGf :
        PXpPath.IsMatch(source.AbsolutePath) && PXpDomains.Any(domain => IsPostVideoAddress(source, domain)) ? Pornxp :
        IsPostVideoAddress(source, Pornozavr) && PZavrPath.IsMatch(source.AbsolutePath) ? Pornozavr :
        PSePath.IsMatch(source.AbsolutePath) && (IsPostVideoAddress(source, "porn.se") || IsPostVideoAddress(source, "sexfilmer.nu")) ? "porn.se" :
        POsPath.IsMatch(source.AbsolutePath) && POsDomains.Any(domain => IsPostVideoAddress(source, domain)) ? "pornos.cc" : null;

    internal static bool IsPornoneVideo(Uri source) =>
        (IsPostVideoAddress(source, Pornone) || IsPostVideoAddress(source, "vporn.com")) && POnePath.IsMatch(source.AbsolutePath);

    private async Task<string> OpenPornoneSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Pornone }) throw new IOException("Select a saved Pornone account.");
        string secret = account.Secret();
        var cookies = new CookieContainer();
        if (ReadSiteCookieHeader(secret, Pornone, POneOrigin.Host) is { } stored && POneSession.IsMatch(stored))
        {
            ImportTakefileSession(cookies, POneOrigin, stored, Pornone);
            await ReadScopedMemberPage(POneOrigin, POneOrigin, cookies, token, siteName: Pornone);
        }
        else
        {
            var (page, html) = await ReadScopedMemberPage(POneOrigin, new Uri(POneOrigin, "/login/"), cookies, token, siteName: Pornone);
            var (endpoint, fields) = ReadRegionalForm(POneOrigin, page, html, (_, form) =>
                HasPublishedFormField(form, "username") && HasPublishedFormField(form, "password"));
            if (endpoint == null) throw new IOException("Pornone did not publish its sign-in form.");
            fields["username"] = account.Name ?? "";
            fields["password"] = secret ?? "";
            await ReadScopedMemberPage(POneOrigin, endpoint, cookies, token, fields, Pornone);
        }
        string cookie = cookies.GetCookieHeader(POneOrigin);
        if (!POneSession.IsMatch(cookie)) throw new IOException("Pornone did not accept the saved sign-in.");
        return cookie;
    }

    private static IEnumerable<Dictionary<string, object>> PSourceRows(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Enumerable.Empty<Dictionary<string, object>>();
        try
        {
            return new JavaScriptSerializer().DeserializeObject(json) is System.Collections.IList list ?
                list.OfType<Dictionary<string, object>>() : Enumerable.Empty<Dictionary<string, object>>();
        }
        catch (ArgumentException) { return Enumerable.Empty<Dictionary<string, object>>(); }
        catch (InvalidOperationException) { return Enumerable.Empty<Dictionary<string, object>>(); }
    }

    private static string DecodePHits(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string base64 = value.Replace('А', 'A').Replace('В', 'B').Replace('С', 'C').Replace('Е', 'E').Replace('М', 'M')
            .Replace('.', '+').Replace(',', '/').Replace('~', '=');
        string decoded;
        try { decoded = Encoding.GetEncoding(28591).GetString(DecodeBundleBase64(base64)); }
        catch (FormatException) { return null; }
        decoded = PEncodedUnicode.Replace(decoded, match => ((char)int.Parse(match.Groups["value"].Value,
            NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());
        return Uri.UnescapeDataString(decoded);
    }

    private async Task<(Uri Page, string Title, PMedia Media)> ReadPPublished(Uri source, string provider, bool? playlist,
        CancellationToken token, SavedAccount account = null)
    {
        var page = JPublicAddress(source);
        string html;
        string title;
        var matches = new List<PMedia>();
        if (provider == Pornlib)
        {
            string id = FilePageValue(PLibPath, page.AbsolutePath);
            var api = new Uri("https://www.pornlib.com/player_config_json/?vid=" + id + "&aid=0&domain_id=0&embed=0&ref=null&check_speed=0");
            using var response = await GetFollowing(api, token, (request, target) =>
            {
                if (target.Scheme != "https" || !IsPostVideoAddress(target, Pornlib))
                    throw new InvalidDataException("The player configuration redirected outside the provider.");
                request.Headers.Referrer = page;
                request.Headers.Accept.ParseAdd("application/json, text/javascript, */*; q=0.01");
            });
            if (!response.IsSuccessStatusCode) return default;
            var configuration = ReadProviderJsonObject(await ReadText(response.Content, token));
            var files = Map(configuration, "files");
            title = Get(configuration, "title") ?? source.Segments.Last();
            Add(page, Get(files, "hq"), null, true, null);
            Add(page, Get(files, "lq"), null, false, null);
            return (page, title, matches.FirstOrDefault(media => playlist == null || playlist == IsPlaylist(media.Address)));
        }
        string domain = provider switch
        {
            Pornktube => PKtubeDomains.First(host => IsPostVideoAddress(source, host)),
            Pornxp => PXpDomains.First(host => IsPostVideoAddress(source, host)),
            "pornos.cc" => POsDomains.First(host => IsPostVideoAddress(source, host)),
            "porn.se" when IsPostVideoAddress(source, "sexfilmer.nu") => "sexfilmer.nu",
            _ => provider
        };
        if (provider == Pornone)
        {
            string path = source.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase)
                ? "/mature/x/" + FilePageValue(POnePath, source.AbsolutePath) : source.PathAndQuery;
            page = new Uri(POneOrigin, path);
            var cookies = new CookieContainer();
            if (account != null) ImportTakefileSession(cookies, POneOrigin, await OpenPornoneSession(account, token), Pornone);
            (page, html) = await ReadScopedMemberPage(POneOrigin, page, cookies, token, siteName: Pornone);
        }
        else (page, html) = await ReadPublicVideoPost(page, domain, token);
        if (html == null) return default;
        title = WebUtilityTitle(html, source.Segments.Last());
        if (provider == Pornktube)
        {
            string node = FilePageValue(PKtubeNode, html);
            if (node.Length > 0 && long.TryParse(FilePageValue(PKtubePath, source.AbsolutePath), out long id))
            {
                string group = (id / 1000 * 1000).ToString(CultureInfo.InvariantCulture);
                foreach (Match match in PKtubeSource.Matches(html))
                {
                    string[] parts = WebUtility.HtmlDecode(match.Groups["value"].Value).Split(';');
                    if (parts.Length < 7 || !PHeight.IsMatch(parts[1])) continue;
                    string path = string.Join("/", parts[5], parts[6], parts[4]);
                    if (!PKtubeSegments.IsMatch(path)) continue;
                    string height = FilePageValue(PHeight, parts[1]);
                    string suffix = height == "720" ? "" : "_" + height + "p";
                    Add(page, $"https://{node}.vstor.top/whpvid/{parts[5]}/{parts[6]}/{group}/{parts[4]}/{parts[4]}{suffix}.mp4",
                        height, true, null);
                }
            }
        }
        else if (provider == Pornone)
            foreach (Match media in POneMedia.Matches(html))
            {
                string quality = media.Groups["quality"].Value.ToLowerInvariant();
                Add(page, media.Groups["value"].Value, quality switch
                {
                    "videourlhd2" => "1080",
                    "videourlmedium2" => "900",
                    "videourllow2" => "800",
                    "videourlhd" => "720",
                    "videourlmedium" => "480",
                    _ => "360"
                }, true, null);
            }
        else if (provider == "pornos.cc")
            foreach (Match media in PixabayContent.Matches(html))
                Add(page, media.Groups["value"].Value.Replace(@"\/", "/"), null, true, null);
        else if (provider == Pornozavr)
            foreach (Match tag in PVideoMetaTag.Matches(html))
            {
                string attrs = tag.Groups["attrs"].Value;
                if (ReadHtmlAttribute(attrs, "property").Equals("og:video:url", StringComparison.OrdinalIgnoreCase))
                    Add(page, ReadHtmlAttribute(attrs, "content"), null, true, null);
            }
        else if (provider == Porndoe)
        {
            string id = FilePageValue(PDoePath, page.AbsolutePath);
            if (id.Length == 0) id = FilePageValue(PVideoId, html);
            if (PixivId.IsMatch(id))
            {
                var api = new Uri(page, "/service/index?device=desktop&page=video&id=" + id);
                using var request = new HttpRequestMessage(HttpMethod.Get, api);
                request.Headers.Referrer = page;
                request.Headers.Accept.ParseAdd("application/json");
                using var response = await SendForHeaders(request, token);
                if (response.IsSuccessStatusCode)
                {
                    var root = ReadProviderJsonObject(await ReadText(response.Content, token));
                    var player = Map(Map(Map(root, "payload"), "player"), "sources");
                    if (player != null)
                        foreach (var row in AlfafileRows(player, "mp4"))
                            Add(page, Get(row, "link"), Get(row, "height"), false, null);
                }
            }
        }
        else if (provider == Pornhits)
        {
            string payload = DecodePHits(FilePageValue(PHitsPayload, html));
            foreach (var item in PSourceRows(payload))
                Add(page, DecodePHits(Get(item, "video_url")), Get(item, "format") == "_hq.mp4" ? "1080" : "", false, null);
        }
        else if (provider == Porndig)
        {
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                var address = ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (!IsPostVideoAddress(address, provider) || !address.AbsolutePath.StartsWith("/download/", StringComparison.Ordinal)) continue;
                string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, " "));
                Add(page, address.AbsoluteUri, FilePageValue(PHeight, label), true, null);
            }
            if (matches.Count == 0)
            {
                var embed = PPostEmbed.Matches(html).Cast<Match>().Select(tag =>
                        ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attrs"].Value, "src")))
                    .FirstOrDefault(address => IsPostVideoAddress(address, provider) &&
                        address.AbsolutePath.IndexOf("/player/", StringComparison.OrdinalIgnoreCase) >= 0);
                if (embed != null)
                {
                    var (frame, content) = await ReadPublicVideoPost(embed, provider, token);
                    if (content != null) (page, html) = (frame, content);
                }
            }
        }

        if (provider == RealGf)
            foreach (Match field in RealGfMedia.Matches(html)) Add(page, field.Groups["value"].Value, null, false, null);
        foreach (Match field in PQualityMap.Matches(html)) Add(page, field.Groups["value"].Value, field.Groups["height"].Value, false, null);
        foreach (Match array in PPlayerSources.Matches(html))
        {
            string values = array.Groups["value"].Value;
            int before = matches.Count;
            foreach (var item in PSourceRows(values))
                Add(page, Get(item, "src") ?? Get(item, "file") ?? Get(item, "url"), Get(item, "res") ?? Get(item, "label"), false, null);
            if (matches.Count == before)
                foreach (Match field in PPlayerField.Matches(values)) Add(page, field.Groups["value"].Value, null, false, null);
        }
        foreach (Match tag in ImageAssetTag.Matches(html))
        {
            string attrs = tag.Groups["attrs"].Value;
            string kind = tag.Groups["tag"].Value.ToLowerInvariant();
            if (kind is "video" or "source")
                Add(page, ReadHtmlAttribute(attrs, "src"), ReadHtmlAttribute(attrs, "label"), false, null);
            else if (provider == Pornhost && kind == "a" && ReadHtmlAttribute(attrs, "class").Contains("download"))
                Add(page, ReadHtmlAttribute(attrs, "href"), null, true, null);
            else if (provider == Pornhost && kind == "img" && ReadHtmlAttribute(attrs, "class").Contains("image"))
                Add(page, ReadHtmlAttribute(attrs, "src"), null, false, null);
        }
        foreach (var uri in HPublishedVideo(page, html)) Add(page, uri.AbsoluteUri, null, false, null);
        if (provider == Pornhost)
            foreach (Match match in PbsPublishedUrls.Matches(html))
            {
                var url = ReadMediaLink(page, match.Value);
                if (!IsPostVideoAddress(url, Pornhost) ||
                    !(url.Host.StartsWith("file", StringComparison.OrdinalIgnoreCase) ||
                      url.Host.EndsWith(".dl.pornhost.com", StringComparison.OrdinalIgnoreCase))) continue;
                Add(page, url.AbsoluteUri, null, false, null);
            }
        var candidate = matches.Where(media => playlist == null || playlist == IsPlaylist(media.Address))
            .OrderByDescending(media => media.Official).ThenByDescending(media => media.Height)
            .ThenBy(media => IsPlaylist(media.Address)).FirstOrDefault();
        return (page, title, candidate);

        void Add(Uri parent, string raw, string quality, bool official, long? size)
        {
            var uri = ReadMediaLink(parent, raw);
            if (!IsPublishedFileDelivery(uri) || uri == parent || matches.Any(item => item.Address == uri)) return;
            string extension = FileNames.Extension(uri.AbsolutePath).ToLowerInvariant();
            if (!official && extension is not (".mp4" or ".m3u8" or ".flv" or ".webm") &&
                !(provider == Pornhost && FileNames.Category(uri.AbsolutePath) == FileCategory.Images)) return;
            if (provider == Pornxp && string.IsNullOrWhiteSpace(quality)) quality = FilePageValue(PXpQuality, uri.AbsolutePath);
            int height = int.TryParse(FilePageValue(PHeight, quality ?? ""), out int parsed) ? parsed : EMediaQuality(uri);
            matches.Add(new PMedia(uri, height, official, size));
        }
    }

    private static bool IsPlaylist(Uri address) => FileNames.Extension(address.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase);

    private async Task<DownloadFile> ResolveQueuedPVariant(DownloadFile saved, Package package, string fragment, Uri direct,
        Func<DownloadFile, CancellationToken, Task<Uri>> renew, CancellationToken token)
    {
        if (saved.Dash != null) return null;
        var variants = package?.Files.Where(file => (fragment == null || file.Url.Fragment == fragment) &&
            (saved.Hls?.Variant is { } variant ? file.Hls?.Variant == variant :
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (variants?.Length != 1) return null;
        var current = variants[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Hls != null)
        {
            current.Checksum = ReadQueuedChecksum(saved);
            return current;
        }
        return await ProbeQueuedFile(saved, current, async (file, range, cancellation) =>
            await OpenKFileDelivery(file, await renew(file, cancellation), range, cancellation, file.Url), token, direct);
    }

    private async Task<Package> DiscoverPPublished(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string provider = PPublishedProvider(source);
        if (provider == null || account != null && (provider != Pornone || account.Provider != provider)) return null;
        var (page, title, media) = await ReadPPublished(source, provider, null, token, account);
        if (media == null) return null;
        Package package;
        if (IsPlaylist(media.Address)) package = await DiscoverHlsPackage(source, media.Address, title, destination, token, page);
        else
        {
            package = new Package { Source = source, Name = title, Destination = destination };
            string extension = FileNames.Extension(media.Address.AbsolutePath);
            AddEGalleryFile(package, source, title + (extension.Length > 0 ? extension : ".mp4"), media.Size);
        }
        if (package == null) return null;
        package.Account = account;
        foreach (var file in package.Files) BindFileToAccount(file, account);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedPPublished(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != Pornone) return null;
        bool IsPage(Uri address)
        {
            if (address == null || PPublishedProvider(address) is not { } provider) return false;
            return saved.EngineHost == provider || saved.EngineHost == provider.Replace(".", "") ||
                saved.EngineHost == "pornxpnet" && provider == Pornxp ||
                saved.EngineHost == "pornktube" && provider == Pornktube;
        }
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverPPublished(page, destination, account, token);
        if (package?.Files.Any(file => file.Hls != null) == true) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        string site = PPublishedProvider(page);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenPPublished(file, site, account, range, cancellation), token,
            !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<IReadOnlyList<Package>> DiscoverPornozavrEmbed(Uri source, string destination, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Pornozavr, token);
        if (html == null) return Array.Empty<Package>();
        var frames = PPostEmbed.Matches(html).Cast<Match>()
            .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attrs"].Value, "src")))
            .Where(address => IsPublishedFileDelivery(address) && !IsPostVideoAddress(address, Pornozavr) &&
                (IsMediaDelivery(address) || address.AbsolutePath.IndexOf("/embed", StringComparison.OrdinalIgnoreCase) >= 0))
            .Take(12);
        return await DiscoverBundleTargets(frames, destination, token);
    }

    private async Task<HttpResponseMessage> OpenPPublished(DownloadFile file, string provider, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, Pornone);
        var (page, _, media) = await ReadPPublished(file.Url, provider, false, token, file.RequiresAccount ? account : null);
        if (media == null) throw new IOException("The provider no longer publishes this file.");
        return await OpenKFileDelivery(file, media.Address, range, token, page);
    }
}
