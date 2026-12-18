using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Xt7 = "xt7.pl";
    private static readonly Uri Xt7Origin = new("https://xt7.pl/");
    internal const string Tb7 = "tb7.pl";
    internal const string TenStream = "tenstream.net";
    internal const string Terabytez = "terabytez.org";
    internal const string TheTube = "the.tube";
    private static readonly Uri Tb7Origin = new("https://tb7.pl/");
    private static readonly Uri BrowsersOrigin = new("https://br0wsers.com/");
    private static readonly Regex TBrowserEntry = Route(@"/blog/detail/(?<slug>[a-z0-9_-]+)-(?<article>[0-9]+)-(?<edition>[0-9]+)\.html");
    private static readonly Regex TaiwebsEntry = Route(@"/[^?#]+[0-9]\.html");
    private static readonly Regex TempShPath = Route(@"/[a-z0-9]+/[^/]+");
    private static readonly Regex TenDrivesPath = Route(@"/(?:b/[a-z0-9]{10,}|(?:file|f)/[a-z0-9_-]+)");
    private static readonly Regex TenFilesPath = Route(@"/file/[a-z0-9]+");
    private static readonly Regex TLegacyFile = Route(@"/[a-f0-9]{16}(?:/[^/]+)?");
    private static readonly Regex Tb7Expiry = new(@"\b[0-9]{2}\.[0-9]{2}\.[0-9]{4}\s*/\s*[0-9]{2}:[0-9]{2}\b");
    private static readonly Regex Tb7Quota = new(@"\b(?:Pozostały Limit Premium do wykorzystania|Pozostały limit na serwisy dodatkowe)\s*:\s*<b>(?<value>[^<]+)",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Tb7Logout = new("""\bhref\s*=\s*["']/\?wyloguj(?:[^"']*)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TempShSize = new(@"\bFile Size\s*</th>\s*<td[^>]*>(?<value>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<(CookieContainer Cookies, string Profile)> OpenTb7(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Tb7 or Xt7 }) throw new IOException("Select a saved TB7 account.");
        var origin = account.Provider == Xt7 ? Xt7Origin : Tb7Origin;
        var jar = SCookies(account, origin, account.Provider);
        var profileAddress = new Uri(origin, "mojekonto");
        if (jar.Count == 0)
        {
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "login"), jar, token, siteName: "TB7");
            if (ShareChallenge.IsMatch(html)) throw new IOException("Sign in through your browser and enter the TB7 session.");
            var (action, fields) = TakefileLoginForm(origin, page, html, account.Name, account.Secret(), exactLoginPath: "/login");
            if (action == null || string.IsNullOrWhiteSpace(account.Secret()))
                throw new IOException("Enter a TB7 password or signed-in browser session.");
            await ReadScopedMemberPage(origin, action, jar, token, fields, "TB7");
        }
        var (_, profile) = await ReadScopedMemberPage(origin, profileAddress, jar, token, siteName: "TB7");
        if (!Tb7Logout.IsMatch(profile)) throw new IOException("TB7 did not accept the saved sign-in.");
        return (jar, profile);
    }

    private async Task CheckTb7(SavedAccount account, CancellationToken token)
    {
        var (cookies, profile) = await OpenTb7(account, token);
        account.EngineStatus = Tb7Expiry.IsMatch(profile) ? "Signed in (Premium)" : "Signed in";
        string quota = FilePageValue(Tb7Quota, profile);
        account.EngineTraffic = quota.Length == 0 ? null : ReadPublishedSize(quota);
        account.EngineUnlimitedTraffic = profile.IndexOf("Bez limitu", StringComparison.OrdinalIgnoreCase) >= 0;
        await ReadTb7Hosts(account.Provider == Xt7 ? Xt7Origin : Tb7Origin, cookies, token);
    }

    private async Task<string[]> ReadTb7Hosts(Uri origin, CookieContainer cookies, CancellationToken token)
    {
        var (_, supported) = await ReadScopedMemberPage(origin, new Uri(origin, "jdhostingi.txt"), cookies, token, siteName: "TB7");
        return supported.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim().ToLowerInvariant()).Where(value => Uri.CheckHostName(value) == UriHostNameType.Dns && value.Contains("."))
            .Distinct().ToArray();
    }

    private async Task<Uri> GenerateTb7(SavedAccount account, Uri source, CancellationToken token)
    {
        if (!IsDebridPublicLink(source)) throw new IOException("Enter a public link for TB7.");
        var (cookies, _) = await OpenTb7(account, token);
        var origin = account.Provider == Xt7 ? Xt7Origin : Tb7Origin;
        var hosts = await ReadTb7Hosts(origin, cookies, token);
        if (hosts.Length > 0 && !hosts.Any(host => IsHost(source, host)))
            throw new IOException("TB7 does not list this file host.");
        var endpoint = new Uri(origin, "mojekonto/sciagaj");
        var first = new Dictionary<string, string> { ["step"] = "1", ["content"] = source.AbsoluteUri };
        var (_, selection) = await ReadScopedMemberPage(origin, endpoint, cookies, token, first, "TB7");
        if (ShareChallenge.IsMatch(selection) || selection.IndexOf("Wymagane dodatkowe", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new IOException("TB7 could not prepare the transfer with the saved account.");
        var fields = new Dictionary<string, string> { ["step"] = "2", ["0"] = "on" };
        var (_, result) = await ReadScopedMemberPage(origin, endpoint, cookies, token, fields, "TB7");
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(result))
        {
            string label = AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "").Trim();
            if (!label.Equals("Pobierz", StringComparison.OrdinalIgnoreCase)) continue;
            var delivery = ReadMediaLink(endpoint, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (IsGeneratedFile(delivery, account.Provider) && delivery != source) return delivery;
        }
        throw new IOException("TB7 did not provide a downloadable result.");
    }

    private async Task<IReadOnlyList<Package>> DiscoverTaiwebs(Uri source, string destination, CancellationToken token)
    {
        var seeds = new List<Uri>();
        if (IsPostVideoAddress(source, "taiwebs.com") && TaiwebsEntry.IsMatch(source.AbsolutePath))
        {
            var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), "taiwebs.com", token);
            if (html == null) return null;
            seeds.AddRange(SPageLinks(page, html).Where(link => IsPostVideoAddress(link, "br0wsers.com") && TBrowserEntry.IsMatch(link.AbsolutePath)));
        }
        else if (IsPostVideoAddress(source, "br0wsers.com") && TBrowserEntry.IsMatch(source.AbsolutePath)) seeds.Add(source);
        else return null;

        var packages = new List<Package>();
        foreach (var seed in seeds.Distinct())
        {
            var match = TBrowserEntry.Match(seed.AbsolutePath);
            var page = new Uri(BrowsersOrigin, seed.PathAndQuery);
            var form = new Dictionary<string, string>
            {
                ["ils"] = match.Groups["edition"].Value, ["tlv"] = match.Groups["article"].Value, ["actions"] = "bannersxyz"
            };
            var (_, result) = await ReadScopedMemberPage(BrowsersOrigin, new Uri(BrowsersOrigin, "data.php"), new CookieContainer(),
                token, form, "Br0wsers", request =>
                {
                    request.Headers.Referrer = page;
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                    request.Headers.TryAddWithoutValidation("Origin", BrowsersOrigin.GetLeftPart(UriPartial.Authority));
                });
            var links = new HashSet<Uri>();
            foreach (var link in SPageLinks(page, result))
            {
                if (IsTakefileOrigin(BrowsersOrigin, link) && !TBrowserEntry.IsMatch(link.AbsolutePath))
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, link);
                    request.Headers.Referrer = page;
                    using var redirect = await SendForHeaders(request, token);
                    if ((int)redirect.StatusCode is >= 300 and < 400 && redirect.Headers.Location is { } location)
                    {
                        var target = new Uri(link, location);
                        if (IsPublicRelayTarget(target, "br0wsers.com")) links.Add(target);
                    }
                }
                else if (IsPublicRelayTarget(link, "br0wsers.com")) links.Add(link);
            }
            packages.AddRange(await DiscoverBundleTargets(links, destination, token));
        }
        return packages;
    }

    private static string TFileHost(Uri source)
    {
        if (IsPostVideoAddress(source, "temp.sh") && TempShPath.IsMatch(source.AbsolutePath)) return "temp.sh";
        if (IsPostVideoAddress(source, "10drives.com") && TenDrivesPath.IsMatch(source.AbsolutePath)) return "10drives.com";
        if ((IsPostVideoAddress(source, "tenfiles.com") || IsPostVideoAddress(source, "tenfiles.info")) &&
            TenFilesPath.IsMatch(source.AbsolutePath)) return "tenfiles.com";
        return null;
    }

    private async Task<Package> DiscoverTFilePage(Uri source, string destination, CancellationToken token)
    {
        string site = TFileHost(source);
        if (site == null) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), FolderDomain(source), token);
        if (html == null) return null;
        string name = EGalleryTitle(page, html);
        if (site == "temp.sh") name = Uri.UnescapeDataString(page.Segments.Last().TrimEnd('/'));
        string sizeText = FilePageValue(TempShSize, html);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        AddEGalleryFile(package, JPublicAddress(source), name, sizeText.Length == 0 ? null : ReadPublishedSize(sizeText));
        if (site == "temp.sh") package.Files[0].HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumChunks: 1, ProbeRanges: false);
        return package;
    }

    private async Task<HttpResponseMessage> OpenTFilePage(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowBrowser = true)
    {
        var start = JPublicAddress(file.Url);
        var origin = new Uri(start.GetLeftPart(UriPartial.Authority));
        string site = TFileHost(start);
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, start, jar, token, siteName: site);
        var delivery = AlphaEpisodeAnchors.Matches(html).Cast<Match>()
            .Where(anchor => ReadHtmlAttribute(anchor.Groups["attributes"].Value, "download").Length > 0 ||
                AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "").IndexOf("download", StringComparison.OrdinalIgnoreCase) >= 0)
            .Select(anchor => ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href")))
            .FirstOrDefault(target => IsPublishedFileDelivery(target) && target != page && TFileHost(target) == null);
        if (delivery == null)
        {
            var (submit, fields) = ReadRegionalForm(origin, page, html, (_, body) =>
                body.IndexOf("download", StringComparison.OrdinalIgnoreCase) >= 0 &&
                body.IndexOf("captcha", StringComparison.OrdinalIgnoreCase) < 0);
            if (submit != null)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, submit) { Content = new FormUrlEncodedContent(fields) };
                request.Headers.Referrer = page;
                if (jar.GetCookieHeader(submit) is { Length: > 0 } cookie) request.Headers.TryAddWithoutValidation("Cookie", cookie);
                var posted = await SendForHeaders(request, token);
                if (HasAnonymousAttachment(posted)) return posted;
                using (posted)
                    if ((int)posted.StatusCode is >= 300 and < 400 && posted.Headers.Location is { } location)
                        delivery = new Uri(submit, location);
            }
        }
        if (delivery == null && allowBrowser && RequestBrowserLink != null)
        {
            var (chosen, _) = await RequestBrowserLink(start, token);
            if (IsPublishedFileDelivery(chosen) && chosen != start) delivery = chosen;
        }
        if (!IsPublishedFileDelivery(delivery))
            throw new IOException("Open the file page in your browser to complete the download step.");
        return await OpenKFileDelivery(file, delivery, (request, target) =>
        {
            if (IsTakefileOrigin(origin, target) && jar.GetCookieHeader(target) is { Length: > 0 } cookie)
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            if (site != "temp.sh") range(request, target);
        }, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedTFilePage(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia) return null;
        string site = saved.EngineHost switch
        {
            "tempsh" => "temp.sh",
            "tendrivescom" => "10drives.com",
            _ => "tenfiles.com"
        };
        var page = TFileHost(saved.Url) == site ? saved.Url : TFileHost(source) == site ? source : null;
        if (page == null) return null;
        var package = await DiscoverTFilePage(page, destination, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancel) => OpenTFilePage(file, range, cancel, allowBrowser: false), token,
            TFileHost(saved.Url) != site && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedTaiwebs(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || source == null || !IsPublishedFileDelivery(saved.Url)) return null;
        var packages = await DiscoverTaiwebs(source, destination, token);
        return await MatchQueuedSCollection(saved, source, packages, probeDirect: false, token);
    }

    private async Task<Package> DiscoverTerabytezRedirect(Uri source, string destination, SavedAccount account, CancellationToken token,
        bool allowBrowser = true)
    {
        if (!IsPostVideoAddress(source, Terabytez) || !TLegacyFile.IsMatch(source.AbsolutePath)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, JPublicAddress(source));
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location == null) return null;
        var target = new Uri(source, response.Headers.Location);
        if (AnonymousShareProvider(target) != Terabytez) return null;
        return await DiscoverAnonymousShare(target, destination, account, token, allowBrowser);
    }

    private async Task<DownloadFile> ResolveQueuedTerabytezRedirect(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != Terabytez) return null;
        bool IsRelay(Uri address) => IsPostVideoAddress(address, Terabytez) && TLegacyFile.IsMatch(address.AbsolutePath);
        var page = IsRelay(saved.Url) ? saved.Url : IsRelay(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverTerabytezRedirect(page, destination, account, token, allowBrowser: false);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase) ||
            !IsRelay(saved.Url) && saved.Url != current.Url) return null;
        current.RelativeFolder = saved.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }
}

