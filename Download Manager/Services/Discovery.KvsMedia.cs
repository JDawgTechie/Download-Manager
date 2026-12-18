using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string BootyExpo = "bootyexpo.net";
    private const string BoundHub = "boundhub.com";
    private const string KvsSavedRendition = "#download-manager-kvs-saved";
    private const string KvsSavedPlaylist = "#download-manager-kvs-playlist";
    private const string BoyfriendTv = "boyfriendtv.com";
    private const string Javbangers = "javbangers.com";
    private const string MulheresVip = "mulherespeladasvip.com";
    private static readonly Regex MulheresVideo = new(@"\A/(?:videos/(?:videos/(?:[0-9]+/)?[\w-]+|(?:videos/)?embed/[0-9]+)|video/[\w-]+)/?\z", RegexOptions.IgnoreCase);
    private const string BoyzTube = "boyztube.com";
    internal const string Pornbimbo = "pornbimbo.com";
    private static readonly Regex PornbimboPath = Route(@"/(?:videos?/[0-9]+(?:/[^/]+)?|embed/[0-9]+)");
    internal static bool IsPornbimboVideo(Uri source) => IsPostVideoAddress(source, Pornbimbo) && PornbimboPath.IsMatch(source.AbsolutePath);
    private const string BravoPorn = "bravoporn.com";
    private const string CamVideos = "camvideos.org";
    internal const string CamWhores = "camwhores.tv";
    private const string CamWhoresBay = "camwhoresbay.com";
    private const string CrazyPorn = "crazyporn.xxx";
    private const string DonkParty = "donkparty.com";
    private const string CartoonTube = "cartoontube.xxx";
    private static readonly string[] KvsMemberSites =
        { BootyExpo, BoundHub, BoyfriendTv, BravoPorn, CamVideos, CamWhoresBay, "camwhoreshd.com", "cwtvembeds.com" };
    private static readonly Regex CamWhoresAliases = new(
        @"\A(?:camwhores(?:[1-9]|10)\.(?:com|tv)|camlovers\.tv|cam-recorder\.net|camwhorestv\.(?:co|org)|" +
        @"camwhoresbay\.(?:adult|net|org|porn|sex|sexy|tv|webcam|wtf|xxx)|camwhorescloud\.(?:net|org|porn|tv|xxx)|" +
        @"camwhorez\.(?:com|net|porn|sex|tv|video)|(?:perfectpussy\.tv|purfectpussy\.(?:com|net|org|porn|sex|tv))|vidwhore\.com|" +
        @"camwhores\.(?:adult|agency|art|best|biz|camera|cc|click|cloud|com\.co|company|cool|dance|digital|eu|exposed|fans|film|" +
        @"global|guru|id|in|io|lol|love|media|movie|one|online|org|porn|red|rip|ru\.com|run|sc|sex|sexy|shop|show|social|store|" +
        @"stream|studio|sucks|tips|today|top|tube|tv|us\.com|vc|video|vip|watch|webcam|work|works|ws|wtf))\z", RegexOptions.CultureInvariant);
    private static readonly Regex KvsPrivateWatch = new(
        @"\A/videos/private/[a-zA-Z0-9_-]+/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CartoonTubePath = new(
        @"\A/(?:video[0-9]+/[a-zA-Z0-9-]+|embed/[0-9]+)/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex KvsWatchPath = new(
        @"\A/(?:videos/[0-9]+(?:/[^/]+)?|embed/[0-9]+)/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BoyzTubePath = new(
        @"\A/[a-z0-9-]+/watch/[a-z0-9_-]+\.html\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex KvsPublishedSource = new(
        """\bvideo(?:_[a-z0-9]+)*_url[0-9]*\b["']?\s*:\s*["'](?<src>[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KvsNumericVideo = new(
        @"\A/(?:videos|embed)/(?<id>[0-9]{1,18})(?:/|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsCamWhoresHost(Uri source) =>
        source is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(source) && CamWhoresAliases.IsMatch(source.Host.StartsWith("www.", StringComparison.Ordinal) ? source.Host.Substring(4) : source.Host);

    private static string KvsProvider(Uri source)
    {
        if (source is not { IsAbsoluteUri: true }) return null;
        string path = source.AbsolutePath;
        if (IsPostVideoAddress(source, "japan-whores.com") && KvsWatchPath.IsMatch(path)) return "japan-whores.com";
        if (IsPostVideoAddress(source, Javbangers) || IsPostVideoAddress(source, "javwhores.com"))
            return JVideoWatch.IsMatch(path) ? Javbangers : null;
        if (IsPostVideoAddress(source, MulheresVip) && MulheresVideo.IsMatch(path)) return MulheresVip;
        if (IsPostVideoAddress(source, BoyzTube) && BoyzTubePath.IsMatch(path)) return BoyzTube;
        if (IsPornbimboVideo(source)) return Pornbimbo;
        if (IsPostVideoAddress(source, CartoonTube) && CartoonTubePath.IsMatch(path)) return CartoonTube;
        if (IsPostVideoAddress(source, CrazyPorn) && KvsWatchPath.IsMatch(path)) return CrazyPorn;
        if (IsPostVideoAddress(source, DonkParty) && KvsWatchPath.IsMatch(path)) return DonkParty;
        if (IsCamWhoresHost(source) && (KvsWatchPath.IsMatch(path) || KvsPrivateWatch.IsMatch(path))) return CamWhores;
        return KvsWatchPath.IsMatch(path) ? KvsMemberSites.FirstOrDefault(site => IsPostVideoAddress(source, site)) : null;
    }

    private async Task<string> OpenKvsWebsiteSession(SavedAccount account, CancellationToken token)
    {
        string stored = MemberMediaCookie(account);
        if (stored != null) return stored;
        string password = account.Secret();
        if (!account.Enabled || string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(password)) return null;
        string provider = account.Provider;
        var origin = MemberMediaOrigin(provider);
        var cookies = new CookieContainer();
        string loginPath = provider == BoyzTube ? "/members/login.html" : provider == MulheresVip ? "/videos/login/" : provider == ThisVid ? "/login.php" : "/login/";
        var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, loginPath), cookies, token, siteName: provider);
        if (ShareChallenge.IsMatch(html) || provider == ThisVid && html.IndexOf("/captcha/logon/", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new IOException($"Complete sign-in on {provider} and save the resulting browser session.");
        var (endpoint, fields) = provider is MulheresVip or ThisVid
            ? ReadRegionalForm(origin, page, html ?? "", (_, form) =>
                HasPublishedFormField(form, "username") && HasPublishedFormField(form, "pass"))
            : TakefileLoginForm(origin, page, html, account.Name, password, exactLoginPath: loginPath);
        if (endpoint != null && provider is MulheresVip or ThisVid)
        {
            fields["username"] = account.Name;
            fields["pass"] = password;
            fields["remember_me"] = "1";
        }
        if (endpoint == null) return null;
        var (_, profile) = await ReadScopedMemberPage(origin, endpoint, cookies, token, fields, provider);
        if (!MemberLogoutLink.IsMatch(profile) && provider is Javbangers or MulheresVip or Porntn or Porntrex or TheyAreHuge or ThisVid or ThotHub)
            (_, profile) = await ReadScopedMemberPage(origin, origin, cookies, token, siteName: provider);
        return MemberLogoutLink.IsMatch(profile) ? ReadSiteCookieHeader(cookies.GetCookieHeader(origin), provider, origin.Host) : null;
    }

    private async Task CheckKvsWebsiteAccount(SavedAccount account, CancellationToken token)
    {
        string cookie = await OpenKvsWebsiteSession(account, token);
        if (cookie == null) throw new IOException($"{account.Provider} did not accept the saved login.");
        await CheckMemberMediaAccount(account, cookie, token);
    }

    private async Task<(Uri Page, Package Package)> ReadKvsVideo(Uri source, string provider, string cookie, CancellationToken token)
    {
        var origin = MemberMediaOrigin(provider) ?? new Uri("https://www." + provider + "/");
        var watch = new Uri(origin, source.PathAndQuery);
        using var response = await ReadMemberMediaResponse(watch, provider, cookie, HttpMethod.Get, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html")
            return await ReadCamVideosWatchPage(source, provider, cookie, token);
        var page = response.RequestMessage.RequestUri;
        string id = KvsNumericVideo.Match(source.AbsolutePath).Groups["id"].Value;
        if (provider is (BootyExpo or BoundHub or BravoPorn or CamVideos or CamWhores or CamWhoresBay or CrazyPorn) &&
            id.Length > 0 && KvsNumericVideo.Match(page.AbsolutePath).Groups["id"].Value != id) return default;
        if (provider == BoyzTube && (KvsProvider(page) != BoyzTube ||
            !string.Equals(page.Segments.Last(), source.Segments.Last(), StringComparison.OrdinalIgnoreCase))) return default;
        string html = await ReadText(response.Content, token);
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        var package = new Package { Source = watch, Name = FileNames.Safe(title.Length > 0 ? title : page.Segments.Last().Trim('/')) };
        var seen = new HashSet<Uri>();
        var configure = KvsUsesMemberPlaylists(provider) ? KvsPlaylistHeaders(provider, cookie) : null;
        var embeds = await AddPublicPostMedia(package, page, html, provider, seen, token, configure: configure);
        await AddKvsPublishedSources(package, page, html, provider, seen, token, configure);
        if (package.Files.Count == 0)
        {
            foreach (var player in embeds.Where(address => KvsProvider(address) == provider &&
                address.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase) &&
                (!KvsKeepsDirectChoices(provider) || id.Length == 0 ||
                    KvsNumericVideo.Match(address.AbsolutePath).Groups["id"].Value == id)).Take(4))
            {
                using var embedded = await ReadMemberMediaResponse(player, provider, cookie, HttpMethod.Get, token,
                    (request, _) => request.Headers.Referrer = page);
                if (!embedded.IsSuccessStatusCode || embedded.Content.Headers.ContentType?.MediaType != "text/html") continue;
                var embed = embedded.RequestMessage.RequestUri;
                string markup = await ReadText(embedded.Content, token);
                await AddPublicPostMedia(package, embed, markup, provider, seen, token, configure: configure);
                await AddKvsPublishedSources(package, embed, markup, provider, seen, token, configure);
                foreach (var stream in package.Files.Where(file => file.Hls != null))
                    stream.Hls = stream.Hls with { Referrer = embed };
                if (package.Files.Count > 0) return (embed, package);
            }
        }
        return package.Files.Count == 0 && provider == CamVideos && source.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase)
            ? await ReadCamVideosWatchPage(source, provider, cookie, token) : (page, package);
    }

    private Task<(Uri Page, Package Package)> ReadCamVideosWatchPage(Uri source, string provider, string cookie, CancellationToken token)
    {
        if (provider != CamVideos || !source.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase) ||
            KvsNumericVideo.Match(source.AbsolutePath) is not { Success: true } embedded)
            return Task.FromResult<(Uri Page, Package Package)>(default);
        var watch = new Uri(MemberMediaOrigin(provider), "videos/" + embedded.Groups["id"].Value + "/");
        return ReadKvsVideo(watch, provider, cookie, token);
    }

    private async Task AddKvsPublishedSources(Package package, Uri page, string markup, string provider,
        HashSet<Uri> seen, CancellationToken token, Action<HttpRequestMessage, Uri> configure)
    {
        foreach (Match sourceTag in KvsPublishedSource.Matches(markup))
        {
            string value = sourceTag.Groups["src"].Value;
            const string wrappedUrl = "function/0/";
            if (value.StartsWith(wrappedUrl, StringComparison.OrdinalIgnoreCase)) value = value.Substring(wrappedUrl.Length);
            if (!value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !value.StartsWith("//", StringComparison.Ordinal)) continue;
            await AddPostVideoResource(package, PublicPostMediaLink(page, value, provider), seen, token, referrer: page, configure: configure);
        }
    }

    private async Task<Package> DiscoverKvsVideo(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string provider = KvsProvider(source);
        if (provider == null || account != null && account.Provider != provider) return null;
        string cookie = await KvsDownloadCookie(account, token);
        if (cookie == null && (account != null || KvsPrivateWatch.IsMatch(source.AbsolutePath))) return null;
        var (_, package) = await ReadKvsVideo(source, provider, cookie, token);
        var direct = package?.Files.Where(candidate => candidate.Category == FileCategory.Video &&
            candidate.Hls == null && IsPostVideoAddress(candidate.Url, provider))
            .Take(KvsKeepsDirectChoices(provider) ? int.MaxValue : 1).ToArray();
        if (direct is not { Length: > 0 } && (!KvsUsesPublicPlaylists(provider) || cookie != null && !KvsUsesMemberPlaylists(provider) ||
            package?.Files.Any(candidate => candidate.Hls != null) != true)) return null;
        package.Destination = destination;
        package.Account = account;
        var streams = KvsUsesPublicPlaylists(provider) && (cookie == null || KvsUsesMemberPlaylists(provider))
            ? package.Files.Where(candidate => candidate.Hls != null).ToArray() : Array.Empty<DownloadFile>();
        package.Files.Clear();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in direct ?? Array.Empty<DownloadFile>())
        {
            if (KvsKeepsDirectChoices(provider))
            {
                file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(file.Url.AbsoluteUri);
                string title = Path.GetFileNameWithoutExtension(file.Name);
                string extension = FileNames.Extension(file.Name);
                for (int number = 2; !names.Add(file.Name); number++) file.Name = $"{title} ({number}){extension}";
            }
            file.Url = package.Source;
            file.RequiresAccount = cookie != null;
            if (cookie != null) file.MemberVideoAccount = new DownloadAccount(provider, account.Name);
            package.Files.Add(file);
        }
        var watch = new UriBuilder(package.Source) { Fragment = KvsSavedPlaylist.Substring(1) }.Uri;
        foreach (var stream in streams)
        {
            stream.Url = watch;
            stream.RequiresAccount = cookie != null;
            if (cookie != null) stream.MemberVideoAccount = new DownloadAccount(provider, account.Name);
            package.Files.Add(stream);
        }
        return package;
    }

    private async Task<HttpResponseMessage> OpenKvsVideo(DownloadFile file, string provider, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.MemberVideoAccount?.Matches(account) == false || file.FileAccount?.Matches(account) == false)
            throw new IOException($"Select the saved {provider} account for this video.");
        string cookie = null;
        if (file.RequiresAccount && account?.Provider == provider)
            cookie = await KvsDownloadCookie(account, token);
        if (file.RequiresAccount && cookie == null) throw new IOException($"Select an authorized {provider} browser session.");
        var (page, package) = await ReadKvsVideo(file.Url, provider, cookie, token);
        var media = package?.Files.FirstOrDefault(candidate => candidate.Hls == null && candidate.Name == file.Name &&
            IsPostVideoAddress(candidate.Url, provider))?.Url;
        if (file.Url.Fragment == KvsSavedRendition)
            media = await MatchKvsRendition(file, package, page, provider, cookie, token);
        else if (KvsKeepsDirectChoices(provider) &&
            Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var originalMedia))
        {
            var matching = package?.Files.Where(candidate => candidate.Hls == null &&
                IsPostVideoAddress(candidate.Url, provider) && candidate.Url.GetLeftPart(UriPartial.Path) ==
                    originalMedia.GetLeftPart(UriPartial.Path)).Select(candidate => candidate.Url).Distinct().ToArray();
            media = matching?.Length == 1 ? matching[0] : matching?.FirstOrDefault(link => link == originalMedia);
        }
        if (media == null && provider is (BootyExpo or BoundHub or BoyzTube or BravoPorn or CamVideos or CrazyPorn) &&
            Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var savedMedia) &&
            await IsMatchingKvsMediaRange(file, savedMedia, file.Url, provider, cookie, token))
        {
            media = savedMedia;
            page = file.Url;
        }
        if (media == null) throw new IOException($"{provider} did not return the saved video.");
        var response = await ReadMemberMediaResponse(media, provider, cookie, HttpMethod.Get, token, (request, address) =>
        {
            request.Headers.Referrer = page;
            range(request, address);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException($"{provider} returned a page instead of the video.");
        }
        return RequireSavedDeliverySize(response, file, provider);
    }

    private async Task<DownloadFile> ResolveQueuedKvsVideo(DownloadFile file, Uri source, SavedAccount account, CancellationToken token,
        string provider = null)
    {
        provider ??= file.EngineHost;
        if (account != null && account.Provider != provider || file.RequiresAccount && account == null ||
            file.MemberVideoAccount?.Matches(account) == false || file.FileAccount?.Matches(account) == false) return null;
        var watch = KvsProvider(file.Url) == provider ? file.Url :
            (IsPostVideoAddress(file.Url, provider) || provider == CamWhores && IsCamWhoresHost(file.Url)) &&
            KvsProvider(source) == provider ? source : null;
        var properties = ReadQueuedProperties(file);
        Uri savedMedia = null;
        if (provider is BootyExpo or BoundHub or BoyzTube or BravoPorn or CamVideos or CamWhores or CamWhoresBay or CrazyPorn)
        {
            var descriptor = ReadProviderJsonObject(file.EngineLink);
            string id = provider == BoyzTube ? null : Get(properties, "fuid") ?? Get(descriptor, "fuid");
            if (id != null && !Regex.IsMatch(id, @"\A[0-9]{1,18}\z", RegexOptions.CultureInvariant)) id = null;
            bool IsSelectedWatch(Uri address) => KvsProvider(address) == provider;
            var originals = ReadQueuedStreamPages(file, source, IsSelectedWatch)
                .Concat(ReadQueuedDescriptorPages(file, IsSelectedWatch))
                .GroupBy(address => KvsNumericVideo.Match(address.AbsolutePath) is { Success: true } video
                    ? video.Groups["id"].Value : address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
            if (originals.Length > 1 || originals.Length == 1 && id != null && originals[0].Key != id) return null;
            watch ??= originals.Length == 1 ? JPublicAddress(originals[0].First()) : null;
            if (watch == null && id != null && provider != BoyzTube)
            {
                var origin = MemberMediaOrigin(provider) ?? new Uri("https://www." + provider + "/");
                watch = new Uri(origin, (provider is BravoPorn or CamVideos ? "videos/" : "embed/") + id + "/");
            }
            if (watch != null && id != null && KvsNumericVideo.Match(watch.AbsolutePath).Groups["id"].Value != id) return null;
            if (watch != null)
                savedMedia = PublicPostMediaLink(watch, Get(properties, "directurl") ??
                    Get(properties, account == null ? "free_directlink" : "premium_directlink") ??
                    Get(descriptor, "directurl") ?? Get(descriptor, account == null ? "free_directlink" : "premium_directlink") ??
                    file.Url?.AbsoluteUri, provider);
            if (watch != null && (account == null || KvsUsesMemberPlaylists(provider)) && (file.Hls != null ||
                savedMedia != null && FileNames.Extension(savedMedia.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase)))
            {
                string session = await KvsDownloadCookie(account, token);
                if (account != null && session == null) return null;
                var (_, streamPackage) = await ReadKvsVideo(watch, provider, session, token);
                var streams = streamPackage?.Files.Where(item => IsMatchingPublishedHls(item.Hls, file.Hls, savedMedia)).Take(2).ToArray();
                if (streams?.Length != 1) return null;
                var stream = streams[0];
                stream.Url = new UriBuilder(streamPackage.Source) { Fragment = KvsSavedPlaylist.Substring(1) }.Uri;
                stream.Name = file.Name;
                stream.RelativeFolder = file.RelativeFolder;
                stream.Checksum = ReadQueuedChecksum(file);
                stream.RequiresAccount = session != null;
                if (session != null) stream.MemberVideoAccount = new DownloadAccount(provider, account.Name);
                return stream;
            }
        }
        if (watch == null || file.Size is not > 0 || file.HasEstimatedSize) return null;
        string cookie = await KvsDownloadCookie(account, token);
        if (account != null && cookie == null) return null;
        var (page, package) = await ReadKvsVideo(watch, provider, cookie, token);
        bool cached = false;
        if (await MatchKvsRendition(file, package, page, provider, cookie, token) == null)
        {
            if (provider is not (BootyExpo or BoundHub or BoyzTube or BravoPorn or CamVideos or CrazyPorn) ||
                !await IsMatchingKvsMediaRange(file, savedMedia, watch, provider, cookie, token))
                return null;
            cached = true;
        }
        return new DownloadFile
        {
            Url = new UriBuilder(package?.Source ?? watch) { Scheme = "https", Port = -1, Fragment = KvsSavedRendition.Substring(1) }.Uri,
            Name = file.Name, Size = file.Size, Category = FileCategory.Video, RelativeFolder = file.RelativeFolder,
            RequiresAccount = account != null, Checksum = ReadQueuedChecksum(file),
            GeneratedLinkProtectedDelivery = cached ? SavedAccount.ProtectValue(savedMedia.AbsoluteUri) : null,
            MemberVideoAccount = account == null ? null : new DownloadAccount(provider, account.Name),
            FileAccount = account == null ? null : new DownloadAccount(provider, account.Name)
        };
    }

    private static bool KvsUsesPublicPlaylists(string provider) =>
        provider is BootyExpo or BoundHub or BoyzTube or BravoPorn or CamVideos or CamWhores or CamWhoresBay or "camwhoreshd.com" or "cwtvembeds.com" or CartoonTube or CrazyPorn;

    private static bool KvsUsesMemberPlaylists(string provider) => provider is CamWhores or CamWhoresBay;

    private static bool KvsKeepsDirectChoices(string provider) => provider is CamVideos or CamWhores or CamWhoresBay;

    private static Action<HttpRequestMessage, Uri> KvsPlaylistHeaders(string provider, string cookie)
    {
        if (cookie == null) return null;
        var origin = MemberMediaOrigin(provider);
        return (request, target) =>
        {
            if (target.Scheme != "https") throw new InvalidDataException("The member video requires a secure delivery address.");
            if (IsTakefileOrigin(origin, target)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        };
    }

    private async Task<Uri> RenewKvsPlaylist(DownloadFile file, string provider, string cookie, CancellationToken token)
    {
        var (_, package) = await ReadKvsVideo(file.Url, provider, cookie, token);
        var matches = package?.Files.Where(candidate => candidate.Hls != null && candidate.Hls.Variant == file.Hls.Variant).ToArray();
        if (matches?.Length > 1 && file.Hls.Playlist is { } previous)
        {
            var exact = matches.Where(candidate => candidate.Hls.Playlist.IdnHost == previous.IdnHost &&
                candidate.Hls.Playlist.AbsolutePath == previous.AbsolutePath).ToArray();
            if (exact.Length > 0) matches = exact;
        }
        if (matches?.Length > 1)
            matches = matches.Where(candidate => string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches?.Length != 1) throw new IOException($"The selected {provider} playlist is no longer available.");
        var selected = matches[0].Hls;
        if (selected.Referrer != null) file.Hls = file.Hls with { Referrer = selected.Referrer };
        return selected.Playlist;
    }

    private Task<string> KvsDownloadCookie(SavedAccount account, CancellationToken token) =>
        account?.Provider is BoyzTube or Javbangers or MulheresVip or Pornbimbo
            ? OpenKvsWebsiteSession(account, token)
            : Task.FromResult(MemberMediaCookie(account));

    private async Task<Uri> MatchKvsRendition(DownloadFile file, Package package, Uri page, string provider, string cookie,
        CancellationToken token)
    {
        if (package == null) return null;
        string extension = FileNames.Extension(file.Name);
        Uri selected = null;
        foreach (var candidate in package.Files.Where(item => item.Hls == null && item.Category == FileCategory.Video &&
            IsPostVideoAddress(item.Url, provider) && FileNames.Extension(item.Name).Equals(extension, StringComparison.OrdinalIgnoreCase)))
        {
            if (!await IsMatchingKvsMediaRange(file, candidate.Url, page, provider, cookie, token)) continue;
            if (selected != null) return null;
            selected = candidate.Url;
        }
        return selected;
    }

    private async Task<bool> IsMatchingKvsMediaRange(DownloadFile file, Uri address, Uri page, string provider, string cookie,
        CancellationToken token)
    {
        if (address is not { Scheme: "https" } || !IsPostVideoAddress(address, provider) ||
            !FileNames.Extension(address.AbsolutePath).Equals(FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase)) return false;
        using var probe = await ReadMemberMediaResponse(address, provider, cookie, HttpMethod.Get, token, (request, _) =>
        {
            request.Headers.Referrer = page;
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        });
        var headers = probe.Content.Headers;
        return probe.StatusCode == HttpStatusCode.PartialContent &&
            headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } size && size.Length == file.Size &&
            headers.ContentEncoding.All(encoding => encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)) &&
            !IsUnexpectedHtml(probe, file);
    }
}
