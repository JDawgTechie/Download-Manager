using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string JubaGet = "jubaget.com";
    private const string JubaGetAlias = "juba-get.com";
    private static readonly HashSet<string> JordanSites = new(StringComparer.OrdinalIgnoreCase)
    {
        "julesjordan.com", "manuelferrara.com", "theassfactory.com", "spermswallowers.com", GirlGirl, AuntJudys
    };
    private static readonly Regex JordanScene = new(
        @"\A/(?:trial|members)/(?<episode>(?:movies|scenes)/[^/]+\.html)\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JordanMovieData = new(
        """\bmovie\[[^]]+\]\[[^]]+\]\s*=\s*(?<json>\{[^}]*\})""", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex JordanArchive = new(
        """["'](?<path>/members/[^"'\s]+\.zip(?:\?[^"'\s]+)?)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JordanBrowserRequirement = new(
        """(?:img\.cptcha|\bname\s*=\s*["']img["']|avVerifyBtn|/verifymyage(?:[/?]["']?|["'])|\bcaptcha_x=1\b)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static CookieContainer ReadJBrowserSession(SavedAccount account, Uri origin)
    {
        var jar = new CookieContainer();
        string header = ReadSiteCookieHeader(account.Secret(), account.Provider, origin.Host);
        if (header == null) return jar;
        foreach (string value in header.Split(';'))
            jar.SetCookies(origin, value.Trim());
        return jar;
    }

    private async Task<(Uri Origin, CookieContainer Cookies, string Html)> OpenJubaGenerator(SavedAccount account, CancellationToken token)
    {
        var origin = new Uri("https://" + account.Provider + "/");
        var generator = new Uri(origin, "generator");
        var cookies = ReadJBrowserSession(account, origin);
        if (cookies.GetCookies(origin).Count == 0)
        {
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(account.Secret()))
                throw new IOException("Enter JubaGet credentials or an authorized browser session.");
            var login = new Uri(origin, "login");
            var (page, html) = await ReadScopedMemberPage(origin, login, cookies, token, siteName: JubaGet);
            if (ShareChallenge.IsMatch(html) || ConexaoChallenge.IsMatch(html))
                throw new IOException("Complete JubaGet sign-in in your browser and save the resulting session.");
            var (action, fields) = TakefileLoginForm(origin, page, html, account.Name, account.Secret());
            if (action == null || action.AbsolutePath != login.AbsolutePath)
                throw new IOException("JubaGet did not provide a sign-in form.");
            fields["remember"] = "on";
            await ReadScopedMemberPage(origin, action, cookies, token, fields, JubaGet);
        }
        var (current, body) = await ReadScopedMemberPage(origin, generator, cookies, token, siteName: JubaGet);
        if (current.AbsolutePath.TrimEnd('/') != "/generator" || body.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("JubaGet did not accept the saved login.");
        return (origin, cookies, body);
    }

    private async Task<string> GenerateJubaLink(SavedAccount account, Uri source, CancellationToken token)
    {
        var (origin, cookies, html) = await OpenJubaGenerator(account, token);
        string csrf = JpgMetaLink.Matches(html).Cast<Match>().Select(match => match.Groups["attrs"].Value)
            .Where(attrs => ReadHtmlAttribute(attrs, "name") == "csrf-token")
            .Select(attrs => WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "content"))).FirstOrDefault();
        var (_, body) = await ReadScopedMemberPage(origin, new Uri(origin, "api/generate"), cookies, token,
            new Dictionary<string, string> { ["url"] = source.AbsoluteUri }, JubaGet, request =>
            {
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.Referrer = new Uri(origin, "generator");
                request.Headers.Add("X-Requested-With", "XMLHttpRequest");
                if (!string.IsNullOrWhiteSpace(csrf)) request.Headers.Add("X-CSRF-Token", csrf);
            });
        if (!body.TrimStart().StartsWith("{", StringComparison.Ordinal)) return null;
        return Get(Parse(body), "download");
    }

    private static string JordanSite(Uri address) => JordanSites.FirstOrDefault(domain => IsPostVideoAddress(address, domain));

    private async Task<CookieContainer> OpenJordanSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true } || !JordanSites.Contains(account.Provider))
            throw new IOException("Select an enabled membership account.");
        var origin = new Uri("https://www." + account.Provider + "/");
        var jar = ReadJBrowserSession(account, origin);
        if (jar.GetCookies(origin).Count == 0)
        {
            string password = account.Secret();
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(password))
                throw new IOException($"Enter the saved credentials for {account.Provider} or save a browser session.");
            var (trialPage, trialHtml) = await ReadScopedMemberPage(origin, new Uri(origin, "trial_pg/"), jar, token,
                siteName: account.Provider, allowMissing: true);
            Uri signIn = new Uri(origin, "members/");
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(trialHtml ?? ""))
            {
                string attrs = anchor.Groups["attributes"].Value;
                if (!ReadHtmlAttribute(attrs, "class").Split(' ').Contains("nav-login") ||
                    !Uri.TryCreate(trialPage, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href")), out var link) ||
                    !IsTakefileOrigin(origin, link)) continue;
                signIn = link;
                break;
            }
            if (signIn.AbsolutePath.TrimEnd('/') == "/verifymyage")
                throw new IOException($"Complete verification on {account.Provider} in the browser and save the resulting session.");
            var (loginPage, loginHtml) = await ReadScopedMemberPage(origin, signIn, jar, token, siteName: account.Provider);
            if (JordanBrowserRequirement.IsMatch(loginHtml) || ConexaoChallenge.IsMatch(loginHtml) || ShareChallenge.IsMatch(loginHtml))
                throw new IOException($"Complete sign-in on {account.Provider} in the browser and save the resulting session.");
            var (action, fields) = ReadRegionalForm(origin, loginPage, loginHtml, (target, body) =>
            {
                if (!target.AbsolutePath.EndsWith("/auth.form", StringComparison.OrdinalIgnoreCase)) return false;
                var names = TakefileInputs.Matches(body).Cast<Match>()
                    .Select(input => ReadHtmlAttribute(input.Groups["attributes"].Value, "name")).ToArray();
                return names.Contains("uid") && names.Contains("pwd");
            });
            if (action == null)
                throw new IOException($"Complete sign-in on {account.Provider} in the browser and save the resulting session.");
            fields["uid"] = account.Name;
            fields["pwd"] = password;
            fields["rmb"] = "y";
            var (result, resultHtml) = await ReadScopedMemberPage(origin, action, jar, token, fields, account.Provider, request =>
            {
                request.Headers.Referrer = loginPage;
                request.Headers.TryAddWithoutValidation("Origin", origin.GetLeftPart(UriPartial.Authority));
            });
            if (result.AbsolutePath.TrimEnd('/').EndsWith("/expired", StringComparison.OrdinalIgnoreCase))
                throw new IOException($"The membership on {account.Provider} has expired.");
            if (JordanBrowserRequirement.IsMatch(resultHtml))
                throw new IOException($"Complete verification on {account.Provider} in the browser and save the resulting session.");
        }
        var (_, html) = await ReadScopedMemberPage(origin, new Uri(origin, "members/index.php"), jar, token, siteName: account.Provider);
        if (html.IndexOf("members/logout", StringComparison.OrdinalIgnoreCase) < 0 && !MemberLogoutLink.IsMatch(html))
            throw new IOException($"{account.Provider} did not accept the membership session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverJordanMedia(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string site = JordanSite(source);
        if (site == null || !JordanScene.IsMatch(source.AbsolutePath) ||
            account != null && !site.Equals(account.Provider, StringComparison.OrdinalIgnoreCase)) return null;
        var jar = account == null ? null : await OpenJordanSession(account, token);
        var (page, title, media) = await ReadJordanMedia(source, site, jar, token);
        if (media.Count == 0) return null;
        var package = new Package { Source = source, Name = title, Destination = destination, Account = account };
        foreach (var item in media)
        {
            var stable = new UriBuilder(page) { Fragment = "asset=" + Uri.EscapeDataString(item.Key) }.Uri;
            AddEGalleryFile(package, stable, item.Name);
            package.Files.Last().RequiresAccount = account != null;
            if (account != null) package.Files.Last().FileAccount = new DownloadAccount(account.Provider, account.Name);
        }
        return package;
    }

    private async Task<(Uri Page, string Title, List<(string Key, string Name, Uri Address)> Media)> ReadJordanMedia(
        Uri source, string site, CookieContainer jar, CancellationToken token)
    {
        var origin = new Uri("https://www." + site + "/");
        var path = JordanScene.Match(source.AbsolutePath).Groups["episode"].Value;
        var page = new Uri(origin, (jar == null ? "trial/" : "members/") + path);
        var (current, html) = jar == null ? await ReadPublicVideoPost(page, site, token) :
            await ReadScopedMemberPage(origin, page, jar, token, siteName: site);
        var media = new List<(string Key, string Name, Uri Address)>();
        if (html == null) return (page, null, media);
        string title = EGalleryTitle(current, html);
        if (jar == null)
        {
            Uri trailer = HMediaTag.Matches(html).Cast<Match>().Where(tag => tag.Groups["tag"].Value.Equals("source", StringComparison.OrdinalIgnoreCase))
                .Select(tag => tag.Groups["attrs"].Value).Where(attrs => ReadHtmlAttribute(attrs, "data-bitrate") == "trailer")
                .Select(attrs => ReadMediaLink(current, ReadHtmlAttribute(attrs, "src"))).FirstOrDefault(address => address != null);
            var listed = JordanMovieData.Matches(html).Cast<Match>().Select(match => ReadProviderJsonObject(match.Groups["json"].Value))
                .Where(item => item != null)
                .OrderByDescending(item => Number(item, "movie_width"))
                .Select(item => ReadMediaLink(current, Get(item, "path"))).FirstOrDefault(address => address != null);
            if ((listed ?? trailer) is { } selected) media.Add(("trailer", title + ".mp4", selected));
            return (page, title, media);
        }
        foreach (var archive in JordanArchive.Matches(html).Cast<Match>()
            .Select(match => ReadMediaLink(current, match.Groups["path"].Value)).Where(address => address != null).Distinct())
        {
            string slug = Uri.UnescapeDataString(archive.Segments.Last());
            media.Add(("archive:" + archive.AbsolutePath, slug, archive));
        }
        if (media.Count > 0) return (page, title, media);
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = link.Groups["attributes"].Value;
            var address = ReadMediaLink(current, ReadHtmlAttribute(attrs, "data-video-path"));
            if (address == null) continue;
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
            if (label.Length == 0) label = (labels.Count + 1).ToString(CultureInfo.InvariantCulture);
            if (labels.Add(label)) media.Add(("video:" + label, title + " - " + FileNames.Safe(label) + ".mp4", address));
        }
        return (page, title, media);
    }

    private async Task<HttpResponseMessage> OpenJordanMedia(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        string site = JordanSite(file.Url);
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account?.Provider != site)
            throw new IOException("Select the saved membership for this download.");
        var jar = file.RequiresAccount ? await OpenJordanSession(account, token) : null;
        var (page, _, links) = await ReadJordanMedia(file.Url, site, jar, token);
        string key = HttpUtility.ParseQueryString(file.Url.Fragment.TrimStart('#'))["asset"] ?? "trailer";
        var delivery = links.FirstOrDefault(item => item.Key == key).Address;
        if (delivery == null) throw new IOException("The membership site did not renew the selected file.");
        var response = await GetFollowing(delivery, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("The file redirected to an invalid address.");
            if (target.Host == delivery.Host) request.Headers.Referrer = page;
            if (jar != null && target.Host == page.Host)
            {
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range?.Invoke(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The membership site returned a page instead of the file.");
        }
        return response;
    }
}
