using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Identifier = @"/[A-Za-z0-9]+";
    private sealed record ShortLinkRule(string Hosts, string Path, bool UseHttps = false, string PreviewLink = null,
        bool BrowserOnPage = false, bool ReadPublishedRedirect = false);

    private static readonly ShortLinkRule MightyShortRule = new("", Identifier, UseHttps: true, BrowserOnPage: true);

    private static readonly ShortLinkRule[] ShortLinkRules =
    {
        new(@"(?:www\.)?(?:short\.am|srt\.am)", @"/(?!images|include|login|templates|js|assets|join|manage)[A-Za-z0-9]+",
            UseHttps: true, BrowserOnPage: true, ReadPublishedRedirect: true),
        new(@"(?:www\.)?(?:short\.es|shortpay\.org|short-jambo\.ink|university\.jargonbuzz\.online|fawzy\.xyz|crizyman\.online)",
            Identifier, UseHttps: true, BrowserOnPage: true, ReadPublishedRedirect: true),
        new(@"(?:(?:www|go)\.)?(?:shortxlinks\.(?:com|in)|arlinks\.in)", @"/(?!register|contact)[a-zA-Z0-9]+",
            UseHttps: true, BrowserOnPage: true, ReadPublishedRedirect: true),
        new(@"(?:www\.)?(?:enagato\.com|shotzon\.com)", @"/(?:full/\?api=[a-f0-9]+&url=[a-zA-Z0-9_/%+=-]+|[A-Za-z0-9]{2,})",
            UseHttps: true, BrowserOnPage: true, ReadPublishedRedirect: true),
        new(@"(?:www\.|en\.)?(?:shrinkme\.(?:click|io|info|site|us|dev)|shrinke\.(?:me|us))", Identifier,
            UseHttps: true, BrowserOnPage: true, ReadPublishedRedirect: true),
        new(@"(?:[a-z0-9-]+\.)?(?:shrink-service\.it|adshnk\.com|dshnk\.com|ashnk\.com)", @"/(?:(?:btn|s)/)?[A-Za-z0-9]{2,}",
            UseHttps: true, BrowserOnPage: true, ReadPublishedRedirect: true),
        new(@"(?:www\.)?(?:shrtfly\.(?:com|vip)|shrtvip\.com|stfly\.(?:io|me|cc|xyz)|smwebs\.xyz|stly\.link)", Identifier,
            UseHttps: true, BrowserOnPage: true, ReadPublishedRedirect: true),
        new(@"(?:(?:www|preview)\.)?tinyurl\.com", Identifier + @"(?:/[^/]+)*", UseHttps: true, ReadPublishedRedirect: true),
        new(@"(?:www\.)?tiny\.cc", Identifier, UseHttps: true, ReadPublishedRedirect: true),
        new(@"(?:www\.)?(?:tr\.link|ay\.link|aylink\.co)", @"/(?!dmca|skype|webroot)[A-Za-z0-9]+",
            UseHttps: true, BrowserOnPage: true, ReadPublishedRedirect: true),
        new(@"(?:[\w.]+\.)?goo\.gl", @"(?:/photos)?" + Identifier, UseHttps: true),
        new(@"(?:[\w.]+\.)?share\.google", Identifier, UseHttps: true),
        new(@"(?:www\.)?google\.com", @"/share\.google\?q=[A-Za-z0-9]+(?:&.*)?", UseHttps: true),
        new(@"(?:www\.)?snd\.sc|on\.soundcloud\.com|soundcloud\.app\.goo\.gl", @"/[A-Za-z0-9_-]+",
            UseHttps: true, ReadPublishedRedirect: true),
        new(@"(?:www\.)?spon\.de", Identifier, UseHttps: true, ReadPublishedRedirect: true),
        new(@"(?:www\.)?tmblr\.co", Identifier, UseHttps: true),
        new(@"(?:www\.)?on\.fb\.me", Identifier + @"\+?", UseHttps: true),
        new(@"(?:www\.)?fb\.watch", @"/[A-Za-z0-9_-]+", UseHttps: true),
        new(@"b23\.tv", Identifier, UseHttps: true),
        new(@"(?:www\.)?t\.co", Identifier, UseHttps: true, PreviewLink: @"http-equiv=""refresh""\s+content=""\d+;\s*URL=(https?[^<>""]*?)(?:#_=_)?"""),
        new(@"(?:www\.)?xgf\.nu", Identifier, UseHttps: true),
        new(@"(?:www\.)?(?:hif\.to|hil\.to|hitf\.to|hitf\.cc|htfl\.net|trbbt\.net|turb\.pw|tbit\.to)", @"/[^/]+(?:/.+)?",
            UseHttps: true, ReadPublishedRedirect: true),
        new(@"(?:www\.)?hypem\.com", @"/go/[a-z0-9]+/[a-z0-9]+", UseHttps: true, ReadPublishedRedirect: true),
        new(@"pin\.it", Identifier),
        new(@"api\.pinterest\.com", @"/url_shortener" + Identifier + "/redirect"),
        new(@"(?:www\.)?fav\.me", Identifier),
        new(@"\w+\.ard\.de", @"/\w+", UseHttps: true),
        new(@"kurz\.zdf\.de", @"/\w+", UseHttps: true),
        new(@"(?:go\.zovo\.ink|zovo2\.top)", @"/[a-zA-Z0-9]{5,}", UseHttps: true, BrowserOnPage: true, ReadPublishedRedirect: true),
        new(@"(?:www\.)?maithinkx\.de", @"/\w+", UseHttps: true),
        new(@"go\.microsoft\.com", @"/fwlink/?\?linkid=\d+(?:&.*)?", UseHttps: true, ReadPublishedRedirect: true),
        new(@"(?:www\.)?is\.gd", Identifier, UseHttps: true,
            PreviewLink: @"the destination shown:\s*-\s*<br\s*/?>\s*<a\s+href=""(https?[^<>""]+)"""),
        new(@"(?:www\.)?(?:mylink\.vc|mylink\.li|mylink\.how|mylink\.cx|myl\.li)", @"/(?=[a-zA-Z0-9]*(?-i:[A-Z]))[a-zA-Z0-9]+",
            UseHttps: true, BrowserOnPage: true),
        new(@"(?:www\.)?(?:ally\.sh|al\.ly|dausel\.co)",
            @"/(?!(?:login|register|signup|support|contact|faq|terms|privacy|dashboard|api)\z)[A-Za-z0-9]{1,160}",
            UseHttps: true, BrowserOnPage: true),
        new(@"(?:www\.)?(?:psa\.)?btcut\.io", Identifier, UseHttps: true, BrowserOnPage: true),
        new(@"(?:www\.)?byte\.to", @"/go\.php\?hash=[A-Za-z0-9/%+_=-]+", UseHttps: true, BrowserOnPage: true),
        new(BurningSeriesShortHosts, @"/out/[0-9]+", UseHttps: true, BrowserOnPage: true),
        new(@"(?:www\.)?camshowdownload\.com", CamShowRelayPattern, UseHttps: true, BrowserOnPage: true),
        new(@"(?:www\.)?(?:linkjust\.com|tei\.ai|loan2host\.com|tii\.ai|tii\.la|tpi\.li|wishes2\.com|ckk\.ai)", Identifier,
            UseHttps: true, BrowserOnPage: true),
        new(@"(?:www\.)?mdh\.to", @"/link/[0-9]+/[0-9]+", UseHttps: true, BrowserOnPage: true),
        new(@"(?:www\.)?ez4short\.com", Identifier, UseHttps: true, BrowserOnPage: true),
        new(@"(?:www\.)?(?:fc\.lc|fcc\.lc|short\.fc-lc\.com|short\.articlix\.com|fc-lc\.com|fc-lc\.xyz)",
            @"/[a-zA-Z0-9]{2,160}", UseHttps: true, BrowserOnPage: true),
        new(@"(?:www\.)?clicka\.cc", @"/[^/].*", UseHttps: true, BrowserOnPage: true),
        new(@"(?:www\.)?(?:clicksfly\.com|clkfly\.pw|clk\.asia|enit\.in)", @"/(?:entrar/[a-zA-Z0-9-]+|(?!full\z)[a-zA-Z0-9]{2,})",
            UseHttps: true, BrowserOnPage: true),
        new(@"(?:www\.)?(?:clictune\.com|mylinks\.xyz|dlink4\.com|dlink8\.com)", Identifier, UseHttps: true, BrowserOnPage: true),
        new(@"(?:www\.)?(?:bc\.vc|bcvc\.live|bcvc\.ink|bcvc\.xyz|bcvc2\.com|bcvcgo\.xyz|bvmbcvc\.com)",
            BcVcPath, UseHttps: true, BrowserOnPage: true),
        new(@"(?:www\.)?(?:crop\.dog|sendurl\.me|lc\.cx|a-s\.re|lan\.wtf|cutl\.in|hbaz\.co|8trx\.com|eepurl\.com|youtubz\.link|securely\.link|upx\.nz|engt\.co|ligman\.me|cur\.bz|pip\.bz|ovh\.to|po\.st|alturl\.com|rapidsky\.net|yhoo\.it|smarturl\.it|sharingdb\.com|ift\.tt|urlm\.in|tinyw\.in|ow\.ly|maticulo\.us|trib\.al|ab\.co|budurl\.com|tiny\.pl|linkth\.at|moourl\.com|ri\.ms|gelen\.org|pettyurl\.com|f5y\.info|starturl\.com|u\.to|up\.ht|dai\.ly|db\.tt|artofx\.org|bit\.ly|sth\.gdn|cutt\.ly|gg\.gg|cutt\.us|link-hs\.com|rb\.gy|youtu\.be)", @"/[a-z0-9_-]+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?xfile\.link", @"/links/download/[a-f0-9]+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?mydealz\.de", @"/visit/threaddesc/[0-9]+/[0-9]+", ReadPublishedRedirect: true),
        new(@"(?:[\w]+\.)?yourserie\.com", @"/l/\w+", ReadPublishedRedirect: true),
        new(@"(?:[\w]+\.)?linx\.cloud", @"/download/[a-z0-9]+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?ixxx\.com", @"/out/\?l=[^#]+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?4shared\.com", @"/s/f[a-z0-9]+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?hungryleech\.com", @"/redir/[a-z0-9]+(?:/[\w-]+)?", ReadPublishedRedirect: true),
        new(@"soo\.gd", @"/[^/].*", ReadPublishedRedirect: true),
        new(@"(?:[\w]+\.)?afl\.to", @"/[a-z0-9]{7}", ReadPublishedRedirect: true),
        new(@"noref\.co", @"/\?id=[0-9]+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?(?:somosmovies\.com|smv\.tv)", @"/link/[a-z0-9=]+", ReadPublishedRedirect: true),
        new(@"feedproxy\.google\.com", @"/~r/.+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?share-films\.net", @"/redirect\.php\?url=[a-z0-9]+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?fburls\.com", @"/[0-9]+-[a-z0-9]+", ReadPublishedRedirect: true),
        new(@"go\.madmimi\.com", @"/redirects/[a-z0-9]+\?pa=[0-9]+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?cutmy\.name", @"/(?:u/[a-f0-9]{6,8}|[a-z0-9]+)", ReadPublishedRedirect: true),
        new(@"(?:www\.)?baidu\.com", @"/link\?url=[a-z0-9_-]+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?clck\.ru", @"/(?:d/)?[a-z0-9_-]+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?(?:redirects\.ca|clickthru\.ca|atu\.ca|easyurl\.net)", @"(?:/[a-z0-9]+)?", ReadPublishedRedirect: true),
        new(@"(?:www\.)?(?:smarturl\.eu|wapurl\.co\.uk|short\.redirect\.am)", @"/\?[a-z0-9_]+", ReadPublishedRedirect: true),
        new(@"[\w.-]+\.decenturl\.com", @"/[a-z0-9.-]+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?2li\.ru", @"//[a-z0-9]+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?t\.ymlp[0-9]+\.com", @"/[a-z0-9]+/click\.php", ReadPublishedRedirect: true),
        new(@"(?:www\.)?lowlifeinc\.us2\.list-manage\.com", @"/track/click\?[^#]+", ReadPublishedRedirect: true),
        new(@"chilp\.it", @"/\??\w{6}", ReadPublishedRedirect: true),
        new(@"(?:www\.)?prfrtv\.co", @"/links/[a-z0-9]+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?fvs\.io", @"/redirector\?[^#]+", ReadPublishedRedirect: true),
        new(@"video\.nudevista\.com", @"/video/.+", ReadPublishedRedirect: true),
        new(@"tbnvid\.com", @"/v/[a-z0-9]+", ReadPublishedRedirect: true),
        new(@"baffleswerv\.cc", @"/\?bs=.+", ReadPublishedRedirect: true),
        new(@"(?:www\.)?bneo\.info", @"/file-id=[0-9]+", ReadPublishedRedirect: true),
    };

    private static readonly Regex FramedRedirect = new("""<iframe\b(?<attrs>[^>]+)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LiteralRedirect = new("""\bwindow\.location\.href\s*=\s*["'](?<url>https?://[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static Uri ReadPublishedShortLink(Uri source, string html)
    {
        if (ShareChallenge.IsMatch(html)) return null;
        foreach (Match match in RefreshMeta.Matches(html))
        {
            string attrs = match.Groups["attributes"].Value;
            if (!ReadHtmlAttribute(attrs, "http-equiv").Equals("refresh", StringComparison.OrdinalIgnoreCase)) continue;
            string value = RefreshDestination.Match(WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "content"))).Groups["value"].Value;
            if (Uri.TryCreate(source, value.Trim('\'', '"'), out var address) && IsDebridPublicLink(address)) return address;
        }
        foreach (Match match in FramedRedirect.Matches(html))
        {
            string attrs = match.Groups["attrs"].Value;
            if (ReadHtmlAttribute(attrs, "frameborder") == "0" &&
                Uri.TryCreate(source, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "src")), out var address) &&
                IsDebridPublicLink(address)) return address;
        }
        string script = LiteralRedirect.Match(html).Groups["url"].Value;
        return Uri.TryCreate(WebUtility.HtmlDecode(script), UriKind.Absolute, out var target) && IsDebridPublicLink(target) ? target : null;
    }

    private static ShortLinkRule GetShortLinkRule(Uri url)
    {
        if (!IsWeb(url) || IsHost(url, "t.co") && !IsDebridPublicLink(url)) return null;
        if (IsMightyShortLink(url)) return MightyShortRule;
        return ShortLinkRules.FirstOrDefault(rule =>
            (!rule.BrowserOnPage && !rule.ReadPublishedRedirect || url.IsDefaultPort && url.UserInfo.Length == 0) &&
            Regex.IsMatch(url.Host, @"\A(?:" + rule.Hosts + @")\z", RegexOptions.CultureInvariant) &&
            Regex.IsMatch(rule.Path.Contains(@"\?") || url.Host == "chilp.it" ? url.PathAndQuery : url.AbsolutePath.TrimEnd('/'),
                @"\A(?:" + rule.Path + @")\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }

    private async Task<DownloadFile> ResolveQueuedShortFile(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia || !IsPublishedFileDelivery(saved.Url) ||
            source == null || GetShortLinkRule(source) == null && ReadUiiEncodedDestination(source) == null) return null;
        var target = await ResolveShortLinks(source, token);
        if (target == null || target != saved.Url || GetShortLinkRule(target) != null) return null;
        var package = await DiscoverHttpAttachment(source, target, destination, token,
            candidate => candidate.Host == target.Host && candidate.AbsolutePath == target.AbsolutePath && candidate.Query == target.Query,
            getOnUnsupportedHead: true, allowInline: true);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RelativeFolder = saved.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<Uri> ResolveShortLinks(Uri url, CancellationToken token)
    {
        if (InvidiousVideo(url) is { } invidious) return invidious;
        if (ReadUiiEncodedDestination(url) is { } encoded) url = encoded;
        if ((IsPostVideoAddress(url, "hooktube.com") || IsPostVideoAddress(url, "cinemaphile.com")) &&
            url.AbsolutePath.Equals("/watch", StringComparison.OrdinalIgnoreCase))
        {
            string video = System.Web.HttpUtility.ParseQueryString(url.Query)["v"];
            if (Regex.IsMatch(video ?? "", @"\A[a-zA-Z0-9_-]{1,64}\z"))
                return new Uri("https://www.youtube.com/watch?v=" + video);
        }
        var visited = new HashSet<Uri>();
        while (GetShortLinkRule(url) is { } rule)
        {
            var address = new UriBuilder(url) { Fragment = "" };
            if (url.Host == "preview.tinyurl.com") address.Host = "tinyurl.com";
            if (rule.UseHttps && url.Scheme == Uri.UriSchemeHttp)
            {
                address.Scheme = Uri.UriSchemeHttps;
                if (url.IsDefaultPort) address.Port = -1;
            }
            if (visited.Count >= 12 || !visited.Add(address.Uri))
                throw new InvalidDataException("The shortened link redirected too many times.");
            url = await ReadShortLink(address.Uri, rule, token);
            url = ReadUiiEncodedDestination(url) ?? url;
            if ((rule.BrowserOnPage || rule.ReadPublishedRedirect) && url == address.Uri) break;
        }
        return url;
    }

    private async Task<Uri> ReadShortLink(Uri url, ShortLinkRule rule, CancellationToken token)
    {
        if (IsHost(url, "tiny.cc") && Regex.IsMatch(url.AbsolutePath.Trim('/'),
            @"\A(?:url|example|help|tools|qrcodes|api|contact|terms|domains|app)\z"))
            throw new FileNotFoundException("The Tiny.cc link was not found.");

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await SendForHeaders(request, token);
        int status = (int)response.StatusCode;
        Uri target = status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location != null
            ? new Uri(url, response.Headers.Location)
            : null;
        if (rule.BrowserOnPage)
        {
            if (target != null && url.Host is ("go.zovo.ink" or "zovo2.top") && IsHost(target, "recaptcha.cloud")) return url;
            if (target == null && rule.ReadPublishedRedirect && response.IsSuccessStatusCode &&
                response.Content?.Headers.ContentType?.MediaType == "text/html")
            {
                string html = await ReadText(response.Content, token);
                target = ReadPublishedShortLink(url, html);
                if (target == null && IsTrLink(url)) target = await ReadTrLinkTarget(url, html, response, token);
            }
            if (target != null && !IsDebridPublicLink(target))
                throw new InvalidDataException("The shortened link pointed to an unsupported address.");
            if (target == null && response.Content?.Headers.ContentType?.MediaType == "text/html" &&
                (response.IsSuccessStatusCode || status == 403))
                return url;
        }

        if (status != 404 && !(url.Host.EndsWith("t.co", StringComparison.Ordinal) && status == 403))
        {
            if (target != null && IsHost(url, "fb.watch") && IsHost(target, "fb.watch"))
                throw new FileNotFoundException("The shortened link was not found.");

            if (rule.PreviewLink != null && (target == null || IsHost(url, "is.gd") && IsHost(target, "is.gd")))
            {
                string html = await ReadText(response.Content, token);
                var match = Regex.Match(html, rule.PreviewLink, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                target = Uri.TryCreate(WebUtility.HtmlDecode(match.Groups[1].Value), UriKind.Absolute, out Uri preview)
                    ? preview : null;
            }

            if (rule.ReadPublishedRedirect)
            {
                if (target == null && response.IsSuccessStatusCode && response.Content?.Headers.ContentType?.MediaType == "text/html")
                    target = ReadPublishedShortLink(url, await ReadText(response.Content, token));
                if (target == null && response.IsSuccessStatusCode) return url;
                if (target != null && !IsDebridPublicLink(target)) throw new InvalidDataException("The shortened link pointed to an invalid address.");
            }
            if (target != null && IsHost(url, "t.co") && !IsDebridPublicLink(target))
                throw new InvalidDataException("The shortened link pointed to an unsupported address.");
            if (target != null && IsWeb(target)) return target;
            if (status >= 400) response.EnsureSuccessStatusCode();
        }

        if (IsHost(url, "tiny.cc") && status != 404)
        {
            string html = await ReadText(response.Content, token);
            if (!Regex.IsMatch(html, @"we weren't able to locate that URL|>\s*Please double check your link", RegexOptions.IgnoreCase))
                throw new InvalidDataException("Tiny.cc did not provide a redirect.");
        }
        throw new FileNotFoundException("The shortened link was not found.");
    }
}
