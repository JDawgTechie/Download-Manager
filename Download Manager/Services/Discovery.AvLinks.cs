using System.IO;
using System.Collections;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] AvArticleSites = { "av-th.co", "av-th.net" };
    private static readonly string[] AvPlayerSites = { "av-th.xyz", "loadx.ws" };
    private static readonly HashSet<string> AvxHomeSites = new(StringComparer.OrdinalIgnoreCase)
    {
        "avxhome.st", "xsava.xyz", "avxhm.in", "zavat.pw", "avh.world", "avaxhome.ws", "avaxhome.bz",
        "avaxhome.cc", "avaxhome.in", "avaxhome.pro", "avaxho.me", "avaxhm.com", "avxhm.is", AvxHomeAccount,
        "avxhome.se", "avxhome.in", "avxde.org", "avxlive.icu"
    };
    private static readonly Regex AvPlayerPath = new(
        @"\A/video/(?<id>[a-f0-9]{32})/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AvArticlePath = new(
        @"\A/[a-z0-9%-]{1,160}/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AvxReleasePath = new(
        @"\A/(?:ebooks|music|software|video|magazines|newspapers|games|graphics|misc|hraphile|comics|audiobooks|girls|tvseries|anime|sheet_music|musik|fernsehserie|zeitschriften|zeitungen|grafik|madchen|horbucher)/(?!facet/)[^/].*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex AvxOverviewPath = new(
        @"\A/m/[0-9]+(?:/[^?#]*)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex AvxRelayPath = new(
        @"\A/go/[a-z0-9%_:/-]+/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string AvxSite(Uri source) => source is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(source) ? AvxHomeSites.FirstOrDefault(site => IsHost(source, site)) : null;

    private static string AvPlayerSite(Uri source) => AvPlayerSites.FirstOrDefault(site => IsPostVideoAddress(source, site));

    private static bool IsAvPlayerPage(Uri source) => AvPlayerSite(source) != null && AvPlayerPath.IsMatch(source.AbsolutePath);

    private async Task<Package> DiscoverAvVideo(Uri source, string destination, CancellationToken token)
    {
        string playerSite = AvPlayerSite(source);
        if (playerSite != null)
            return await ReadAvPlayer(source, playerSite, destination, null, null, token);

        string site = AvArticleSites.FirstOrDefault(host => IsPostVideoAddress(source, host));
        if (site == null || !AvArticlePath.IsMatch(source.AbsolutePath)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, site, token);
        if (html == null) return null;

        string title = FileNames.Safe(WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim());
        var package = new Package { Source = page, Name = title, Destination = destination };
        var found = new HashSet<Uri>();
        foreach (Match tag in ArdEmbeddedMedia.Matches(html))
        {
            string attrs = tag.Groups["attrs"].Value;
            string reference = ReadHtmlAttribute(attrs, "src");
            if (reference.Length == 0) reference = ReadHtmlAttribute(attrs, "href");
            if (!Uri.TryCreate(page, WebUtility.HtmlDecode(reference), out var player) || player.Scheme != "https" ||
                AvPlayerSite(player) is not { } provider || !AvPlayerPath.IsMatch(player.AbsolutePath) || !found.Add(player)) continue;
            string part = found.Count == 1 ? title : $"{title} ({found.Count})";
            if (await ReadAvPlayer(player, provider, destination, page, part, token) is { } video)
                package.Files.AddRange(video.Files);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<Package> ReadAvPlayer(Uri source, string site, string destination, Uri referrer, string title,
        CancellationToken token)
    {
        string id = AvPlayerPath.Match(source.AbsolutePath).Groups["id"].Value;
        if (id.Length == 0) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var endpoint = new Uri(page, "/player/index.php?data=" + id + "&do=getVideo");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Referrer = referrer ?? page;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["hash"] = id });
        using var response = await SendForHeaders(request, token);
        var data = response.IsSuccessStatusCode ? ReadProviderJsonObject(await ReadText(response.Content, token)) : null;
        var package = new Package { Source = page, Name = title ?? id, Destination = destination };
        var known = new HashSet<Uri>();
        if (data != null && data.TryGetValue("downloadLinks", out var links) && links is IList downloads)
        {
            foreach (var link in downloads)
            {
                string target = link is Dictionary<string, object> item ? Get(item, "url") : link as string;
                if (ReadMediaLink(page, target) is { Scheme: "https" } delivery && IsPostVideoAddress(delivery, site))
                    await AddPostVideoResource(package, delivery, known, token, referrer: referrer ?? page);
            }
        }
        if (ReadMediaLink(page, Get(data, "videoSource")) is { Scheme: "https" } media && IsPostVideoAddress(media, site))
            await AddPostVideoResource(package, media, known, token, referrer: referrer ?? page);
        if (package.Files.Count == 0)
        {
            var (current, markup) = await ReadPublicVideoPost(page, site, token);
            if (markup != null && AvPlayerPath.Match(current.AbsolutePath).Groups["id"].Value.Equals(id, StringComparison.OrdinalIgnoreCase))
                await AddPublicPostMedia(package, current, markup, site, known, token);
        }
        foreach (var file in package.Files.Where(item => item.Hls == null))
            file.SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedAvPlayer(DownloadFile file, Uri source, string destination,
        CancellationToken token)
    {
        var properties = ReadQueuedProperties(file);
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        string savedReferrer = Get(properties, "URL_REFERRER") ?? Get(descriptor, "URL_REFERRER");
        var referrer = Uri.TryCreate(savedReferrer, UriKind.Absolute, out var savedPage) &&
            AvArticleSites.Any(domain => IsPostVideoAddress(savedPage, domain)) ? savedPage :
            AvArticleSites.Any(domain => IsPostVideoAddress(source, domain)) ? source : null;
        var players = ReadQueuedStreamPages(file, source, IsAvPlayerPage)
            .Concat(ReadQueuedDescriptorPages(file, IsAvPlayerPage)).Select(JPublicAddress).Distinct().Take(2).ToArray();
        var page = players.Length == 1 ? players[0] : null;
        string site = AvPlayerSite(page);
        if (site == null || file.EngineHost != "avthxyz" && file.EngineHost != site ||
            !IsAvPlayerPage(file.Url) && !IsPostVideoAddress(file.Url, site)) return null;
        try
        {
            var package = await ReadAvPlayer(page, site, destination, referrer, Get(properties, "title"), token);
            if (file.Hls == null && TryRestoreRetainedHls(file, package, out var retained)) return retained;
            if (file.Hls != null || FileNames.Extension(file.Url.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var candidates = package?.Files.Where(item => IsMatchingPublishedHls(item.Hls, file.Hls, file.Url)).Take(2).ToArray();
                if (candidates?.Length != 1) return null;
                candidates[0].Name = file.Name;
                candidates[0].RelativeFolder = file.RelativeFolder;
                candidates[0].Checksum = ReadQueuedChecksum(file);
                return candidates[0];
            }
            return await MatchQueuedPublishedMedia(file, package, target => IsPostVideoAddress(target, site), token);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static readonly Uri AvxOrigin = new("https://avxhm.se/");

    private async Task<CookieContainer> OpenAvxSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: AvxHomeAccount })
            throw new IOException("Select an enabled AvxHome account.");
        var jar = new CookieContainer();
        string secret = account.Secret();
        if (MemberMediaCookie(account) is { } cookie)
        {
            ImportTakefileSession(jar, AvxOrigin, cookie, AvxHomeAccount);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
                throw new IOException("Enter the AvxHome password or a valid browser session.");
            var (page, html) = await ReadScopedMemberPage(AvxOrigin, new Uri(AvxOrigin, "login/"), jar, token, siteName: "AvxHome");
            var (action, fields) = TakefileLoginForm(AvxOrigin, page, html, account.Name, secret, exactLoginPath: "/login/");
            if (ShareChallenge.IsMatch(html) || action == null)
                throw new IOException("Sign in to AvxHome in your browser and enter the saved session.");
            await ReadScopedMemberPage(AvxOrigin, action, jar, token, fields, "AvxHome");
        }
        var (_, profile) = await ReadScopedMemberPage(AvxOrigin, AvxOrigin, jar, token, siteName: "AvxHome");
        if (!MemberLogoutLink.IsMatch(profile)) throw new IOException("AvxHome did not accept the saved account.");
        return jar;
    }

    private async Task<Uri> ResolveAvxRelay(Uri source, CookieContainer session, CancellationToken token)
    {
        var visited = new HashSet<Uri>();
        var current = source;
        while (AvxSite(current) != null && AvxRelayPath.IsMatch(current.AbsolutePath) && visited.Count < 5 && visited.Add(current))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (session != null && current.Host == AvxHomeAccount)
            {
                string cookie = session.GetCookieHeader(current);
                if (cookie.Length != 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                response.Headers.Location is not { } location) return null;
            current = new Uri(current, location);
            if (!IsDebridPublicLink(current) || current.Scheme != "https") return null;
            if (AvxSite(current) == null) return current;
        }
        return null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverAvxRelease(Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        string site = AvxSite(source);
        if (site == null || !(AvxReleasePath.IsMatch(source.AbsolutePath) || AvxOverviewPath.IsMatch(source.AbsolutePath) ||
            AvxRelayPath.IsMatch(source.AbsolutePath)) ||
            account != null && account.Provider != AvxHomeAccount) return null;
        var session = account == null ? null : await OpenAvxSession(account, token);
        return await ReadAvxPublication(source, destination, session, token, allowOverview: true, allowBrowser: true);
    }

    private async Task<IReadOnlyList<Package>> ReadAvxPublication(Uri source, string destination, CookieContainer session,
        CancellationToken token, bool allowOverview, bool allowBrowser)
    {
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (AvxRelayPath.IsMatch(address.AbsolutePath))
        {
            if (await ResolveAvxRelay(address, session, token) is { } delivery)
                return await DiscoverPackagesCore(delivery, destination, null, null, token, expandModSources: false);
            return allowBrowser ? await OpenAvxInBrowser(address, destination, token) : null;
        }
        using var response = await GetFollowing(address, token, (request, current) =>
        {
            if (current.Scheme != "https" || AvxSite(current) == null)
                throw new InvalidDataException("The release page redirected outside its publishing sites.");
            if (session != null && current.Host == AvxHomeAccount)
            {
                string cookie = session.GetCookieHeader(current);
                if (cookie.Length != 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
        });
        if (!response.IsSuccessStatusCode) return null;
        var page = response.RequestMessage.RequestUri;
        string html = await ReadText(response.Content, token);
        var packages = new List<Package>();
        var known = new HashSet<Uri>();
        var deliveries = new HashSet<Uri>();
        bool overview = allowOverview && AvxOverviewPath.IsMatch(page.AbsolutePath);
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string attributes = anchor.Groups["attributes"].Value;
            string href = ReadHtmlAttribute(attributes, "href");
            if (href.Length == 0 || href == "#")
                href = ReadHtmlAttribute(attributes, overview ? "data-release-url" : "data-download-url");
            href = WebUtility.HtmlDecode(href);
            if (!Uri.TryCreate(page, href, out var link) || link.Scheme != "https" || !IsDebridPublicLink(link)) continue;
            bool relay = AvxSite(link) != null && AvxRelayPath.IsMatch(link.AbsolutePath);
            bool release = overview && AvxSite(link) != null && AvxReleasePath.IsMatch(link.AbsolutePath);
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim();
            bool external = AvxSite(link) == null && label.StartsWith("Download from", StringComparison.OrdinalIgnoreCase);
            if (!(relay || release || external) || !known.Add(link)) continue;
            try
            {
                if (release)
                {
                    var entries = await ReadAvxPublication(link, destination, session, token, allowOverview: false, allowBrowser: false);
                    if (entries != null) packages.AddRange(entries);
                    continue;
                }
                var delivery = relay ? await ResolveAvxRelay(link, session, token) : link;
                if (delivery != null && deliveries.Add(delivery))
                    packages.AddRange(await DiscoverPackagesCore(delivery, destination, null, null, token, expandModSources: false));
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
            { }
        }
        if (packages.Count > 0) return packages;
        return allowBrowser ? await OpenAvxInBrowser(page, destination, token) : null;
    }

    private async Task<DownloadFile> ResolveQueuedAvxRelease(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (account != null && account.Provider != AvxHomeAccount || file.RequiresAccount && account == null ||
            file.FileAccount?.Matches(account) == false) return null;
        bool IsRelay(Uri address) => AvxSite(address) != null && AvxRelayPath.IsMatch(address.AbsolutePath);
        bool IsRelease(Uri address) => AvxSite(address) != null && AvxReleasePath.IsMatch(address.AbsolutePath);
        var relays = ReadQueuedStreamPages(file, source, IsRelay)
            .Concat(ReadQueuedDescriptorPages(file, IsRelay)).GroupBy(JPublicAddress).Take(2).ToArray();
        if (relays.Length > 1) return null;
        var relay = relays.SingleOrDefault()?.First();
        var releases = ReadQueuedStreamPages(file, source, IsRelease)
            .Concat(ReadQueuedDescriptorPages(file, IsRelease)).GroupBy(JPublicAddress).Take(2).ToArray();
        if (relay == null && releases.Length != 1) return null;
        var page = relay ?? releases[0].First();
        if (page == null) return null;
        try
        {
            var session = account == null ? null : await OpenAvxSession(account, token);
            var packages = await ReadAvxPublication(page, destination, session, token, allowOverview: false, allowBrowser: false);
            string checksum = ReadQueuedChecksum(file);
            var matches = packages?.SelectMany(package => package.Files)
                .Where(candidate => !candidate.RequiresAccount && string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
                    candidate.Hls?.Variant == file.Hls?.Variant && candidate.Dash == file.Dash && candidate.Hds == file.Hds &&
                    (candidate.Url == file.Url || relay != null && file.Size is > 0 && !file.HasEstimatedSize &&
                        candidate.Size == file.Size && !candidate.HasEstimatedSize ||
                     checksum != null && string.Equals(candidate.Checksum, checksum, StringComparison.OrdinalIgnoreCase)))
                .Take(2).ToArray();
            if (matches?.Length != 1) return null;
            var restored = RestoreIdentifiedQueuedFile(file, matches[0], checksum);
            if (restored != null) restored.RelativeFolder = file.RelativeFolder ?? restored.RelativeFolder;
            return restored;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or HttpRequestException or InvalidDataException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Package>> OpenAvxInBrowser(Uri page, string destination, CancellationToken token)
    {
        if (RequestBrowserLink == null) return null;
        var selected = await RequestBrowserLink(page, token);
        token.ThrowIfCancellationRequested();
        if (!IsWebDestination(selected.Address) || AvxSite(selected.Address) != null)
            throw new IOException("Select the resulting download link in your browser.");
        return await DiscoverPackagesCore(selected.Address, destination, selected.Account,
            selected.Account?.ArchiveOptions, token, expandModSources: false);
    }
}
