using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Gotporn = "gotporn.com";
    internal const string GrabItShare = "grabitshare.com";
    private static readonly Uri GotpornOrigin = new("https://www.gotporn.com/");
    private static readonly Uri GrabItShareOrigin = new("https://www.grabitshare.com/");
    private static readonly Regex GotpornPage = new(@"\A/(?:video/(?:video-)?|[a-z0-9-]+/video-)(?<value>[0-9]{1,18})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GrabItShareId = new(@"\A[a-z0-9]{1,150}\z", RegexOptions.IgnoreCase);
    private static readonly Regex GrabItSharePage = new(@"\A/(?:[a-z]{2}/)?file/[0-9]{1,18}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GrabItShareName = new("""\btitle\s*=\s*["']Click this to report\s+(?<value>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GrabItShareLink = new("""["'](?<url>https?://[^"'<>/\s]+/getfile\.php\?id=[0-9]+[^"'<>\s]*)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<CookieContainer> OpenGSignedAccount(SavedAccount account, CancellationToken token)
    {
        var origin = account.Provider == Gotporn ? GotpornOrigin : GrabItShareOrigin;
        var jar = new CookieContainer();
        string secret = account.Secret();
        if (!account.Enabled || string.IsNullOrWhiteSpace(secret)) throw new IOException("Enable the account and enter a password or browser session cookies.");
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, origin, secret, account.Provider);
        else if (account.Provider == Gotporn)
            await ReadScopedMemberPage(origin, new Uri(origin, "login"), jar, token,
                new Dictionary<string, string> { ["remember-me"] = "1", ["username"] = account.Name, ["password"] = secret }, Gotporn);
        else
        {
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "en/login.php"), jar, token, siteName: GrabItShare);
            var (action, fields) = ReadRegionalForm(origin, page, html, (_, form) => form.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0);
            if (action == null) throw new IOException("Sign in to GrabItShare in your browser and enter the session cookies.");
            fields["user"] = account.Name;
            fields["pass"] = secret;
            fields["autologin"] = "0";
            fields.Remove("refer_url");
            await ReadScopedMemberPage(origin, action, jar, token, fields, GrabItShare);
        }
        if (account.Provider == Gotporn)
        {
            if (jar.GetCookies(origin)["hstauth"] == null) throw new IOException("Gotporn did not accept the saved account.");
            account.EngineStatus = "Signed in";
            account.EngineUnlimitedTraffic = true;
        }
        else
        {
            var (_, profile) = await ReadScopedMemberPage(origin, new Uri(origin, "en/members.php"), jar, token, siteName: GrabItShare);
            if (profile.IndexOf("logout=1", StringComparison.OrdinalIgnoreCase) < 0 && !MemberLogoutLink.IsMatch(profile))
                throw new IOException("GrabItShare did not accept the saved account.");
            account.EngineStatus = Regex.IsMatch(profile, @">\s*Premium\s*</a>", RegexOptions.IgnoreCase) ? "Signed in (Premium)" : "Signed in";
        }
        return jar;
    }

    private static string GSignedProvider(Uri source)
    {
        if (IsPostVideoAddress(source, Gotporn) && GotpornPage.IsMatch(source.AbsolutePath)) return Gotporn;
        if (IsPostVideoAddress(source, GrabItShare) && (GrabItSharePage.IsMatch(source.AbsolutePath) ||
            source.AbsolutePath is "/" or "/download.php" &&
            GrabItShareId.IsMatch(HttpUtility.ParseQueryString(source.Query)[source.AbsolutePath == "/" ? "d" : "id"] ?? ""))) return GrabItShare;
        return null;
    }

    private async Task<Package> DiscoverGSignedShare(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string site = GSignedProvider(source);
        if (site == null || account != null && (!account.Enabled || account.Provider != site)) return null;
        Uri origin = site == Gotporn ? GotpornOrigin : GrabItShareOrigin;
        string path = site == Gotporn && source.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase) ?
            "/video/video-" + FilePageValue(GotpornPage, source.AbsolutePath) : source.PathAndQuery;
        var start = new Uri(origin, path);
        var jar = account == null ? new CookieContainer() : await OpenGSignedAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(origin, start, jar, token, siteName: site);
        string name = site == GrabItShare ? FilePageValue(GrabItShareName, html) : EGalleryTitle(page, html);
        if (name.Length == 0) name = EGalleryTitle(page, html);
        var package = new Package { Source = source, Destination = destination, Account = account, Name = FileNames.Safe(name) };
        if (site == Gotporn && FileNames.Extension(name).Length == 0) name += ".mp4";
        AddEGalleryFile(package, page, name);
        var file = package.Files[0];
        file.FFilePage = new PublishedFilePage(site, page, account?.Name, null);
        file.RequiresAccount = account != null;
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        file.HttpPolicy = new SavedHttpPolicy(site == Gotporn || premium, premium, 0, MaximumActiveFiles: premium ? 0 : 1, MaximumChunks: premium ? 0 : 1);
        return package;
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveGSignedShare(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var saved = file.FFilePage;
        string site = saved.Provider;
        var origin = site == Gotporn ? GotpornOrigin : GrabItShareOrigin;
        var jar = account == null ? new CookieContainer() : await OpenGSignedAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(origin, saved.Page, jar, token, siteName: site);
        if (site == Gotporn)
        {
            foreach (Match tag in PostMediaTags.Matches(html))
            {
                var address = ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attributes"].Value, "src"));
                if (address != null && FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp4" or ".flv" or ".webm")
                    return (address, jar);
            }
            foreach (Match item in FVideoAbsolute.Matches(WebUtility.HtmlDecode(html).Replace(@"\/", "/")))
            {
                var address = ReadMediaLink(page, item.Groups["url"].Value);
                if (address != null) return (address, jar);
            }
            if (account != null)
            {
                var endpoint = new Uri("https://www.hardsextube.com/video/" + FilePageValue(GotpornPage, page.AbsolutePath) + "/download");
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                request.Headers.Referrer = page;
                using var response = await SendForHeaders(request, token);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    var address = new Uri(endpoint, location);
                    if (IsPublishedFileDelivery(address)) return (address, jar);
                }
            }
            return (null, jar);
        }

        string password = saved.ProtectedPassword == null ? null : SavedAccount.ReadProtectedValue(saved.ProtectedPassword);
        for (int i = 0; i < 4; i++)
        {
            var address = ReadMediaLink(page, GrabItShareLink.Match(html).Groups["url"].Value);
            if (address != null)
            {
                if (password != null) file.FFilePage = saved with { ProtectedPassword = SavedAccount.ProtectValue(password) };
                return (address, jar);
            }
            if (html.IndexOf("Password Error", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                file.FFilePage = saved with { ProtectedPassword = null };
                throw new IOException("GrabItShare rejected the file password.");
            }
            var (form, fields) = ReadRegionalForm(origin, page, html, (_, content) =>
                content.IndexOf("captchacode", StringComparison.OrdinalIgnoreCase) < 0 &&
                (content.IndexOf("downloadtype", StringComparison.OrdinalIgnoreCase) >= 0 || content.IndexOf("downloadpw", StringComparison.OrdinalIgnoreCase) >= 0));
            if (form == null) break;
            if (html.IndexOf("downloadpw", StringComparison.OrdinalIgnoreCase) >= 0)
                fields["downloadpw"] = password ??= await ReadDropCollectionPassword(file.Name, token);
            (page, html) = await ReadScopedMemberPage(origin, form, jar, token, fields, site);
        }
        return (null, jar);
    }
}
