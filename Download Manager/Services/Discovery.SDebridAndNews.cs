using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string SimplyDebrid = "simply-debrid.com";
    internal const string SimplyPremium = "simply-premium.com";
    internal const string SunnyUsenet = "sunnyusenet.com";
    private static readonly Uri SunnyWeb = new("https://www.sunnyusenet.com/");
    private static readonly Regex SunnyNewsUser = new("""
        User\s*Name\s*</[^>]+>\s*<div\b[^>]*\bserver-settings__value\b[^>]*>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    internal const string SnelUsenet = "snelnl.com";
    private static readonly Uri SimplyDebridWeb = new("https://simply-debrid.com/");
    private static readonly Uri SnelWeb = new("https://www.snelnl.com/");
    private static readonly Regex SnelUser = new("""\bitem-title["']>\s*Username\s*:\s*</div>[\s\S]*?\bitem-text["']>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SnelPlan = new("""\bitem-title["']>\s*Account type\s*:\s*</div>[\s\S]*?\bitem-text["']>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<CookieContainer> OpenSimplyDebrid(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: SimplyDebrid } ||
            string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(account.Secret()))
            throw new IOException("Enter the Simply-Debrid account name and password.");

        var jar = new CookieContainer();
        string login = await ReadSimplyDebrid("login=1&u=" + Uri.EscapeDataString(account.Name) +
            "&p=" + Uri.EscapeDataString(account.Secret()), jar, token);
        if (!login.Equals("02: loggin success", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Simply-Debrid did not accept the saved account.");
        return jar;
    }

    private async Task<string> ReadSimplyDebrid(string query, CookieContainer jar, CancellationToken token)
    {
        var address = new Uri(SimplyDebridWeb, "api.php?" + query);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        string cookie = jar.GetCookieHeader(address);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"Simply-Debrid responded with HTTP {(int)response.StatusCode}.");
        if (response.Headers.TryGetValues("Set-Cookie", out var headers))
            foreach (string value in headers)
                try { jar.SetCookies(address, value); }
                catch (CookieException) { }
        return (await ReadText(response.Content, token)).Trim();
    }

    private async Task CheckSimplyDebrid(SavedAccount account, CancellationToken token)
    {
        var jar = await OpenSimplyDebrid(account, token);
        string profile = await ReadSimplyDebrid("login=2&u=" + Uri.EscapeDataString(account.Name) +
            "&p=" + Uri.EscapeDataString(account.Secret()), jar, token);
        string[] fields = profile.Split(';');
        if (fields.Length < 3 || fields[0] != "1") throw new IOException("Simply-Debrid did not confirm a premium account.");
        if (DateTime.TryParseExact(fields[2].Trim(), "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry) &&
            expiry.Date < DateTime.Today) throw new IOException("The Simply-Debrid subscription has expired.");
        account.EngineStatus = "Signed in (Premium)";
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateSimplyDebrid(SavedAccount account,
        Uri source, CancellationToken token)
    {
        if (!IsDebridPublicLink(source)) throw new InvalidDataException("Enter a public URL for the Simply-Debrid request.");
        var jar = await OpenSimplyDebrid(account, token);
        string answer = await ReadSimplyDebrid("dl=" + Uri.EscapeDataString(source.AbsoluteUri), jar, token);
        if (!Uri.TryCreate(answer, UriKind.Absolute, out var address) || !IsGeneratedFile(address, SimplyDebrid) || address == source)
            throw new IOException("Simply-Debrid did not provide a download for this URL.");
        return (address, new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: 10), null);
    }

    private async Task<string> ReadSunnyNewsUsername(SavedAccount account, CookieContainer cookies, CancellationToken token)
    {
        var (_, html) = await ReadScopedMemberPage(SunnyWeb, new Uri(SunnyWeb, "en/login"), cookies, token, siteName: "Sunny Usenet");
        string username = FilePageValue(SunnyNewsUser, html);
        if (username.Length == 0) throw new IOException("Sunny Usenet did not identify the signed-in news account.");
        account.EngineStatus = "Signed in";
        return System.Web.HttpUtility.HtmlDecode(username).Trim();
    }

    private async Task CheckSunnyUsenet(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, SunnyWeb, SunnyUsenet);
        if (cookies.Count > 0)
        {
            account.NewsServiceUsername = await ReadSunnyNewsUsername(account, cookies, token);
            if (string.IsNullOrEmpty(SavedAccount.ReadProtectedValue(account.ProtectedNewsServicePassword))) return;
        }
        await CheckNativeUsenetAccount(account, token);
    }

    private async Task<(string User, string Password)> GetSunnyNewsCredentials(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, SunnyWeb, SunnyUsenet);
        if (cookies.Count == 0) return (account.Name, account.Secret());
        string username = account.NewsServiceUsername ?? await ReadSunnyNewsUsername(account, cookies, token);
        string password = SavedAccount.ReadProtectedValue(account.ProtectedNewsServicePassword);
        if (!string.IsNullOrEmpty(password)) return (username, password);
        password = RequestAllsyncPassword == null ? null : await RequestAllsyncPassword("Sunny Usenet news server", token);
        if (string.IsNullOrEmpty(password)) throw new IOException("Enter your Sunny Usenet news server password.");
        return (username, password);
    }

    private async Task<string> ReadSnelNewsUsername(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, SnelWeb, SnelUsenet);
        var (_, page) = await ReadScopedMemberPage(SnelWeb, new Uri(SnelWeb, "en/user"), cookies, token, siteName: "SnelNL");
        string username = FilePageValue(SnelUser, page);
        if (username.Length == 0) throw new IOException("SnelNL did not confirm the saved browser session.");
        string plan = FilePageValue(SnelPlan, page);
        account.EngineStatus = plan.Length == 0 ? "Signed in" : plan;
        return username;
    }

    private async Task CheckSnelUsenet(SavedAccount account, CancellationToken token)
    {
        if (SCookies(account, SnelWeb, SnelUsenet).Count == 0)
        {
            await CheckNativeUsenetAccount(account, token);
            return;
        }
        account.NewsServiceUsername = await ReadSnelNewsUsername(account, token);
        if (!string.IsNullOrEmpty(SavedAccount.ReadProtectedValue(account.ProtectedNewsServicePassword)))
            await CheckNativeUsenetAccount(account, token);
    }

    private async Task<(string User, string Password)> GetSnelNewsCredentials(SavedAccount account, CancellationToken token)
    {
        if (SCookies(account, SnelWeb, SnelUsenet).Count == 0) return (account.Name, account.Secret());
        string username = account.NewsServiceUsername ?? await ReadSnelNewsUsername(account, token);
        string password = SavedAccount.ReadProtectedValue(account.ProtectedNewsServicePassword);
        if (!string.IsNullOrEmpty(password)) return (username, password);
        if (RequestAllsyncPassword == null) throw new IOException("Enter the SnelNL news server password to download an NZB.");
        password = await RequestAllsyncPassword("SnelNL news server", token);
        if (string.IsNullOrEmpty(password)) throw new IOException("The SnelNL news server password was not entered.");
        return (username, password);
    }
}
