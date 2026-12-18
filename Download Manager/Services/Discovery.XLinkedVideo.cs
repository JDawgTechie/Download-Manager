using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string XtremeStream = "xtremestream.co";
    private const string XPornTo = "xporn.to";
    private static readonly Regex XPornToVideo = Route(@"/video/[a-z0-9_-]+");
    private static readonly Regex XtremePlayer = Route(@"/player/index\.php");
    private static readonly Regex XtremeVideoId = new(@"\A[a-f0-9]{32}\z", RegexOptions.IgnoreCase);
    private static readonly Regex XtremeDownloadTag = new("""<[^>]+\bdata-folderid\s*=[^>]+>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex XtremeDownloadField = new(@"\A[a-zA-Z0-9_.~+%/=-]{1,2048}\z", RegexOptions.CultureInvariant);
    private static readonly Regex XporniumPage = Route(@"/(?:watch|embed)/(?<value>[a-z0-9]{1,100})");
    private static readonly Regex XporniumPlayerUrl = new("""\bXPSYS\(\s*["'](?<value>[a-zA-Z0-9+/=]{4,8192})["']\s*\)""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsXtremeStream(Uri source) =>
        (IsPostVideoAddress(source, XtremeStream) || IsPostVideoAddress(source, "xtremestream.xyz")) &&
        XtremePlayer.IsMatch(source.AbsolutePath) && XtremeVideoId.IsMatch(XtremeStreamId(source));

    private static string XtremeStreamId(Uri address) => HttpUtility.ParseQueryString(address.Query)["data"] ?? "";

    private static bool IsXPornTo(Uri source) => IsPostVideoAddress(source, XPornTo) && XPornToVideo.IsMatch(source.AbsolutePath);
    private static bool IsXpornium(Uri source) => IsPostVideoAddress(source, "xpornium.net") && XporniumPage.IsMatch(source.AbsolutePath);

    private async Task<(Uri Page, Uri Asset, string Title)> ReadXporniumVideo(Uri source, CancellationToken token)
    {
        var (page, markup) = await ReadPublicVideoPost(JPublicAddress(source), "xpornium.net", token);
        if (markup == null || ShareChallenge.IsMatch(markup)) return default;
        string title = EGalleryTitle(page, markup);
        var selected = SMediaCandidates(page, markup, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
        if (selected != null) return (page, selected, title);
        string id = FilePageValue(XporniumPage, page.AbsolutePath);
        if (id.Length == 0) return default;
        var frame = new Uri(page, "/embed/" + id);
        var (player, html) = await ReadUVideoEmbed(frame, page, token);
        if (html == null || ShareChallenge.IsMatch(html)) return default;
        selected = SMediaCandidates(player, html, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
        string sourceValue = FilePageValue(XporniumPlayerUrl, html);
        if (selected == null && sourceValue.Length > 0)
        {
            try
            {
                var decoded = ReadMediaLink(player, Encoding.UTF8.GetString(Convert.FromBase64String(sourceValue)));
                if (IsSMediaDelivery(decoded, false, false)) selected = decoded;
            }
            catch (FormatException) { }
        }
        return (player, selected, title);
    }

    private static bool IsXtremeDownload(Uri address) => IsPublishedFileDelivery(address) &&
        (IsHost(address, XtremeStream) || IsHost(address, "xtremestream.xyz")) && !IsXtremeStream(address) &&
        address.AbsolutePath is not ("/" or "/generateLinkForPlayer") && !address.AbsolutePath.StartsWith("/player/", StringComparison.OrdinalIgnoreCase);

    private async Task<(Uri Page, Uri Asset, string Title)> ReadXtremeStream(Uri frame, Uri parent, CancellationToken token,
        string parentMarkup = null, bool? playlist = null)
    {
        if (!IsXtremeStream(frame) || parent != null && !IsXPornTo(parent)) return default;
        if (parent != null && parentMarkup == null)
        {
            var (page, html) = await ReadPublicVideoPost(JPublicAddress(parent), XPornTo, token);
            if (html == null || !UVideoFrames(page, html).Any(address => JPublicAddress(address) == frame)) return default;
            parent = page;
            parentMarkup = html;
        }
        var (player, markup) = await ReadUVideoEmbed(frame, parent, token);
        if (markup == null || !IsXtremeStream(player) || ShareChallenge.IsMatch(markup) ||
            !string.Equals(XtremeStreamId(player), XtremeStreamId(frame), StringComparison.OrdinalIgnoreCase)) return default;
        var address = SMediaCandidates(player, markup, false, false).Where(item => !playlist.HasValue || IsPlaylist(item.Address) == playlist.Value)
            .OrderByDescending(item => item.Height).FirstOrDefault().Address;
        if (address == null && playlist != true)
            address = await ReadXtremeDownload(player, parent, markup, parentMarkup, token);
        return (player, address, EGalleryTitle(player, markup));
    }

    private async Task<Uri> ReadXtremeDownload(Uri player, Uri parent, string markup, string parentMarkup, CancellationToken token)
    {
        if (parentMarkup != null && ShareChallenge.IsMatch(parentMarkup)) return null;
        var metadata = XtremeDownloadTag.Matches(markup).Cast<Match>()
            .Concat(XtremeDownloadTag.Matches(parentMarkup ?? "").Cast<Match>())
            .Select(tag => (Folder: ReadHtmlAttribute(tag.Value, "data-folderid"), Server: ReadHtmlAttribute(tag.Value, "data-xtremestream"),
                Token: ReadHtmlAttribute(tag.Value, "data-token")))
            .Where(item => XtremeDownloadField.IsMatch(item.Folder) && XtremeDownloadField.IsMatch(item.Server) && XtremeDownloadField.IsMatch(item.Token))
            .Distinct().Take(2).ToArray();
        if (metadata.Length != 1) return null;
        var (folder, server, ticket) = metadata[0];
        var query = HttpUtility.ParseQueryString("");
        query["folder"] = folder;
        query["xtremestream"] = server;
        query["token"] = ticket;
        var endpoint = new UriBuilder("https://download.xtremestream.xyz/generateLinkForPlayer") { Query = query.ToString() }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(new JavaScriptSerializer().Serialize(new { folder, xtremestream = server }), Encoding.UTF8, "application/json")
        };
        request.Headers.Referrer = parent ?? player;
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
        var address = ReadMediaLink(player, Get(data, "link"));
        return IsXtremeDownload(address) && !IsPlaylist(address) ? address : null;
    }

    private async Task<Package> DiscoverXLinkedVideo(Uri source, Uri parent, string destination, CancellationToken token,
        string parentMarkup = null, bool? playlist = null)
    {
        bool providerPlayer = IsXtremeStream(source);
        if (!providerPlayer && !IsXpornium(source)) return null;
        var (page, asset, title) = providerPlayer ? await ReadXtremeStream(JPublicAddress(source), parent, token, parentMarkup, playlist) :
            await ReadXporniumVideo(source, token);
        if (asset == null) return null;
        Package package;
        if (IsPlaylist(asset)) package = await DiscoverHlsPackage(source, asset, title, destination, token, page);
        else
        {
            string extension = FileNames.Extension(asset.AbsolutePath);
            if (providerPlayer && extension.Length == 0) extension = ".mp4";
            package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title) };
            AddEGalleryFile(package, source, title.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? title : title + extension);
        }
        if (package != null)
            foreach (var file in package.Files)
                file.FFilePage = new PublishedFilePage(providerPlayer ? XtremeStream : "xpornium.net", parent, null, null);
        return package;
    }

    private async Task<IReadOnlyList<Package>> DiscoverXPornTo(Uri source, string destination, CancellationToken token)
    {
        if (!IsXPornTo(source)) return null;
        var (page, markup) = await ReadPublicVideoPost(JPublicAddress(source), XPornTo, token);
        if (markup == null) return null;
        var items = UVideoFrames(page, markup).Distinct().Take(15).ToArray();
        var packages = new List<Package>();
        foreach (var frame in items.Where(IsXtremeStream))
            if (await DiscoverXLinkedVideo(frame, page, destination, token, markup) is { } selected) packages.Add(selected);
        if (packages.Count > 0) return packages;
        return await DiscoverBundleTargets(items.Where(frame => !IsXPornTo(frame) && !IsXtremeStream(frame) &&
            (SMediaProvider(frame) != null || IsXpornium(frame) || IsXHamsterSource(frame) || VimeoCanonical(frame) != null || IsTapeVideo(frame))),
            destination, token);
    }

    private async Task<(Uri Page, Uri Asset)> RenewXLinkedVideo(DownloadFile file, CancellationToken token)
    {
        bool xtreme = IsXtremeStream(file.Url);
        var (page, asset, _) = xtreme ? await ReadXtremeStream(JPublicAddress(file.Url), file.FFilePage?.Page, token, playlist: file.Hls != null) :
            await ReadXporniumVideo(file.Url, token);
        string extension = asset == null ? "" : FileNames.Extension(asset.AbsolutePath);
        if (xtreme && extension.Length == 0 && IsXtremeDownload(asset)) extension = ".mp4";
        if (asset == null || (file.Hls != null) != IsPlaylist(asset) || file.Hls == null &&
            !string.Equals(extension, FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The player did not renew the saved video format.");
        return (page, asset);
    }

    private async Task<HttpResponseMessage> OpenXLinkedVideo(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, asset) = await RenewXLinkedVideo(file, token);
        return RequireSavedDeliverySize(await OpenKFileDelivery(file, asset, range, token, page), file, page.Host);
    }
}
