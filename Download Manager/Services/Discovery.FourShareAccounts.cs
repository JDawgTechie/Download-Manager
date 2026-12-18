using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string FourShareVn = "4share.vn";
    private const string FourShared = "4shared.com";
    private static readonly Uri FourShareVnOrigin = new("https://up.4share.vn/");
    private static readonly Uri FourShareVnApi = new("https://api.4share.vn/api/v1/");
    private static readonly Uri FourSharedOrigin = new("https://www.4shared.com/");
    private static readonly Regex FourShareSignout = new(
        """\bhref\s*=\s*["'][^"']*(?:logout|signout)[^"']*["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FourShareLoginForm = new(
        """<form\b[^>]*\baction\s*=\s*["'][^"']*(?:/default/login|/public-common/login)[^"']*["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FourShareVnDelivery = new(
        """\Asv[0-9]+\.4share\.vn\z""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string FourShareProvider(Uri source) =>
        IsPostVideoAddress(source, FourShareVn) && FourShareVnFile.IsMatch(source.AbsolutePath) ? FourShareVn :
        (IsPostVideoAddress(source, FourShared) || IsPostVideoAddress(source, "4shared-china.com") || IsPostVideoAddress(source, "4s.io")) &&
            FourSharedFile.IsMatch(source.AbsolutePath) ? FourShared : null;

    private static Uri FourShareOrigin(string provider) => provider == FourShareVn ? FourShareVnOrigin : FourSharedOrigin;

    private async Task<CookieContainer> OpenFourShareAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: FourShareVn or FourShared })
            throw new IOException("Select the saved account for this file.");
        var origin = FourShareOrigin(account.Provider);
        var jar = SCookies(account, origin, account.Provider);
        if (jar.Count == 0)
        {
            if (account.Provider == FourShareVn) return jar;
            if (string.IsNullOrWhiteSpace(account.Secret()) || string.IsNullOrWhiteSpace(account.Name))
                throw new IOException("Sign in on the provider website and enter the resulting browser session.");
            var (page, markup) = await ReadScopedMemberPage(origin, new Uri(origin, "login.jsp"), jar, token, siteName: account.Provider);
            var (action, fields) = ReadRegionalForm(origin, page, markup, (target, body) =>
                target.AbsolutePath == "/web/login" && HasPublishedFormField(body, "login") && HasPublishedFormField(body, "password"));
            if (action == null) throw new IOException("4shared did not publish a supported login form. Use a saved browser session.");
            fields["login"] = account.Name;
            fields["password"] = account.Secret();
            await ReadScopedMemberPage(origin, action, jar, token, fields, account.Provider);
        }
        return jar;
    }

    private async Task CheckFourShareAccount(SavedAccount account, CancellationToken token)
    {
        var origin = FourShareOrigin(account.Provider);
        var jar = await OpenFourShareAccount(account, token);
        if (account.Provider == FourShareVn && jar.Count == 0)
        {
            await CheckFourShareVnApiAccount(account, token);
            return;
        }
        var profile = new Uri(origin, account.Provider == FourShareVn ? "default" : "account/home.jsp");
        var (page, html) = await ReadScopedMemberPage(origin, profile, jar, token, siteName: account.Provider);
        if (!FourShareSignout.IsMatch(html) || account.Provider == FourShareVn &&
            (page.AbsolutePath.TrimEnd('/').EndsWith("/login", StringComparison.OrdinalIgnoreCase) || FourShareLoginForm.IsMatch(html)))
            throw new IOException("The provider did not confirm the account session. Sign in in your browser and replace the saved session.");
        account.EngineStatus = "Signed in";
    }

    private async Task CheckFourShareVnApiAccount(SavedAccount account, CancellationToken token)
    {
        string secret = account.Secret()?.Trim();
        if (string.IsNullOrEmpty(secret)) throw new IOException("Enter your 4share.vn account credential.");
        string accessToken = secret.StartsWith("token:", StringComparison.OrdinalIgnoreCase) ? secret.Substring(6).Trim() :
            await ReadFourShareVnApi("get_token", null, new Dictionary<string, string>
            {
                ["username"] = account.Name,
                ["password"] = secret
            }, token) as string;
        if (string.IsNullOrEmpty(accessToken) || accessToken.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
            throw new IOException("4share.vn did not return a valid access token.");
        if (await ReadFourShareVnApi("get_user_info", accessToken, new Dictionary<string, string>(), token)
            is not Dictionary<string, object> profile)
            throw new IOException("4share.vn did not confirm the account.");
        account.EngineStatus = "Signed in";
        account.EngineTraffic = Number(profile, "quota_limit_download_daily_byte");
    }

    private async Task<object> ReadFourShareVnApi(string command, string accessToken, Dictionary<string, string> fields,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(FourShareVnApi, "?cmd=" + command))
        {
            Content = new FormUrlEncodedContent(fields)
        };
        if (accessToken != null) request.Headers.Add("accesstoken01", accessToken);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || ReadProviderJsonObject(await ReadText(response.Content, token)) is not { } body ||
            Number(body, "errorNumber") is not (null or 0) || !body.TryGetValue("payload", out var value))
            throw new IOException("4share.vn did not accept the account request.");
        return value;
    }

    private async Task<(HttpResponseMessage Response, CookieContainer Jar)> ReadFourShareFilePage(Uri source, string site,
        SavedAccount account, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var origin = FourShareOrigin(site);
        var address = new UriBuilder(JPublicAddress(source)) { Host = origin.Host }.Uri;
        var jar = account == null ? new CookieContainer() : await OpenFourShareAccount(account, token);
        var response = await GetFollowing(address, token, (request, target) =>
        {
            bool filePage = IsTakefileOrigin(origin, target) && IsSameFourShareFile(address, target, site);
            bool delivery = site == FourShareVn && IsPublishedFileDelivery(target) && target.Scheme == "https" &&
                target.IsDefaultPort && FourShareVnDelivery.IsMatch(target.Host);
            if (!filePage && !delivery)
                throw new InvalidDataException("The provider redirected away from the selected file.");
            range?.Invoke(request, target);
        }, cookies: jar);
        return (response, jar);
    }

    private async Task<Package> DiscoverFourShareFile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string provider = FourShareProvider(source);
        if (provider == null || account != null && (!account.Enabled || account.Provider != provider)) return null;
        var (response, _) = await ReadFourShareFilePage(source, provider, account, null, token);
        using var listing = response;
        if (!listing.IsSuccessStatusCode) return null;
        var page = listing.RequestMessage.RequestUri;
        var attachment = HasAnonymousAttachment(listing) ? AnonymousAttachment(listing) : default;
        if (attachment.Name == null && !IsSameFourShareFile(source, page, provider)) return null;
        string name = attachment.Name ?? EGalleryTitle(page, await ReadText(listing.Content, token));
        if (attachment.Name != null) page = new UriBuilder(JPublicAddress(source)) { Host = FourShareOrigin(provider).Host }.Uri;
        var package = new Package { Source = source, Name = name, Destination = destination, Account = account };
        AddEGalleryFile(package, page, name, attachment.Size);
        var file = package.Files.Last();
        file.FFilePage = new PublishedFilePage(provider, page, account?.Name, null);
        BindFileToAccount(file, account);
        return package;
    }

    private static bool IsSameFourShareFile(Uri source, Uri page, string provider) =>
        FourShareProvider(page) == provider && string.Equals(source.Segments[2].TrimEnd('/'),
            page.Segments[2].TrimEnd('/'), StringComparison.Ordinal);

    private async Task<HttpResponseMessage> OpenFourShareFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowBrowser = true)
    {
        string site = FourShareProvider(file.Url);
        if (site == null || file.FileAccount?.Matches(account) == false ||
            file.RequiresAccount && (account is not { Enabled: true } || account.Provider != site ||
            !string.Equals(file.FFilePage?.AccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved account for this download.");
        var (direct, jar) = await ReadFourShareFilePage(file.Url, site, file.RequiresAccount ? account : null, range, token);
        if (direct.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) return direct;
        if (HasAnonymousAttachment(direct))
        {
            if (!string.Equals(AnonymousAttachment(direct).Name, file.Name, StringComparison.OrdinalIgnoreCase))
            {
                using (direct) throw new IOException("The provider returned a different file.");
            }
            return RequireSavedDeliverySize(direct, file, site);
        }
        Uri page;
        string html;
        using (direct)
        {
            direct.EnsureSuccessStatusCode();
            page = direct.RequestMessage.RequestUri;
            if (!IsSameFourShareFile(file.Url, page, site))
                throw new IOException("The provider did not return the selected file.");
            html = await ReadText(direct.Content, token);
        }
        Uri asset = FourSharePublishedLink(page, html);
        if (asset == null && allowBrowser && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(selected) && selected.Scheme == "https" && FourShareProvider(selected) == null) asset = selected;
        }
        if (asset == null || asset.Scheme != "https") throw new IOException("The provider did not publish the selected download.");
        var response = await GetFollowing(asset, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target) || target.Scheme != "https")
                throw new InvalidDataException("The file redirected to an invalid download address.");
            if (IsTakefileOrigin(page, target))
            {
                request.Headers.Referrer = page;
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range?.Invoke(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The provider returned a page instead of the file.");
        }
        return RequireSavedDeliverySize(response, file, site);
    }
}
