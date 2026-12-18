using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string ZeroToleranceFilms = "zerotolerancefilms.com";
    internal const string TouchMyWife = "touchmywife.com";
    internal const string TabooHeat = "tabooheat.com";
    private const string XEmpire = "xempire.com";
    private const string Wicked = "wicked.com";
    internal const string EvilAngel = "evilangel.com";
    internal const string MyPervyFamily = "mypervyfamily.com";
    internal const string EvilAngelLegacy = "evilangel.legacy";
    internal const string InterracialVision = "interracialvision.com";
    internal const string FilthyKings = "filthykings.com";
    internal const string GangBangCreampie = "gangbangcreampie.com";
    internal const string GirlfriendsFilms = "girlfriendsfilms.com";
    internal const string LethalHardcore = "lethalhardcore.com";
    internal const string GloryHoleSecrets = "gloryholesecrets.com";
    internal const string GenderXFilms = "genderxfilms.com";
    private static readonly Regex EvilAngelPage = new(@"\A/(?:(?:[a-z]{2}/)?(?:movie|video)/[-_a-zA-Z0-9%]+(?:/[-_a-zA-Z0-9%]+)?/[0-9]{1,18}|[a-z]{2}/[-_a-zA-Z0-9%]+/film/[0-9]{1,18})/?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex EvilAngelDownload = new(@"\A/movieaction/download/[0-9]{1,18}/[0-9]{2,4}p/mp4/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex EvilAngelMemberState = new("""\bsiteSection["']\s*:\s*["']members["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsEvilAngelAccount(SavedAccount account) => account is { Enabled: true, Provider: XEmpire or Wicked or EvilAngel or EvilAngelLegacy or FilthyKings or GangBangCreampie or GenderXFilms or GirlfriendsFilms or GloryHoleSecrets or LethalHardcore or InterracialVision or MyPervyFamily or TabooHeat or TouchMyWife or ZeroToleranceFilms };

    private static string EvilAngelDomain(SavedAccount account) =>
        account?.Provider is XEmpire or Wicked or FilthyKings or GangBangCreampie or GenderXFilms or GirlfriendsFilms or GloryHoleSecrets or LethalHardcore or InterracialVision or MyPervyFamily or TabooHeat or TouchMyWife or ZeroToleranceFilms ? account.Provider : EvilAngel;

    private static string EvilAngelDomain(Uri address)
    {
        if (IsPostVideoAddress(address, TouchMyWife) && !address.Host.StartsWith("site-ma.", StringComparison.OrdinalIgnoreCase)) return TouchMyWife;
        if (IsPostVideoAddress(address, ZeroToleranceFilms)) return ZeroToleranceFilms;
        if (IsPostVideoAddress(address, TabooHeat)) return TabooHeat;
        if (IsPostVideoAddress(address, MyPervyFamily)) return MyPervyFamily;
        if (IsPostVideoAddress(address, FilthyKings)) return FilthyKings;
        if (IsPostVideoAddress(address, GangBangCreampie)) return GangBangCreampie;
        if (IsPostVideoAddress(address, GenderXFilms)) return GenderXFilms;
        if (IsPostVideoAddress(address, GirlfriendsFilms)) return GirlfriendsFilms;
        if (IsPostVideoAddress(address, LethalHardcore)) return LethalHardcore;
        if (IsPostVideoAddress(address, GloryHoleSecrets)) return GloryHoleSecrets;
        if (IsPostVideoAddress(address, InterracialVision)) return InterracialVision;
        if (IsPostVideoAddress(address, XEmpire)) return XEmpire;
        if (IsPostVideoAddress(address, Wicked)) return Wicked;
        return EvilAngel;
    }

    private static string EvilAngelSession(SavedAccount account)
    {
        if (!IsEvilAngelAccount(account)) return null;
        string domain = EvilAngelDomain(account);
        return ReadSiteCookieHeader(account.Secret(), domain, "members." + domain);
    }

    private const string EvilAngelTrailerHost = "trailers-evilangel.gammacdn.com";

    private static bool IsEvilAngelAsset(Uri address, string domain) => address is { Scheme: "https" } &&
        IsDebridPublicLink(address) && (IsHost(address, domain) || domain == EvilAngel && address.Host == EvilAngelTrailerHost);

    private async Task CheckEvilAngelAccount(SavedAccount account, CancellationToken token)
    {
        string cookie = EvilAngelSession(account) ?? throw new IOException("Sign in on the Evil Angel member site and enter your session cookies.");
        string domain = EvilAngelDomain(account);
        using var response = await RequestEvilAngel(new Uri("https://members." + domain + "/en"), domain, cookie, HttpMethod.Get, null, token);
        string body = response.IsSuccessStatusCode ? await ReadText(response.Content, token) : "";
        if (!EvilAngelMemberState.IsMatch(body) && !MemberLogoutLink.IsMatch(body))
            throw new IOException("Evil Angel did not confirm the saved member session.");
        account.EngineStatus = "Member session";
    }

    private Task<HttpResponseMessage> RequestEvilAngel(Uri address, string domain, string cookie, HttpMethod method, Action<HttpRequestMessage, Uri> range,
        CancellationToken token) => GetFollowing(address, token, (request, target) =>
        {
            if (!IsEvilAngelAsset(target, domain)) throw new InvalidDataException("Evil Angel redirected outside its media service.");
            if (cookie != null && target.Host == "members." + domain) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            range?.Invoke(request, target);
        }, method);

    private async Task<Package> DiscoverEvilAngel(Uri source, string destination, SavedAccount account, CancellationToken token,
        Uri savedMedia = null, bool includePublishedPlaylists = false)
    {
        string domain = EvilAngelDomain(source);
        if (!IsPostVideoAddress(source, domain) || account != null && (!IsEvilAngelAccount(account) || EvilAngelDomain(account) != domain)) return null;
        bool direct = EvilAngelDownload.IsMatch(source.AbsolutePath);
        if (!direct && !EvilAngelPage.IsMatch(source.AbsolutePath)) return null;
        bool members = direct || source.Host == "members." + domain;
        string cookie = members ? EvilAngelSession(account) : null;
        if (members && cookie == null) throw new IOException("Select an authorized Evil Angel member session.");
        var page = new UriBuilder(source) { Scheme = "https", Host = (members ? "members." : "www.") + domain, Port = -1, Fragment = "" }.Uri;
        var package = new Package { Source = source, Destination = destination, Account = members ? account : null };
        if (direct)
        {
            using var probe = await RequestEvilAngel(page, domain, cookie, HttpMethod.Head, null, token);
            if (!HasAnonymousAttachment(probe)) return null;
            var (_, name, size) = AnonymousAttachment(probe);
            package.Name = name;
            AddEvilAngelFile(package, page, name, size, account);
            return package;
        }
        using var response = await RequestEvilAngel(page, domain, cookie, HttpMethod.Get, null, token);
        if (!response.IsSuccessStatusCode) return null;
        string html = await ReadText(response.Content, token);
        package.Name = EGalleryTitle(page, html);
        var assets = ReadPublishedEVideo(page, html, domain, address => IsEvilAngelAsset(address, domain)).ToList();
        if (members)
        {
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (Uri.TryCreate(page, href, out var candidate) && IsEvilAngelAsset(candidate, domain) && EvilAngelDownload.IsMatch(candidate.AbsolutePath))
                    assets.Add(candidate);
            }
        }
        foreach (var asset in assets.Distinct().OrderByDescending(EMediaQuality))
        {
            string extension = FileNames.Extension(asset.AbsolutePath).ToLowerInvariant();
            if (savedMedia != null && asset.AbsolutePath != savedMedia.AbsolutePath) continue;
            if (extension == ".m3u8")
            {
                if (asset.Host == "members." + domain && cookie == null) continue;
                var stream = await DiscoverHlsPackage(page, asset, package.Name, destination, token, page,
                    EvilAngelPlaylistHeaders(domain, cookie));
                if (stream != null)
                {
                    stream.Account = package.Account;
                    foreach (var file in stream.Files)
                    {
                        file.EvilAngelAsset = true;
                        file.EvilAngelAccountName = package.Account?.Name;
                        file.EvilAngelAccountProvider = package.Account?.Provider;
                        file.RequiresAccount = members;
                    }
                    if (!includePublishedPlaylists) return stream;
                    package.Files.AddRange(stream.Files);
                }
                continue;
            }
            if (includePublishedPlaylists) continue;
            AddEvilAngelFile(package, asset, package.Name + (extension.Length == 0 ? ".mp4" : extension), null, members ? account : null);
            break;
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static void AddEvilAngelFile(Package package, Uri address, string name, long? size, SavedAccount account)
    {
        AddEGalleryFile(package, address, name, size);
        var file = package.Files.Last();
        file.EvilAngelAsset = true;
        file.EvilAngelAccountName = account?.Name;
        file.EvilAngelAccountProvider = account?.Provider;
        file.RequiresAccount = account != null;
    }

    private async Task<DownloadFile> ResolveQueuedEvilAngel(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        string provider = saved.EngineHost is "evilangellegacy" or EvilAngelLegacy ? EvilAngel : saved.EngineHost;
        bool IsMediaPage(Uri address) => IsPostVideoAddress(address, provider) &&
            (EvilAngelPage.IsMatch(address.AbsolutePath) || EvilAngelDownload.IsMatch(address.AbsolutePath));
        if (saved.RequiresAccount && account == null || saved.FileAccount?.Matches(account) == false ||
            account != null && (!IsEvilAngelAccount(account) || EvilAngelDomain(account) != provider) ||
            saved.EvilAngelAccountProvider != null && saved.EvilAngelAccountProvider != account?.Provider ||
            saved.EvilAngelAccountName != null && !string.Equals(saved.EvilAngelAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var properties = ReadQueuedProperties(saved);
        var pages = ReadQueuedStreamPages(saved, source, IsMediaPage)
            .Concat(ReadQueuedDescriptorPages(saved, IsMediaPage))
            .Append(DirectHttpAddress(Get(properties, "mainlink"))).Where(IsMediaPage)
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        var storedReferrer = saved.Hls?.Referrer;
        var page = IsMediaPage(saved.Url) ? saved.Url : IsMediaPage(storedReferrer) ? storedReferrer :
            pages.Length == 1 ? pages[0].First() : null;
        if (page == null) return null;
        if (saved.RequiresAccount && page.Host != "members." + provider)
            page = new UriBuilder(page) { Host = "members." + provider }.Uri;
        var previous = DirectHttpAddress(saved.Url?.OriginalString);
        var savedMedia = saved.Hls == null && !IsMediaPage(previous) && IsEvilAngelAsset(previous, provider) &&
            FileNames.Extension(previous.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm" ? previous : null;
        bool wantsPlaylist = saved.Hls != null || ReadRetainedLegacyHls(saved).Length > 0;
        var package = await DiscoverEvilAngel(page, destination, account, token, savedMedia, includePublishedPlaylists: wantsPlaylist);
        if (TryRestoreRetainedHls(saved, package, out var stream)) return stream;
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var current = package?.Files.SingleOrDefault();
        if (current is not { EvilAngelAsset: true } || saved.RequiresAccount && !current.RequiresAccount ||
            current.Hls != null ||
            !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase) ||
            !IsMediaPage(saved.Url) && (!IsEvilAngelAsset(saved.Url, provider) || current.Url.AbsolutePath != saved.Url.AbsolutePath))
            return null;
        using var probe = await OpenEvilAngelFile(current, account, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        if (probe.StatusCode != HttpStatusCode.PartialContent ||
            probe.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
            probe.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0, Length: > 0 } range) return null;
        current.Size = range.Length;
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private static Action<HttpRequestMessage, Uri> EvilAngelPlaylistHeaders(string domain, string cookie) => (request, target) =>
    {
        if (!IsEvilAngelAsset(target, domain)) throw new InvalidDataException("The playlist redirected outside its media service.");
        if (cookie != null && target.Host == "members." + domain)
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
    };

    private async Task<(Uri Playlist, Action<HttpRequestMessage, Uri> Configure)> RenewEvilAngelPlaylist(
        DownloadFile file, SavedAccount account, CancellationToken token)
    {
        string domain = EvilAngelDomain(file.Url);
        string cookie = file.RequiresAccount ? EvilAngelSession(account) : null;
        if (file.RequiresAccount && (cookie == null || file.EvilAngelAccountProvider != account.Provider ||
            !string.Equals(file.EvilAngelAccountName, account.Name, StringComparison.OrdinalIgnoreCase) || EvilAngelDomain(account) != domain))
            throw new IOException("Select the saved member account for the playlist.");
        var package = await DiscoverEvilAngel(file.Url, "", file.RequiresAccount ? account : null, token, includePublishedPlaylists: true);
        if (!TryRestoreRetainedHls(file, package, out var stream) || stream == null)
            throw new IOException("The member site did not renew the selected playlist.");
        return (stream.Hls.Playlist, EvilAngelPlaylistHeaders(domain, cookie));
    }

    private async Task<HttpResponseMessage> OpenEvilAngelFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        string cookie = file.RequiresAccount ? EvilAngelSession(account) : null;
        if (file.RequiresAccount && (cookie == null || file.EvilAngelAccountProvider != account.Provider ||
            !string.Equals(file.EvilAngelAccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the Evil Angel account used to add this file.");
        string domain = EvilAngelDomain(file.Url);
        if (file.RequiresAccount && EvilAngelDomain(account) != domain) throw new IOException("Select an account for this media site.");
        var response = await RequestEvilAngel(file.Url, domain, cookie, HttpMethod.Get, range, token);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Evil Angel returned a page instead of the file.");
        }
        return RequireSavedDeliverySize(response, file, "The member site");
    }
}
