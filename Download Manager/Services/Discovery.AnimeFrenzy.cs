using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex FrenzySeriesPath = new(
        @"\A/(?:anime|cartoon)/(?<slug>[a-z0-9_-]{1,180})/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FrenzyCatalogPath = new(
        @"\A/(?:anime|cartoon|watch|stream)/[a-z0-9_-]{1,180}-(?<id>[0-9]{1,18})/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FrenzyEpisodeFeed = new(
        """\bdata-episodes-url\s*=\s*["'](?<url>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FrenzyEpisodeId = new(@"\A[0-9]{1,18}\z", RegexOptions.CultureInvariant);

    private static string FrenzySite(Uri address) =>
        FrenzyDomains.FirstOrDefault(domain => IsPostVideoAddress(address, domain));

    private async Task<IReadOnlyList<Package>> DiscoverFrenzyListing(Uri source, string destination, CancellationToken token)
    {
        string domain = FrenzySite(source);
        if (domain == null || FrenzyEpisodeNumber(source) != null) return null;
        var listing = FrenzySeriesPath.Match(source.AbsolutePath);
        var catalog = FrenzyCatalogPath.Match(source.AbsolutePath);
        if (!listing.Success && !catalog.Success) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, domain, token);
        if (html == null) return null;
        string slug = listing.Groups["slug"].Value;
        var episodePath = new Regex(@"\A/(?:anime|cartoon|watch|stream)/" + Regex.Escape(slug) + @"-(?:episode-)?(?<number>[0-9]+)/?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        string id = catalog.Groups["id"].Value;
        var links = new Dictionary<string, Uri>(StringComparer.Ordinal);
        var episodes = new List<Package>();
        void ReadLinks(string markup)
        {
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(markup))
            {
                var link = PublicPostMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"), domain);
                if (link == null || link == page) continue;
                var reference = FrenzyCatalogPath.Match(link.AbsolutePath);
                string number = catalog.Success && reference.Success && reference.Groups["id"].Value == id
                    ? FrenzyEpisodeNumber(link) : null;
                if (number == null && listing.Success && !catalog.Success)
                {
                    var legacy = episodePath.Match(link.AbsolutePath);
                    if (legacy.Success) number = legacy.Groups["number"].Value;
                }
                if (number != null && !links.ContainsKey(number.TrimStart('0'))) links.Add(number.TrimStart('0'), link);
            }
        }
        ReadLinks(html);
        if (catalog.Success &&
            PublicPostMediaLink(page, FrenzyEpisodeFeed.Match(html).Groups["url"].Value, domain) is { } feed &&
            IsTakefileOrigin(page, feed) && feed.AbsolutePath == "/ajax/v2/episode/list/" + id)
        {
            using var response = await GetFollowing(feed, token, (request, next) =>
            {
                if (!IsTakefileOrigin(page, next) || next.AbsolutePath != feed.AbsolutePath)
                    throw new InvalidDataException("AnimeFrenzy redirected outside the selected episode list.");
                request.Headers.Referrer = page;
                request.Headers.Accept.ParseAdd("application/json");
            });
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                try
                {
                    var result = Parse(await ReadText(response.Content, token));
                    if (SavedHttpFlag(result, "status") && Get(result, "html") is { } markup) ReadLinks(markup);
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
        }
        foreach (var link in links.Values.Take(500))
        {
            var episode = await DiscoverPublicVideoPost(link, destination, token);
            if (episode != null) episodes.Add(episode);
        }
        return episodes.Count == 0 ? null : episodes;
    }

    private static string FrenzyEpisodeNumber(Uri address)
    {
        string value = HttpUtility.ParseQueryString(address.Query)["ep"];
        return value != null && FrenzyEpisodeId.IsMatch(value) ? value : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverFrenzyBrowserDestination(Uri source, string destination, CancellationToken token)
    {
        if (RequestBrowserLink == null || FrenzySite(source) == null ||
            !FrenzyWatchPath.IsMatch(source.AbsolutePath) && !FrenzySeriesPath.IsMatch(source.AbsolutePath)) return null;
        var (address, account) = await RequestBrowserLink(source, token);
        token.ThrowIfCancellationRequested();
        if (!IsDebridPublicLink(address)) throw new IOException("The AnimeFrenzy browser step did not return a download link.");
        if (FrenzySite(address) != null && (address == source ||
            FrenzyEpisodeNumber(address) == null && FrenzyWatchPath.IsMatch(address.AbsolutePath)))
            throw new InvalidDataException("Select the download destination from the episode page.");
        return await DiscoverPackagesCore(address, destination, account, account?.ArchiveOptions, token, expandModSources: false);
    }
}
