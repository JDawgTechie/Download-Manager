using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Zpaste = "zpaste.net";
    private const string Zophar = "zophar.net";
    private static readonly Regex ZpastePage = Route(@"/p/[a-z0-9]+");
    private static readonly Regex ZpasteLinks = new(
        """<div\b[^>]*\bid=["']zPaste-links["'][^>]*>(?<links>.*?)</div>""", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex ZpasteTextUrl = new("""https?://[^\s"'<>]+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ZopharFile = Route(@"/download_file/[0-9]+");
    private static readonly Regex ZopharListing = Route(@"/(?:[^/]+/){1,2}[^/]+\.html");

    private static bool IsZopharAsset(Uri address) =>
        IsPostVideoAddress(address, Zophar) && address.Scheme == "https";

    private async Task<IReadOnlyList<Package>> DiscoverZophar(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Zophar)) return null;
        if (ZopharFile.IsMatch(source.AbsolutePath))
        {
            var attachment = await DiscoverHttpAttachment(source, JPublicAddress(source), destination, token, IsZopharAsset,
                getOnUnsupportedHead: true, allowInline: true);
            return attachment == null ? null : new[] { attachment };
        }
        if (!expand || !ZopharListing.IsMatch(source.AbsolutePath)) return null;
        var (page, markup) = await ReadPublicVideoPost(JPublicAddress(source), Zophar, token);
        if (markup == null) return null;
        var links = SPageLinks(page, markup).Where(link => IsPostVideoAddress(link, Zophar) && ZopharFile.IsMatch(link.AbsolutePath))
            .Select(JPublicAddress).Distinct().Take(200);
        var packages = new List<Package>();
        foreach (var link in links)
        {
            var item = await DiscoverHttpAttachment(page, link, destination, token, IsZopharAsset,
                getOnUnsupportedHead: true, allowInline: true);
            if (item != null) packages.Add(item);
        }
        return packages.Count == 0 ? null : packages;
    }

    private async Task<IReadOnlyList<Package>> DiscoverZpaste(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Zpaste) || !ZpastePage.IsMatch(source.AbsolutePath)) return null;
        var (page, markup) = await ReadPublicVideoPost(JPublicAddress(source), Zpaste, token);
        if (markup == null) return null;
        var region = ZpasteLinks.Match(markup);
        string content = region.Success ? region.Groups["links"].Value : markup;
        var links = SPageLinks(page, content)
            .Concat(ZpasteTextUrl.Matches(content).Cast<Match>().Select(link => ReadMediaLink(page, link.Value)))
            .Where(link => IsDebridPublicLink(link) && !IsPostVideoAddress(link, Zpaste)).Distinct().Take(500);
        return await DiscoverBundleTargets(links, destination, token);
    }
}
