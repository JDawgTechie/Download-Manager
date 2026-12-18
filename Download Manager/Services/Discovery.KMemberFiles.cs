using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Kink = "kink.com";
    private static readonly Uri KinkOrigin = new("https://www.kink.com/");
    private static readonly Regex KinkShoot = new(@"\A/shoot/(?<id>[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex KinkSetup = new("""\bdata-setup\s*=\s*(?<quote>["'])(?<value>.*?)\k<quote>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex KinkOfficialMedia = new("""\bdownload\s*=\s*["'](?<url>https://[^"']+)["'][^>]*\bquality\s*=\s*["'](?<quality>[0-9]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KwikPath = new(@"\A/(?:f|e)/(?<id>[a-z0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex KwikName = new("""File\s+name\s*</strong>\s*:\s*(?<value>[^<>"]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KwikSize = new("""\btitle\s*=\s*["'](?<value>[0-9]+)\s+Bytes\b""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KwikChecksum = new("""\b(?:SHA1|MD5|CRC32)\s*</strong>\s*:\s*<code>(?<value>[a-f0-9]+)</code>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private const string KinkSavedAsset = "#kink-asset=";

    private static string KinkShootId(Uri address) => IsPostVideoAddress(address, Kink)
        ? KinkShoot.Match(address.AbsolutePath).Groups["id"].Value : "";

    private async Task<CookieContainer> OpenKinkSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Kink }) throw new IOException("Select an enabled Kink account.");
        var jar = ReadJBrowserSession(account, KinkOrigin);
        if (jar.GetCookies(KinkOrigin).Count == 0)
        {
            var (page, html) = await ReadScopedMemberPage(KinkOrigin, new Uri(KinkOrigin, "login"), jar, token, siteName: Kink);
            if (ShareChallenge.IsMatch(html) || ConexaoChallenge.IsMatch(html) ||
                html.IndexOf("grecaptchaRequired = true", StringComparison.OrdinalIgnoreCase) >= 0 ||
                Regex.IsMatch(html, """\bname\s*=\s*["']pf["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
                throw new IOException("Complete sign-in in the browser and save the authorized member session.");
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(account.Secret()))
                throw new IOException("Enter the member credentials or save an authorized browser session.");
            var (action, fields) = TakefileLoginForm(KinkOrigin, page, html, account.Name, account.Secret(), exactLoginPath: "/login");
            if (action == null) throw new IOException("The site did not publish a password sign-in form.");
            fields["remember"] = "on";
            await ReadScopedMemberPage(KinkOrigin, action, jar, token, fields, Kink);
        }
        var (_, billing) = await ReadScopedMemberPage(KinkOrigin, new Uri(KinkOrigin, "my/billing"), jar, token, siteName: Kink);
        if (!MemberLogoutLink.IsMatch(billing) && billing.IndexOf("/logout\"", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("The site did not accept the saved member session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<(Uri Page, string Title, Uri Media)> ReadKinkVideo(Uri source, CookieContainer jar, CancellationToken token,
        string identity = null)
    {
        var page = new Uri(KinkOrigin, source.AbsolutePath);
        var (current, html) = jar == null ? await ReadPublicVideoPost(page, Kink, token) :
            await ReadScopedMemberPage(KinkOrigin, page, jar, token, siteName: Kink);
        if (html == null) return default;
        string title = EGalleryTitle(current, html);
        if (jar != null)
        {
            var downloads = KinkOfficialMedia.Matches(html).Cast<Match>().Select(match =>
                (Address: ReadMediaLink(current, match.Groups["url"].Value), Quality: KinkResolution(match.Groups["quality"].Value)))
                .Where(item => Matches(item.Address)).OrderByDescending(item => item.Quality).FirstOrDefault();
            if (downloads.Address != null) return (page, title, downloads.Address);
        }
        foreach (Match tag in KinkSetup.Matches(html))
        {
            string body = WebUtility.HtmlDecode(tag.Groups["value"].Value).Trim();
            if (!body.StartsWith("{", StringComparison.Ordinal)) continue;
            var setup = Parse(body);
            var tracks = Map(setup, jar == null ? "trailer" : "video");
            if (tracks == null && jar != null) tracks = Map(setup, "trailer");
            var best = ArdObjects(tracks, "sources").Select(item =>
                (Address: ReadMediaLink(current, Get(item, "url")), Height: KinkResolution(Get(item, "resolution"))))
                .Where(item => Matches(item.Address) && FileNames.Extension(item.Address.AbsolutePath) != ".m3u8")
                .OrderByDescending(item => item.Height).FirstOrDefault();
            if (best.Address != null) return (page, FileNames.Safe(Get(setup, "title") ?? title), best.Address);
        }
        return (page, title, null);

        bool Matches(Uri address) => address != null && (identity == null || PublishedMediaIdentity(address) == identity);
    }

    private static int KinkResolution(string quality) =>
        int.TryParse(quality?.TrimEnd('p', 'P'), NumberStyles.None, CultureInfo.InvariantCulture, out int height) ? height : 0;

    private async Task<Package> DiscoverKinkVideo(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (KinkShootId(source).Length == 0 || account != null && account.Provider != Kink) return null;
        var jar = account == null ? null : await OpenKinkSession(account, token);
        var (page, title, media) = await ReadKinkVideo(source, jar, token);
        if (media == null) return null;
        var package = new Package { Source = source, Name = title, Destination = destination, Account = account };
        AddEGalleryFile(package, page, title + ".mp4");
        package.Files[0].RequiresAccount = jar != null;
        return package;
    }

    private async Task<HttpResponseMessage> OpenKinkVideo(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account?.Provider != Kink)
            throw new IOException("Select the saved membership for this download.");
        var jar = file.RequiresAccount ? await OpenKinkSession(account, token) : null;
        string identity = file.Url.Fragment.StartsWith(KinkSavedAsset, StringComparison.Ordinal)
            ? file.Url.Fragment.Substring(KinkSavedAsset.Length) : null;
        var (page, _, media) = await ReadKinkVideo(file.Url, jar, token, identity);
        if (media == null) throw new IOException("The site did not renew the published video.");
        var response = await GetFollowing(media, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("The video redirected to an invalid address.");
            if (target.Host == media.Host) request.Headers.Referrer = page;
            if (jar != null && IsTakefileOrigin(KinkOrigin, target))
            {
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The membership site returned a page instead of the file.");
        }
        return response;
    }

    private static string KwikSite(Uri address) => IsPostVideoAddress(address, "kwik.cx") ? "kwik.cx" :
        IsPostVideoAddress(address, "kwik.si") ? "kwik.si" : null;

    private static string KwikId(Uri address) => KwikSite(address) != null ? KwikPath.Match(address.AbsolutePath).Groups["id"].Value : "";

    private async Task<DownloadFile> ResolveQueuedKinkVideo(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize ||
            saved.RequiresAccount && account == null || account != null && account.Provider != Kink ||
            saved.FileAccount?.Matches(account) == false) return null;
        var page = KinkShootId(saved.Url).Length > 0 ? saved.Url : source;
        if (KinkShootId(page).Length == 0) return null;
        string identity = page.Fragment.StartsWith(KinkSavedAsset, StringComparison.Ordinal) ? page.Fragment.Substring(KinkSavedAsset.Length) :
            IsPublishedFileDelivery(saved.Url) && KinkShootId(saved.Url).Length == 0 ? PublishedMediaIdentity(saved.Url) : null;
        var jar = account == null ? null : await OpenKinkSession(account, token);
        var (currentPage, title, media) = await ReadKinkVideo(page, jar, token, identity);
        if (media == null || !string.Equals(saved.Name, title + ".mp4", StringComparison.OrdinalIgnoreCase)) return null;
        var package = new Package { Source = page, Destination = destination, Account = account };
        var selected = new UriBuilder(currentPage) { Fragment = KinkSavedAsset.Substring(1) + PublishedMediaIdentity(media) }.Uri;
        AddEGalleryFile(package, selected, saved.Name);
        var file = package.Files.Single();
        file.RequiresAccount = account != null;
        file.FileAccount = account == null ? null : new DownloadAccount(account.Provider, account.Name);
        return await ProbeQueuedFile(saved, file, (candidate, range, cancellation) => OpenKinkVideo(candidate, account, range, cancellation), token);
    }

    private async Task<DownloadFile> ResolveQueuedKwik(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = KwikId(saved.Url).Length > 0 ? saved.Url : source;
        if (KwikId(page).Length == 0) return null;
        var package = await DiscoverKwik(page, destination, token);
        var current = package?.Files.SingleOrDefault();
        if (!string.Equals(saved.Name, current?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<Package> DiscoverKwik(Uri source, string destination, CancellationToken token)
    {
        string id = KwikId(source);
        if (id.Length == 0) return null;
        string site = KwikSite(source);
        var start = new Uri(JPublicAddress(source), "/f/" + id);
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;
        string name = WebUtility.HtmlDecode(KwikName.Match(html).Groups["value"].Value).Trim();
        if (name.Length == 0) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        AddEGalleryFile(package, page, name, long.TryParse(KwikSize.Match(html).Groups["value"].Value, out long size) ? size : null);
        var file = package.Files[0];
        file.Checksum = KwikChecksum.Matches(html).Cast<Match>().Select(match => match.Groups["value"].Value)
            .Where(value => value.Length is 8 or 32 or 40).OrderByDescending(value => value.Length).FirstOrDefault();
        file.HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumChunks: 2);
        return package;
    }

    private async Task<HttpResponseMessage> OpenKwikFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var start = JPublicAddress(file.Url);
        var origin = new Uri(start.GetLeftPart(UriPartial.Authority));
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, start, jar, token, siteName: "Kwik");
        string route = "/d/" + KwikId(start);
        var (action, fields) = ReadRegionalForm(origin, page, html, (target, _) => target.AbsolutePath == route);
        Uri delivery = null;
        if (action != null && fields.ContainsKey("_token"))
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(fields) };
            request.Headers.Referrer = page;
            string cookie = jar.GetCookieHeader(action);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            var response = await SendForHeaders(request, token);
            if (HasAnonymousAttachment(response)) return response;
            using (response)
                if ((int)response.StatusCode is 301 or 302 or 303 && response.Headers.Location is { } location)
                    delivery = ReadMediaLink(page, location.OriginalString);
        }
        if (delivery == null && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(selected) && selected != page && KwikId(selected).Length == 0) delivery = selected;
        }
        if (delivery == null) throw new IOException("Complete the Kwik download step in your browser.");
        return await OpenKFileDelivery(file, delivery, range, token);
    }
}
