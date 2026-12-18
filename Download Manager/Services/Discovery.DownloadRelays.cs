using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Downlink = "downl.ink";
    private const string Downmagaz = "downmagaz.net";
    private static readonly Regex DownlinkPath = new(@"\A/[a-f0-9]{6,100}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DownmagazArticle = new(
        @"\A/[a-z0-9_-]+/[0-9]+-[a-z0-9_-]+\.html/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LiteralWindowRedirect = new(
        """\b(?:window\.)?location\s*(?:(?:\.\s*href\s*)?=\s*(?<quote>["'])(?<url>[^"'<>]+)\k<quote>|\.\s*(?:replace|assign)\s*\(\s*(?<quote>["'])(?<url>[^"'<>]+)\k<quote>\s*\))""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DownlinkWrappedScript = new(
        """\beval\s*\(\s*atob\s*\(\s*["'](?<data>[a-z0-9+/_=-]+)["']\s*\)\s*\)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DownmagazMultiplier = new(
        @"\bdown\s*\*\s*(?<factor>[0-9]{1,12})", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly string[] DramaCoolSites =
    {
        "asianctv.site", "asianc.sh", "dramacool.pa", "dramacool.cr", "dramacool.ch", "dramacool.bz", "dramacool.video",
        "dramacool.movie", "dramacool.so", "dramacool.link", "dramacool.vc", "dramacool.fo", "asianctv.com", "asianctv.net",
        "dramacool9.com.ro", "kisskh.com.ro"
    };
    private static readonly Regex DramaCoolEpisode = new(
        @"\A/(?:watch/|episode/)?[a-z0-9_-]+(?:\.html)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex DramaCoolMediaTags = new(
        """<(?<tag>iframe|a|li|div|button)\b(?<attributes>[^>]+)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<(Uri Page, Uri Redirect, string Html)> ReadPublishedRelay(Uri page, string domain, CancellationToken token)
    {
        var address = new UriBuilder(page) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        for (int hop = 0; hop < 5; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode == 429) throw new IOException($"{domain} is limiting requests. Try again later.");
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location != null)
            {
                var next = new Uri(address, response.Headers.Location);
                if (!IsDebridPublicLink(next)) return (address, null, null);
                if (!IsPostVideoAddress(next, domain)) return (address, next, null);
                if (next.Scheme != "https") return (address, null, null);
                address = next;
                continue;
            }
            return (address, null, response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html" ?
                await ReadText(response.Content, token) : null);
        }
        return (address, null, null);
    }

    private static Uri ReadLiteralRedirect(Uri page, string html)
    {
        if (string.IsNullOrEmpty(html)) return null;
        string value = WebUtility.HtmlDecode(LiteralWindowRedirect.Match(html).Groups["url"].Value);
        return value.Length > 0 && Uri.TryCreate(page, value, out var target) && IsDebridPublicLink(target) ? target : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverDownlink(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Downlink) || !DownlinkPath.IsMatch(source.AbsolutePath)) return null;
        var (page, redirect, html) = await ReadPublishedRelay(source, Downlink, token);
        if (redirect == null && html != null && !ShareChallenge.IsMatch(html))
        {
            redirect = ReadLiteralRedirect(page, html);
            for (int depth = 0; redirect == null && depth < 3; depth++)
            {
                string data = DownlinkWrappedScript.Match(html).Groups["data"].Value;
                if (data.Length == 0 || data.Length > MaximumCnlPayload) break;
                try { html = new UTF8Encoding(false, true).GetString(DecodeBundleBase64(data)); }
                catch (Exception error) when (error is FormatException or DecoderFallbackException) { break; }
                if (ShareChallenge.IsMatch(html)) break;
                redirect = ReadLiteralRedirect(page, html);
            }
        }
        if (redirect == null && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            redirect = selected;
        }
        return IsDebridPublicLink(redirect) && !IsHost(redirect, Downlink) ?
            await DiscoverBundleTargets(new[] { redirect }, destination, token) : null;
    }

    private static bool IsDownmagazRedirect(Uri address)
    {
        if (!IsPostVideoAddress(address, Downmagaz) || address.AbsolutePath != "/out.php") return false;
        var query = HttpUtility.ParseQueryString(address.Query);
        return Regex.IsMatch(query["f"] ?? "", @"\A[a-z0-9]+\z", RegexOptions.IgnoreCase) &&
            long.TryParse(query["down"], out long number) && number > 0;
    }

    private async Task<IReadOnlyList<Package>> DiscoverDownmagaz(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Downmagaz) || !DownmagazArticle.IsMatch(source.AbsolutePath) && !IsDownmagazRedirect(source)) return null;
        var (page, redirect, html) = await ReadPublishedRelay(source, Downmagaz, token);
        var result = new HashSet<Uri>();
        if (redirect != null) result.Add(redirect);
        if (html != null && !ShareChallenge.IsMatch(html))
        {
            if (IsDownmagazRedirect(page))
            {
                var target = ReadLiteralRedirect(page, html);
                if (target != null && !IsHost(target, Downmagaz)) result.Add(target);
            }
            else
            {
                long.TryParse(DownmagazMultiplier.Match(html).Groups["factor"].Value, out long factor);
                foreach (Match item in AlphaEpisodeAnchors.Matches(html))
                {
                    string attrs = item.Groups["attributes"].Value;
                    string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href"));
                    string field = ReadHtmlAttribute(attrs, "data-field");
                    if (Regex.IsMatch(field, @"\A[a-z0-9]+\z", RegexOptions.IgnoreCase) &&
                        long.TryParse(ReadHtmlAttribute(attrs, "data-down"), out long down) && factor > 0 && down > 0 && down <= long.MaxValue / factor)
                        href = "/out.php?f=" + field + "&down=" + (down * factor).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (href.Length == 0 || !Uri.TryCreate(page, href, out var link) || !IsDebridPublicLink(link)) continue;
                    if (IsDownmagazRedirect(link))
                    {
                        var (mirror, moved, markup) = await ReadPublishedRelay(link, Downmagaz, token);
                        var target = moved ?? ReadLiteralRedirect(mirror, markup);
                        if (target != null && !IsHost(target, Downmagaz)) result.Add(target);
                    }
                    else if (IsHost(link, Downmagaz))
                    {
                        string value = HttpUtility.ParseQueryString(link.Query)["url"];
                        if (string.IsNullOrWhiteSpace(value)) continue;
                        try
                        {
                            if (Uri.TryCreate(Encoding.UTF8.GetString(DecodeBundleBase64(value.Replace(' ', '+'))), UriKind.Absolute, out var target) &&
                                IsDebridPublicLink(target) && !IsHost(target, Downmagaz)) result.Add(target);
                        }
                        catch (FormatException) { }
                    }
                    else if (ReadHtmlAttribute(attrs, "target") == "_blank" ||
                        Regex.IsMatch(attrs, @"\sdownload(?:\s|=|\z)", RegexOptions.IgnoreCase) ||
                        LinkListAddresses.IsMatch(AlphaMarkupTags.Replace(item.Groups["label"].Value, "")))
                        result.Add(link);
                }
            }
        }
        return result.Count == 0 ? null : await DiscoverBundleTargets(result, destination, token);
    }

    private static string DramaCoolSite(Uri address) => DramaCoolSites.FirstOrDefault(site => IsPostVideoAddress(address, site));

    private async Task<IReadOnlyList<Package>> DiscoverDramaCool(Uri source, string destination, CancellationToken token)
    {
        string site = DramaCoolSite(source);
        if (site == null || !DramaCoolEpisode.IsMatch(source.AbsolutePath) ||
            source.AbsolutePath is "/login" or "/register" or "/about" or "/popular" or "/contact") return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var pending = new Queue<Uri>();
        var visited = new HashSet<Uri>();
        var targets = new HashSet<Uri>();
        pending.Enqueue(page);
        while (pending.Count > 0 && visited.Count < 350)
        {
            var next = pending.Dequeue();
            if (!visited.Add(next)) continue;
            using var response = await GetFollowing(next, token, (_, address) =>
            {
                if (address.Scheme != "https" || DramaCoolSite(address) == null)
                    throw new InvalidDataException("The episode redirected outside the series website.");
            });
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") continue;
            var effective = response.RequestMessage.RequestUri;
            string html = await ReadText(response.Content, token);
            if (ShareChallenge.IsMatch(html)) continue;
            foreach (Match element in DramaCoolMediaTags.Matches(html))
            {
                string attrs = element.Groups["attributes"].Value;
                string tag = element.Groups["tag"].Value.ToLowerInvariant();
                string value = ReadHtmlAttribute(attrs, "data-video");
                if (value.Length == 0) value = ReadHtmlAttribute(attrs, "data-src");
                if (value.Length == 0 && tag is "iframe" or "button") value = ReadHtmlAttribute(attrs, "data-url");
                if (value.Length == 0 && tag == "iframe") value = ReadHtmlAttribute(attrs, "src");
                if (value.Length > 0 && Uri.TryCreate(effective, WebUtility.HtmlDecode(value), out var target) &&
                    IsDebridPublicLink(target) && DramaCoolSite(target) == null)
                    targets.Add(target);
                if (tag != "a" || !ReadHtmlAttribute(attrs, "class").Split(' ').Any(name => name is "img" or "episode")) continue;
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href"));
                if (Uri.TryCreate(effective, href, out var episode) && episode.Scheme == "https" &&
                    DramaCoolSite(episode) != null && DramaCoolEpisode.IsMatch(episode.AbsolutePath) && episode != effective)
                    pending.Enqueue(episode);
            }
        }
        if (targets.Count == 0 && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsDebridPublicLink(selected) && DramaCoolSite(selected) == null) targets.Add(selected);
        }
        return targets.Count == 0 ? null : await DiscoverBundleTargets(targets, destination, token);
    }
}
