using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Takefile = "takefile.link";
    private static readonly HashSet<string> TakefileProviders = new(
        ("vip erofullsets musiclibrary mega-rip webcam pwc scat rare files 3dmodel 4kuhd copro eros fetish goldenrain hentai hmu " +
         "momroleplay monster pissing spy test voyeur gaybb hdmusic wandering-voyeur mh siteriplinks 88nsm allvoyeur asian avcens " +
         "babes bestero camvip eliteporn erotelki extremesiterips goldhiphop kaprettiscat npkps payperview pornogayphy " +
         "premiumbbwcontent seduction4life shitting siterip siteripz spanking spyerotic submales supervoyeur voyeurauthor " +
         "voyeurzona watches scatbb").Split(' ').Select(host => host + "." + Takefile).Append(Takefile), StringComparer.OrdinalIgnoreCase);
    private static readonly Regex TakefileForms = new(
        @"<form\b(?<attributes>[^>]*)>(?<body>.*?)</form\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex TakefileInputs = new(
        @"<input\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TakefileAccountLinks = new(
        """<a\b[^>]*\bhref\s*=\s*(?:"[^"]*(?:/user_logout|\?op=logout)"|'[^']*(?:/user_logout|\?op=logout)')""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TakefileExpiration = new(
        """\bclass\s*=\s*["']acc_data["'][^>]*>\s*(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}:[0-9]{2})\s*<""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TakefileRemainingTraffic = new(
        """<(?:td|th)\b[^>]*>\s*(?:Download traffic (?:left|remaining)|(?:Remaining|Available) (?:download )?traffic|Traffic left)\s*:?\s*</(?:td|th)>\s*<td\b[^>]*>\s*(?:<strong>\s*)?(?<value>[0-9]+(?:\.[0-9]+)?(?:\s|&nbsp;)+(?:[KMGT]i?B|B|bytes))\s*(?:</strong>\s*)?</td>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex TakefileSessionCookie = new(
        @"(?:\A|;\s*)xf(?:ss|sts)=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsTakefileCookieHeader(string secret) =>
        IsAbbyWintersCookie(secret) && TakefileSessionCookie.IsMatch(secret);

    private static bool IsTakefileAccount(SavedAccount account) =>
        account is { Enabled: true, Provider: not null } && TakefileProviders.Contains(account.Provider) &&
        !string.IsNullOrWhiteSpace(account.Name) && !string.IsNullOrWhiteSpace(account.ProtectedSecret);

    private static void ImportTakefileSession(CookieContainer jar, Uri origin, string secret, string providerDomain = null)
    {
        if (providerDomain == null ? IsTakefileCookieHeader(secret) : IsAbbyWintersCookie(secret))
        {
            foreach (string pair in secret.Split(';'))
            {
                string value = pair.TrimStart();
                int equals = value.IndexOf('=');
                jar.Add(origin, new Cookie(value.Substring(0, equals), value.Substring(equals + 1), "/"));
            }
            return;
        }
        if (secret.Length > 65536 || !secret.TrimStart().StartsWith("[", StringComparison.Ordinal) ||
            new JavaScriptSerializer().DeserializeObject(secret) is not IList entries)
            throw new InvalidDataException($"{providerDomain ?? "TakeFile"} needs a valid browser cookie export.");
        foreach (var entry in entries.OfType<Dictionary<string, object>>())
        {
            string domain = Get(entry, "domain");
            string path = Get(entry, "path") ?? "/";
            string name = Get(entry, "name");
            string value = Get(entry, "value");
            if (domain == null || (!origin.Host.Equals(domain.TrimStart('.'), StringComparison.OrdinalIgnoreCase) &&
                !domain.TrimStart('.').Equals(providerDomain ?? Takefile, StringComparison.OrdinalIgnoreCase)) ||
                !path.StartsWith("/", StringComparison.Ordinal) || path.Any(char.IsControl) ||
                string.IsNullOrEmpty(name) || value == null || !IsAbbyWintersCookie(name + "=" + value))
                continue;
            jar.Add(origin, new Cookie(name, value, path) { Secure = true });
        }
    }

    private static bool IsTakefileOrigin(Uri origin, Uri target) =>
        target is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } && target.Host == origin.Host;

    private async Task<(Uri Page, string Html)> ReadScopedMemberPage(Uri origin, Uri address, CookieContainer jar,
        CancellationToken token, Dictionary<string, string> fields = null, string siteName = "TakeFile",
        Action<HttpRequestMessage> headers = null, bool allowMissing = false)
    {
        for (int redirects = 0; redirects <= 8; redirects++)
        {
            if (!IsTakefileOrigin(origin, address))
                throw new InvalidDataException($"{siteName} redirected outside the selected account site.");
            using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, address);
            string cookie = jar.GetCookieHeader(address);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            if (fields != null) request.Content = new FormUrlEncodedContent(fields);
            headers?.Invoke(request);
            using var response = await SendForHeaders(request, token);
            if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
                foreach (string value in cookies)
                    try { jar.SetCookies(address, value); }
                    catch (CookieException) { }
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                if (fields != null && (int)response.StatusCode is (307 or 308))
                    throw new InvalidDataException($"Open {siteName} in your browser to complete sign-in.");
                fields = null;
                address = new Uri(address, location);
                continue;
            }
            if (allowMissing && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                return (address, null);
            if (!response.IsSuccessStatusCode)
            {
                if (siteName == YouTube)
                    throw new InvalidDataException($"YouTube returned HTTP {(int)response.StatusCode} while checking the browser session.");
                throw new IOException($"{siteName} returned HTTP {(int)response.StatusCode}.");
            }
            return (address, await ReadText(response.Content, token));
        }
        throw new InvalidDataException($"{siteName} redirected too many times.");
    }

    private static (Uri Action, Dictionary<string, string> Fields) TakefileLoginForm(Uri origin, Uri page,
        string html, string name, string password, bool allowLoginHtml = false, string exactLoginPath = null)
    {
        foreach (Match form in TakefileForms.Matches(html))
        {
            string attributes = form.Groups["attributes"].Value;
            if (!string.Equals(ReadHtmlAttribute(attributes, "method"), "post", StringComparison.OrdinalIgnoreCase))
                continue;
            string action = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "action")) ?? "";
            if (!Uri.TryCreate(page, action, out var endpoint) || !IsTakefileOrigin(origin, endpoint) ||
                endpoint.AbsolutePath is not ("/" or "/user_login" or "/login") &&
                !(allowLoginHtml && endpoint.AbsolutePath is "/login.html" or "/index.php" or "/account/login") &&
                endpoint.AbsolutePath != exactLoginPath) continue;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            string userField = null;
            string passwordField = null;
            foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
            {
                string inputAttributes = input.Groups["attributes"].Value;
                string field = ReadHtmlAttribute(inputAttributes, "name");
                string type = ReadHtmlAttribute(inputAttributes, "type")?.ToLowerInvariant() ?? "text";
                if (string.IsNullOrWhiteSpace(field)) continue;
                if (type == "password") passwordField = field;
                else if (type == "email" || type == "text" &&
                    (field is ("login" or "email" or "username") || exactLoginPath != null && field == "data[User][username]" ||
                     exactLoginPath == "/forum/index.php" && field == "user")) userField = field;
                else if (type == "hidden") fields[field] = WebUtility.HtmlDecode(ReadHtmlAttribute(inputAttributes, "value")) ?? "";
            }
            if (userField == null || passwordField == null) continue;
            fields[userField] = name;
            fields[passwordField] = password;
            return (endpoint, fields);
        }
        return default;
    }

    private async Task CheckTakefileAccount(SavedAccount account, CancellationToken token)
    {
        await OpenTakefileSession(account, token);
    }

    private async Task<CookieContainer> OpenTakefileSession(SavedAccount account, CancellationToken token)
    {
        var origin = new Uri("https://" + account.Provider + "/");
        var jar = new CookieContainer();
        string secret = account.Secret();
        var info = new Uri(origin, "?op=my_account");
        if (IsTakefileCookieHeader(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
        {
            ImportTakefileSession(jar, origin, secret);
        }
        else
        {
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "user_login"), jar, token);
            if (Regex.IsMatch(html, @"\bdata-sitekey\s*=", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
                throw new InvalidDataException("Sign in to TakeFile in your browser and enter the resulting session cookies.");
            var (action, fields) = TakefileLoginForm(origin, page, html, account.Name, secret);
            if (action == null) throw new InvalidDataException("TakeFile did not publish a supported sign-in form.");
            await ReadScopedMemberPage(origin, action, jar, token, fields);
        }

        var (_, profile) = await ReadScopedMemberPage(origin, info, jar, token);
        if (!TakefileAccountLinks.IsMatch(profile))
            throw new IOException("TakeFile did not accept the saved account or browser session.");
        string expiration = TakefileExpiration.Match(profile).Groups["date"].Value;
        account.EngineStatus = DateTime.TryParseExact(expiration, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var expires) && expires.ToUniversalTime() > DateTime.UtcNow ? "Premium account" : "Signed in";
        account.EngineUnlimitedTraffic = false;
        account.EngineTraffic = ReadPublishedSize(FilePageValue(TakefileRemainingTraffic, profile));
        return jar;
    }
}
