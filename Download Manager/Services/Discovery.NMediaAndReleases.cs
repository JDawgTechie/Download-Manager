using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string NowPlay = "nowplay.to";
    private const string NxtFileDrop = "nxtfiledrop.com";
    private const string Ntv = "n-tv.de";
    private const string NubileFilms = "nubilefilms.com";
    private const string NewAlbumReleases = "newalbumreleases.net";
    private static readonly Uri NtvMedia = new("https://video.n-tv.de/");
    private static readonly Regex NtvPage = new(@"\A/mediathek/(?:videos|sendungen|magazine)/[^/]+/[^/]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex NubileFilmPage = new(@"\A/tube/watch/[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex AlbumReleasePage = new(@"\A/[0-9]+/[a-z0-9-]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NtvProgressive = new("""\b(?:progressive|web-prog)["']?\s*:\s*["'](?<value>[^"']+)""", RegexOptions.IgnoreCase);
    private static readonly Regex NtvPlaylist = new("""\b(?:videoM3u8|web-hls)["']?\s*:\s*["'](?<value>[^"']+)""", RegexOptions.IgnoreCase);
    private static readonly Regex NtvHeadline = new("""\bheadline["']?\s*:\s*["'](?<value>[^"']+)""", RegexOptions.IgnoreCase);
    private static readonly Regex NtvDate = new("""\bpublishedAt["']?\s*:\s*["'](?<value>[0-9]{4}-[0-9]{2}-[0-9]{2})""", RegexOptions.IgnoreCase);
    private static readonly Regex ReleaseLink = new("""<a\b(?<attrs>[^>]*)>\s*DOWNLOAD\s*</a>""", RegexOptions.IgnoreCase);
    private static readonly Regex ReleaseEmbed = new("""<(?:iframe|embed)\b(?<attrs>[^>]*)>""", RegexOptions.IgnoreCase);
    private static readonly Regex NShareEmbed = new(@"\A/embed-(?<id>[a-z0-9]{12})(?:\.html)?/?\z", RegexOptions.IgnoreCase);

    private static string NVideoProvider(Uri source) =>
        IsPostVideoAddress(source, Ntv) && NtvPage.IsMatch(source.AbsolutePath) ? Ntv :
        IsPostVideoAddress(source, NubileFilms) && NubileFilmPage.IsMatch(source.AbsolutePath) ? NubileFilms : null;

    private async Task<(Uri Page, Uri Media, string Title)> ReadNVideo(Uri source, string site, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), site, token);
        if (html == null || NVideoProvider(page) != site) return default;
        var media = HPublishedVideo(page, html).FirstOrDefault();
        string title = EGalleryTitle(page, html);
        if (site == Ntv)
        {
            string progressive = FilePageValue(NtvProgressive, html).Replace(@"\/", "/");
            var video = ReadMediaLink(NtvMedia, progressive);
            if (video != null && video.Query.StartsWith("?filter=", StringComparison.OrdinalIgnoreCase))
                video = new UriBuilder(video) { Query = "" }.Uri;
            var playlist = ReadMediaLink(NtvMedia, FilePageValue(NtvPlaylist, html).Replace(@"\/", "/"));
            media = video ?? playlist ?? media;
            string headline = FilePageValue(NtvHeadline, html);
            string date = FilePageValue(NtvDate, html);
            title = FileNames.Safe((date.Length == 0 ? "" : date + "_") + "n-tv_" + (headline.Length == 0 ? title : headline));
        }
        return (page, media, title);
    }

    private async Task<Package> DiscoverNVideo(Uri source, string destination, CancellationToken token)
    {
        string site = NVideoProvider(source);
        if (site == null) return null;
        var (page, media, title) = await ReadNVideo(source, site, token);
        if (media == null) return null;
        string extension = FileNames.Extension(media.AbsolutePath);
        if (extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            return await DiscoverHlsPackage(page, media, title, destination, token, page);
        var package = new Package { Source = source, Destination = destination, Name = title };
        AddEGalleryFile(package, page, title + (extension.Length == 0 ? ".mp4" : extension));
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, true, 0);
        return package;
    }

    private async Task<HttpResponseMessage> OpenNVideo(DownloadFile file, string site, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _) = await ReadNVideo(file.Url, site, token);
        if (media == null) throw new IOException($"{site} did not publish the requested video.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private async Task<IReadOnlyList<Package>> DiscoverNewAlbumRelease(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, NewAlbumReleases) || !AlbumReleasePage.IsMatch(source.AbsolutePath)) return null;
        var (page, redirect, html) = await ReadPublishedRelay(source, NewAlbumReleases, token);
        if (redirect != null) return await DiscoverBundleTargets(new[] { redirect }, destination, token);
        if (html == null) return null;

        var downloads = ReleaseLink.Matches(html).Cast<Match>()
            .Select(match => ReadMediaLink(page, ReadHtmlAttribute(match.Groups["attrs"].Value, "href")))
            .Where(address => address != null).Distinct();
        var targets = new List<Uri>();
        foreach (var address in downloads)
        {
            if (!IsPostVideoAddress(address, NewAlbumReleases))
            {
                targets.Add(address);
                continue;
            }
            var (_, moved, _) = await ReadPublishedRelay(address, NewAlbumReleases, token);
            if (moved != null) targets.Add(moved);
        }

        var embedded = ReleaseEmbed.Matches(html).Cast<Match>()
            .Select(match => ReadMediaLink(page, ReadHtmlAttribute(match.Groups["attrs"].Value, "src")))
            .Where(address => address != null && !IsPostVideoAddress(address, NewAlbumReleases));
        targets.AddRange(embedded);
        return await DiscoverBundleTargets(targets, destination, token);
    }
}
