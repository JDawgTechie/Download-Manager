using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string FlyFiles = "flyfiles.net";
    private const string FourSync = "4sync.com";
    private const string Flyfile = "flyfile.app";
    private const string Flyflv = "flyflv.com";
    private const string FocusDe = "focus.de";
    private const string Fondsfinanz = "fondsfinanz.de";
    private const string XdaDevDb = "forum.xda-developers.com";
    private static readonly Uri FlyFilesOrigin = new("https://flyfiles.net/");
    private static readonly Regex FlyFilesPath = new(@"\A/(?<id>[a-z0-9]{10})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FlyFilesMeta = new("""\bid\s*=\s*["']file_det["'][^>]*>\s*(?<name>[^<>]+?)\s+-\s+(?<size>[0-9.]+\s*[a-z]{1,4})\s*<""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FlyFilesDelivery = new("""(?:#downlink\||["'])(?<url>https://[^/"'\s]+\.flyfiles\.net/[^"'<>\s|]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FlyfilePath = new(@"\A/v/(?<id>[a-z0-9]{10,160})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex SlugToken = new(@"\A[a-zA-Z0-9_-]{1,200}\z");
    private static readonly Regex FlyflvPath = new(@"\A/movies/(?:player/)?(?<id>[0-9]{1,20})(?:/[a-z0-9_-]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FondsfinanzPath = new(@"\A/film/v[0-9]{1,20}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FocusKey = new("""videoplayer\.focus\.de/p/(?:abtest|player)/latest/tfa\.js\?key=(?<value>[a-f0-9]{1,128})""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FocusId = new("""(?:"vms_id"\s*:\s*"|contentId\s*:\s*')(?<value>[a-z0-9_-]{1,200})""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FocusMedia = new("""(?:videoUrl["']?\s*[:=]|fileUrl\s*=)\s*["'](?<url>https?://[^"'<>\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex XdaPath = new(@"\A/devdb/project/dl/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex XdaName = new(@"Filename\s*:\s*</label>\s*<div>\s*(?<value>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex XdaMd5 = new(@"MD5 Hash\s*:\s*</label>\s*<div>\s*(?<value>[a-f0-9]{32})", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex XdaSize = new(@"Size\s*:\s*</label>\s*<div>\s*(?<value>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FourSyncPath = new(@"\A/(?:file|rar|video|web/directDownload)/[a-z0-9_-]{1,200}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FourSyncName = new("""\bid=["']fileNameTextSpan["'][^>]*>(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FourSyncSize = new("""\btitle=["']Size:\s*(?<value>[^"']+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FourSyncAsset = new("""["'](?<url>https://[a-z0-9]+\.4sync\.com/download/[^"'<>\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<CookieContainer> OpenFlyFiles(SavedAccount account, CancellationToken token)
    {
        if (account is not { Provider: FlyFiles, Enabled: true }) throw new IOException("Select an enabled FlyFiles account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the FlyFiles password or session cookies.");
        var jar = new CookieContainer();
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, FlyFilesOrigin, secret, FlyFiles);
        else
            await ReadScopedMemberPage(FlyFilesOrigin, new Uri(FlyFilesOrigin, "login.html"), jar, token,
                new Dictionary<string, string> { ["user"] = account.Name, ["pass"] = secret }, FlyFiles);
        var (_, profile) = await ReadScopedMemberPage(FlyFilesOrigin, FlyFilesOrigin, jar, token, siteName: FlyFiles);
        if (profile.IndexOf("form_logout", StringComparison.OrdinalIgnoreCase) < 0 && !MemberLogoutLink.IsMatch(profile))
            throw new IOException("FlyFiles did not confirm the saved session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private static string FWebFileProvider(Uri source) => IsPostVideoAddress(source, FlyFiles) && FlyFilesPath.IsMatch(source.AbsolutePath) ? FlyFiles :
            IsPostVideoAddress(source, FourSync) && FourSyncPath.IsMatch(source.AbsolutePath) ? FourSync :
            IsPostVideoAddress(source, XdaDevDb) && XdaPath.IsMatch(source.AbsolutePath) &&
                long.TryParse(System.Web.HttpUtility.ParseQueryString(source.Query)["id"], out _) ? XdaDevDb : null;

    private async Task<Package> DiscoverFlyFilesGroup(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string site = FWebFileProvider(source);
        if (site == null || account != null && (!account.Enabled || site != account.Provider)) return null;
        var start = site == FlyFiles ? new Uri(FlyFilesOrigin, source.AbsolutePath) :
            new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var jar = account == null ? new CookieContainer() : await OpenFlyFiles(account, token);
        string name;
        string sizeLabel;
        var (page, html) = await ReadScopedMemberPage(start, start, jar, token, siteName: site);
        if (site == FlyFiles)
        {
            var metadata = FlyFilesMeta.Match(html);
            name = WebUtility.HtmlDecode(metadata.Groups["name"].Value).Trim();
            sizeLabel = metadata.Groups["size"].Value;
        }
        else
        {
            name = FilePageValue(site == FourSync ? FourSyncName : XdaName, html);
            sizeLabel = FilePageValue(site == FourSync ? FourSyncSize : XdaSize, html);
        }
        if (name.Length == 0) name = EGalleryTitle(page, html);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name), Account = account };
        AddEGalleryFile(package, page, name, ParseDataHuSize(sizeLabel));
        var file = package.Files[0];
        file.HasEstimatedSize = file.Size.HasValue && IsFFileSizeEstimate(sizeLabel);
        file.FFilePage = new PublishedFilePage(site, page, account?.Name, null);
        file.RequiresAccount = account != null;
        file.HttpPolicy = new SavedHttpPolicy(site != FlyFiles || account != null, account != null, 0, MaximumChunks: account == null ? 1 : 0);
        if (site == XdaDevDb)
        {
            string digest = FilePageValue(XdaMd5, html);
            if (digest.Length == 32) file.Checksum = digest;
        }
        return package;
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveFlyFilesGroup(PublishedFilePage saved, SavedAccount account, CancellationToken token)
    {
        Uri page = saved.Page;
        if (saved.Provider == XdaDevDb)
        {
            if (!XdaPath.IsMatch(page.AbsolutePath)) return default;
            return (new UriBuilder(page) { Query = page.Query.TrimStart('?') + "&task=get" }.Uri, null);
        }
        var jar = account == null ? new CookieContainer() : await OpenFlyFiles(account, token);
        if (saved.Provider == FlyFiles)
        {
            if (!FlyFilesPath.IsMatch(page.AbsolutePath)) return default;
            var (_, body) = account == null ? await ReadScopedMemberPage(page, page, jar, token, siteName: FlyFiles) :
                await ReadScopedMemberPage(FlyFilesOrigin, FlyFilesOrigin, jar, token,
                    new Dictionary<string, string> { ["getDownLink"] = FlyFilesPath.Match(page.AbsolutePath).Groups["id"].Value }, FlyFiles);
            return (Uri.TryCreate(WebUtility.HtmlDecode(FlyFilesDelivery.Match(body).Groups["url"].Value), UriKind.Absolute, out var address) &&
                IsPublishedFileDelivery(address) ? address : null, jar);
        }
        var (_, markup) = await ReadScopedMemberPage(page, page, jar, token, siteName: FourSync);
        return (Uri.TryCreate(WebUtility.HtmlDecode(FourSyncAsset.Match(markup).Groups["url"].Value), UriKind.Absolute, out var direct) &&
            IsPublishedFileDelivery(direct) ? direct : null, jar);
    }

    private static string FWebVideoProvider(Uri source) => IsPostVideoAddress(source, Flyfile) && FlyfilePath.IsMatch(source.AbsolutePath) ? Flyfile :
            IsPostVideoAddress(source, Flyflv) && FlyflvPath.IsMatch(source.AbsolutePath) ? Flyflv :
            IsPostVideoAddress(source, FocusDe) && source.AbsolutePath.Length > 1 &&
                FileNames.Extension(source.AbsolutePath).ToLowerInvariant() is not (".mp4" or ".webm" or ".flv" or ".m3u8") ? FocusDe :
            IsPostVideoAddress(source, Fondsfinanz) && FondsfinanzPath.IsMatch(source.AbsolutePath) ? Fondsfinanz : null;

    private async Task<DownloadFile> ResolveQueuedFWebVideo(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        string site = saved.EngineHost switch
        {
            "flyfileapp" => Flyfile,
            "flyflvcom" => Flyflv,
            "focusde" => FocusDe,
            "fondsfinanzde" => Fondsfinanz,
            _ => saved.EngineHost
        };
        bool IsPage(Uri address) => FWebVideoProvider(address) == site;
        var page = site != Flyfile && IsPage(saved.Url) ? saved.Url : null;
        if (page == null)
        {
            var descriptor = ReadProviderJsonObject(saved.EngineLink);
            var pages = ReadQueuedStreamPages(saved, source, IsPage)
                .Concat(ReadQueuedDescriptorPages(saved, IsPage))
                .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"))).Where(IsPage)
                .GroupBy(address => site == Flyfile ? FlyfilePath.Match(address.AbsolutePath).Groups["id"].Value :
                    address.PathAndQuery.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
            if (pages.Length == 1) page = pages[0].First();
        }
        if (page == null || saved.RequiresAccount) return null;
        var package = (site == Flyfile ? await DiscoverFlyfile(page, destination, token, allowBrowser: false) :
            await DiscoverFWebVideo(page, destination, token))?.SingleOrDefault();
        if (package == null) return null;
        if (site == Flyfile && TryRestoreRetainedHls(saved, package, out var rendition)) return rendition;
        if (site == Flyfile && (saved.Hls != null || IsPublishedFileDelivery(saved.Url) && IsPlaylist(saved.Url)))
            return MatchQueuedHlsVariant(saved, package);
        if (IsPublishedFileDelivery(saved.Url) && FWebVideoProvider(saved.Url) != site)
            package.Files.RemoveAll(file => file.Url.AbsolutePath != saved.Url.AbsolutePath);
        return await MatchQueuedPublishedMedia(saved, package, IsPublishedFileDelivery, token, requireName: true);
    }

    private async Task<IReadOnlyList<Package>> DiscoverFWebVideo(Uri source, string destination, CancellationToken token)
    {
        string site = FWebVideoProvider(source);
        if (site == null) return null;
        Uri start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (site == Flyfile) return await DiscoverFlyfile(start, destination, token);
        if (site == Flyflv) start = new Uri("https://www.flyflv.com/movies/" + FlyflvPath.Match(source.AbsolutePath).Groups["id"].Value);
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;
        string name = EGalleryTitle(page, html);
        var candidates = new HashSet<Uri>();
        if (site == Fondsfinanz)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(page, "/film/redirect/index?popup=1"));
            request.Headers.Referrer = page;
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location &&
                Uri.TryCreate(page, location, out var media) && IsPublishedFileDelivery(media) && IsHost(media, "amazonaws.com"))
            {
                var resolved = new UriBuilder(media) { Path = media.AbsolutePath.Replace("/index.php", "/video.mp4") }.Uri;
                candidates.Add(resolved);
            }
        }
        if (site == FocusDe)
        {
            string key = FilePageValue(FocusKey, html);
            string id = FilePageValue(FocusId, html);
            if (key.Length > 0 && id.Length > 0)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("https://media-api-prod.delight-vr.com/api/v1/content/" + id));
                request.Headers.TryAddWithoutValidation("X-Dl8-Licensekey", key);
                request.Headers.TryAddWithoutValidation("Origin", "https://www.focus.de");
                request.Headers.Referrer = new Uri("https://www.focus.de/");
                using var response = await SendForHeaders(request, token);
                if (response.IsSuccessStatusCode)
                {
                    var info = Map(Parse(await ReadText(response.Content, token)), "result");
                    if (ArdFlag(info, "isLiveVideo")) return null;
                    name = Get(info, "title") ?? name;
                    foreach (var rendition in ArdObjects(info, "videoRenditions").OrderByDescending(item => Number(item, "size") ?? 0))
                        if (Uri.TryCreate(Get(rendition, "src"), UriKind.Absolute, out var media) && IsPublishedFileDelivery(media))
                            candidates.Add(media);
                }
            }
        }
        foreach (Match match in FilmMediaReference.Matches(html).Cast<Match>().Concat(FocusMedia.Matches(html).Cast<Match>()))
            if (Uri.TryCreate(WebUtility.HtmlDecode(match.Groups["url"].Value), UriKind.Absolute, out var link) && IsPublishedFileDelivery(link))
                candidates.Add(link);
        foreach (Match tag in FlickrTags.Matches(html).Cast<Match>().Concat(FPublishedTags.Matches(html).Cast<Match>()))
        {
            string attrs = tag.Groups["attrs"].Value;
            string raw = ReadHtmlAttribute(attrs, "property") is "og:video" or "og:video:secure_url" ?
                ReadHtmlAttribute(attrs, "content") : ReadHtmlAttribute(attrs, "src");
            if (Uri.TryCreate(page, WebUtility.HtmlDecode(raw), out var link) && IsPublishedFileDelivery(link)) candidates.Add(link);
        }
        foreach (Uri media in candidates.OrderByDescending(EMediaQuality))
        {
            string extension = FileNames.Extension(media.AbsolutePath).ToLowerInvariant();
            if (extension == ".m3u8")
            {
                var stream = await DiscoverHlsPackage(page, media, name, destination, token);
                if (stream != null) return new[] { stream };
            }
            if (extension is not (".mp4" or ".webm" or ".flv")) continue;
            var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
            AddEGalleryFile(package, media, name + extension);
            package.Files[0].ProtectedHttpHeaders = ProtectSavedHttpRequest(media, new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, null);
            return new[] { package };
        }
        return null;
    }

    private async Task<Dictionary<string, object>> ReadFlyfileMetadata(Uri page, CancellationToken token)
    {
        string id = FlyfilePath.Match(page.AbsolutePath).Groups["id"].Value;
        if (id.Length == 0 || !IsPostVideoAddress(page, Flyfile)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("https://api.flyfile.app/api/public/file/" + id));
        using var response = await SendForHeaders(request, token);
        return response.IsSuccessStatusCode ? Parse(await ReadText(response.Content, token)) : null;
    }

    private async Task<Uri> ResolveFlyfilePlaylist(Uri page, Dictionary<string, object> metadata, CancellationToken token)
    {
        if (!ArdFlag(Map(metadata, "videoSettings"), "disableDownload")) return null;
        string manifestId = Get(metadata, "token") ?? FlyfilePath.Match(page.AbsolutePath).Groups["id"].Value;
        if (manifestId == null || !SlugToken.IsMatch(manifestId)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("https://api.flyfile.app/api/streaming/assign/" + manifestId));
        request.Headers.Referrer = page;
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        var result = Parse(await ReadText(response.Content, token));
        string key = Get(result, "token");
        return key != null && SlugToken.IsMatch(key) && Uri.TryCreate(Get(result, "url"), UriKind.Absolute, out var origin) &&
            IsPublishedFileDelivery(origin) ? new Uri(origin, "/hls/" + key + "/master.m3u8") : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverFlyfile(Uri page, string destination, CancellationToken token,
        bool allowBrowser = true)
    {
        var metadata = await ReadFlyfileMetadata(page, token);
        string name = Get(metadata, "name");
        if (string.IsNullOrWhiteSpace(name) || !string.Equals(Get(metadata, "status"), "READY", StringComparison.OrdinalIgnoreCase)) return null;
        var playlist = await ResolveFlyfilePlaylist(page, metadata, token);
        if (playlist != null && await DiscoverHlsPackage(page, playlist, name, destination, token, page) is { } stream)
            return new[] { stream };
        if (!ArdFlag(Map(metadata, "videoSettings"), "disableDownload") &&
            Uri.TryCreate(Get(metadata, "downloadUrl"), UriKind.Absolute, out var published) && IsPublishedFileDelivery(published) &&
            await DiscoverHttpAttachment(page, published, destination, token, IsPublishedFileDelivery,
                getOnUnsupportedHead: true, allowInline: true) is { } attachment)
            return new[] { attachment };
        if (!allowBrowser || RequestBrowserLink == null) return null;
        var (selected, _) = await RequestBrowserLink(page, token);
        if (!IsPublishedFileDelivery(selected) || selected == page) return null;
        var item = await DiscoverHttpAttachment(page, selected, destination, token, IsPublishedFileDelivery, getOnUnsupportedHead: true, allowInline: true);
        return item == null ? null : new[] { item };
    }
}
