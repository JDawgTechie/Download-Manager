using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Transfaze = "transfaze.com";
    internal const string TransferIoPl = "transferio.pl";
    internal const string Transload = "transload.me";
    internal const string TriniMix = "trinimixzone.com";
    internal const string TropicShare = "tropicshare.com";
    internal const string Truefile = "truefile.cc";
    internal const string Tstorage = "tstorage.info";
    private static readonly Uri TriniOrigin = new("https://trinimixzone.com/");
    private static readonly Uri TropicOrigin = new("https://tropicshare.com/");
    private static readonly Uri TransloadApi = new("https://api.transload.me/");
    private static readonly Regex TriniThread = Route(@"/forum/(?:showthread\.php|thread-[^/]+\.html|[^/]+)");
    private static readonly Regex TriniPosts = new("""
        <!--\s*start:\s*postbit\s*-->(?<value>[\s\S]*?)<!--\s*end:\s*postbit\s*-->
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TropicFile = Route(@"/files/(?<value>[0-9]+)");
    private static readonly Regex TropicWait = new(@"<count>\s*(?<value>[0-9]+)\s*</count>", RegexOptions.IgnoreCase);
    private static readonly Regex TropicLogin = new("""
        \bclass\s*=\s*["'][^"']*\bsettings-panel\b
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TropicPremium = new(@"<span>\s*Premium\b", RegexOptions.IgnoreCase);
    private static readonly Regex TrendyPath = Route(@"/(?:video/[a-z0-9-]*-(?<id>[0-9]+)\.html|embed/(?<id>[0-9]+))");
    private static readonly Regex TrAppField = new("""
        \bapp\[\s*["'](?<key>csrf|token)["']\s*\]\s*=\s*["'](?<value>[^"'<>]{1,4096})["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsTriniThread(Uri source) => IsPostVideoAddress(source, TriniMix) && TriniThread.IsMatch(source.AbsolutePath) &&
        !source.AbsolutePath.EndsWith("/member.php", StringComparison.OrdinalIgnoreCase) &&
        !source.AbsolutePath.EndsWith("/index.php", StringComparison.OrdinalIgnoreCase);

    internal static bool IsTropicFile(Uri source) => IsPostVideoAddress(source, TropicShare) && TropicFile.IsMatch(source.AbsolutePath);

    private async Task<Dictionary<string, object>> CallTransload(SavedAccount account, string action, Uri file, CancellationToken token)
    {
        if (account is not { Provider: Transload, Enabled: true } || string.IsNullOrWhiteSpace(account.Name) ||
            string.IsNullOrWhiteSpace(account.Secret())) throw new IOException("Enter the Transload account credentials.");
        var query = HttpUtility.ParseQueryString("");
        query["require"] = action;
        query["username"] = account.Name;
        query["password"] = account.Secret();
        if (file != null) query["link"] = file.AbsoluteUri;
        using var request = new HttpRequestMessage(HttpMethod.Get, new UriBuilder(TransloadApi) { Query = query.ToString() }.Uri);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"Transload returned HTTP {(int)response.StatusCode}.");
        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (data == null) throw new IOException("The Transload API did not return an account or download result.");
        string code = Get(data, "result");
        if (code != "0" && !(code == null && action == "supporthost" && ArdObjects(data, "host_list").Length > 0))
            throw new IOException(code switch
            {
                "4" => "The Transload account has insufficient balance.",
                "5" => "Transload did not accept the saved credentials.",
                "2" => "Transload does not support the selected file host.",
                _ => "Transload did not complete the request."
            });
        return data;
    }

    private async Task CheckTransload(SavedAccount account, CancellationToken token)
    {
        var data = await CallTransload(account, "accountdetalis", null, token);
        if (!decimal.TryParse(Get(data, "balance"), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal balance) || balance <= 0)
            throw new IOException("The Transload account has no available balance.");
        account.EngineStatus = "Signed in (Premium)";
        await CallTransload(account, "supporthost", null, token);
    }

    private async Task<Uri> GenerateTransload(SavedAccount account, Uri source, CancellationToken token)
    {
        if (!IsDebridPublicLink(source)) throw new IOException("Enter a public link for Transload.");
        var data = await CallTransload(account, "downloadfile", source, token);
        var delivery = ReadMediaLink(TransloadApi, Get(data, "link"));
        if (!IsGeneratedFile(delivery, Transload) || delivery == source) throw new IOException("Transload did not provide a downloadable link.");
        return delivery;
    }

    private async Task<CookieContainer> OpenTriniMix(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, TriniOrigin, TriniMix);
        if (cookies.Count == 0)
        {
            string secret = account?.Secret();
            if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(account?.Name))
                throw new IOException("Save the TriniMixZone sign-in or its browser session.");
            var (page, html) = await ReadScopedMemberPage(TriniOrigin, new Uri(TriniOrigin, "forum/member.php?action=login"),
                cookies, token, siteName: "TriniMixZone");
            var (action, fields) = ReadRegionalForm(TriniOrigin, page, html, (address, body) =>
                address.AbsolutePath == "/forum/member.php" &&
                (HasPublishedFormField(body, "quick_username") || HasPublishedFormField(body, "username")) &&
                (HasPublishedFormField(body, "quick_password") || HasPublishedFormField(body, "password")));
            if (action == null) throw new IOException("Finish sign-in in your browser and save the TriniMixZone session.");
            bool quick = html.IndexOf("quick_username", StringComparison.OrdinalIgnoreCase) >= 0;
            fields[quick ? "quick_username" : "username"] = account.Name;
            fields[quick ? "quick_password" : "password"] = secret;
            await ReadScopedMemberPage(TriniOrigin, action, cookies, token, fields, "TriniMixZone");
        }
        var (_, profile) = await ReadScopedMemberPage(TriniOrigin, new Uri(TriniOrigin, "forum/index.php"), cookies, token, siteName: "TriniMixZone");
        if (profile.IndexOf("action=logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("TriniMixZone did not accept the saved session.");
        account.EngineStatus = "Signed in";
        return cookies;
    }

    private async Task<IReadOnlyList<Package>> DiscoverTriniLinks(Uri source, string destination, SavedAccount account, CancellationToken token,
        bool allowBrowser = true)
    {
        if (!IsTriniThread(source) || account != null && account.Provider != TriniMix) return null;
        var cookies = account == null ? new CookieContainer() : await OpenTriniMix(account, token);
        var (page, html) = await ReadScopedMemberPage(TriniOrigin, new Uri(TriniOrigin, source.PathAndQuery), cookies, token, siteName: "TriniMixZone");
        var links = TriniPosts.Matches(html).Cast<Match>().SelectMany(post => SPageLinks(page, post.Groups["value"].Value))
            .Where(address => IsPublicRelayTarget(address, TriniMix));
        var result = await DiscoverBundleTargets(links, destination, token);
        if (result.Count == 0 && allowBrowser && html.IndexOf("alerta_thx", StringComparison.OrdinalIgnoreCase) >= 0 && RequestBrowserLink != null)
        {
            var (link, _) = await RequestBrowserLink(page, token);
            if (IsPublicRelayTarget(link, TriniMix)) return await DiscoverBundleTargets(new[] { link }, destination, token);
        }
        return result;
    }

    private async Task<CookieContainer> OpenTropicSession(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, TropicOrigin, TropicShare);
        if (account == null) return cookies;
        if (account is not { Provider: TropicShare, Enabled: true }) throw new IOException("Select the saved TropicShare account.");
        if (cookies.Count == 0)
        {
            var (page, html) = await ReadScopedMemberPage(TropicOrigin, TropicOrigin, cookies, token, siteName: "TropicShare");
            var (action, fields) = TakefileLoginForm(TropicOrigin, page, html, account.Name, account.Secret(), exactLoginPath: "/users/login");
            if (action == null || action.AbsolutePath != "/users/login")
                throw new IOException("Sign in to TropicShare in your browser and save the session.");
            await ReadScopedMemberPage(TropicOrigin, action, cookies, token, fields, "TropicShare");
        }
        var (_, result) = await ReadScopedMemberPage(TropicOrigin, TropicOrigin, cookies, token, siteName: "TropicShare");
        if (!TropicLogin.IsMatch(result)) throw new IOException("TropicShare did not confirm the saved account.");
        account.EngineStatus = TropicPremium.IsMatch(result) ? "Signed in (Premium)" : "Signed in";
        return cookies;
    }

    private async Task<Package> DiscoverTropicFile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsTropicFile(source) || account != null && account.Provider != TropicShare) return null;
        var cookies = await OpenTropicSession(account, token);
        var (page, html) = await ReadScopedMemberPage(TropicOrigin, new Uri(TropicOrigin, source.PathAndQuery), cookies, token, siteName: "TropicShare");
        string title = EGalleryTitle(page, html);
        var package = new Package { Source = source, Destination = destination, Name = title, Account = account };
        AddEGalleryFile(package, page, title);
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        BindFileToAccount(package.Files[0], account);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(premium, premium, 0, MaximumChunks: premium ? 4 : 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenTropicFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowBrowser = true)
    {
        account = SelectBoundProviderAccount(file, account, TropicShare);
        var cookies = await OpenTropicSession(account, token);
        var (page, html) = await ReadScopedMemberPage(TropicOrigin, new Uri(TropicOrigin, file.Url.PathAndQuery), cookies, token, siteName: "TropicShare");
        string id = FilePageValue(TropicFile, file.Url.AbsolutePath);
        Uri delivery = null;
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        if (premium) delivery = new Uri(TropicOrigin, "files/download/premium/" + id);
        else if (!ShareChallenge.IsMatch(html) && html.IndexOf("captcha", StringComparison.OrdinalIgnoreCase) < 0 &&
            int.TryParse(FilePageValue(TropicWait, html), out int seconds) && seconds is >= 0 and <= 120)
        {
            var (_, result) = await ReadScopedMemberPage(TropicOrigin, new Uri(TropicOrigin, "files/time/"), cookies, token,
                new Dictionary<string, string> { ["id"] = id }, "TropicShare", request =>
                {
                    request.Headers.Referrer = page;
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                });
            var data = ReadProviderJsonObject(result);
            if (string.Equals(Get(Map(data, "response"), "status"), "success", StringComparison.OrdinalIgnoreCase) &&
                Get(data, "uid") is { } uid && Regex.IsMatch(uid, @"\A[a-zA-Z0-9_-]{1,160}\z"))
            {
                if (seconds > 0) await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                delivery = new Uri(TropicOrigin, "files/download/?uid=" + Uri.EscapeDataString(uid));
            }
        }
        if (delivery == null && allowBrowser && RequestBrowserLink != null)
        {
            var (link, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(link) && link != page) delivery = link;
        }
        if (!IsPublishedFileDelivery(delivery)) throw new IOException("Open the TropicShare page in your browser to finish the download.");
        return await OpenKFileDelivery(file, delivery, (request, target) =>
        {
            if (IsTakefileOrigin(TropicOrigin, target) && cookies.GetCookieHeader(target) is { Length: > 0 } header)
                request.Headers.TryAddWithoutValidation("Cookie", header);
            if (premium) range(request, target);
        }, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedTropic(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != TropicShare ||
            saved.HasSegmentedMedia) return null;
        var page = IsTropicFile(saved.Url) ? saved.Url : IsTropicFile(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverTropicFile(page, destination, account, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancel) => OpenTropicFile(file, account, range, cancel, allowBrowser: false), token,
            !IsTropicFile(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedTrini(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != TriniMix ||
            !IsTriniThread(source) || !IsPublishedFileDelivery(saved.Url)) return null;
        var packages = await DiscoverTriniLinks(source, destination, account, token, allowBrowser: false);
        return await MatchQueuedSCollection(saved, source, packages, probeDirect: false, token);
    }

    private static bool IsTrLink(Uri address) =>
        (IsPostVideoAddress(address, "tr.link") || IsPostVideoAddress(address, "ay.link") || IsPostVideoAddress(address, "aylink.co")) &&
        Regex.IsMatch(address.AbsolutePath, @"\A/(?!dmca|skype|webroot)[a-zA-Z0-9]+/?\z", RegexOptions.IgnoreCase);

    private async Task<Uri> ReadTrLinkTarget(Uri page, string html, HttpResponseMessage landing, CancellationToken token)
    {
        if (ShareChallenge.IsMatch(html) || html.IndexOf("turnstile-form", StringComparison.OrdinalIgnoreCase) >= 0) return null;
        var fields = TrAppField.Matches(html).Cast<Match>().ToLookup(match => match.Groups["key"].Value,
            match => match.Groups["value"].Value, StringComparer.OrdinalIgnoreCase);
        string csrf = fields["csrf"].FirstOrDefault();
        string ticket = fields["token"].FirstOrDefault();
        if (csrf == null || ticket == null) return null;
        if (int.TryParse(ShareWait.Match(html).Groups["seconds"].Value, out int seconds) && seconds > 0)
        {
            if (seconds > 120) return null;
            await Task.Delay(TimeSpan.FromSeconds(seconds), token);
        }
        var origin = new Uri(page.GetLeftPart(UriPartial.Authority));
        var query = HttpUtility.ParseQueryString("");
        query["alias"] = page.AbsolutePath.Trim('/');
        query["csrf"] = csrf;
        query["token"] = ticket;
        query["_"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "links/go2?" + query));
        request.Headers.Referrer = page;
        var cookies = new CookieContainer();
        if (landing.Headers.TryGetValues("Set-Cookie", out var headers))
            foreach (string header in headers)
                try { cookies.SetCookies(page, header); }
                catch (CookieException) { }
        if (cookies.GetCookieHeader(page) is { Length: > 0 } cookie)
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        var target = ReadMediaLink(page, Get(ReadProviderJsonObject(await ReadText(response.Content, token)), "url"));
        return IsPublishedFileDelivery(target) && target != page ? target : null;
    }
}

