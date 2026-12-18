using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string BurningSeriesShortHosts =
        @"(?:www\.)?(?:bs\.to|burningseries\.(?:ac|co|sx|vc|cx|nz|se|tw)|burning-series\.(?:io|fun)|bs\.cine\.to|bs-to\.fun)";
    private static readonly Regex BurningSeriesHosts = new(
        @"\A" + BurningSeriesShortHosts + @"\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BurningSeriesPath = new(
        @"\A/serie/[a-zA-Z0-9_-]+(?:/[0-9]+(?:/[a-zA-Z0-9_-]+(?:/[a-zA-Z]{2,8}/[a-zA-Z0-9_-]+)?)?)?/?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex BurningSeriesRelay = new(@"\A/out/[0-9]+/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex ByteWidget = new(@"/widgets/button\.php\?(?<hash>[a-zA-Z0-9_/%+\-=]+)", RegexOptions.CultureInvariant);
    private static readonly Regex ByteCategory = new(@"/category/[a-zA-Z0-9/_-]+-[0-9]+\.html\z", RegexOptions.CultureInvariant);
    private const string CamShowDownload = "camshowdownload.com";
    private const string CamShowRelayPattern = @"/(?:dl|download)/[^/?#]+(?:/[^/?#]+)*";
    private static readonly Regex CamShowListingPath = new(
        @"\A/(?:[^/]+/)?video/[^/]+(?:/[^/]+)*/?\z|\A/[\w-]+/[\w-]+/model/[\w-]+/[\w-]+/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsBurningSeries(Uri source) =>
        source is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(source) && BurningSeriesHosts.IsMatch(source.Host);

    private static bool IsByteArticle(Uri source) => IsPostVideoAddress(source, "byte.to") &&
        (ByteCategory.IsMatch(source.AbsolutePath) ||
            source.AbsolutePath == "/" && long.TryParse(HttpUtility.ParseQueryString(source.Query)["id"], out long id) && id > 0);

    private async Task<IReadOnlyList<Package>> DiscoverPublishedRelays(Uri source, string destination, CancellationToken token)
    {
        bool burningSeries = IsBurningSeries(source) && BurningSeriesPath.IsMatch(source.AbsolutePath);
        bool camShow = IsPostVideoAddress(source, CamShowDownload) && CamShowListingPath.IsMatch(source.AbsolutePath);
        if (!burningSeries && !camShow && !IsByteArticle(source)) return null;
        string listingDomain = camShow ? CamShowDownload : "byte.to";
        var original = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        string scope = original.AbsolutePath.TrimEnd('/');
        var pages = new Queue<Uri>();
        var seen = new HashSet<Uri>();
        var relays = new HashSet<Uri>();
        pages.Enqueue(original);
        while (pages.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var address = pages.Dequeue();
            if (!seen.Add(address)) continue;
            using var response = await GetFollowing(address, token, (_, target) =>
            {
                if (target.Scheme != "https" || !(burningSeries ? IsBurningSeries(target) : IsPostVideoAddress(target, listingDomain)))
                    throw new InvalidDataException("The listing redirected outside its publishing site.");
            });
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") continue;
            var page = response.RequestMessage.RequestUri;
            string html = await ReadText(response.Content, token);
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                string value = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
                if (!Uri.TryCreate(page, value, out var link) || link.Scheme != "https" || !IsDebridPublicLink(link)) continue;
                link = new UriBuilder(link) { Fragment = "" }.Uri;
                if (burningSeries && IsBurningSeries(link))
                {
                    if (BurningSeriesRelay.IsMatch(link.AbsolutePath)) relays.Add(link);
                    else if (BurningSeriesPath.IsMatch(link.AbsolutePath) && link.AbsolutePath.StartsWith(scope + "/", StringComparison.Ordinal))
                        pages.Enqueue(new UriBuilder(link) { Query = "", Fragment = "" }.Uri);
                }
                else if (!burningSeries && IsPostVideoAddress(link, listingDomain) && GetShortLinkRule(link) != null)
                    relays.Add(link);
            }
            if (!burningSeries && !camShow)
                foreach (Match widget in ByteWidget.Matches(html))
                    relays.Add(new Uri(page, "/go.php?hash=" + widget.Groups["hash"].Value));
        }

        var packages = new List<Package>();
        var targets = new HashSet<Uri>();
        Uri browserRelay = null;
        foreach (var relay in relays)
        {
            try
            {
                var target = await ResolveShortLinks(relay, token);
                if (target == relay || IsBrowserLink(target))
                {
                    browserRelay ??= target;
                    continue;
                }
                if (!IsDebridPublicLink(target) || !targets.Add(target)) continue;
                packages.AddRange(await DiscoverPackagesCore(target, destination, null, null, token, expandModSources: false));
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or TimeoutException or InvalidDataException) { }
        }
        if (packages.Count == 0 && RequestBrowserLink != null && (browserRelay != null || camShow))
        {
            var (selected, account) = browserRelay == null ? await RequestBrowserLink(original, token) :
                await ReadBrowserLinks(browserRelay, null, token);
            token.ThrowIfCancellationRequested();
            if (IsDebridPublicLink(selected) && selected != original && selected != browserRelay)
                return await DiscoverPackagesCore(selected, destination, account, account?.ArchiveOptions, token, expandModSources: false);
        }
        return packages.Count > 0 ? packages : null;
    }
}
