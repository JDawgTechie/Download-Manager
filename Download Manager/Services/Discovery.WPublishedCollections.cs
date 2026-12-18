using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private async Task<DownloadFile> ResolveQueuedWCollection(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || !IsPublishedFileDelivery(file.Url)) return null;
        if (file.EngineHost == "webtoonscom") return await ResolveQueuedWebtoonPanel(file, source, destination, token);
        var packages = file.EngineHost switch
        {
            "wiadomosciplesspl" => new[] { await DiscoverPlessGallery(source, destination, token) },
            "wikifeetcom" => new[] { await DiscoverWikiGallery(source, destination, token) },
            "wildpornstarscomcrawler" => await DiscoverWildPornstars(source, destination, true, token),
            _ => await DiscoverWrdprss(source, destination, token)
        };
        return await MatchQueuedSCollection(file, source, packages, probeDirect: file.EngineHost is "wikifeetcom" or "wiadomosciplesspl", token);
    }

    private const string WorldStarHipHop = "worldstarhiphop.com";
    private const string WorldStar = "worldstar.com";
    private static readonly Regex WorldStarPage = Route(@"/(?:videos/[a-z0-9]+/[a-z0-9-]+|(?:embed|featured)/[0-9]+)");
    private static readonly Regex WorldStarLegacy = Route(@"/video[0-9]*\.php");
    private static readonly Regex WorldStarVideoId = new(@"\A[a-zA-Z0-9]{1,100}\z", RegexOptions.CultureInvariant);
    private static readonly Regex WpCgArticle = Route(@"/[0-9]{4}/[0-9]{1,2}/[^/]+\.html?");
    private static readonly Regex WpSceneArticle = Route(@"/(?!(?:category|releases|contact|wp-json|tag|author)(?:/|$))[a-z0-9_-]+(?:/[a-z0-9_-]+)*");
    private static readonly Regex WpPreformatted = new(@"<pre\b[^>]*>(?<text>[^<]{1,262144})</pre>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WpPublicUrl = new("""https?://[^\s<>"']+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsWorldStarVideo(Uri source) =>
        (IsPostVideoAddress(source, WorldStarHipHop) || IsPostVideoAddress(source, WorldStar)) &&
        (WorldStarPage.IsMatch(source.AbsolutePath) || WorldStarLegacy.IsMatch(source.AbsolutePath) &&
            WorldStarVideoId.IsMatch(HttpUtility.ParseQueryString(source.Query)["v"] ?? ""));

    private async Task<IReadOnlyList<Package>> DiscoverWorldStarRelays(Uri source, string destination, CancellationToken token)
    {
        if (!IsWorldStarVideo(source)) return null;
        var (page, markup) = await ReadPublicVideoPost(JPublicAddress(source), source.Host, token);
        if (markup == null || SMediaCandidates(page, markup, false, false).Any()) return null;
        var links = UVideoFrames(page, markup).Concat(SPageLinks(page, markup))
            .Where(address => IsPublishedFileDelivery(address) && !IsWorldStarVideo(address) &&
                (YoutubeMediaId(address) != null || VimeoCanonical(address) != null ||
                    IsPostVideoAddress(address, "facebook.com") && address.AbsolutePath.StartsWith("/video/embed", StringComparison.Ordinal) ||
                    IsPostVideoAddress(address, "kaltura.com") && (KalturaFramePath.IsMatch(address.AbsolutePath) || KalturaEmbedPath.IsMatch(address.AbsolutePath))))
            .Distinct().Take(4);
        var packages = await DiscoverBundleTargets(links, destination, token);
        return packages.Count == 0 ? null : packages;
    }

    private static bool IsWrdprssDestination(Uri address, string sourceDomain) =>
        IsPublishedFileDelivery(address) && !IsPostVideoAddress(address, sourceDomain) &&
        (AnonymousShareProvider(address) != null || MegaPublicLink.IsShareSite(address) ||
            IsPostVideoAddress(address, "filecrypt.cc") || IsPostVideoAddress(address, "filetransfer.io") ||
            FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".zip" or ".rar" or ".7z" or ".nzb" or ".torrent");

    private async Task<IReadOnlyList<Package>> DiscoverWrdprss(Uri source, string destination, CancellationToken token)
    {
        if (source is not { IsAbsoluteUri: true }) return null;
        string site = IsPostVideoAddress(source, "cgpersia.com") && WpCgArticle.IsMatch(source.AbsolutePath) ? "cgpersia.com" :
            IsPostVideoAddress(source, "hi10anime.com") && source.AbsolutePath == "/" &&
                WorldStarVideoId.IsMatch(HttpUtility.ParseQueryString(source.Query)["page_id"] ?? "") ? "hi10anime.com" :
            IsPostVideoAddress(source, "scene-rls.com") && WpSceneArticle.IsMatch(source.AbsolutePath) ? "scene-rls.com" :
            IsPostVideoAddress(source, "scene-rls.net") && WpSceneArticle.IsMatch(source.AbsolutePath) ? "scene-rls.net" : null;
        if (site == null) return null;
        var (page, markup) = await ReadPublicVideoPost(JPublicAddress(source), site, token);
        if (markup == null) return null;
        var preformatted = WpPreformatted.Matches(markup).Cast<Match>().SelectMany(block =>
            WpPublicUrl.Matches(System.Net.WebUtility.HtmlDecode(block.Groups["text"].Value)).Cast<Match>()
                .Select(link => ReadMediaLink(page, link.Value)));
        var candidates = SPageLinks(page, markup).Concat(preformatted)
            .Where(link => IsWrdprssDestination(link, site)).Distinct().Take(80);
        var packages = await DiscoverBundleTargets(candidates, destination, token);
        return packages.Count == 0 ? null : packages;
    }
}
