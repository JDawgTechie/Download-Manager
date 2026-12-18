using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string GirlGirl = "girlgirl.com";
    private const string AuntJudys = "auntjudysxxx.com";
    private const string AvEntertainment = "aventertainments.com";
    internal const string AvImageAccount = "imgs.aventertainments.com";
    private const string AshemaleTube = "ashemaletube.com";
    private const string AvxHomeAccount = "avxhm.se";
    private const string EroticaVip = "eroticavipclub.com";
    private const string Bang = "bang.com";
    private const string BigCamTube = "bigcamtube.com";
    private const string Pornoxo = "pornoxo.com";
    private static readonly Regex MemberMoviePage = new(
        @"\A/(?:trial|members)/(?:movies|scenes)/[^/]+\.html\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex MemberDownloadLink = new(
        @"\A(?:/dl/[^/].+|/ppv/download\.aspx)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AvPublicAsset = new(
        """(?:https?:)?//(?:imgs[0-9]*|ppvclips[0-9]+)\.aventertainments\.com/[^"'<>\s]+|/newdlsample\.aspx\?[^"'<>\s]+""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex AvCatalogPath = new(
        @"\A/ppv/(?:default|search|newrelease|my[0-9a-z]+)\.aspx\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BangWatchPath = new(
        @"\A/video/(?<id>[a-z0-9_-]+)(?:/[a-z0-9-]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BangCollectionPath = new(
        @"\A/dvd/[a-z0-9_-]+/[a-z0-9-]+/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BangDownloadPath = new(
        @"\A/video/download/(?<id>[a-z0-9-]+)/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BangPhotoArchive = new(
        """["'](?<url>(?:https?:)?//photos\.[a-z0-9.-]+/[^"'< >]+\.zip(?:\?[^"'<>\s]*)?)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BangPlayerData = new(
        """\bdata-videoplayer-video-value\s*=\s*(?:"(?<json>[^"]+)"|'(?<json>[^']+)')""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BangMediaQuality = new(
        @"(?:[0-9]+x(?<height>[0-9]{2,4})(?:-|\.)|(?<height>[0-9]{2,4})p(?:\.|-))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex MemberLogoutLink = new(
        """\b(?:href|action)\s*=\s*["'][^"']*/(?:members/)?logout(?:[/.?#][^"']*)?["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static Uri MemberMediaOrigin(string provider) => provider switch
    {
        AuntJudys or AvEntertainment or AshemaleTube or Bang or EroticaVip or BigCamTube or BootyExpo or BoundHub or BoyfriendTv or BoyzTube or Javbangers or CamVideos or
            CamWhores or CamWhoresBay or GirlGirl or MulheresVip or Pornbimbo or Pornoxo or Porntn or Porntrex or TheyAreHuge or ThisVid or ThotHub =>
            new Uri("https://www." + provider + "/"),
        TwentyOneMembers => TwentyOneOrigin,
        EightMuses => EightMusesOrigin,
        AvImageAccount => new Uri("https://www.aventertainments.com/"),
        AvxHomeAccount => new Uri("https://avxhm.se/"),
        _ => null
    };

    private static string MemberMediaCookie(SavedAccount account) =>
        account is { Enabled: true } && MemberMediaOrigin(account.Provider) is { } origin
            ? ReadSiteCookieHeader(account.Secret(), account.Provider == AvImageAccount ? AvEntertainment : account.Provider, origin.Host) : null;

    private static bool IsMemberDownloadAccount(string provider, SavedAccount account) =>
        account is { Enabled: true } && (account.Provider == provider ||
            provider == AvEntertainment && account.Provider == AvImageAccount);

    private static bool IsBangMembership(string provider) => provider is Bang or EroticaVip;

    private static bool IsBangPublicWatchPage(Uri address) =>
        (IsPostVideoAddress(address, Bang) || IsPostVideoAddress(address, EroticaVip) ||
            IsPostVideoAddress(address, "videosz.com")) && BangWatchPath.IsMatch(address.AbsolutePath);

    private static bool IsBangPublishedFile(Uri address, string provider) =>
        IsBangMembership(provider) && address is { Scheme: "https" } && IsPostVideoAddress(address, provider) &&
        FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp4" or ".zip";

    private static bool IsBigCamTubeVideo(Uri source) => IsPostVideoAddress(source, BigCamTube) &&
        (BigCamTubeVideoSlug.IsMatch(source.AbsolutePath) || NumberedVideoSlug.IsMatch(source.AbsolutePath));

    private async Task CheckVideoSiteAccount(SavedAccount account, CancellationToken token)
    {
        if (MemberMediaCookie(account) is { } cookie)
        {
            await CheckMemberMediaAccount(account, cookie, token);
            return;
        }
        await OpenVideoSiteSession(account, token);
        account.EngineStatus = "Signed in";
    }

    private async Task<string> OpenVideoSiteSession(SavedAccount account, CancellationToken token)
    {
        if (MemberMediaCookie(account) is { } saved) return saved;
        string password = account.Secret();
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(account.Name))
            throw new IOException("Enter the saved username and password or a browser session.");

        string provider = account.Provider;
        var origin = MemberMediaOrigin(provider);
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "login.php"), jar, token, siteName: provider);
        var (action, fields) = ReadRegionalForm(origin, page, html, (_, body) =>
        {
            var names = TakefileInputs.Matches(body).Cast<Match>()
                .Select(input => ReadHtmlAttribute(input.Groups["attributes"].Value, "name")).ToArray();
            return names.Contains("login") && names.Contains("password") && !PortalLoginChallenge.IsMatch(body);
        }, "loginForm");
        if (action == null)
            throw new IOException("Open the provider in your browser to sign in and save its browser session.");

        fields["login"] = account.Name;
        fields["password"] = password;
        fields["rememberMe"] = "1";
        var (resultPage, result) = await ReadScopedMemberPage(origin, action, jar, token, fields, provider, request =>
        {
            request.Headers.Referrer = page;
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        });
        Dictionary<string, object> reply;
        try { reply = Parse(result); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            throw new IOException("The provider did not return a sign-in result.", error);
        }
        if (reply == null || !reply.TryGetValue("SUCCESS", out var success) || success is not true ||
            Get(reply, "URL") is not { Length: > 0 } next ||
            !Uri.TryCreate(resultPage, next, out var landing) || !IsTakefileOrigin(origin, landing))
            throw new IOException("The provider did not accept the saved sign-in.");
        var (_, profile) = await ReadScopedMemberPage(origin, landing, jar, token, siteName: provider);
        string cookie = jar.GetCookieHeader(origin);
        if (!MemberLogoutLink.IsMatch(profile) || !IsAbbyWintersCookie(cookie))
            throw new IOException("The provider did not return a signed-in page.");
        return cookie;
    }

    private async Task CheckMemberMediaAccount(SavedAccount account, string cookie, CancellationToken token)
    {
        var origin = MemberMediaOrigin(account.Provider);
        string path = account.Provider switch
        {
            AuntJudys or GirlGirl => "members/index.php",
            AvEntertainment or AvImageAccount => "main.aspx?languageID=1",
            TwentyOneMembers => "en",
            _ => ""
        };
        using var response = await ReadMemberMediaResponse(new Uri(origin, path), account.Provider == AvImageAccount ? AvEntertainment : account.Provider, cookie, HttpMethod.Get, token);
        string html = response.IsSuccessStatusCode ? await ReadText(response.Content, token) : "";
        if (!MemberLogoutLink.IsMatch(html))
            throw new IOException($"{account.Provider} did not accept the saved browser session.");
        if (IsBangMembership(account.Provider) && html.IndexOf("data-age-guard", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new IOException($"Complete age verification on {account.Provider} in your browser and save the resulting session.");
        account.EngineStatus = "Signed in";
    }

    private async Task<string> OpenBangSession(SavedAccount account, CancellationToken token)
    {
        if (MemberMediaCookie(account) is { } saved) return saved;
        string provider = account.Provider;
        string password = account.Secret();
        if (!IsBangMembership(provider) || string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(password))
            throw new IOException("Enter the saved credentials or a browser session for your membership.");
        var origin = MemberMediaOrigin(provider);
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "login"), jar, token, siteName: provider);
        var (action, fields) = ReadRegionalForm(origin, page, html, (target, body) =>
        {
            if (!target.AbsolutePath.EndsWith("/login_check", StringComparison.OrdinalIgnoreCase)) return false;
            var names = TakefileInputs.Matches(body).Cast<Match>()
                .Select(input => ReadHtmlAttribute(input.Groups["attributes"].Value, "name")).ToArray();
            return names.Contains("_username") && names.Contains("_password");
        });
        if (action == null || html.IndexOf("cf-turnstile", StringComparison.OrdinalIgnoreCase) >= 0 ||
            html.IndexOf("data-age-guard", StringComparison.OrdinalIgnoreCase) >= 0 || ConexaoChallenge.IsMatch(html))
            throw new IOException($"Complete sign-in on {provider} in your browser and save the resulting session.");
        fields["_username"] = account.Name;
        fields["_password"] = password;
        await ReadScopedMemberPage(origin, action, jar, token, fields, provider, request => request.Headers.Referrer = page);
        string cookie = jar.GetCookieHeader(origin);
        if (!IsAbbyWintersCookie(cookie)) throw new IOException($"{provider} did not return a membership session.");
        await CheckMemberMediaAccount(account, cookie, token);
        return cookie;
    }

    private async Task<string> OpenAvEntertainmentSession(SavedAccount account, CancellationToken token)
    {
        if (MemberMediaCookie(account) is { } saved) return saved;
        string password = account.Secret();
        if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(password))
            throw new IOException("Enter the AV Entertainments credentials or save a browser session.");
        var origin = MemberMediaOrigin(AvEntertainment);
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "login.aspx?languageID=1&VODTypeID=1&Site=PPV"),
            jar, token, siteName: AvEntertainment);
        const string prefix = "ctl00$ContentPlaceHolder1$";
        var (action, fields) = ReadRegionalForm(origin, page, html, (target, body) =>
        {
            if (!target.AbsolutePath.Equals("/login.aspx", StringComparison.OrdinalIgnoreCase)) return false;
            var names = TakefileInputs.Matches(body).Cast<Match>()
                .Select(input => ReadHtmlAttribute(input.Groups["attributes"].Value, "name")).ToArray();
            return names.Contains("__EVENTTARGET") && names.Contains(prefix + "uid") && names.Contains(prefix + "passwd");
        });
        if (action == null || ConexaoChallenge.IsMatch(html))
            throw new IOException("Complete AV Entertainments sign-in in your browser and save the resulting session.");
        fields[prefix + "uid"] = account.Name;
        fields[prefix + "passwd"] = password;
        fields[prefix + "SavedLoginBox"] = "on";
        fields["__EVENTTARGET"] = prefix + "SubmitBtn";
        fields["__EVENTARGUMENT"] = "";
        var (_, result) = await ReadScopedMemberPage(origin, action, jar, token, fields, AvEntertainment,
            request => request.Headers.Referrer = page);
        string cookie = jar.GetCookieHeader(origin);
        if (!MemberLogoutLink.IsMatch(result) || !IsAbbyWintersCookie(cookie))
            throw new IOException("AV Entertainments did not accept the saved sign-in.");
        return cookie;
    }

    private async Task<string> MemberDownloadCookie(string provider, SavedAccount account, CancellationToken token)
    {
        if (!IsMemberDownloadAccount(provider, account)) return null;
        string cookie = MemberMediaCookie(account);
        if (cookie != null) return cookie;
        if (provider == AvEntertainment) return await OpenAvEntertainmentSession(account, token);
        if (provider is AshemaleTube or BigCamTube) return await OpenVideoSiteSession(account, token);
        if (IsBangMembership(provider)) return await OpenBangSession(account, token);
        if (provider != AuntJudys) return null;
        var jar = await OpenJordanSession(account, token);
        return jar.GetCookieHeader(MemberMediaOrigin(provider));
    }

    private static string MemberDeliveryProvider(Uri uri)
    {
        if (IsTwentyOneAsset(uri)) return TwentyOneMembers;
        if (IsPostVideoAddress(uri, AuntJudys) && MemberDownloadLink.IsMatch(uri.AbsolutePath)) return AuntJudys;
        if (IsPostVideoAddress(uri, Bang) && BangDownloadPath.IsMatch(uri.AbsolutePath)) return Bang;
        if (IsPostVideoAddress(uri, EroticaVip) && BangDownloadPath.IsMatch(uri.AbsolutePath)) return EroticaVip;
        return IsPostVideoAddress(uri, AvEntertainment) &&
            uri.AbsolutePath.Equals("/ppv/download.aspx", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(uri.Query) ? AvEntertainment : null;
    }

    private Task<HttpResponseMessage> ReadMemberMediaResponse(Uri source, string provider, string cookie, HttpMethod method,
        CancellationToken token, Action<HttpRequestMessage, Uri> range = null) =>
        GetFollowing(source, token, (request, address) =>
        {
            if (address.Scheme != "https" || !IsPostVideoAddress(address, provider))
                throw new InvalidDataException("The member page redirected outside the provider.");
            if (cookie != null && address.Host == MemberMediaOrigin(provider).Host)
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            range?.Invoke(request, address);
        }, method);

    private async Task<Package> DiscoverMemberMedia(Uri source, string destination, SavedAccount account, CancellationToken token,
        string memberCookie = null)
    {
        if (account is { Enabled: true, Provider: AshemaleTube or BigCamTube } &&
            IsRenewablePublicVideoPage(source, account.Provider))
            return await DiscoverMemberVideo(source, destination, account, token, memberCookie);
        string provider = IsPostVideoAddress(source, AuntJudys) ? AuntJudys :
            IsPostVideoAddress(source, AvEntertainment) ? AvEntertainment :
            IsPostVideoAddress(source, Bang) ? Bang : IsPostVideoAddress(source, EroticaVip) ? EroticaVip :
            IsPostVideoAddress(source, "videosz.com") ? Bang : null;
        if (provider == null || account != null && !IsMemberDownloadAccount(provider, account)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (address.Host == provider || provider == Bang && IsHost(address, "videosz.com"))
            address = new UriBuilder(address) { Host = MemberMediaOrigin(provider).Host }.Uri;
        if (account == null && IsBangMembership(provider) &&
            BangDownloadPath.Match(address.AbsolutePath) is { Success: true } preview)
            address = new Uri(MemberMediaOrigin(provider), "/video/" + preview.Groups["id"].Value);
        bool memberPage = source.AbsolutePath.StartsWith("/members/", StringComparison.OrdinalIgnoreCase) ||
            source.AbsolutePath.StartsWith("/ppv/my", StringComparison.OrdinalIgnoreCase);
        bool direct = MemberDeliveryProvider(address) != null;
        bool collection = IsBangMembership(provider) && BangCollectionPath.IsMatch(source.AbsolutePath) ||
            provider == AvEntertainment && AvCatalogPath.IsMatch(source.AbsolutePath);
        bool supported = provider switch
        {
            AuntJudys => MemberMoviePage.IsMatch(source.AbsolutePath),
            Bang or EroticaVip => BangWatchPath.IsMatch(source.AbsolutePath) || collection,
            _ => IsAvProductPage(source) || memberPage || collection
        };
        if (!direct && !supported) return null;
        string cookie = memberCookie ?? await MemberDownloadCookie(provider, account, token);
        if ((account != null || direct || memberPage) && cookie == null) return null;
        if (direct)
        {
            var (name, size) = await ReadMemberAttachment(address, provider, cookie, token);
            if (name == null) return null;
            var file = new Package { Name = name, Source = address, Destination = destination, Account = account };
            file.Files.Add(new DownloadFile
            {
                Name = name, Url = address, Size = size, Category = FileNames.Category(name), RequiresAccount = true,
                FFilePage = provider is (AuntJudys or AvEntertainment or Bang or EroticaVip)
                    ? new PublishedFilePage(account.Provider, address, account.Name, null) : null
            });
            return file;
        }

        using var listing = await ReadMemberMediaResponse(address, provider, cookie, HttpMethod.Get, token);
        if (!listing.IsSuccessStatusCode) return null;
        var page = listing.RequestMessage.RequestUri;
        string html = await ReadText(listing.Content, token);
        if (memberPage && !MemberLogoutLink.IsMatch(html)) return null;
        if (cookie != null && IsBangMembership(provider) &&
            (!MemberLogoutLink.IsMatch(html) || html.IndexOf("data-age-guard", StringComparison.OrdinalIgnoreCase) >= 0))
            throw new IOException($"Complete sign-in and any account verification on {provider} in your browser.");
        string title = FileNames.Safe(WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim());
        var package = new Package { Source = page, Name = title, Destination = destination, Account = account };
        var known = new HashSet<Uri>();
        if (!memberPage && !collection)
            await AddPublicPostMedia(package, page, html, provider, known, token);
        if (IsBangMembership(provider) && !collection)
            AddBangPhotoArchives(package, page, html, provider, account, known);
        if (provider == AvEntertainment && !memberPage && !collection)
            await AddAvPublishedAssets(package, page, html, known, token);
        if (collection)
        {
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = anchor.Groups["attributes"].Value;
                string href = ReadHtmlAttribute(attrs, "href");
                if (provider == AvEntertainment && (href.Length == 0 || href == "#"))
                    href = ReadHtmlAttribute(attrs, "data-product-url");
                href = WebUtility.HtmlDecode(href);
                if (!Uri.TryCreate(page, href, out var video) || video.Scheme != "https") continue;
                if (IsBangMembership(provider))
                {
                    if (!IsPostVideoAddress(video, provider) || !BangWatchPath.IsMatch(video.AbsolutePath) ||
                        BangDownloadPath.IsMatch(video.AbsolutePath)) continue;
                    video = new UriBuilder(video) { Query = "", Fragment = "" }.Uri;
                }
                else
                {
                    if (!IsAvProductPage(video)) continue;
                    string id = System.Web.HttpUtility.ParseQueryString(video.Query)["ProID"];
                    video = new Uri(MemberMediaOrigin(AvEntertainment), "/ppv/new_detail.aspx?ProID=" + id);
                }
                if (known.Add(video) && await DiscoverMemberMedia(video, destination, account, token, cookie) is { } item)
                    package.Files.AddRange(item.Files);
            }
        }
        if (cookie != null)
        {
            if (IsBangMembership(provider) && !collection && MemberLogoutLink.IsMatch(html) &&
                html.IndexOf("data-age-guard", StringComparison.OrdinalIgnoreCase) < 0)
                AddBangMemberFiles(package, page, html, provider, account, known);
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
                if (!Uri.TryCreate(page, href, out var asset) || asset.Scheme != "https" ||
                    MemberDeliveryProvider(asset) != provider || !known.Add(asset)) continue;
                if (await DiscoverMemberMedia(asset, destination, account, token, cookie) is not { } purchased) continue;
                foreach (var file in purchased.Files)
                {
                    if (file.FFilePage != null) file.FFilePage = file.FFilePage with { Page = page };
                    package.Files.Add(file);
                }
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static void AddBangPhotoArchives(Package package, Uri page, string html, string provider, SavedAccount account,
        HashSet<Uri> known)
    {
        foreach (Match match in BangPhotoArchive.Matches(html))
        {
            if (ReadMediaLink(page, match.Groups["url"].Value) is not { } address ||
                !IsBangPublishedFile(address, provider) || !address.Host.StartsWith("photos.", StringComparison.Ordinal) ||
                !known.Add(address)) continue;
            package.Files.Add(new DownloadFile
            {
                Name = package.Name + " Photos.zip", Url = address, Category = FileCategory.Archives,
                RequiresAccount = account != null, FFilePage = account == null ? null :
                    new PublishedFilePage(provider, page, account.Name, null),
                SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }
            });
        }
    }

    private static void AddBangMemberFiles(Package package, Uri page, string html, string provider, SavedAccount account,
        HashSet<Uri> known)
    {
        foreach (Match config in BangPlayerData.Matches(html))
        {
            var data = ReadProviderJsonObject(WebUtility.HtmlDecode(config.Groups["json"].Value));
            foreach (var item in ArdObjects(data, "files"))
            {
                if (ReadMediaLink(page, Get(item, "url")) is not { } asset || !IsBangPublishedFile(asset, provider) ||
                    SavedHttpFlag(item, "drm") || SavedHttpFlag(item, "drm_protected")) continue;
                var previous = package.Files.FirstOrDefault(file => file.Url == asset && !file.RequiresAccount);
                if (previous != null) package.Files.Remove(previous);
                else if (!known.Add(asset)) continue;
                string height = BangMediaQuality.Match(asset.AbsolutePath).Groups["height"].Value;
                string extension = FileNames.Extension(asset.AbsolutePath);
                string filename = height.Length == 0 ? FileNames.Safe(Uri.UnescapeDataString(asset.Segments.Last())) :
                    $"{package.Name} - {height}p{extension}";
                package.Files.Add(new DownloadFile
                {
                    Name = filename, Url = asset, Category = FileNames.Category(filename), Size = Number(item, "fileSize"),
                    RequiresAccount = true, FFilePage = new PublishedFilePage(provider, page, account.Name, null)
                });
            }
        }
    }

    private static bool IsAvProductPage(Uri source) =>
        IsPostVideoAddress(source, AvEntertainment) &&
        source.AbsolutePath.Equals("/ppv/new_detail.aspx", StringComparison.OrdinalIgnoreCase) &&
        System.Web.HttpUtility.ParseQueryString(source.Query)["ProID"] is { Length: > 0 and <= 12 } id &&
        id.All(character => character is >= '0' and <= '9');

    private async Task AddAvPublishedAssets(Package package, Uri page, string html, HashSet<Uri> known, CancellationToken token)
    {
        foreach (Match match in AvPublicAsset.Matches(html))
        {
            token.ThrowIfCancellationRequested();
            if (ReadMediaLink(page, match.Value) is not { } asset || !IsPostVideoAddress(asset, AvEntertainment)) continue;
            if (asset.Scheme == "http") asset = new UriBuilder(asset) { Scheme = "https", Port = -1 }.Uri;
            string extension = FileNames.Extension(asset.AbsolutePath).ToLowerInvariant();
            if (FileNames.Category(asset.AbsolutePath) == FileCategory.Images && asset.Host.StartsWith("imgs", StringComparison.Ordinal) &&
                (asset.AbsolutePath.IndexOf("/screenshot/large/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    asset.AbsolutePath.IndexOf("/gallery/large/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    asset.AbsolutePath.IndexOf("/bigcover/", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                if (known.Add(asset)) AddEGalleryFile(package, asset, FileNames.Safe(Uri.UnescapeDataString(asset.Segments.Last())));
            }
            else if (asset.Host.StartsWith("ppvclips", StringComparison.Ordinal) && extension == ".m3u8")
                await AddPostVideoResource(package, asset, known, token, referrer: page);
            else if (asset.AbsolutePath.Equals("/newdlsample.aspx", StringComparison.OrdinalIgnoreCase) && known.Add(asset))
                package.Files.Add(new DownloadFile
                {
                    Url = asset, Name = package.Name + " - Preview.mp4", Category = FileCategory.Video,
                    SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }
                });
        }
    }

    private async Task<Package> DiscoverMemberVideo(Uri source, string destination, SavedAccount account,
        CancellationToken token, string cookie = null)
    {
        string provider = account.Provider;
        cookie ??= await OpenVideoSiteSession(account, token);
        var page = new Uri(MemberMediaOrigin(provider), source.PathAndQuery);
        using var response = await ReadMemberMediaResponse(page, provider, cookie, HttpMethod.Get, token);
        if (!response.IsSuccessStatusCode) return null;
        page = response.RequestMessage.RequestUri;
        if (!IsRenewablePublicVideoPage(page, provider) || (provider == AshemaleTube
            ? page.Segments[2] != source.Segments[2]
            : !string.Equals(page.AbsolutePath.TrimEnd('/'), source.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)))
            return null;
        string html = await ReadText(response.Content, token);
        if (!MemberLogoutLink.IsMatch(html)) return null;
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        var package = new Package { Name = FileNames.Safe(title), Source = page, Destination = destination, Account = account };
        await AddPublicPostMedia(package, page, html, provider, new HashSet<Uri>(), token,
            configure: MemberVideoHlsScope(provider, cookie));
        foreach (var file in package.Files.ToArray())
        {
            if (file.Hls != null)
            {
                file.RequiresAccount = true;
                file.FFilePage = new PublishedFilePage(provider, page, account.Name, null);
                continue;
            }
            using var probe = await ReadMemberMediaResponse(file.Url, provider, cookie, HttpMethod.Get, token, (request, _) =>
            {
                request.Headers.Referrer = page;
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            });
            string type = probe.Content.Headers.ContentType?.MediaType;
            if (!probe.IsSuccessStatusCode || type == null ||
                !type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) && type != "application/octet-stream")
            {
                package.Files.Remove(file);
                continue;
            }
            file.Size = probe.Content.Headers.ContentRange?.Length ??
                (probe.StatusCode == HttpStatusCode.OK ? probe.Content.Headers.ContentLength : null);
            file.RequiresAccount = true;
            file.FFilePage = new PublishedFilePage(provider, page, account.Name, null);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static Action<HttpRequestMessage, Uri> MemberVideoHlsScope(string provider, string cookie) => (request, address) =>
    {
        if (!IsPublishedFileDelivery(address) || address.Scheme != "https")
            throw new InvalidDataException("The member stream redirected to an invalid delivery address.");
        if (cookie != null && address.Host == MemberMediaOrigin(provider).Host)
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
    };

    private async Task<(string Name, long? Size)> ReadMemberAttachment(Uri address, string provider, string cookie,
        CancellationToken token)
    {
        using var head = await ReadMemberMediaResponse(address, provider, cookie, HttpMethod.Head, token);
        if (HasAnonymousAttachment(head) && (head.Content.Headers.ContentLength.HasValue ||
            provider is not (AuntJudys or AvEntertainment or Bang or EroticaVip)))
        {
            var metadata = AnonymousAttachment(head);
            return (metadata.Name, metadata.Size);
        }
        if (provider is not (AuntJudys or AvEntertainment or Bang or EroticaVip) ||
            !HasAnonymousAttachment(head) && head.StatusCode is not (HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented))
            return default;
        using var probe = await ReadMemberMediaResponse(address, provider, cookie, HttpMethod.Get, token, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        });
        if (probe.StatusCode != HttpStatusCode.PartialContent || !HasAnonymousAttachment(probe) ||
            probe.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0, Length: > 0 } range)
            return default;
        return (AnonymousAttachment(probe).Name, range.Length);
    }

    private async Task<DownloadFile> ResolveQueuedBang(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (account != null) return await ResolveQueuedMemberAttachment(file, source, destination, account, token);
        if (file.RequiresAccount) return null;
        string provider = file.EngineHost == EroticaVip ? EroticaVip : Bang;
        bool IsPublicPage(Uri uri) => (IsPostVideoAddress(uri, provider) ||
            provider == Bang && IsPostVideoAddress(uri, "videosz.com")) &&
            (BangWatchPath.IsMatch(uri.AbsolutePath) || BangCollectionPath.IsMatch(uri.AbsolutePath));
        var pages = ReadQueuedStreamPages(file, source, IsPublicPage).Concat(ReadQueuedDescriptorPages(file, IsPublicPage))
            .GroupBy(address =>
            {
                var shortLink = BangDownloadPath.Match(address.AbsolutePath);
                var watch = BangWatchPath.Match(address.AbsolutePath);
                return shortLink.Success ? shortLink.Groups["id"].Value : watch.Success ? watch.Groups["id"].Value :
                    address.AbsolutePath.TrimEnd('/');
            }, StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (pages.Length != 1) return null;
        var page = pages[0].OrderBy(address => BangDownloadPath.IsMatch(address.AbsolutePath)).First();
        try
        {
            var package = await DiscoverMemberMedia(page, destination, null, token);
            if (TryRestoreRetainedHls(file, package, out var stream)) return stream;
            bool collection = BangCollectionPath.IsMatch(page.AbsolutePath);
            if (IsBangPublishedFile(file.Url, provider))
                package?.Files.RemoveAll(candidate => candidate.Url?.GetLeftPart(UriPartial.Path) != file.Url.GetLeftPart(UriPartial.Path));
            return await MatchQueuedPublishedMedia(file, package, address => IsPostVideoAddress(address, provider), token,
                requireName: collection, allowUnknownSize: !collection);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private async Task<DownloadFile> ResolveQueuedMemberAttachment(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        string provider = file.EngineHost is AvImageAccount or "aventertainmentscom" ? AvEntertainment :
            file.EngineHost is "videosz.com" or "bangcom" ? Bang : file.EngineHost;
        bool stream = provider is (AshemaleTube or BigCamTube) && (file.Hls != null || file.Url is { } &&
            FileNames.Extension(file.Url.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase));
        if (!IsMemberDownloadAccount(provider, account) || file.FileAccount?.Matches(account) == false ||
            !stream && (file.Size is not > 0 || file.HasEstimatedSize)) return null;
        bool Belongs(Uri address) => IsPostVideoAddress(address, provider) ||
            provider == Bang && IsPostVideoAddress(address, "videosz.com");
        string mainlink = Get(ReadQueuedProperties(file), "mainlink");
        bool IsMemberPage(Uri address) => IsRenewablePublicVideoPage(address, provider);
        var retained = ReadQueuedStreamPages(file, source, address => Belongs(address) && MemberDeliveryProvider(address) == null &&
            (provider == AuntJudys ? MemberMoviePage.IsMatch(address.AbsolutePath) :
                provider == AvEntertainment ? IsAvProductPage(address) : IsMemberPage(address)));
        Uri page = Uri.TryCreate(mainlink, UriKind.Absolute, out var saved) && Belongs(saved) ? saved :
            Belongs(source) ? source : retained.Length == 1 ? retained[0] : file.Url;
        try
        {
            if (stream)
            {
                var package = await DiscoverMemberMedia(page, destination, account, token);
                var matches = package?.Files.Where(candidate => IsMatchingPublishedHls(candidate.Hls, file.Hls, file.Url)).Take(2).ToArray();
                if (matches?.Length != 1) return null;
                matches[0].Name = file.Name;
                matches[0].RelativeFolder = file.RelativeFolder;
                matches[0].Checksum = ReadQueuedChecksum(file);
                BindFileToAccount(matches[0], account);
                return matches[0];
            }
            var match = await MatchMemberAttachment(file, page, destination, account, token);
            return match ?? (page != file.Url && MemberDeliveryProvider(file.Url) == provider
                ? await MatchMemberAttachment(file, file.Url, destination, account, token) : null);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private async Task<DownloadFile> ResolveQueuedAvEntertainment(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        string mainlink = Get(ReadQueuedProperties(file), "mainlink");
        var page = IsAvProductPage(file.Url) ? file.Url : IsAvProductPage(source) ? source :
            Uri.TryCreate(mainlink, UriKind.Absolute, out var savedPage) && IsAvProductPage(savedPage) ? savedPage :
            (ReadQueuedStreamPages(file, source, IsAvProductPage) is { Length: 1 } originals ? originals[0] : null);
        if (account != null)
        {
            if (!IsMemberDownloadAccount(AvEntertainment, account)) return null;
            var purchased = await ResolveQueuedMemberAttachment(file, page ?? source, destination, account, token);
            if (purchased != null || file.RequiresAccount) return purchased;
        }
        if (file.RequiresAccount || page == null) return null;
        try
        {
            var package = await DiscoverMemberMedia(page, destination, null, token);
            Uri originalPlaylist = IsPostVideoAddress(file.Url, AvEntertainment) && IsPlaylist(file.Url)
                ? JPublicAddress(file.Url) : null;
            if (file.Hls == null && IsPostVideoAddress(file.Url, AvEntertainment) &&
                FileNames.Extension(file.Url.AbsolutePath).Equals(".m3u9", StringComparison.OrdinalIgnoreCase))
                originalPlaylist = new UriBuilder(file.Url)
                {
                    Scheme = "https", Port = -1, Path = file.Url.AbsolutePath.Substring(0, file.Url.AbsolutePath.Length - 1) + "8"
                }.Uri;
            if (file.Hls != null || originalPlaylist != null)
            {
                var matches = package?.Files.Where(item => IsMatchingPublishedHls(item.Hls, file.Hls, originalPlaylist)).Take(2).ToArray();
                if (matches?.Length != 1) return null;
                matches[0].Name = file.Name;
                matches[0].RelativeFolder = file.RelativeFolder;
                matches[0].Checksum = ReadQueuedChecksum(file);
                return matches[0];
            }
            return await MatchQueuedPublishedMedia(file, package, uri => uri.Scheme == "https" &&
                IsPostVideoAddress(uri, AvEntertainment), token);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private async Task<DownloadFile> MatchMemberAttachment(DownloadFile file, Uri page, string destination,
        SavedAccount account, CancellationToken token, string cookie = null)
    {
        var package = await DiscoverMemberMedia(page, destination, account, token, cookie);
        string quality = IsBangMembership(account.Provider) ? Get(ReadQueuedProperties(file), "quality") : null;
        var matches = package?.Files.Where(candidate => candidate.RequiresAccount && MatchesQueuedMetadata(file, candidate, null) &&
            (string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) ||
             IsBangPublishedFile(file.Url, account.Provider) && file.Url.Host == candidate.Url.Host &&
                file.Url.AbsolutePath == candidate.Url.AbsolutePath ||
             quality != null && Regex.IsMatch(quality, @"\A[0-9]{2,4}p\z") &&
                candidate.Name.EndsWith(" - " + quality + ".mp4", StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        matches[0].Name = file.Name;
        matches[0].RelativeFolder = file.RelativeFolder;
        matches[0].Checksum = ReadQueuedChecksum(file);
        BindFileToAccount(matches[0], account);
        return matches[0];
    }

    private async Task<HttpResponseMessage> OpenMemberMedia(DownloadFile file, string provider, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FFilePage is { } selection &&
            (selection.Provider != account?.Provider || !string.Equals(selection.AccountName, account?.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved account for this member download.");
        string cookie = await MemberDownloadCookie(provider, account, token);
        if (cookie == null) throw new IOException($"Select an authorized {provider} browser session.");
        var page = file.FFilePage?.Page;
        void SetHeaders(HttpRequestMessage request, Uri address)
        {
            if (page != file.Url && IsPostVideoAddress(page, provider)) request.Headers.Referrer = page;
            range?.Invoke(request, address);
        }
        var response = await ReadMemberMediaResponse(file.Url, provider, cookie, HttpMethod.Get, token, SetHeaders);
        if (response.StatusCode is (HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone) &&
            page != file.Url && IsPostVideoAddress(page, provider) && MemberDeliveryProvider(page) == null &&
            file.Size is > 0 && !file.HasEstimatedSize)
        {
            response.Dispose();
            var renewed = await MatchMemberAttachment(file, page, "", account, token, cookie);
            if (renewed == null) throw new IOException("The member page did not return the saved attachment.");
            response = await ReadMemberMediaResponse(renewed.Url, provider, cookie, HttpMethod.Get, token, SetHeaders);
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException($"{provider} returned a page instead of the authorized file.");
        }
        return RequireSavedDeliverySize(response, file, provider);
    }
}
