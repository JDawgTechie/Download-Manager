using System.Globalization;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string WildPornstars = "wild-pornstars.com";
    private static readonly Regex WikiGalleryPage = Route(@"/(?!(?:photos|videos|privacy|upload|rules|login|signup|about)(?:/|$))[a-z0-9_%.-]+");
    private static readonly Regex WikiGalleryData = new("""\btdata\s*=\s*(?<value>\{[\s\S]*?\})\s*;\s*(?:</script|tbody)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WikiGalleryPicture = new(@"\A(?:#)?pid=(?<value>[0-9]{1,18})\z", RegexOptions.CultureInvariant);
    private static readonly Regex WikiGalleryFile = Route(@"/(?<value>[0-9]{1,18})\.jpg");
    private static readonly Regex WildPornstarsPage = Route(@"/videos/[0-9]+/[a-z0-9_-]+");
    private static readonly Uri WikiGalleryImages = new("https://pics.wikifeet.com/");

    private static string WikiGalleryProvider(Uri source)
    {
        if (source is not { IsAbsoluteUri: true } || !WikiGalleryPage.IsMatch(source.AbsolutePath)) return null;
        return source.Host is "wikifeet.com" or "www.wikifeet.com" ? "wikifeet.com" :
            source.Host is "wikifeetx.com" or "www.wikifeetx.com" ? "wikifeetx.com" : null;
    }

    private async Task<Package> DiscoverWikiGallery(Uri source, string destination, CancellationToken token)
    {
        string provider = WikiGalleryProvider(source);
        if (provider == null || !IsPostVideoAddress(source, provider)) return null;
        string selected = FilePageValue(WikiGalleryPicture, source.Fragment);
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), provider, token);
        if (html == null || WikiGalleryProvider(page) != provider) return null;
        var gallery = ReadProviderJsonObject(WikiGalleryData.Match(html).Groups["value"].Value);
        if (gallery?.TryGetValue("gallery", out var rows) != true) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(Get(gallery, "cname") ?? EGalleryTitle(page, html)) };
        var seen = new HashSet<long>();
        foreach (var item in SProviderRows(rows))
        {
            if (Number(item, "pid") is not long number || number <= 0 || !seen.Add(number) ||
                item.TryGetValue("removed", out var removed) && removed != null && !string.Equals(Convert.ToString(removed, CultureInfo.InvariantCulture), "false",
                    StringComparison.OrdinalIgnoreCase) && Convert.ToString(removed, CultureInfo.InvariantCulture) != "0") continue;
            string id = number.ToString(CultureInfo.InvariantCulture);
            if (selected.Length > 0 && selected != id) continue;
            var declared = ReadMediaLink(page, Get(item, "url"));
            var image = declared is { Scheme: "https", Host: "pics.wikifeet.com" or "pics.wikifeetx.com" } &&
                FilePageValue(WikiGalleryFile, declared.AbsolutePath) == id ? declared : new Uri(WikiGalleryImages, id + ".jpg");
            AddEGalleryFile(package, image);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<IReadOnlyList<Package>> DiscoverWildPornstars(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!expand || !IsPostVideoAddress(source, WildPornstars) || !WildPornstarsPage.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), WildPornstars, token);
        if (html == null || SMediaCandidates(page, html, false, false).Any()) return null;
        var frames = UVideoFrames(page, html).Where(address => !IsPostVideoAddress(address, WildPornstars) &&
            (SMediaProvider(address) != null || WistiaId(address).Length > 0 || VPublicProvider(address) != null ||
                VimeoCanonical(address) != null || IsTube8Source(address))).Take(4);
        var packages = await DiscoverBundleTargets(frames, destination, token);
        return packages.Count == 0 ? null : packages;
    }
}
