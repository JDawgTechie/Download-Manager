using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string ShahidProvider = "shahid.mbc.net";
    internal const string ShutterstockProvider = "shutterstock.com";
    internal const string Sharemods = "sharemods.com";
    internal const string Shareplace = "shareplace.org";
    internal const string SharingWtf = "sharing.wtf";
    internal const string Silkfile = "silkfile.com";
    private const string SimShare = "simfileshare.net";
    private const string SigmaTv = "sigmatv.com";
    private static readonly Uri ShahidWeb = new("https://shahid.mbc.net/");
    private static readonly Uri ShutterstockWeb = new("https://www.shutterstock.com/");
    private static readonly Uri SimShareWeb = new("https://simfileshare.net/");
    private static readonly Regex ShahidPath = Route(@"/(?:media/video|(?:ar|en)/episode)/(?<value>[0-9]+)(?:/[^/]+)?");
    private static readonly Regex ShahidModern = Route(@"/(?:ar|en)/(?:series|movies|shows|sports)/(?:[^/]+/)*(?:series-|movie-|show-|episode-)(?<value>[0-9]+)");
    private static readonly Regex ShahidMedia = new(@"[""'](?:url|videoUrl|playbackUrl|hlsUrl|dashUrl|manifestUrl)[""']\s*:\s*""(?<double>(?:\\.|[^""\\])+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ShStockPath = Route(@"/(?:pic-[0-9]+/[a-z0-9-]+\.html|(?:[a-z]{2}/)?image-(?:photo|illustration|vector)/[a-z0-9-]+-[0-9]+)");
    private static readonly Regex SigmaTvPath = Route(@"/shows/[^/]+/episodes/[0-9]+");
    private static readonly Regex SimShareFile = Route(@"/(?:download/)?(?<value>[0-9]+)");
    private static readonly Regex SimShareFolder = Route(@"/folder/(?<value>[0-9]+)");
    private static readonly Regex SimShareTitle = new("""<h4\b[^>]*>\s*Folder:\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex ShooshVideo = Route(@"/videos/[0-9]+/[a-z0-9_-]+");
    private static readonly Regex ShareplaceOld = new(@"\A\?(?:d=)?(?<value>[a-z0-9_]+)(?:/[^&]*)?\z", RegexOptions.IgnoreCase);

    internal static bool IsShahidSource(Uri source) => IsPostVideoAddress(source, ShahidProvider) &&
        (ShahidPath.IsMatch(source.AbsolutePath) || ShahidModern.IsMatch(source.AbsolutePath));

    internal static bool IsShutterstockSource(Uri source) => IsPostVideoAddress(source, ShutterstockProvider) && ShStockPath.IsMatch(source.AbsolutePath);
    private static bool IsSimShareHost(Uri source) => IsPostVideoAddress(source, SimShare) || IsPostVideoAddress(source, "simfil.es");
    private static bool IsSimShareFile(Uri source) => IsSimShareHost(source) && SimShareFile.IsMatch(source.AbsolutePath);

    internal static bool IsShShareForAccount(Uri source, string provider) =>
        (IsStagedShareFamily(provider) || provider is Sharemods or Shareplace or SharingWtf or Silkfile or StreamA2z or StreamHb or StreamRuby or StreamWish or Subyshare or SuperVideo or TenStream or TheTube or Terabytez or TheFilesLocker or TheUserCloud or Transfaze or Tstorage or TurboVid or Ubiqfile) && AnonymousShareProvider(source) == provider;

    private static bool IsOldShareplace(Uri source) =>
        (IsPostVideoAddress(source, Shareplace) || IsPostVideoAddress(source, "shareplace.com")) &&
        source.AbsolutePath == "/" && ShareplaceOld.IsMatch(source.Query);

    private async Task<(Uri Url, string Name, long? Size)> ReadShareModsButton(Uri source, CookieContainer cookies, CancellationToken token)
    {
        var origin = new Uri("https://sharemods.com/");
        var (page, markup) = await ReadScopedMemberPage(origin, source, cookies ?? new CookieContainer(), token, siteName: Sharemods);
        if (ShareChallenge.IsMatch(markup)) return default;

        foreach (Match anchor in AlphaEpisodeAnchors.Matches(markup))
        {
            string attrs = anchor.Groups["attributes"].Value;
            string css = ReadHtmlAttribute(attrs, "class");
            string id = ReadHtmlAttribute(attrs, "id");
            if (id != "downloadbtn" && !css.Split(' ').Contains("btn-primary")) continue;
            var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
            if (address == page || !IsAnonymousDelivery(address, Sharemods)) continue;
            using var response = await OpenAnonymousShareResponse(address, Sharemods, cookies, HttpMethod.Get, null, token);
            if (HasAnonymousAttachment(response)) return AnonymousAttachment(response);
        }
        return default;
    }

    private async Task CheckShahidAccount(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, ShahidWeb, ShahidProvider);
        if (cookies.Count == 0) throw new IOException("Enter an authorized Shahid browser session.");
        var (_, page) = await ReadScopedMemberPage(ShahidWeb, new Uri(ShahidWeb, "ar/widgets.html?widget=login"), cookies, token, siteName: "Shahid");
        bool signedIn = page.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) >= 0 ||
            Regex.IsMatch(page, "\"(?:isLoggedIn|loggedIn)\"\\s*:\\s*true", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (!signedIn) throw new IOException("Shahid did not confirm the browser session.");
        account.EngineStatus = "Signed in";
    }

    private static bool IsShahidDash(Uri address) => IsPublishedFileDelivery(address) &&
        address.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);

    private static string ShahidSelection(Uri address)
    {
        if (!IsShahidSource(address)) return null;
        string id = FilePageValue(ShahidPath, address.AbsolutePath);
        if (id.Length > 0) return "episode-" + id;
        return address.AbsolutePath.TrimEnd('/').Split('/').Last();
    }

    private async Task<(Uri Page, Uri Media, string Title)> ResolveShahid(Uri source, SavedAccount account, bool needsAccount,
        CancellationToken token, bool dash = false)
    {
        var cookies = SCookies(account, ShahidWeb, ShahidProvider);
        if (needsAccount && cookies.Count == 0) throw new IOException("Select the Shahid account used to add this video.");
        var (page, html) = await ReadScopedMemberPage(ShahidWeb, new Uri(ShahidWeb, source.PathAndQuery), cookies, token, siteName: "Shahid");
        string selection = ShahidSelection(source);
        if (selection == null || !string.Equals(ShahidSelection(page), selection, StringComparison.OrdinalIgnoreCase))
            return default;
        bool Restricted(string body) => ShareChallenge.IsMatch(body) || Regex.IsMatch(body,
            """["'](?:drmProtected|requiresDrm)["']\s*:\s*true""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (Restricted(html)) return default;

        Uri PublishedDash(Uri origin, string markup) => ShahidMedia.Matches(markup).Cast<Match>()
            .Select(match => ReadMediaLink(origin, SMediaJsValue(match))).FirstOrDefault(IsShahidDash);
        var direct = dash ? PublishedDash(page, html) :
            SMediaCandidates(page, html, false, false).OrderByDescending(asset => asset.Height).FirstOrDefault().Address ?? PublishedDash(page, html);
        if (direct == null && cookies.Count > 0)
        {
            string id = FilePageValue(ShahidPath, source.AbsolutePath);
            if (id.Length == 0) id = FilePageValue(ShahidModern, source.AbsolutePath);
            if (id.Length == 0) return default;
            var playerAddress = new Uri(ShahidWeb, $"arContent/getPlayerContent-param-.id-{id}.type-player.html");
            var (playerPage, player) = await ReadScopedMemberPage(ShahidWeb, playerAddress, cookies, token, siteName: "Shahid");
            if (!string.Equals(playerPage.AbsolutePath, playerAddress.AbsolutePath, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(ShahidSelection(playerPage), selection, StringComparison.OrdinalIgnoreCase) || Restricted(player))
                return default;
            direct = dash ? PublishedDash(playerPage, player) : ShahidMedia.Matches(player).Cast<Match>()
                .Select(match => ReadMediaLink(playerPage, SMediaJsValue(match)))
                .FirstOrDefault(address => IsSMediaDelivery(address, false, false)) ?? PublishedDash(playerPage, player);
        }
        return direct == null ? default : (page, direct, EGalleryTitle(page, html));
    }

    private async Task<Package> DiscoverShahid(Uri source, string destination, SavedAccount account, CancellationToken token, bool dash = false)
    {
        if (!IsShahidSource(source) || account != null && account.Provider != ShahidProvider) return null;
        var (page, media, title) = await ResolveShahid(source, account, false, token, dash);
        if (media == null) return null;
        var package = IsShahidDash(media) ? await DiscoverDashPackage(JPublicAddress(source), media, title, destination, token)
            : IsPlaylist(media) ? await DiscoverHlsPackage(JPublicAddress(source), media, title, destination, token, page)
            : new Package { Source = source, Destination = destination, Name = title };
        if (package == null) return null;
        if (!IsPlaylist(media) && !IsShahidDash(media)) AddEGalleryFile(package, JPublicAddress(source), title + FileNames.Extension(media.AbsolutePath));
        package.Account = account;
        foreach (var file in package.Files) BindFileToAccount(file, account);
        return package;
    }

    private async Task<HttpResponseMessage> OpenShahid(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, ShahidProvider);
        var (page, target, _) = await ResolveShahid(file.Url, account, file.RequiresAccount, token);
        if (target == null || IsPlaylist(target) || IsShahidDash(target)) throw new IOException("Shahid did not renew the direct video.");
        return RequireSavedDeliverySize(await OpenKFileDelivery(file, target, range, token, page), file, "Shahid");
    }

    private async Task<DownloadFile> ResolveQueuedShahid(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != ShahidProvider ||
            saved.Hds != null) return null;
        var pages = ReadQueuedStreamPages(saved, source, IsShahidSource)
            .Concat(ReadQueuedDescriptorPages(saved, IsShahidSource))
            .GroupBy(ShahidSelection, StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (pages.Length != 1) return null;
        var page = pages[0].First();
        var package = await DiscoverShahid(page, destination, account, token, dash: saved.Dash != null);
        if (saved.Hls == null && saved.Dash == null && TryRestoreRetainedHls(saved, package, out var restored))
            return restored;
        if (package?.Files.Any(file => file.Dash != null) == true) return MatchQueuedDashTracks(saved, package);
        if (saved.Dash != null) return null;
        if (package?.Files.Any(file => file.Hls != null) == true) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null) return null;
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancel) => OpenShahid(file, account, range, cancel), token,
            !IsShahidSource(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task CheckShutterstockAccount(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, ShutterstockWeb, ShutterstockProvider);
        if (cookies.Count == 0) throw new IOException("Enter an authorized Shutterstock browser session.");
        var (_, html) = await ReadScopedMemberPage(ShutterstockWeb, new Uri(ShutterstockWeb, "account/plans"),
            cookies, token, siteName: "Shutterstock");
        if (!Regex.IsMatch(html, """\b(?:logout|signout)\b|"(?:isLoggedIn|isAuthenticated)"\s*:\s*true""",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            throw new IOException("Shutterstock did not confirm the saved browser session.");
        account.EngineStatus = "Signed in";
    }

    private static bool IsShutterstockDownload(Uri address) => IsPublishedFileDelivery(address) &&
        address.Host.Equals("download.shutterstock.com", StringComparison.OrdinalIgnoreCase) &&
        address.AbsolutePath.StartsWith("/gatekeeper/", StringComparison.OrdinalIgnoreCase);

    private async Task<(Uri Page, Uri Target, string Title)> ReadShutterstock(Uri source, SavedAccount account, bool licensed,
        CancellationToken token)
    {
        var cookies = SCookies(account, ShutterstockWeb, ShutterstockProvider);
        if (licensed && cookies.Count == 0) throw new IOException("Select the Shutterstock account used to add this asset.");
        var (page, html) = await ReadScopedMemberPage(ShutterstockWeb, new Uri(ShutterstockWeb, source.PathAndQuery),
            cookies, token, siteName: "Shutterstock");
        if (ShareChallenge.IsMatch(html)) return default;

        if (licensed)
        {
            var download = SPageLinks(page, html).FirstOrDefault(IsShutterstockDownload);
            return download == null ? default : (page, download, EGalleryTitle(page, html));
        }
        var preview = SMediaTag.Matches(html).Cast<Match>().Select(match =>
        {
            string attrs = match.Groups["value"].Value;
            if (ReadHtmlAttribute(attrs, "property") == "og:image") return ReadMediaLink(page, ReadHtmlAttribute(attrs, "content"));
            return ReadHtmlAttribute(attrs, "class").Split(' ').Contains("thumb_image") ?
                ReadMediaLink(page, ReadHtmlAttribute(attrs, "src")) : null;
        }).FirstOrDefault(address => IsSMediaDelivery(address, true, false) && FileNames.Category(address.AbsolutePath) == FileCategory.Images &&
            (IsPostVideoAddress(address, ShutterstockProvider) || address.Host == "image.shutterstock.com"));
        return preview == null ? default : (page, preview, EGalleryTitle(page, html));
    }

    private async Task<Package> DiscoverShutterstock(Uri source, string destination, SavedAccount account, CancellationToken token,
        bool allowBrowser = true)
    {
        if (!IsShutterstockSource(source) || account != null && account.Provider != ShutterstockProvider) return null;
        bool licensed = account != null;
        var (page, target, title) = await ReadShutterstock(source, account, licensed, token);
        if (target == null && licensed && allowBrowser && RequestBrowserLink != null)
        {
            var original = JPublicAddress(source);
            var (selected, _) = await RequestBrowserLink(original, token);
            if (!IsShutterstockDownload(selected)) return null;
            var attachment = await ReadShutterstockAttachment(original, selected, destination, token);
            var file = attachment?.Files.SingleOrDefault();
            if (file == null) return null;
            file.Url = original;
            file.BrowserRelayFileName = file.Name;
            file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(selected.AbsoluteUri);
            BindFileToAccount(file, account);
            attachment.Account = account;
            return attachment;
        }
        if (target == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = title, Account = account };
        string extension = FileNames.Extension(target.AbsolutePath);
        if (string.IsNullOrWhiteSpace(extension)) extension = ".jpg";
        AddEGalleryFile(package, page, title + extension);
        BindFileToAccount(package.Files.Last(), account);
        return package;
    }

    private Task<Package> ReadShutterstockAttachment(Uri asset, Uri address, string destination, CancellationToken token) =>
        DiscoverHttpAttachment(asset, address, destination, token, target => IsShutterstockDownload(target) ||
            IsPublishedFileDelivery(target) && IsHost(target, ShutterstockProvider) && !IsShutterstockSource(target),
            getOnUnsupportedHead: true);

    private async Task<HttpResponseMessage> OpenShutterstock(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, ShutterstockProvider);
        if (file.RequiresAccount && file.BrowserRelayFileName != null)
        {
            var original = JPublicAddress(file.Url);
            var cached = ReadMediaLink(original, SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery));
            if (IsShutterstockDownload(cached))
            {
                var response = await OpenShutterstockAttachment(file, cached, range, token);
                if (response.IsSuccessStatusCode || response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone))
                    return response;
                response.Dispose();
            }
            if (RequestBrowserLink == null) throw new IOException("Open Shutterstock in your browser to renew the licensed download.");
            var (selected, _) = await RequestBrowserLink(original, token);
            if (!IsShutterstockDownload(selected)) throw new IOException("Select the licensed file download from Shutterstock.");
            var attachment = await ReadShutterstockAttachment(original, selected, null, token);
            if (!MatchesBrowserRelayFile(file, attachment?.Files.SingleOrDefault()))
                throw new IOException("The browser download does not match the selected Shutterstock file.");
            var refreshed = await OpenShutterstockAttachment(file, selected, range, token);
            if (refreshed.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(selected.AbsoluteUri);
            return refreshed;
        }
        var (page, target, _) = await ReadShutterstock(file.Url, account, file.RequiresAccount, token);
        if (target == null) throw new IOException("Shutterstock did not renew the selected asset.");
        return await OpenKFileDelivery(file, target, range, token, page);
    }

    private async Task<HttpResponseMessage> OpenShutterstockAttachment(DownloadFile file, Uri address,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target) || !IsHost(target, ShutterstockProvider) || IsShutterstockSource(target))
                throw new InvalidDataException("Shutterstock redirected outside its download service.");
            range?.Invoke(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Shutterstock returned a page instead of the file.");
        }
        return RequireSavedDeliverySize(response, file, "Shutterstock");
    }

    private async Task<DownloadFile> ResolveQueuedShutterstock(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != ShutterstockProvider ||
            saved.HasSegmentedMedia) return null;
        var pages = ReadQueuedStreamPages(saved, source, IsShutterstockSource)
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        var page = IsShutterstockSource(saved.Url) ? saved.Url : pages.Length == 1 ? pages[0].First() : null;
        if (page == null) return null;
        if (account is { Enabled: true, Provider: ShutterstockProvider })
        {
            var priorDelivery = DirectHttpAddress(SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery));
            var cached = IsShutterstockDownload(priorDelivery) ? priorDelivery :
                IsShutterstockDownload(saved.Url) ? saved.Url : null;
            if (cached != null)
            {
                var attachment = await ReadShutterstockAttachment(JPublicAddress(page), cached, destination, token);
                var current = attachment?.Files.SingleOrDefault();
                if (MatchesBrowserRelayFile(saved, current))
                {
                    current.Url = JPublicAddress(page);
                    current.BrowserRelayFileName = current.Name;
                    current.Name = saved.Name;
                    current.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(cached.AbsoluteUri);
                    BindFileToAccount(current, account);
                    return await ProbeQueuedFile(saved, current, (file, range, cancel) =>
                        OpenShutterstockAttachment(file, cached, range, cancel), token);
                }
            }
        }
        var package = await DiscoverShutterstock(page, destination, account, token, allowBrowser: false);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancel) => OpenShutterstock(file, account, range, cancel), token,
            !IsShutterstockSource(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<Package> DiscoverSimShare(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsSimShareHost(source)) return null;
        var result = new Package { Source = source, Destination = destination, Name = "Sim File Share" };
        if (IsSimShareFile(source))
        {
            var file = await ReadSimShareFile(source, token);
            if (file == null) return null;
            result.Name = file.Name;
            result.Files.Add(file);
            return result;
        }
        if (!expand || !SimShareFolder.IsMatch(source.AbsolutePath)) return null;
        var pending = new Queue<(Uri Address, string Parent, bool Root)>();
        var visited = new HashSet<Uri>();
        var files = new HashSet<Uri>();
        pending.Enqueue((new Uri(SimShareWeb, source.AbsolutePath.TrimEnd('/') + "/"), null, true));
        while (pending.Count > 0)
        {
            var (address, parent, root) = pending.Dequeue();
            if (!visited.Add(address)) continue;
            var (page, html) = await ReadPublicVideoPost(address, SimShare, token);
            if (html == null) continue;
            string title = FilePageValue(SimShareTitle, html);
            if (title.Length == 0) title = EGalleryTitle(page, html);
            title = FileNames.Safe(title);
            if (root) result.Name = title;
            string path = parent == null ? title : Path.Combine(parent, title);
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                var target = ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (!IsSimShareHost(target)) continue;
                if (SimShareFolder.IsMatch(target.AbsolutePath))
                {
                    string lead = html.Substring(Math.Max(0, link.Index - 120), Math.Min(link.Index, 120));
                    if (!Regex.IsMatch(lead, @"Back to parent:\s*</strong>\s*$", RegexOptions.IgnoreCase))
                        pending.Enqueue((new Uri(SimShareWeb, target.AbsolutePath.TrimEnd('/') + "/"), path, false));
                    continue;
                }
                if (!IsSimShareFile(target)) continue;
                var canonical = SimShareAddress(target);
                if (!files.Add(canonical)) continue;
                var file = await ReadSimShareFile(canonical, token);
                if (file == null) continue;
                file.RelativeFolder = path;
                result.Files.Add(file);
            }
        }
        return result.Files.Count > 0 ? result : null;
    }

    private static Uri SimShareAddress(Uri source) => new(SimShareWeb, "download/" + FilePageValue(SimShareFile, source.AbsolutePath) + "/");

    private Task<HttpResponseMessage> OpenSimShareAddress(Uri address, Action<HttpRequestMessage, Uri> range, CancellationToken token) =>
        GetFollowing(address, token, (request, target) =>
        {
            if (!IsPostVideoAddress(target, SimShare) || target.Scheme != "https")
                throw new InvalidDataException("Sim File Share redirected outside its service.");
            range?.Invoke(request, target);
        });

    private async Task<DownloadFile> ReadSimShareFile(Uri source, CancellationToken token)
    {
        var canonical = SimShareAddress(source);
        using var response = await OpenSimShareAddress(canonical, null, token);
        if (!response.IsSuccessStatusCode) return null;
        string name = response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"');
        long? bytes = response.Content.Headers.ContentLength;
        if (response.Content.Headers.ContentType?.MediaType == "text/html")
        {
            string html = await ReadText(response.Content, token);
            var heading = Regex.Match(html, @"<h3\b[^>]*>\s*(?<name>[^<]+?)\s*\((?<size>[^)]+)\)\s*</h3>",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            if (!heading.Success || ShareChallenge.IsMatch(html)) return null;
            name = WebUtility.HtmlDecode(heading.Groups["name"].Value.Trim());
            bytes = ParseDataHuSize(heading.Groups["size"].Value);
        }
        if (string.IsNullOrWhiteSpace(name)) return null;
        return new DownloadFile
        {
            Url = canonical, Name = FileNames.Safe(name), Size = bytes, Category = FileNames.Category(name),
            HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1)
        };
    }

    private async Task<HttpResponseMessage> OpenSimShare(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var address = SimShareAddress(file.Url);
        var response = await OpenSimShareAddress(address, range, token);
        if (!response.IsSuccessStatusCode || !IsUnexpectedHtml(response, file)) return response;
        Uri download;
        using (response)
        {
            string html = await ReadText(response.Content, token);
            var page = response.RequestMessage.RequestUri;
            download = AlphaEpisodeAnchors.Matches(html).Cast<Match>().Where(anchor =>
                SendspaceText(anchor.Groups["label"].Value).Equals("Download", StringComparison.OrdinalIgnoreCase))
                .Select(anchor => ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href")))
                .FirstOrDefault(target => IsPostVideoAddress(target, SimShare) && target != page);
        }
        if (download == null) throw new IOException("Sim File Share did not publish a download button.");
        response = await OpenSimShareAddress(download, range, token);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Sim File Share returned a page instead of a file.");
        }
        return response;
    }

    private async Task<IReadOnlyList<Package>> DiscoverShooshRelay(Uri source, string destination, CancellationToken token)
    {
        const string domain = "shooshtime.com";
        if (!IsPostVideoAddress(source, domain) || !ShooshVideo.IsMatch(source.AbsolutePath)) return null;
        var target = await ReadPRelayLocation(JPublicAddress(source), token);
        if (!IsPublicRelayTarget(target, domain))
        {
            var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), domain, token);
            if (html == null) return null;
            target = ReadPublishedShortLink(page, html) ??
                SMediaTag.Matches(html).Cast<Match>().Where(tag => tag.Groups["kind"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase))
                    .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["value"].Value, "src")))
                    .FirstOrDefault(address => IsPublicRelayTarget(address, domain));
        }
        return IsPublicRelayTarget(target, domain) ? await DiscoverBundleTargets(new[] { target }, destination, token) : null;
    }

    private async Task<DownloadFile> ResolveQueuedSimShare(DownloadFile saved, CancellationToken token, Uri source = null)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia) return null;
        var page = IsSimShareFile(saved.Url) ? saved.Url : IsSimShareFile(source) ? source : null;
        if (page == null) return null;
        var file = await ReadSimShareFile(page, token);
        if (file == null || !string.Equals(saved.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
        file.RelativeFolder = saved.RelativeFolder ?? file.RelativeFolder;
        if (IsSimShareFile(saved.Url) && file.Size.HasValue)
            return RestoreIdentifiedQueuedFile(saved, file, ReadQueuedChecksum(saved));
        return await ProbeQueuedFile(saved, file, OpenSimShare, token,
            !IsSimShareFile(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}
