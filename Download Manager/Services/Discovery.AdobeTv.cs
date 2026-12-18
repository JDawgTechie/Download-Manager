using System.IO;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string AdobeTv = "tv.adobe.com";
    private static readonly Regex AdobeTvPage = Route(@"/(?:(?:watch|embed)/[a-z0-9-]+/[a-z0-9-]+|v/[a-z0-9-]+)");
    private static readonly Regex AdobeTvPlayer = new("""
        \b(?:var|let|const)\s+bridge\s*=\s*(?<start>\{)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsAdobeTvPage(Uri address) =>
        IsPostVideoAddress(address, AdobeTv) && AdobeTvPage.IsMatch(address.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedAdobeTv(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia || !IsAdobeTvPage(source)) return null;
        var package = await DiscoverAdobeTv(source, destination, token);
        return await MatchQueuedSCollection(saved, source, [package], probeDirect: true, token);
    }

    private async Task<Package> DiscoverAdobeTv(Uri source, string destination, CancellationToken token)
    {
        if (!IsAdobeTvPage(source)) return null;
        Uri page;
        string html;
        try
        {
            (page, html) = await ReadPublicVideoPost(JPublicAddress(source), AdobeTv, token);
            if (html == null || !IsAdobeTvPage(page)) return null;
            if (page.AbsolutePath.StartsWith("/watch/", StringComparison.OrdinalIgnoreCase))
            {
                var player = SPageLinks(page, html).Concat(SMediaTag.Matches(html).Cast<Match>()
                    .Where(tag => tag.Groups["kind"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase))
                    .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["value"].Value, "src"))))
                    .FirstOrDefault(link => IsAdobeTvPage(link) && link.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase));
                if (player != null) (page, html) = await ReadPublicVideoPost(JPublicAddress(player), AdobeTv, token);
                if (html == null || !IsAdobeTvPage(page)) return null;
            }
        }
        catch (InvalidDataException) when (!token.IsCancellationRequested) { return null; }

        var data = ReadScriptObject(html, AdobeTvPlayer);
        string title = FileNames.Safe(Get(data, "title") ?? EGalleryTitle(page, html));
        var package = new Package { Source = source, Destination = destination, Name = title };
        var seen = new HashSet<Uri>();
        foreach (var row in ArdObjects(data, "sources").OrderByDescending(item => Number(item, "bitrate") ?? 0))
        {
            var address = ReadMediaLink(page, Get(row, "fsrc") ?? Get(row, "src"));
            if (!IsSMediaDelivery(address, false, false) || IsPlaylist(address) || !seen.Add(address)) continue;
            string quality = Number(row, "bitrate") is long bitrate ? " - " + bitrate : "";
            AddEGalleryFile(package, address, title + quality + FileNames.Extension(address.AbsolutePath));
        }
        foreach (var (media, _) in SMediaCandidates(page, html, false, false))
            if (!IsPlaylist(media) && seen.Add(media)) AddEGalleryFile(package, media, title + FileNames.Extension(media.AbsolutePath));
        return package.Files.Count > 0 ? package : null;
    }
}
