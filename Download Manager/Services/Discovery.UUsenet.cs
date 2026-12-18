using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string UsenetFarm = "usenet.farm";
    internal const string UsenetBucket = "usenetbucket.com";
    internal const string UsenetNow = "usenetnow.net";
    internal const string Usenext = "usenext.com";
    internal const string UsenextHighSpeed = "high.usenext.de";

    private static readonly Uri FarmPortal = new("https://usenet.farm/");
    private static readonly Uri BucketPortal = new("https://member.usenetbucket.com/");
    private static readonly Uri NowPortal = new("https://billing.usenetnow.net/");
    private static readonly Regex BucketUser = new(
        """<div\b[^>]*>\s*(?:Username|Gebruikersnaam)\s*:\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BucketPassword = new(
        """<div\b[^>]*>\s*(?:Password|Wachtwoord)\s*:\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex NowUser = new(
        """<div\b[^>]*class\s*=\s*["'][^"']*\bam-user-identity-block\b[^"']*["'][^>]*>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsAdditionalUsenetProvider(string provider) =>
        provider is UsenetFarm or UsenetBucket or UsenetNow or Usenext;

    private static Uri UsenetFarmLogin(string value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var login) || !IsTakefileOrigin(FarmPortal, login) ||
            string.IsNullOrWhiteSpace(HttpUtility.ParseQueryString(login.Query)["uuid"])) return null;
        return login;
    }

    private async Task<(string Username, string Password)> ReadFarmNewsCredentials(Uri login, CancellationToken token)
    {
        var jar = new CookieContainer();
        await ReadScopedMemberPage(FarmPortal, login, jar, token, siteName: UsenetFarm);
        if (string.IsNullOrWhiteSpace(jar.GetCookies(FarmPortal)["sessid"]?.Value))
            throw new IOException("Usenet.farm did not accept the saved sign-in link.");
        var (_, state) = await ReadScopedMemberPage(FarmPortal, new Uri(FarmPortal, "action/auth/state"), jar, token,
            siteName: UsenetFarm);
        if (!bool.TryParse(Get(ReadProviderJsonObject(state), "state"), out bool signedIn) || !signedIn)
            throw new IOException("Usenet.farm did not confirm the account session.");
        var (_, body) = await ReadScopedMemberPage(FarmPortal, new Uri(FarmPortal, "action/config/userpass"), jar, token,
            siteName: UsenetFarm);
        var credentials = ReadProviderJsonObject(body);
        return (Get(credentials, "user"), Get(credentials, "pass"));
    }

    private async Task<(string Username, string Password)> ReadAdditionalNewsPortalCredentials(SavedAccount account,
        CancellationToken token)
    {
        bool bucket = account.Provider == UsenetBucket;
        Uri origin = bucket ? BucketPortal : NowPortal;
        string member = bucket ? "/" : "/member";
        string usernameField = bucket ? "email" : "amember_login";
        string passwordField = bucket ? "password" : "amember_pass";
        var jar = SCookies(account, origin, account.Provider);
        bool useBrowserSession = jar.Count > 0;
        if (!useBrowserSession)
        {
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "/login"), jar, token, siteName: account.Provider);
            if (ShareChallenge.IsMatch(html))
                throw new IOException($"Sign in to {account.Provider} in your browser and use the news server credentials from your account.");
            var (action, fields) = ReadRegionalForm(origin, page, html, (_, form) =>
                HasPublishedFormField(form, usernameField) && HasPublishedFormField(form, passwordField));
            if (action == null) throw new IOException($"{account.Provider} did not publish a supported sign-in form.");
            fields[usernameField] = account.Name;
            fields[passwordField] = account.Secret();
            await ReadScopedMemberPage(origin, action, jar, token, fields, account.Provider);
        }
        var (_, profile) = await ReadScopedMemberPage(origin, new Uri(origin, member), jar, token, siteName: account.Provider);
        string user = FilePageValue(bucket ? BucketUser : NowUser, profile);
        string password = bucket ? FilePageValue(BucketPassword, profile) :
            useBrowserSession && RequestAllsyncPassword != null
                ? await RequestAllsyncPassword("UsenetNow news server", token)
                : useBrowserSession ? null : account.Secret();
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(password))
            throw new IOException($"Enter the news server username and password from your {account.Provider} account.");
        return (user, password);
    }
}
