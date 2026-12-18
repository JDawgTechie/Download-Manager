using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex XVideoCollection = Route(
        @"/(?<root>(?:profiles|(?:pornstar-|amateur-|model-)?(?:channels|models|pornstars))/[a-z0-9_-]+|favorite/[0-9]+/[a-z0-9_-]+|account/favorites/[0-9]+)(?:/(?:videos|uploads|[0-9]+)){0,2}");
    private static readonly string[] XVideoNextClasses = { "next-page", "pagination-next" };

    private static bool IsXVideoCollection(Uri source) => XVideoSite(source) == XVideos && XVideoCollection.IsMatch(source.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverXVideoCollection(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsXVideoCollection(source) || account != null && account is not { Enabled: true, Provider: XVideos }) return null;
        string collection = XVideoCollection.Match(source.AbsolutePath).Groups["root"].Value;
        bool privateList = collection.StartsWith("account/", StringComparison.OrdinalIgnoreCase);
        var origin = new Uri("https://www.xvideos.com/");
        var cookie = account == null || !IsPostVideoAddress(source, XVideos) ? null : await OpenXVideoAccount(account, token);
        if (privateList && cookie == null) throw new System.IO.IOException("Select a saved XVideos account to open this collection.");
        var visited = new HashSet<Uri>();
        var seenVideos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var packages = new List<Package>();
        string domain = XVideosDomains.First(item => IsPostVideoAddress(source, item));
        Uri first = cookie == null ? JPublicAddress(source) : new Uri(origin, source.PathAndQuery);
        for (Uri address = first; address != null && visited.Count < 80 && seenVideos.Count < 1200 && visited.Add(address);)
        {
            Uri page;
            string html;
            if (cookie == null) (page, html) = await ReadPublicVideoPost(address, domain, token);
            else (page, html) = await ReadScopedMemberPage(origin, address, cookie, token, siteName: XVideos);
            if (html == null || !IsXVideoCollection(page) || ShareChallenge.IsMatch(html)) break;
            address = null;
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = anchor.Groups["attributes"].Value;
                var link = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                if (!IsPublishedFileDelivery(link) || XVideoSite(link) != XVideos) continue;
                if (IsXVideoPage(link, XVideos))
                {
                    var candidate = new UriBuilder(link) { Query = "", Fragment = "" }.Uri;
                    if (!seenVideos.Add(candidate.AbsolutePath)) continue;
                    var package = await DiscoverXVideo(candidate, destination, cookie == null ? null : account, token, cookie);
                    if (package != null) packages.Add(package);
                    if (seenVideos.Count >= 1200) break;
                }
                else if (link.Host == page.Host && IsXVideoCollection(link) &&
                    string.Equals(collection, XVideoCollection.Match(link.AbsolutePath).Groups["root"].Value, StringComparison.OrdinalIgnoreCase) &&
                    (ReadHtmlAttribute(attrs, "rel").Equals("next", StringComparison.OrdinalIgnoreCase) ||
                        ReadHtmlAttribute(attrs, "class").Split(' ').Intersect(XVideoNextClasses).Any()))
                    address = link;
            }
        }
        return packages.Count == 0 ? null : packages;
    }
}
