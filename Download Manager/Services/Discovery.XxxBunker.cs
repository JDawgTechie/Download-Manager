using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string XxxBunker = "xxxbunker.com";
    private static readonly Regex XxxBunkerSlug = Route(@"/(?!(?:terms-of-service|contact-us|privacy-policy|search|javascript|tos|flash|footer|display|videolist|categories|newest|toprated|mostviewed|pornstars|forgotpassword|ourfavorites|signup|contactus|community|tags)(?:/|$))[a-z0-9_-]+");
    private static readonly Regex XxxBunkerPlayer = Route(@"/(?:player|embed)/[0-9]+");
    private static readonly Regex XxxBunkerCanonical = new("""<link\b(?<attrs>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex XxxSexZooPage = Route(@"/[a-z0-9-]+/[^/]+");

    private async Task<IReadOnlyList<Package>> DiscoverXxxBunkerRelays(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, XxxBunker) || !XxxBunkerSlug.IsMatch(source.AbsolutePath)) return null;
        var (page, markup) = await ReadPublicVideoPost(JPublicAddress(source), XxxBunker, token);
        if (markup == null || SMediaCandidates(page, markup, false, false).Any()) return null;
        var relays = UVideoFrames(page, markup).Concat(SPageLinks(page, markup))
            .Where(address => IsPublishedFileDelivery(address) && !IsPostVideoAddress(address, XxxBunker) &&
                (VimeoCanonical(address) != null || YoutubeMediaId(address) != null || IsXtremeStream(address) ||
                    SMediaProvider(address) != null || IsXHamsterSource(address) || IsXpornium(address)))
            .Distinct().Take(12);
        var packages = await DiscoverBundleTargets(relays, destination, token);
        return packages.Count == 0 ? null : packages;
    }

    private static Uri XxxBunkerPostFromPlayer(Uri page, string markup)
    {
        if (!XxxBunkerPlayer.IsMatch(page.AbsolutePath)) return null;
        return XxxBunkerCanonical.Matches(markup).Cast<Match>().Select(match => match.Groups["attrs"].Value)
            .Where(attrs => ReadHtmlAttribute(attrs, "rel").Equals("canonical", StringComparison.OrdinalIgnoreCase))
            .Select(attrs => ReadMediaLink(page, ReadHtmlAttribute(attrs, "href")))
            .FirstOrDefault(address => IsPostVideoAddress(address, XxxBunker) && XxxBunkerSlug.IsMatch(address.AbsolutePath));
    }
}
