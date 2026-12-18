using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string LeechAll = "leechall.io";
    private const string Linkgen = "linkgen.vip";
    private const string LinkSnappy = "linksnappy.com";
    private const string LinksVip = "linksvip.net";
    private static readonly Regex LeechAllCookie = new(@"(?:\A|;\s*)access_token=(?<token>[^\s;]+)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex LinkgenTraffic = new(
        """Used\s+Today:\s*<[^>]*>\s*(?<used>[^/<]+)/(?<limit>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LGeneratorPassword = new(
        @"(?:password|passcode).{0,24}(?:required|invalid|incorrect|wrong)|(?:required|invalid|incorrect|wrong).{0,24}(?:password|passcode)",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private sealed record LGeneratorSession(Uri Origin, CookieContainer Cookies, string Bearer, bool Premium, string Markup = null);

    private static bool IsLLinkGenerator(string provider) => provider is LeechAll or Linkgen or LinkSnappy or LinksVip;

    private async Task<LGeneratorSession> OpenLGeneratorAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true } || !IsLLinkGenerator(account.Provider))
            throw new IOException("Select an enabled link generator account.");
        var origin = new Uri("https://" + account.Provider + "/");
        string secret = account.Secret();
        if (account.Provider == LeechAll)
        {
            string cookie = ReadSiteCookieHeader(secret, LeechAll, origin.Host);
            string bearer = secret?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true ? secret.Substring(7).Trim() :
                LeechAllCookie.Match(cookie ?? "").Groups["token"].Value;
            if (bearer is not { Length: > 0 and <= 4096 } || !HttpToken68.IsMatch(bearer))
                throw new IOException("Complete LeechAll sign-in in your browser and save its authorized session.");
            var session = new LGeneratorSession(origin, null, bearer, false);
            var profile = Map(await ReadLGeneratorJson(session, "api/user/account", token), "data");
            if (!string.Equals(Get(profile, "status"), "active", StringComparison.OrdinalIgnoreCase))
                throw new IOException("LeechAll did not accept the saved account.");
            var quota = Map(await ReadLGeneratorJson(session, "api/user/bandwidth", token), "bandwidth");
            if (Number(quota, "maximum") is { } max && Number(quota, "usage") is { } used)
                account.EngineTraffic = Math.Max(0, max - used);
            bool premium = KFileTrue(profile, "has_premium");
            account.EngineStatus = premium ? "Premium account" : "Signed in (Premium required for downloads)";
            return session with { Premium = premium };
        }

        var cookies = ReadJBrowserSession(account, origin);
        var website = new LGeneratorSession(origin, cookies, null, false);
        if (account.Provider == LinkSnappy)
        {
            if (cookies.GetCookies(origin).Count == 0)
            {
                EnsureLGeneratorCredentials(account, secret);
                string route = "api/AUTHENTICATE?username=" + Uri.EscapeDataString(account.Name) + "&password=" + Uri.EscapeDataString(secret);
                try
                {
                    var signed = await ReadLGeneratorJson(website, route, token);
                    if (signed == null || LGeneratorError(signed) != null) throw new IOException("The account rejected the request.");
                }
                catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or IOException or TimeoutException)
                {
                    throw new IOException("LinkSnappy did not accept the saved credentials.");
                }
            }
            var response = await ReadLGeneratorJson(website, "api/USERDETAILS", token);
            var profile = Map(response, "return");
            if (profile == null || LGeneratorError(response) != null)
                throw new IOException("LinkSnappy did not accept the saved account.");
            account.EngineUnlimitedTraffic = string.Equals(Get(profile, "trafficleft"), "unlimited", StringComparison.OrdinalIgnoreCase);
            account.EngineTraffic = Number(profile, "trafficleft");
            if (Number(profile, "maxtraffic") is { } max && Number(profile, "trafficused") is { } used)
            {
                long today = Math.Max(0, max - used);
                account.EngineTraffic = account.EngineTraffic is { } remaining ? Math.Min(today, remaining) : today;
                account.EngineUnlimitedTraffic = false;
            }
            bool paid = Number(profile, "expire") > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
                string.Equals(Get(profile, "accountType"), "elite", StringComparison.OrdinalIgnoreCase);
            account.EngineStatus = paid ? "Elite account" : "Free account";
            return website with { Premium = paid };
        }

        if (account.Provider == LinksVip)
        {
            var home = await ReadScopedMemberPage(origin, origin, cookies, token, siteName: LinksVip);
            if (home.Html.IndexOf("/login/logout.php", StringComparison.OrdinalIgnoreCase) < 0)
            {
                EnsureLGeneratorCredentials(account, secret);
                if (ShareChallenge.IsMatch(home.Html) || ConexaoChallenge.IsMatch(home.Html))
                    throw new IOException("Complete LinksVIP sign-in in the browser and save the resulting session.");
                var fields = new Dictionary<string, string> { ["auto_login"] = "checked", ["u"] = account.Name, ["p"] = secret };
                var (_, login) = await ReadScopedMemberPage(origin, new Uri(origin, "login/"), cookies, token, fields, LinksVip, ConfigureLGeneratorAjax);
                var result = ParseLGeneratorJson(login);
                string status = Get(result, "status");
                if (result == null || status != null && status != "1") throw new IOException("LinksVIP did not accept the saved login.");
                home = await ReadScopedMemberPage(origin, new Uri(origin, "login/logined.php"), cookies, token, siteName: LinksVip);
            }
            if (home.Html.IndexOf("/login/logout.php", StringComparison.OrdinalIgnoreCase) < 0)
                throw new IOException("LinksVIP did not confirm the saved account.");
            account.EngineStatus = "Link generator available";
            return website with { Markup = home.Html };
        }

        var downloader = new Uri(origin, "downloader.php");
        if (cookies.GetCookies(origin).Count == 0)
        {
            EnsureLGeneratorCredentials(account, secret);
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "login.php"), cookies, token, siteName: Linkgen);
            if (ShareChallenge.IsMatch(html) || ConexaoChallenge.IsMatch(html))
                throw new IOException("Complete LinkGen sign-in in the browser and save the resulting session.");
            var (action, fields) = TakefileLoginForm(origin, page, html, account.Name, secret, exactLoginPath: "/login.php");
            if (action == null) throw new IOException("LinkGen did not publish a supported sign-in form.");
            await ReadScopedMemberPage(origin, action, cookies, token, fields, Linkgen);
        }
        var (current, markup) = await ReadScopedMemberPage(origin, downloader, cookies, token, siteName: Linkgen);
        if (current.AbsolutePath != downloader.AbsolutePath || markup.IndexOf("logout.php", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("LinkGen did not accept the saved account.");
        var traffic = LinkgenTraffic.Match(markup);
        if (ParseDataHuSize(traffic.Groups["used"].Value) is { } consumed && ParseDataHuSize(traffic.Groups["limit"].Value) is { } daily)
            account.EngineTraffic = Math.Max(0, daily - consumed);
        account.EngineStatus = "Link generator available";
        return website with { Markup = markup, Premium = true };
    }

    private static void EnsureLGeneratorCredentials(SavedAccount account, string secret)
    {
        if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(secret))
            throw new IOException($"Enter the {account.Provider} credentials or save an authorized browser session.");
    }

    private static Dictionary<string, object> ParseLGeneratorJson(string html) =>
        html?.TrimStart().StartsWith("{", StringComparison.Ordinal) == true ? Parse(html) : null;

    private static void ConfigureLGeneratorAjax(HttpRequestMessage request)
    {
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
    }

    private async Task<Dictionary<string, object>> ReadLGeneratorJson(LGeneratorSession session, string route, CancellationToken token)
    {
        var endpoint = new Uri(session.Origin, route);
        if (!IsTakefileOrigin(session.Origin, endpoint)) throw new InvalidDataException("Invalid link-generator endpoint.");
        if (session.Bearer != null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", session.Bearer);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await SendForHeaders(request, token);
            return response.IsSuccessStatusCode ? ParseLGeneratorJson(await ReadText(response.Content, token)) : null;
        }
        var (_, body) = await ReadScopedMemberPage(session.Origin, endpoint, session.Cookies, token,
            siteName: session.Origin.Host, headers: ConfigureLGeneratorAjax);
        return ParseLGeneratorJson(body);
    }

    private static string LGeneratorError(Dictionary<string, object> data)
    {
        string problem = Get(data, "error");
        if (problem is "true" or "True" or "1" || string.Equals(Get(data, "status"), "error", StringComparison.OrdinalIgnoreCase))
            return Get(data, "message") ?? problem ?? "error";
        return problem is null or "" or "false" or "False" or "0" ? null : problem;
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateLLink(SavedAccount account, Uri source,
        string password, bool allowPrompt, CancellationToken token)
    {
        if (!IsDebridPublicLink(source)) throw new IOException("Enter a public file URL.");
        var session = await OpenLGeneratorAccount(account, token);
        Uri address = null;
        if (account.Provider == LeechAll)
        {
            if (!session.Premium) throw new IOException("LeechAll requires an active premium account to generate download links.");
            var fields = new Dictionary<string, object> { ["url"] = source.AbsoluteUri };
            if (!string.IsNullOrEmpty(password)) fields["password"] = password;
            var referrer = new Uri(session.Origin, "downloader");
            var result = await PostKFileJson(session.Origin, "api/user/generator", fields, token, session.Bearer, referrer);
            if (allowPrompt && LGeneratorPassword.IsMatch(Get(result, "message") ?? ""))
            {
                password = await ReadDropCollectionPassword(source.Host, token);
                fields["password"] = password;
                result = await PostKFileJson(session.Origin, "api/user/generator", fields, token, session.Bearer, referrer);
            }
            if (KFileNeedsBrowser(result) || string.Equals(Get(result, "message"), "Please verify to continue.", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Complete the LeechAll download verification in your browser.");
            address = ReadMediaLink(session.Origin, Get(Map(result, "file"), "dllink"));
        }
        else if (account.Provider == LinkSnappy)
        {
            string method = session.Premium ? "linkgen" : "linkfree";
            var fields = new Dictionary<string, string> { ["link"] = source.AbsoluteUri, ["type"] = "" };
            var json = new JavaScriptSerializer();
            Dictionary<string, object> result = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!string.IsNullOrEmpty(password)) fields["linkpass"] = password;
                result = ArdObjects(await ReadLGeneratorJson(session,
                    "api/" + method + "?genLinks=" + Uri.EscapeDataString(json.Serialize(fields)), token), "links").FirstOrDefault();
                string failure = LGeneratorError(result) ?? Get(result, "message") ?? "";
                if (!LGeneratorPassword.IsMatch(failure)) break;
                if (!allowPrompt || attempt > 0) throw new IOException("LinkSnappy requires the correct file password.");
                password = await ReadDropCollectionPassword(source.Host, token);
            }
            if (result?.ContainsKey("cacheDL") == true && Get(result, "hash") is { Length: > 0 } job)
                await WaitForLinkSnappyCache(session, job, token);
            address = ReadMediaLink(session.Origin, Get(result, "generated"));
        }
        else if (account.Provider == LinksVip)
        {
            if (ShareChallenge.IsMatch(session.Markup)) throw new IOException("Complete LinksVIP download verification in your browser.");
            var fields = new Dictionary<string, string>
            {
                ["link"] = source.AbsoluteUri, ["pass"] = password ?? "undefined", ["hash"] = "undefined", ["captcha"] = ""
            };
            var (_, body) = await ReadScopedMemberPage(session.Origin, new Uri(session.Origin, "GetLinkFs"), session.Cookies, token,
                fields, LinksVip, ConfigureLGeneratorAjax);
            address = ReadMediaLink(session.Origin, Get(ParseLGeneratorJson(body), "linkvip"));
        }
        else
        {
            if (ShareChallenge.IsMatch(session.Markup) || ConexaoChallenge.IsMatch(session.Markup))
                throw new IOException("Complete LinkGen download verification in your browser.");
            var page = new Uri(session.Origin, "downloader.php");
            var (action, fields) = ReadRegionalForm(session.Origin, page, session.Markup, (endpoint, form) =>
                endpoint.AbsolutePath == "/downloader.php" && form.IndexOf("urllist", StringComparison.OrdinalIgnoreCase) >= 0);
            action ??= new Uri(session.Origin, "downloader.php?rand=0." + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
            fields ??= new Dictionary<string, string> { ["captcha"] = "none" };
            fields["urllist"] = source.AbsoluteUri;
            var (current, body) = await ReadScopedMemberPage(session.Origin, action, session.Cookies, token, fields, Linkgen);
            address = AlphaEpisodeAnchors.Matches(body).Cast<Match>().Select(match => match.Groups["attributes"].Value)
                .Where(attrs => int.TryParse(ReadHtmlAttribute(attrs, "target"), NumberStyles.None, CultureInfo.InvariantCulture, out _))
                .Select(attrs => ReadMediaLink(current, ReadHtmlAttribute(attrs, "href"))).FirstOrDefault(target => target != null);
        }
        if (!IsGeneratedFile(address, account.Provider)) throw new IOException($"{account.Provider} did not provide a secure download link.");
        bool parallel = account.Provider is LeechAll or LinksVip || session.Premium;
        return (address, new SavedHttpPolicy(true, parallel, 0, ProbeRanges: false, MaximumChunks: parallel ? 0 : 1), password);
    }

    private async Task WaitForLinkSnappyCache(LGeneratorSession session, string job, CancellationToken token)
    {
        var idle = System.Diagnostics.Stopwatch.StartNew();
        long? progress = null;
        while (idle.Elapsed < TimeSpan.FromMinutes(5))
        {
            var state = Map(await ReadLGeneratorJson(session, "api/CACHEDLSTATUS?id=" + Uri.EscapeDataString(job), token), "return");
            long? value = Number(state, "percent");
            if (value >= 100) return;
            if (value == null) throw new IOException("LinkSnappy did not return the cache status.");
            if (progress == null || value > progress)
            {
                progress = value;
                idle.Restart();
            }
            await Task.Delay(TimeSpan.FromSeconds(10), token);
        }
        throw new IOException("LinkSnappy stopped reporting cache progress.");
    }
}