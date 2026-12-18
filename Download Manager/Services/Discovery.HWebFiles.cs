using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string HyperFileShare = "hyperfileshare.com";
    private const string Hostuje = "hostuje.net";
    private const string Hshop = "hshop.erista.me";
    private static readonly Uri HyperFileSite = new("https://www.hyperfileshare.com/");
    private static readonly Uri HyperFileDownload = new("https://download.hyperfileshare.com/");
    private static readonly Regex HyperFileRoute = new(@"\A/(?:d/(?<value>[a-f0-9]{1,100})/?|download\.php\?code=(?<value>[a-f0-9]{1,100})(?:&[^#]*)?)\z", RegexOptions.IgnoreCase);
    private static readonly Regex HyperFileStage = new("""(?:^|/|\b)download\.php\?code=[a-f0-9]{1,100}&sid=[a-f0-9]{1,100}&s=[0-9]+""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HshopContentHost = new(@"\Adownload[0-9]+\.erista\.me\z", RegexOptions.IgnoreCase);
    private static readonly Regex HshopTitle = new("""<div\b[^>]*\bclass\s*=\s*["']title-name["'][^>]*>\s*<h2\b[^>]*>(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HostujeTitle = new("""<input\b[^>]*\bname\s*=\s*["']name["'][^>]*\bvalue\s*=\s*["'](?<value>[^"']+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsHyperFilePage(Uri source) => IsPostVideoAddress(source, HyperFileShare) && HyperFileRoute.IsMatch(source.PathAndQuery);

    private async Task<CookieContainer> OpenHyperFileAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: HyperFileShare }) throw new IOException("Select an enabled HyperFileShare account.");
        var jar = new CookieContainer();
        var login = new Uri(HyperFileSite, "index.php");
        string password = account.Secret();
        if (string.IsNullOrEmpty(password)) throw new IOException("Enter a HyperFileShare password or session cookies.");
        if (IsAbbyWintersCookie(password) || password.TrimStart().StartsWith("[", StringComparison.Ordinal))
        {
            ImportTakefileSession(jar, HyperFileSite, password, HyperFileShare);
            await ReadScopedMemberPage(HyperFileSite, login, jar, token, siteName: HyperFileShare);
        }
        else
            await ReadScopedMemberPage(HyperFileSite, login, jar, token,
                new Dictionary<string, string> { ["login"] = account.Name, ["psw"] = password, ["rem_me"] = "1" }, HyperFileShare);
        if (jar.GetCookies(HyperFileSite)["sid"] == null) throw new IOException("HyperFileShare did not accept the saved account.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverHyperFile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsHyperFilePage(source) || account != null && account.Provider != HyperFileShare) return null;
        var page = new UriBuilder(source) { Host = HyperFileSite.Host, Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var jar = account == null ? new CookieContainer() : await OpenHyperFileAccount(account, token);
        var (view, html) = await ReadScopedMemberPage(HyperFileSite, page, jar, token, siteName: HyperFileShare);
        if (html.IndexOf("file not found", StringComparison.OrdinalIgnoreCase) >= 0) return null;
        string title = EGalleryTitle(view, html);
        var package = new Package { Source = source, Destination = destination, Name = title, Account = account };
        AddEGalleryFile(package, page, title);
        var file = package.Files[0];
        file.RequiresAccount = account != null;
        file.HttpPolicy = new SavedHttpPolicy(true, account != null, 0, MaximumActiveFiles: account == null ? 5 : 0,
            MaximumChunks: account == null ? 1 : 0);
        file.FFilePage = new PublishedFilePage(HyperFileShare, page, account?.Name, null);
        return package;
    }

    private async Task<(Uri Address, CookieContainer Session)> ResolveHyperFile(Uri page, SavedAccount account, CancellationToken token)
    {
        if (!IsHyperFilePage(page)) return default;
        var jar = account == null ? new CookieContainer() : await OpenHyperFileAccount(account, token);
        var (current, html) = await ReadScopedMemberPage(HyperFileSite, page, jar, token, siteName: HyperFileShare);
        for (int stage = 0; stage < 3; stage++)
        {
            Uri next = null;
            foreach (Match tag in AlphaEpisodeAnchors.Matches(html))
            {
                string raw = WebUtility.HtmlDecode(ReadHtmlAttribute(tag.Groups["attributes"].Value, "href"));
                if (!HyperFileStage.IsMatch(raw) ||
                    ReadMediaLink(HyperFileDownload, raw) is not { } candidate || candidate.Host != HyperFileDownload.Host || candidate == current) continue;
                next = candidate;
                break;
            }
            if (next == null) break;
            using var request = new HttpRequestMessage(HttpMethod.Head, next);
            string cookies = jar.GetCookieHeader(next);
            if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
            request.Headers.Referrer = current;
            using var response = await SendForHeaders(request, token);
            if (HasAnonymousAttachment(response) ||
                response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/octet-stream")
                return (next, jar);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                var delivery = ReadMediaLink(next, location.OriginalString);
                if (IsPostVideoAddress(delivery, HyperFileShare) && delivery != current) return (delivery, jar);
            }
            (current, html) = await ReadScopedMemberPage(HyperFileDownload, next, jar, token, siteName: HyperFileShare);
        }
        return (null, jar);
    }

    private static bool IsHostujePage(Uri page)
    {
        if (!IsPostVideoAddress(page, Hostuje) || page.AbsolutePath != "/file.php") return false;
        string id = HttpUtility.ParseQueryString(page.Query)["id"];
        return id is { Length: > 0 and <= 120 } && id.All(char.IsLetterOrDigit);
    }

    private static string HshopId(Uri page)
    {
        if (!IsPostVideoAddress(page, Hshop)) return null;
        string id = page.AbsolutePath.StartsWith("/t/", StringComparison.Ordinal) ? page.AbsolutePath.Substring(3).TrimEnd('/') :
            page.AbsolutePath is "/landing" or "/landing.html" ? HttpUtility.ParseQueryString(page.Query)["id"] : null;
        return id is { Length: > 0 and <= 18 } && id.All(character => character is >= '0' and <= '9') ? id : null;
    }

    private static bool IsHshopContent(Uri source, string id) => IsPublishedFileDelivery(source) &&
        HshopContentHost.IsMatch(source.Host) && source.AbsolutePath.Equals("/content/" + id, StringComparison.Ordinal);

    private async Task<Package> DiscoverHWebFile(Uri source, string destination, CancellationToken token)
    {
        string site = IsHostujePage(source) ? Hostuje : HshopId(source) != null ? Hshop : null;
        if (site == null) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;
        string name = WebUtility.HtmlDecode(FilePageValue(site == Hostuje ? HostujeTitle : HshopTitle, html));
        if (name.Length == 0) name = EGalleryTitle(page, html);
        if (site == Hshop && FileNames.Extension(name).Length == 0) name += ".cia";
        var package = new Package { Source = source, Destination = destination, Name = name };
        AddEGalleryFile(package, page, name);
        package.Files[0].FFilePage = new PublishedFilePage(site, page, null, null);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, site == Hshop, 0, MaximumChunks: site == Hostuje ? 1 : 0);
        return package;
    }

    private async Task<Uri> ResolveHWebFile(Uri source, string site, CancellationToken token, bool allowBrowser = true)
    {
        string hshopId = site == Hshop ? HshopId(source) : null;
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(source, source, jar, token, siteName: site);
        for (int stage = 0; stage < 3; stage++)
        {
            foreach (Match item in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = item.Groups["attributes"].Value;
                string label = AlphaMarkupTags.Replace(item.Groups["label"].Value, "").Trim();
                var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                if (site == Hshop ? IsHshopContent(address, hshopId) :
                    IsPostVideoAddress(address, Hostuje) && label.IndexOf("Pobierz", StringComparison.OrdinalIgnoreCase) >= 0 && address != source)
                    return address;
            }
            if (site != Hostuje || !IsHostujePage(source)) break;
            var (action, fields) = ReadRegionalForm(source, page, html, (_, body) =>
                body.IndexOf("Pobierz", StringComparison.OrdinalIgnoreCase) >= 0);
            if (action == null) break;
            (page, html) = await ReadScopedMemberPage(source, action, jar, token, fields, site);
        }
        if (allowBrowser && RequestBrowserLink != null)
        {
            var (target, _) = await RequestBrowserLink(source, token);
            if (site == Hshop ? IsHshopContent(target, hshopId) : IsPostVideoAddress(target, Hostuje) && target != source) return target;
        }
        throw new IOException($"Open the download page in your browser to finish the {site} download.");
    }
}
