using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string ContasTurbo = "contasturbo.com";
    internal const string CoolDebrid = "cooldebrid.com";
    private static readonly Uri ContasTurboOrigin = new("https://www.contasturbo.com/");
    private static readonly Uri CoolDebridOrigin = new("https://cooldebrid.com/");
    private static readonly Regex ContasTurboLink = new(
        """https://cdn\.contasturbo\.com/dl/[^"'<>\s]+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex CoolDebridSignOut = new(
        """href\s*=\s*["']javascript:logout\(\)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<string> OpenContasTurboSession(SavedAccount account, CancellationToken token)
    {
        var origin = ContasTurboOrigin;
        string secret = account.Secret();
        string header = ReadSiteCookieHeader(secret, ContasTurbo, origin.Host);
        var jar = new CookieContainer();
        foreach (string pair in (header ?? "").Split(';').Select(item => item.Trim()))
        {
            int equals = pair.IndexOf('=');
            if (equals > 0 && pair.Substring(0, equals) is "ct_auth" or "ct_user")
                jar.Add(origin, new Cookie(pair.Substring(0, equals), pair.Substring(equals + 1), "/"));
        }
        if (!HasContasTurboSession())
        {
            if (header != null || string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrEmpty(secret))
                throw new IOException("Enter a Contas Turbo password or both sign-in cookies.");
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "login/"), jar, token, siteName: ContasTurbo);
            if (ConexaoChallenge.IsMatch(html)) throw new IOException("Complete sign-in in your browser and enter the session cookies.");
            var (action, fields) = TakefileLoginForm(origin, page, html, account.Name, secret, exactLoginPath: "/login/");
            if (action == null) throw new IOException("Contas Turbo did not provide a supported login form.");
            await ReadScopedMemberPage(origin, action, jar, token, fields, ContasTurbo);
        }
        var (generator, _) = await ReadScopedMemberPage(origin, new Uri(origin, "gerador/"), jar, token, siteName: ContasTurbo);
        if (!HasContasTurboSession() || generator.AbsolutePath.TrimEnd('/') != "/gerador")
            throw new IOException("Contas Turbo did not accept the saved credentials.");
        return jar.GetCookieHeader(origin);

        bool HasContasTurboSession() => new[] { "ct_auth", "ct_user" }.All(name =>
            jar.GetCookies(origin)[name]?.Value is { Length: > 0 } value &&
            !value.Equals("deleted", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<string> RequestContasTurboLink(SavedAccount account, Uri source, CancellationToken token)
    {
        string cookie = await OpenContasTurboSession(account, token);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(ContasTurboOrigin, "api/ext/linkRequest/"));
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["links"] = source.AbsoluteUri });
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        string body = await ReadText(response.Content, token);
        return ContasTurboLink.Match(WebUtility.HtmlDecode(body).Replace(@"\/", "/")).Value;
    }

    private async Task<string> RequestCoolDebridLink(SavedAccount account, Uri source, CancellationToken token)
    {
        var origin = CoolDebridOrigin;
        string secret = account.Secret()?.Trim() ?? "";
        string key = secret.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? secret.Substring(7).Trim() : secret;
        bool useToken = key.Length == 40 && key.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'z' or >= 'A' and <= 'Z');
        string cookie = useToken ? null : ReadSiteCookieHeader(secret, CoolDebrid, origin.Host);
        if (!useToken)
        {
            if (cookie == null) throw new IOException("Enter a CoolDebrid API key or sign in on its website and enter your session cookies.");
            using var profile = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "generate.html"));
            profile.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var session = await SendForHeaders(profile, token);
            if (!session.IsSuccessStatusCode || !CoolDebridSignOut.IsMatch(await ReadText(session.Content, token)))
                throw new IOException("CoolDebrid did not accept the saved session.");
            if (source == null) return "";
        }

        string path = useToken ? source == null ? "api/v1/user" : "api/v1/link/unlock" : "api/admin/generate.php";
        using var request = new HttpRequestMessage(source == null ? HttpMethod.Get : HttpMethod.Post, new Uri(origin, path));
        request.Headers.Accept.ParseAdd("application/json");
        if (useToken)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            if (source != null)
                request.Content = new StringContent(new JavaScriptSerializer().Serialize(new { link = source.AbsoluteUri }),
                    Encoding.UTF8, "application/json");
        }
        else
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            request.Headers.Referrer = new Uri(origin, "generate.html");
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["link"] = source.AbsoluteUri, ["res"] = "" });
        }

        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("CoolDebrid is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) throw new IOException("CoolDebrid did not accept the request. Check your saved credentials.");
        Dictionary<string, object> body;
        try { body = Parse(await ReadText(response.Content, token)); }
        catch (ArgumentException) { throw new IOException("CoolDebrid returned an invalid response."); }
        if (!useToken) return Get(body, "dl_link");
        var data = Map(body, "data");
        if (!string.Equals(Get(body, "status"), "success", StringComparison.OrdinalIgnoreCase) || data == null)
            throw new IOException("CoolDebrid rejected the request.");
        return source == null ? "" : Get(data, "download_url") ?? Get(data, "unlocked_url");
    }
}
