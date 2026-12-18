using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string GoUrl = "gourl.us";
    private static readonly Regex GoUrlPath = new(@"\A/[a-z0-9_-]{1,160}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GoUrlFrame = new("""<frame\b[^>]*\bsrc\s*=\s*["'](?<url>/?interstitualAdTop\.php\?url=[0-9]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GoUrlPassword = new("""\bname\s*=\s*["']accessPass["']""", RegexOptions.IgnoreCase);

    private static bool IsGoUrl(Uri address) => IsPostVideoAddress(address, GoUrl) && GoUrlPath.IsMatch(address.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedGoUrl(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        string checksum = ReadQueuedChecksum(saved);
        if (saved.RequiresAccount || checksum == null && (saved.Size is not > 0 || saved.HasEstimatedSize)) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        bool IsDelivery(Uri address) => IsPublishedFileDelivery(address) && !IsPostVideoAddress(address, GoUrl);
        var destinations = ReadSavedCrawlerValues(descriptor, properties, "URL", "url").Select(DirectHttpAddress)
            .Prepend(saved.Url).Where(IsDelivery).GroupBy(address => address.AbsoluteUri, StringComparer.Ordinal).Take(2).ToArray();
        if (destinations.Length != 1) return null;
        var previous = destinations[0].First();
        var originals = ReadQueuedStreamPages(saved, source, IsGoUrl).Concat(ReadQueuedDescriptorPages(saved, IsGoUrl))
            .GroupBy(address => (Path: address.AbsolutePath.TrimEnd('/'), address.Query))
            .Take(2).ToArray();
        if (originals.Length != 1) return null;
        var original = originals[0].First();
        var passwords = ReadSavedCrawlerValues(descriptor, properties, "downloadPassword")
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        string password = passwords.Length == 1 && passwords[0].Length <= 1024 ? passwords[0] : null;
        var delivery = await ReadGoUrlDelivery(original, token, allowPassword: false, savedPassword: password);
        if (delivery == null || !IsSameRelayTarget(delivery, previous, checksum != null)) return null;
        var found = await DiscoverBundleTargets(new[] { delivery }, destination, token);
        var matches = found.SelectMany(package => package.Files)
            .Where(file => file.Url?.AbsoluteUri == delivery.AbsoluteUri).Take(2).ToArray();
        return matches.Length == 1
            ? await RestorePublicListedFile(saved, matches[0], original, address => address?.AbsoluteUri == delivery.AbsoluteUri, token,
                allowUnknownSize: checksum != null)
            : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverGoUrl(Uri source, string destination, CancellationToken token)
    {
        if (!IsGoUrl(source)) return null;
        var delivery = await ReadGoUrlDelivery(source, token, allowPassword: true);
        return delivery == null ? null : await DiscoverBundleTargets(new[] { delivery }, destination, token);
    }

    private async Task<Uri> ReadGoUrlDelivery(Uri source, CancellationToken token, bool allowPassword, string savedPassword = null)
    {
        var address = JPublicAddress(source);
        var origin = new Uri(address.GetLeftPart(UriPartial.Authority) + "/");
        var jar = new CookieContainer();
        var visited = new HashSet<Uri>();
        string html = null;
        while (visited.Count < 8 && visited.Add(address))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            string cookie = jar.GetCookieHeader(address);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var response = await SendForHeaders(request, token);
            if (response.Headers.TryGetValues("Set-Cookie", out var updates))
                foreach (string update in updates)
                    try { jar.SetCookies(address, update); }
                    catch (CookieException) { }
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } redirect)
            {
                var next = ReadMediaLink(address, redirect.OriginalString);
                if (next == null) return null;
                if (!IsPostVideoAddress(next, GoUrl))
                    return IsDebridPublicLink(next) ? next : null;
                if (next.Scheme == Uri.UriSchemeHttps && next.IsDefaultPort && next.Host != origin.Host &&
                    next.Host is ("gourl.us" or "www.gourl.us"))
                    origin = new Uri(next.GetLeftPart(UriPartial.Authority) + "/");
                if (!IsTakefileOrigin(origin, next)) return null;
                address = next;
                continue;
            }
            if (!response.IsSuccessStatusCode || HttpUtility.ParseQueryString(address.Query)["e"] != null) return null;
            html = await ReadText(response.Content, token);
            break;
        }
        if (html == null) return null;
        var form = ReadRegionalForm(origin, address, html, (_, contents) => GoUrlPassword.IsMatch(contents));
        if (form.Address != null)
        {
            if (!allowPassword && savedPassword == null) return null;
            string password = savedPassword ?? await ReadDropCollectionPassword(GoUrl, token);
            form.Fields["accessPass"] = password;
            (address, html) = await ReadScopedMemberPage(origin, form.Address, jar, token, form.Fields, GoUrl);
            if (ReadRegionalForm(origin, address, html, (_, body) => GoUrlPassword.IsMatch(body)).Address != null)
                throw new IOException("The short link did not accept the password.");
        }
        var frame = ReadMediaLink(address, GoUrlFrame.Match(html).Groups["url"].Value);
        if (!IsTakefileOrigin(origin, frame)) return null;
        (address, html) = await ReadScopedMemberPage(origin, frame, jar, token, siteName: GoUrl);
        var delivery = AlphaEpisodeAnchors.Matches(html).Cast<Match>().Where(link =>
                AlphaMarkupTags.Replace(link.Groups["label"].Value, "").Trim().Equals("skip advert", StringComparison.OrdinalIgnoreCase))
            .Select(link => ReadMediaLink(address, ReadHtmlAttribute(link.Groups["attributes"].Value, "href")))
            .FirstOrDefault(item => IsDebridPublicLink(item) && !IsPostVideoAddress(item, GoUrl));
        return delivery;
    }
}
