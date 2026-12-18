using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string LoadMe = "loadme.cc";
    private const string Hostr = "hostr.co";
    private const string Loadvid = "loadvid.com";
    private static readonly Regex LoadMePage = new(@"\A/file/[a-f0-9]{20}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LoadMeFile = new("""["'](?<url>/download/[a-f0-9]{20}(?:\?[^"']*)?)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LoadMeLabel = new(
        """(?<key>File name|Size):?\s*</strong>(?<value>[^<]+)</p>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HostrCode = new(@"\A/[a-z0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HostrFile = new("""["'](?<url>/file/[^"'<>\s]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HostrTitle = new("""<title>\s*(?:Download\s+)?(?<name>[^<]+?)\s*-\s*Hostr\b[^<]*</title>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HostrLabel = new("""<span\b[^>]*class\s*=\s*["'](?<key>filename|filesize)["'][^>]*>(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LoadvidPath = new(@"\A/videos/play/[a-z0-9]{15,}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LoadvidPlaylist = new(
        """\bconst\s+newUrl\s*=\s*["'](?<url>https://[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string LFileProvider(Uri url) => IsPostVideoAddress(url, LoadMe) && LoadMePage.IsMatch(url.AbsolutePath) ? LoadMe :
        (IsPostVideoAddress(url, Hostr) || IsPostVideoAddress(url, "localhostr.com")) && HostrCode.IsMatch(url.AbsolutePath) &&
            url.AbsolutePath.Trim('/').ToLowerInvariant() is not ("apps" or "pricing" or "privacy" or "signin" or "signup" or "terms") ? Hostr : null;

    private static bool IsLoadvid(Uri address) => IsPostVideoAddress(address, Loadvid) &&
        address.Host.Equals("cdn.loadvid.com", StringComparison.OrdinalIgnoreCase) && LoadvidPath.IsMatch(address.AbsolutePath);

    private async Task<(Uri Page, Uri Playlist, string Title)> ReadLoadvid(Uri source, CancellationToken token, Uri preferredPlaylist = null)
    {
        var (page, playlists, title) = await ReadLoadvidPlaylists(source, token);
        if (preferredPlaylist == null || playlists == null || playlists.Length < 2)
            return (page, playlists?.FirstOrDefault(), title);
        var exact = playlists.FirstOrDefault(address => address.AbsoluteUri == preferredPlaylist.AbsoluteUri);
        if (exact != null) return (page, exact, title);
        var renewed = playlists.Where(address => address.GetLeftPart(UriPartial.Path) == preferredPlaylist.GetLeftPart(UriPartial.Path))
            .Take(2).ToArray();
        return (page, renewed.Length == 1 ? renewed[0] : null, title);
    }

    private async Task<(Uri Page, Uri[] Playlists, string Title)> ReadLoadvidPlaylists(Uri source, CancellationToken token)
    {
        var (page, text) = await ReadPublicVideoPost(JPublicAddress(source), Loadvid, token);
        if (text == null || !IsLoadvid(page) ||
            !string.Equals(page.AbsolutePath.TrimEnd('/'), source.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return default;
        var explicitPlaylist = ReadMediaLink(page, LoadvidPlaylist.Match(text).Groups["url"].Value);
        var publishedPlaylists = HPublishedVideo(page, text).Where(address =>
            FileNames.Extension(address.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            .Concat(HMediaTag.Matches(text).Cast<Match>().Select(match => match.Groups["attrs"].Value)
                .Where(attributes => ReadHtmlAttribute(attributes, "type").IndexOf("mpegurl", StringComparison.OrdinalIgnoreCase) >= 0)
                .Select(attributes => ReadMediaLink(page, ReadHtmlAttribute(attributes, "src"))))
            .Prepend(explicitPlaylist).Where(IsPublishedFileDelivery).Distinct().ToArray();
        return (page, publishedPlaylists, EGalleryTitle(page, text));
    }

    private async Task<DownloadFile> ResolveQueuedLPublishedFile(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        bool stream = saved.EngineHost is Loadvid or "loadvidcom";
        string provider = saved.EngineHost is LoadMe or "loadmecc" ? LoadMe : Hostr;
        bool IsPage(Uri address) => stream ? IsLoadvid(address) : LFileProvider(address) == provider;
        if (stream) return await ResolveQueuedLoadvid(saved, source, destination, token);
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverLPublishedFile(page, destination, token);
        var current = package?.Files.SingleOrDefault();
        var delivery = IsPublishedFileDelivery(saved.Url) && !IsPage(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, current, OpenLPublishedFile, token, delivery);
    }

    private async Task<DownloadFile> ResolveQueuedLoadvid(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        var retained = saved.Hls == null ? ReadRetainedLegacyHls(saved) : Array.Empty<(Uri Playlist, Uri Referrer)>();
        if (retained.Length > 1) return null;
        var pages = ReadQueuedStreamPages(saved, source, IsLoadvid).Concat(ReadQueuedDescriptorPages(saved, IsLoadvid))
            .Concat(retained.Select(item => item.Referrer)).Where(IsLoadvid)
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (pages.Length != 1) return null;
        var (page, playlists, title) = await ReadLoadvidPlaylists(pages[0].First(), token);
        var preferred = saved.Hls?.Playlist ?? retained.SingleOrDefault().Playlist;
        var exact = playlists?.FirstOrDefault(playlist => playlist.AbsoluteUri == preferred?.AbsoluteUri);
        if (exact != null) playlists = new[] { exact };
        return await RestorePublishedHlsSelection(saved, page, playlists, title, destination, token);
    }

    private async Task<Package> DiscoverLPublishedFile(Uri source, string destination, CancellationToken token,
        Uri preferredPlaylist = null)
    {
        if (IsLoadvid(source))
        {
            var (page, stream, title) = await ReadLoadvid(source, token, preferredPlaylist);
            return stream == null ? null : await DiscoverHlsPackage(page, stream, title, destination, token, page);
        }
        string site = LFileProvider(source);
        if (site == null) return null;
        var info = await ReadLPublishedFile(source, site, token);
        if (info.Page == null || string.IsNullOrWhiteSpace(info.Name)) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(info.Name) };
        AddEGalleryFile(package, info.Page, info.Name, info.Size);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, site == LoadMe, 0, MaximumChunks: site == Hostr ? 1 : 0);
        return package;
    }

    private async Task<(Uri Page, Uri Delivery, string Name, long? Size)> ReadLPublishedFile(Uri source, string site, CancellationToken token)
    {
        var start = site == Hostr ? new Uri("https://hostr.co" + source.AbsolutePath) : JPublicAddress(source);
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return default;
        var pattern = site == Hostr ? HostrLabel : LoadMeLabel;
        var values = pattern.Matches(html).Cast<Match>().ToLookup(match => match.Groups["key"].Value,
            match => WebUtility.HtmlDecode(match.Groups["value"].Value).Trim(), StringComparer.OrdinalIgnoreCase);
        string name = site == Hostr ? values["filename"].FirstOrDefault() ??
            WebUtility.HtmlDecode(HostrTitle.Match(html).Groups["name"].Value).Trim() : values["File name"].FirstOrDefault();
        var delivery = ReadMediaLink(page, (site == Hostr ? HostrFile : LoadMeFile).Match(html).Groups["url"].Value);
        if (delivery != null && site == Hostr)
        {
            var builder = new UriBuilder(delivery);
            var query = System.Web.HttpUtility.ParseQueryString(delivery.Query);
            query["warning"] = "on";
            builder.Query = query.ToString();
            delivery = builder.Uri;
        }
        return (page, delivery, name, ParseDataHuSize(values[site == Hostr ? "filesize" : "Size"].FirstOrDefault()));
    }

    private async Task<HttpResponseMessage> OpenLPublishedFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string site = LFileProvider(file.Url);
        var info = await ReadLPublishedFile(file.Url, site, token);
        if (info.Delivery == null || !IsPostVideoAddress(info.Delivery, site))
            throw new IOException($"{site} did not publish a download for this file.");
        return await OpenKFileDelivery(file, info.Delivery, range, token);
    }
}
