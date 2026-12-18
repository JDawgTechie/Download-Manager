using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri Puls4Origin = new("https://www.puls4.com/");
    private static readonly Uri PeriscopeOrigin = new("https://proxsee.pscp.tv/");
    private static readonly Regex Puls4Numeric = new(@"(?:^|[/-])(?<value>[0-9]{5,})/?$", RegexOptions.CultureInvariant);
    private static readonly Regex Puls4Grid = new(@"/video-grid/(?<value>[0-9]+)\b", RegexOptions.CultureInvariant);
    private static readonly Regex Puls4Media = new(
        """["']url["']\s*:\s*["'](?<value>[^"']+)["']\s*,\s*["']hd["']\s*:\s*(?<hd>true|false)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PeriscopePage = Route(@"/w/(?<value>[a-z0-9_-]{1,100})(?:/[a-z0-9_-]+)?");
    private static readonly Regex PrzeklejPage = Route(@"/file/[a-z0-9]+");
    private static readonly Regex PrzeklejPageRedirect = new(
        """\blocation\.href\s*=\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PrzeklejDelivery = new(
        """["'](?<value>/file/download/[a-z0-9_]+[^'"]*)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PrzeklejName = new(
        """["']name["']\s*:\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsPuls4Page(Uri source) =>
        IsPostVideoAddress(source, "puls4.com") && source.AbsolutePath.Length > 1 &&
        !source.AbsolutePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase);

    private static bool IsPeriscopePage(Uri source) => IsPostVideoAddress(source, "pscp.tv") && PeriscopePage.IsMatch(source.AbsolutePath);

    private static bool IsPrzeklejFile(Uri source) =>
        (IsPostVideoAddress(source, "przeklej.org") || IsPostVideoAddress(source, "easypaste.org")) &&
        PrzeklejPage.IsMatch(source.AbsolutePath);

    private async Task<(Uri Media, string Title)> ReadPuls4(Uri source, CancellationToken token)
    {
        string id = FilePageValue(Puls4Numeric, source.AbsolutePath);
        if (id.Length == 0)
        {
            var info = new UriBuilder(Puls4Origin) { Path = "/api/json-fe/page/" + source.AbsolutePath.TrimStart('/') }.Uri;
            using var request = new HttpRequestMessage(HttpMethod.Get, info);
            using var response = await SendForHeaders(request, token);
            if (response.IsSuccessStatusCode)
                id = FilePageValue(Puls4Grid, (await ReadText(response.Content, token)).Replace(@"\/", "/"));
        }
        if (id.Length > 0)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Puls4Origin, "api/video/single/" + id + "?version=v4"));
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            using var response = await SendForHeaders(request, token);
            if (response.IsSuccessStatusCode)
            {
                var data = ReadProviderJsonObject(await ReadText(response.Content, token));
                var files = Map(data, "files");
                foreach (string quality in new[] { "h3", "h1", "h2", "h4" })
                {
                    var media = ReadMediaLink(Puls4Origin, Get(Map(files, quality), "url"));
                    if (!IsPublishedFileDelivery(media)) continue;
                    string title = Get(data, "title") ?? id;
                    string date = Get(data, "broadcast_date");
                    return (media, string.IsNullOrWhiteSpace(date) ? title : date + " - " + title);
                }
            }
        }
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), "puls4.com", token);
        if (html == null) return default;
        var address = Puls4Media.Matches(html).Cast<Match>().OrderByDescending(item => item.Groups["hd"].Value == "true")
            .Select(item => ReadMediaLink(page, item.Groups["value"].Value.Replace(@"\/", "/"))).FirstOrDefault(IsPublishedFileDelivery);
        return (address, EGalleryTitle(page, html));
    }

    private async Task<(Uri Media, string Title)> ReadPeriscope(Uri source, CancellationToken token)
    {
        string id = FilePageValue(PeriscopePage, source.AbsolutePath);
        var endpoint = new Uri(PeriscopeOrigin, "api/v2/accessVideoPublic?replay_redirect=false&broadcast_id=" + id);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return default;
        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
        var broadcast = Map(data, "broadcast");
        var media = ReadMediaLink(source, Get(data, "replay_url") ?? Get(broadcast, "replay_url"));
        string title = Get(broadcast, "status") ?? Get(data, "status") ?? id;
        string name = Get(broadcast, "user_display_name");
        return (IsPublishedFileDelivery(media) ? media : null, string.IsNullOrWhiteSpace(name) ? title : name + " - " + title);
    }

    private async Task<(Uri Media, string Title)> ReadPrzeklej(Uri source, CancellationToken token)
    {
        string provider = IsPostVideoAddress(source, "przeklej.org") ? "przeklej.org" : "easypaste.org";
        var address = new UriBuilder(JPublicAddress(source)) { Query = "lang=en" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, provider, token);
        if (html == null) return default;
        var alternate = ReadMediaLink(page, FilePageValue(PrzeklejPageRedirect, html));
        if (IsPrzeklejFile(alternate) && alternate != page)
        {
            provider = IsPostVideoAddress(alternate, "przeklej.org") ? "przeklej.org" : "easypaste.org";
            (page, html) = await ReadPublicVideoPost(alternate, provider, token);
            if (html == null) return default;
        }
        var delivery = ReadMediaLink(page, FilePageValue(PrzeklejDelivery, html));
        if (!IsPostVideoAddress(delivery, provider) || !IsPublishedFileDelivery(delivery)) return default;
        var query = HttpUtility.ParseQueryString(delivery.Query);
        query["code"] = "free";
        string title = FilePageValue(PrzeklejName, html);
        return (new UriBuilder(delivery) { Query = query.ToString() }.Uri, title.Length > 0 ? title : EGalleryTitle(page, html));
    }

    private async Task<Package> DiscoverPRegionalMedia(Uri source, string destination, CancellationToken token)
    {
        bool periscope = IsPeriscopePage(source);
        bool puls4 = IsPuls4Page(source);
        bool przeklej = IsPrzeklejFile(source);
        if (!periscope && !puls4 && !przeklej) return null;
        var page = JPublicAddress(source);
        var (media, title) = periscope ? await ReadPeriscope(page, token) :
            puls4 ? await ReadPuls4(page, token) : await ReadPrzeklej(page, token);
        if (media == null) return null;
        if (periscope || IsPlaylist(media)) return await DiscoverHlsPackage(page, media, title, destination, token, page);
        var package = new Package { Source = page, Name = title, Destination = destination };
        AddEGalleryFile(package, page, FileNames.Safe(puls4 && !title.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? title + ".mp4" : title));
        if (przeklej) package.Files[0].HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenPRegionalMedia(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (media, _) = IsPuls4Page(file.Url) ? await ReadPuls4(file.Url, token) : await ReadPrzeklej(file.Url, token);
        if (media == null) throw new IOException("The provider no longer publishes this file.");
        return await OpenKFileDelivery(file, media, range, token, file.Url);
    }

    private async Task<DownloadFile> ResolveQueuedPRegionalMedia(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null) return null;
        bool IsPage(Uri page) => saved.EngineHost switch
        {
            "przeklejorg" => IsPrzeklejFile(page),
            "pscptv" => IsPeriscopePage(page),
            _ => IsPuls4Page(page)
        };
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverPRegionalMedia(page, destination, token);
        if (package?.Files.Any(file => file.Hls != null) == true) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.EngineHost == "pscptv") return null;
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), OpenPRegionalMedia, token,
            !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}
