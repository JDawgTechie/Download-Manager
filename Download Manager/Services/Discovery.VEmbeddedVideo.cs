using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] VidsrcDomains =
        { "vidsrc.sh", "vidsrc.net", "vidsrcme.ru", "vidsrcme.su", "vsrc.su", "vidsrc-embed.ru", "vidsrc-embed.su", "vsdash.net" };
    private static readonly string[] VietVideoDomains =
        { "viet69.be", "viet69.mu", "viet69.moi", "viet69.gg", "viet69.in", "viet69.net", "viet69.co", "viet69.love",
          "viet69.page", "viet69.vc", "viet69.tube", "viet69.zip", "viet69.ec" };
    private static readonly Regex VidsrcTitle = Route(@"/embed/(?:movie|tv)(?:/(?:tt)?[0-9]+(?:/[0-9]+-[0-9]+)?)?");
    private static readonly Regex VidsrcId = new(@"\A(?:tt)?[0-9]{1,15}\z", RegexOptions.CultureInvariant);
    private static readonly Regex VietVideoPage = Route(@"/(?!bai-viet\b|bdsm\b|camera\b|check-hang\b|lienhe\b|may-bay-ba-gia\b|my-videos\b|sex-viet\b|sinh-vien\b|teen\b|thu-dam\b|upload\b|wp-)[a-zA-Z0-9-]+");

    private static string VEmbeddedVideoProvider(Uri source)
    {
        if (source is not { IsAbsoluteUri: true }) return null;
        if (VidsrcTitle.IsMatch(source.AbsolutePath))
        {
            string host = VidsrcDomains.FirstOrDefault(domain => IsPostVideoAddress(source, domain));
            if (host != null)
            {
                var query = HttpUtility.ParseQueryString(source.Query);
                if (source.Segments.Length >= 4 || VidsrcId.IsMatch(query["imdb"] ?? query["tmdb"] ?? "")) return host;
            }
        }
        return VietVideoPage.IsMatch(source.AbsolutePath)
            ? VietVideoDomains.FirstOrDefault(domain => IsPostVideoAddress(source, domain)) : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverVEmbeddedVideos(Uri source, string destination, CancellationToken token)
    {
        string provider = VEmbeddedVideoProvider(source);
        if (provider == null) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), provider, token);
        if (html == null || ShareChallenge.IsMatch(html)) return null;
        string[] serviceHosts = VidsrcDomains.Contains(provider) ? VidsrcDomains : VietVideoDomains;
        var embeds = UVideoFrames(page, html).Concat(PublishedVideoDownloadLinks(page, html).Select(item => item.Address))
            .Where(link => !serviceHosts.Any(host => IsHost(link, host))).Distinct().Take(16).ToList();
        if (embeds.Count > 0)
        {
            var targets = await DiscoverBundleTargets(embeds, destination, token);
            if (targets.Count > 0) return targets;
        }
        var asset = SMediaCandidates(page, html, false, false).OrderByDescending(item => item.Height)
            .Select(item => item.Address).FirstOrDefault();
        if (asset == null) return null;
        string title = EGalleryTitle(page, html);
        if (IsPlaylist(asset))
        {
            var stream = await DiscoverHlsPackage(asset, asset, title, destination, token, page);
            return stream == null ? null : new[] { stream };
        }
        var package = new Package { Source = page, Destination = destination, Name = title };
        AddEGalleryFile(package, asset, title + FileNames.Extension(asset.AbsolutePath));
        return new[] { package };
    }

    private async Task<DownloadFile> ResolveQueuedVEmbedded(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || !IsPublishedFileDelivery(saved.Url) || VEmbeddedVideoProvider(source) == null) return null;
        var packages = await DiscoverVEmbeddedVideos(source, destination, token);
        return await MatchQueuedSCollection(saved, source, packages, probeDirect: false, token);
    }
}
