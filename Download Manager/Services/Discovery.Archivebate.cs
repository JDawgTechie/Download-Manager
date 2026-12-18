using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static string ArchivebateSite(Uri address) =>
        IsPostVideoAddress(address, "archivebate.com") ? "archivebate.com" :
        IsPostVideoAddress(address, "archivebate.cc") ? "archivebate.cc" : null;

    private async Task<IReadOnlyList<Package>> DiscoverArchivebateListing(Uri source, string destination, CancellationToken token)
    {
        string site = ArchivebateSite(source);
        if (site == null || ArchivebateVideoPath.IsMatch(source.AbsolutePath)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, site, token);
        if (html == null) return null;
        var found = new HashSet<string>(StringComparer.Ordinal);
        var episodes = new List<Package>();
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (!Uri.TryCreate(page, href, out var link) || ArchivebateSite(link) == null ||
                !ArchivebateVideoPath.IsMatch(link.AbsolutePath))
                continue;
            string id = link.Segments.Last().TrimEnd('/');
            if (found.Contains(id)) continue;
            var package = await DiscoverPublicVideoPost(link, destination, token);
            if (package == null) continue;
            found.Add(id);
            episodes.Add(package);
        }
        return episodes.Count == 0 ? null : episodes;
    }
}
