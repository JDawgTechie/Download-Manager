using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Dlcrypt = "dlcrypt.net";
    private const string DancehallArena = "dancehallarena.com";
    private static readonly string[] DlProtectDomains = { "dl-protect.cc", "dl-protect.net", "dl-protect.info", "dl-protect.link" };
    private static readonly Regex DlcOvhPath = new(
        @"\A/(?:enlace/redireccion|online/mostrar)/[^/]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex DlcryptPath = new(@"\A/(?:gets|views)/[a-z0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex DlProtectPath = new(@"\A/(?:[a-z0-9]+|go\.php)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex DancehallPath = new(
        @"\A/(?:[a-z0-9-]+/|category/[a-z0-9/-]+/?)\z", RegexOptions.IgnoreCase);
    private static readonly Regex LinkListAddresses = new("""https?://[^\s"'<>]+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RefreshMeta = new("""<meta\b(?<attributes>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RefreshDestination = new(
        @"\A[0-9]+\s*;\s*url\s*=\s*(?<value>.+)\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DancehallArticles = new(
        """<article\b[^>]*>(?<body>.*?)</article>""", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static bool IsDlProtect(Uri address) => address is { IsAbsoluteUri: true } &&
        DlProtectDomains.Any(domain => IsPostVideoAddress(address, domain));

    internal static bool IsJdLinkList(Uri address) => address is { IsAbsoluteUri: true, Scheme: "jdlist" };

    internal static bool TryParseJdLinkList(string value, out Uri address)
    {
        address = null;
        if (!value.StartsWith("jdlist://", StringComparison.OrdinalIgnoreCase)) return false;
        string payload = value.Substring("jdlist://".Length);
        return payload.Length <= MaximumCnlPayload && Uri.TryCreate("jdlist:" + payload, UriKind.Absolute, out address);
    }

    private async Task<IReadOnlyList<Package>> DiscoverJdLinkList(Uri source, string destination, CancellationToken token)
    {
        string data = source.OriginalString.Substring("jdlist:".Length);
        if (data.StartsWith("//", StringComparison.Ordinal)) data = data.Substring(2);
        if (data.Length == 0 || data.Length > MaximumCnlPayload) throw new InvalidDataException("The encoded link list is empty or too large.");
        string decoded;
        try { decoded = new UTF8Encoding(false, true).GetString(DecodeBundleBase64(Uri.UnescapeDataString(data))); }
        catch (Exception error) when (error is FormatException or DecoderFallbackException)
        {
            throw new InvalidDataException("The encoded link list contains invalid text.", error);
        }
        return await DiscoverBundleTargets(LinkListAddresses.Matches(WebUtility.HtmlDecode(decoded)).Cast<Match>()
            .Select(match => Uri.TryCreate(match.Value, UriKind.Absolute, out var address) ? address : null), destination, token);
    }

    private static Uri DecodePublishedDestination(Uri page, string href)
    {
        if (!Uri.TryCreate(page, href.Trim(), out var address)) return null;
        if (address.Host == page.Host && address.AbsolutePath == "/go.php")
        {
            string value = HttpUtility.ParseQueryString(address.Query)["url"];
            if (string.IsNullOrWhiteSpace(value)) return null;
            if (!Uri.TryCreate(value, UriKind.Absolute, out address) || !IsDebridPublicLink(address))
            {
                try { value = Encoding.UTF8.GetString(DecodeBundleBase64(value.Replace(' ', '+'))); }
                catch (FormatException) { return null; }
                if (!Uri.TryCreate(value, UriKind.Absolute, out address)) return null;
            }
        }
        return IsDebridPublicLink(address) ? address : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverDlcOvh(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "dlc.ovh") || source.Host == "dlc.ovh" || !DlcOvhPath.IsMatch(source.AbsolutePath)) return null;
        var target = await ResolveDlcOvhDestination(source, token);
        return target == null ? null : await DiscoverBundleTargets(new[] { target }, destination, token);
    }

    private async Task<Uri> ResolveDlcOvhDestination(Uri source, CancellationToken token)
    {
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var visited = new HashSet<Uri>();
        while (visited.Count < 5 && visited.Add(address))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using var response = await SendForHeaders(request, token);
            Uri target = null;
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location != null)
                target = new Uri(address, response.Headers.Location);
            else if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html")
            {
                string html = await ReadText(response.Content, token);
                foreach (Match tag in RefreshMeta.Matches(html))
                {
                    string attributes = tag.Groups["attributes"].Value;
                    if (!ReadHtmlAttribute(attributes, "http-equiv").Equals("refresh", StringComparison.OrdinalIgnoreCase)) continue;
                    string content = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "content"));
                    string value = RefreshDestination.Match(content).Groups["value"].Value.Trim('\'', '"');
                    if (value.Length > 0 && Uri.TryCreate(address, value, out target)) break;
                }
            }
            if (!IsDebridPublicLink(target)) return null;
            if (!IsHost(target, "dlc.ovh")) return target;
            if (target.Scheme != "https" || !DlcOvhPath.IsMatch(target.AbsolutePath)) return null;
            address = new UriBuilder(target) { Fragment = "" }.Uri;
        }
        return null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverDlProtected(Uri source, string destination, CancellationToken token)
    {
        bool crypt = IsPostVideoAddress(source, Dlcrypt) && DlcryptPath.IsMatch(source.AbsolutePath);
        if (!crypt && (!IsDlProtect(source) || !DlProtectPath.IsMatch(source.AbsolutePath) ||
            source.AbsolutePath is "/login" or "/register" or "/contact" or "/terms")) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var origin = new Uri(page.GetLeftPart(UriPartial.Authority));
        var session = new CookieContainer();
        var links = new HashSet<Uri>();
        string html = null;
        if (!crypt && page.AbsolutePath == "/go.php")
        {
            if (DecodePublishedDestination(page, page.AbsoluteUri) is { } direct && !IsDlProtect(direct)) links.Add(direct);
        }
        else
            (page, html) = await ReadScopedMemberPage(origin, page, session, token, siteName: source.Host);
        if (html != null && !ShareChallenge.IsMatch(html))
        {
            if (crypt && page.AbsolutePath.StartsWith("/gets/", StringComparison.OrdinalIgnoreCase))
            {
                foreach (Match item in AlphaEpisodeAnchors.Matches(html))
                {
                    string href = WebUtility.HtmlDecode(ReadHtmlAttribute(item.Groups["attributes"].Value, "href"));
                    if (!Uri.TryCreate(page, href, out var view) || !IsTakefileOrigin(origin, view) ||
                        !view.AbsolutePath.StartsWith("/views/", StringComparison.OrdinalIgnoreCase) || !DlcryptPath.IsMatch(view.AbsolutePath))
                        continue;
                    (page, html) = await ReadScopedMemberPage(origin, view, session, token, siteName: source.Host);
                    break;
                }
            }

            if (!ShareChallenge.IsMatch(html) && RequestDaddyPassword != null)
                (page, html) = await OpenProtectedLinkForm(origin, page, html, session, crypt ? "pass" : "password", token);

            if (!ShareChallenge.IsMatch(html))
                foreach (Match item in AlphaEpisodeAnchors.Matches(html))
                {
                    string attributes = item.Groups["attributes"].Value;
                    string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
                    string rel = ReadHtmlAttribute(attributes, "rel");
                    string classes = ReadHtmlAttribute(attributes, "class");
                    bool published = crypt ? ReadHtmlAttribute(attributes, "target") == "_blank" :
                        classes.Split(' ').Contains("btn-proceed") || rel.Split(' ').Contains("external") ||
                        href.StartsWith("/go.php?", StringComparison.OrdinalIgnoreCase) || href.StartsWith("go.php?", StringComparison.OrdinalIgnoreCase);
                    if (published && href.Length > 0 && DecodePublishedDestination(page, href) is { } address &&
                        !IsHost(address, Dlcrypt) && !IsDlProtect(address)) links.Add(address);
                }
        }
        if (links.Count == 0 && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsDebridPublicLink(selected) && !IsHost(selected, Dlcrypt) && !IsDlProtect(selected)) links.Add(selected);
        }
        return links.Count == 0 ? null : await DiscoverBundleTargets(links, destination, token);
    }

    private async Task<(Uri Page, string Html)> OpenProtectedLinkForm(Uri origin, Uri page, string html,
        CookieContainer session, string passwordField, CancellationToken token)
    {
        foreach (Match form in TakefileForms.Matches(html))
        {
            string attributes = form.Groups["attributes"].Value;
            if (!ReadHtmlAttribute(attributes, "method").Equals("post", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "action")), out var action) ||
                !IsTakefileOrigin(origin, action)) continue;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            bool requiresPassword = false;
            foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
            {
                string attrs = input.Groups["attributes"].Value;
                string field = ReadHtmlAttribute(attrs, "name");
                if (field == passwordField) requiresPassword = true;
                if (field.Length > 0 && ReadHtmlAttribute(attrs, "type").Equals("hidden", StringComparison.OrdinalIgnoreCase))
                    fields[field] = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"));
            }
            if (!requiresPassword) continue;
            string password = await RequestDaddyPassword(page.Host, token);
            if (string.IsNullOrEmpty(password)) return (page, html);
            fields[passwordField] = password;
            return await ReadScopedMemberPage(origin, action, session, token, fields, page.Host);
        }
        return (page, html);
    }

    private async Task<IReadOnlyList<Package>> DiscoverDancehallArena(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, DancehallArena) || !DancehallPath.IsMatch(source.AbsolutePath) ||
            source.AbsolutePath is "/contact/" or "/about/" or "/privacy-policy/") return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var pending = new Queue<Uri>();
        var visited = new HashSet<Uri>();
        var links = new HashSet<Uri>();
        pending.Enqueue(start);
        while (pending.Count > 0 && visited.Count < 200)
        {
            var next = pending.Dequeue();
            if (!visited.Add(next)) continue;
            var (page, html) = await ReadPublicVideoPost(next, DancehallArena, token);
            if (html == null) continue;
            bool category = page.AbsolutePath.StartsWith("/category/", StringComparison.OrdinalIgnoreCase);
            if (category)
            {
                string basePath = Regex.Replace(page.AbsolutePath, @"/page/[0-9]+/?\z", "", RegexOptions.IgnoreCase).TrimEnd('/');
                string prefix = basePath + "/page/";
                foreach (Match row in AlphaEpisodeAnchors.Matches(html))
                {
                    string attrs = row.Groups["attributes"].Value;
                    if (!ReadHtmlAttribute(attrs, "rel").Split(' ').Contains("next", StringComparer.OrdinalIgnoreCase)) continue;
                    string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href"));
                    if (Uri.TryCreate(page, href, out var more) && IsPostVideoAddress(more, DancehallArena) &&
                        more.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(more.AbsolutePath.Substring(prefix.Length).TrimEnd('/'), out int number) && number > 1)
                        pending.Enqueue(new UriBuilder(more) { Scheme = "https", Port = -1, Query = "", Fragment = "" }.Uri);
                }
            }
            var contents = DancehallArticles.Matches(html).Cast<Match>().Select(item => item.Groups["body"].Value).ToArray();
            if (contents.Length == 0) contents = new[] { html };
            foreach (string content in contents)
            {
                foreach (Match item in AlphaEpisodeAnchors.Matches(content))
                {
                    string attrs = item.Groups["attributes"].Value;
                    string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href"));
                    if (href.Length == 0 || !Uri.TryCreate(page, href, out var address) || !IsDebridPublicLink(address)) continue;
                    if (IsHost(address, DancehallArena))
                    {
                        if (category && DancehallPath.IsMatch(address.AbsolutePath) && !address.AbsolutePath.StartsWith("/category/", StringComparison.OrdinalIgnoreCase))
                            pending.Enqueue(new UriBuilder(address) { Scheme = "https", Port = -1, Query = "", Fragment = "" }.Uri);
                        string embedded = HttpUtility.ParseQueryString(address.Query)["xurl"];
                        if (string.IsNullOrWhiteSpace(embedded)) continue;
                        if (embedded.StartsWith("://", StringComparison.Ordinal)) embedded = "https" + embedded;
                        if (Uri.TryCreate(embedded, UriKind.Absolute, out var target) && IsDebridPublicLink(target) && !IsHost(target, DancehallArena))
                            links.Add(target);
                    }
                    else if (!category && (ReadHtmlAttribute(attrs, "target") == "_blank" ||
                        WebUtility.HtmlDecode(AlphaMarkupTags.Replace(item.Groups["label"].Value, "")).Trim().StartsWith("Download", StringComparison.OrdinalIgnoreCase)))
                        links.Add(address);
                }
                if (!category)
                    foreach (Match item in PostMediaTags.Matches(content))
                        if (item.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase) &&
                            Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(item.Groups["attributes"].Value, "src")), out var embed) &&
                            IsDebridPublicLink(embed) && !IsHost(embed, DancehallArena)) links.Add(embed);
            }
        }
        return links.Count == 0 ? null : await DiscoverBundleTargets(links, destination, token);
    }
}
