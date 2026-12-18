using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri TvigleCloud = new("https://cloud.tvigle.ru/");
    private static readonly Regex TvigleEmbed = Route(@"/video/(?<value>[0-9]{1,18})");
    private static readonly Regex TvigleArticle = Route(@"/video/[a-z0-9-]+");
    private static readonly Regex TvigleId = new("""
        (?:\bcloudId\s*=\s*["']|["']first_video_id["']\s*:\s*|(?:cloud\.tvigle\.ru/video|api/v1/video)/)(?<value>[0-9]{1,18})\b
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TvigleNumber = new(@"\A[0-9]{1,18}\z");
    private static readonly string[] TvShowsDomains = { "tvshows.club", "tvshows.show", "tvshows.me", "tvshows.ac" };
    private static readonly Regex TvShowsPath = Route(@"/[a-z0-9_-]+(?:/[a-z0-9_-]+)?");
    private static readonly Regex TvShowsDataSrc = new("""
        \bsrc\s*=\s*["']data:text/javascript;base64,(?<value>[A-Za-z0-9_+/=%-]{4,131072})["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TvShowsEncodedUrl = new("""
        \barr\s*\[\s*["'][^"']+["']\s*\]\s*=\s*["'](?<value>[A-Za-z0-9_+/=-]{4,16384})["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsTvigleSource(Uri source) => IsPostVideoAddress(source, "tvigle.ru") &&
        (source.Host == TvigleCloud.Host ? TvigleEmbed.IsMatch(source.AbsolutePath) : TvigleArticle.IsMatch(source.AbsolutePath));

    private async Task<Dictionary<string, object>> ReadTvigleJson(Uri address, CancellationToken token, string guestToken = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        if (guestToken != null)
        {
            if (!IsPostVideoAddress(address, "tvigle.ru") || address.Scheme != "https")
                throw new InvalidDataException("Tvigle sent its playback token to an unexpected address.");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Token", guestToken);
        }
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<(Uri Media, string Name, long? Size)> ReadTvigle(Uri source, CancellationToken token, long? expectedSize = null)
    {
        var page = JPublicAddress(source);
        string id = FilePageValue(TvigleEmbed, page.AbsolutePath);
        if (page.Host != TvigleCloud.Host)
        {
            var (publication, html) = await ReadPublicVideoPost(page, "tvigle.ru", token);
            if (html == null || !IsTvigleSource(publication) || ShareChallenge.IsMatch(html)) return default;
            page = publication;
            id = page.Host == TvigleCloud.Host ? FilePageValue(TvigleEmbed, page.AbsolutePath) : FilePageValue(TvigleId, html);
        }
        if (!TvigleNumber.IsMatch(id)) return default;
        var tokenData = await ReadTvigleJson(new Uri(page, "/api/bff/updateAppToken"), token);
        string guestToken = Get(tokenData, "token");
        if (string.IsNullOrWhiteSpace(guestToken) || guestToken.Any(char.IsWhiteSpace)) return default;
        var meta = await ReadTvigleJson(new Uri(page, "/api/video/" + id + "/"), token, guestToken);
        string content = Get(meta, "content_id") ?? "";
        if (!TvigleNumber.IsMatch(content)) return default;
        var data = await ReadTvigleJson(new Uri(TvigleCloud, "api/play/video/" + content + "/"), token);
        var item = ArdObjects(Map(data, "playlist"), "items").FirstOrDefault();
        if (item == null || string.Equals(Get(item, "isGeoBlocked"), "true", StringComparison.OrdinalIgnoreCase) ||
            Number(item, "errorType") is > 0) return default;

        var sizes = Map(Map(item, "video_files_size"), "mp4");
        var videos = Map(Map(item, "videos"), "mp4");
        if (videos == null) return default;
        string title = FileNames.Safe(Get(meta, "name") ?? id);
        foreach (var candidate in videos.OrderByDescending(entry =>
            int.TryParse(entry.Key.TrimEnd('p', 'P'), out int height) ? height : 0))
        {
            var media = ReadMediaLink(TvigleCloud, Convert.ToString(candidate.Value));
            long? size = Number(sizes, candidate.Key);
            if (IsPublishedFileDelivery(media) && (expectedSize == null || expectedSize == size))
                return (media, title + ".mp4", size);
        }
        return default;
    }

    private async Task<Package> DiscoverTvigle(Uri source, string destination, CancellationToken token)
    {
        if (!IsTvigleSource(source)) return null;
        var (media, name, size) = await ReadTvigle(source, token);
        if (media == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = name };
        AddEGalleryFile(package, JPublicAddress(source), name, size);
        return package;
    }

    private async Task<HttpResponseMessage> OpenTvigle(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (media, _, _) = await ReadTvigle(file.Url, token, file.Size);
        if (media == null) throw new IOException("Tvigle did not renew the selected video.");
        return await OpenKFileDelivery(file, media, range, token, file.Url);
    }

    private static string DecodeTvShowsData(string encoded)
    {
        string value = Uri.UnescapeDataString(encoded).Replace('-', '+').Replace('_', '/');
        if (value.Length % 4 == 1) return null;
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(value.PadRight((value.Length + 3) / 4 * 4, '='))); }
        catch (FormatException) { return null; }
    }

    private async Task<IReadOnlyList<Package>> DiscoverTvShows(Uri source, string destination, CancellationToken token)
    {
        string site = TvShowsDomains.FirstOrDefault(domain => IsPostVideoAddress(source, domain));
        if (site == null || !TvShowsPath.IsMatch(source.AbsolutePath)) return null;
        string show = source.AbsolutePath.Trim('/').Split('/')[0];
        var targets = new HashSet<Uri>();
        var visited = new HashSet<Uri>();
        var pages = new Queue<Uri>();
        pages.Enqueue(JPublicAddress(source));
        while (pages.Count > 0)
        {
            var address = pages.Dequeue();
            if (!visited.Add(address)) continue;
            var (page, html) = await ReadPublicVideoPost(address, site, token);
            if (html == null || ShareChallenge.IsMatch(html)) continue;
            foreach (var link in SPageLinks(page, html))
            {
                if (IsPostVideoAddress(link, site) && TvShowsPath.IsMatch(link.AbsolutePath) && link.AbsolutePath.StartsWith("/" + show + "/", StringComparison.Ordinal))
                    pages.Enqueue(new UriBuilder(JPublicAddress(link)) { Query = "" }.Uri);
            }
            foreach (Match data in TvShowsDataSrc.Matches(html))
            {
                string script = DecodeTvShowsData(data.Groups["value"].Value);
                if (script == null) continue;
                foreach (Match match in TvShowsEncodedUrl.Matches(script))
                {
                    string decoded = DecodeTvShowsData(match.Groups["value"].Value);
                    if (!Uri.TryCreate(decoded, UriKind.Absolute, out var target) && decoded != null)
                        Uri.TryCreate(DecodeTvShowsData(decoded), UriKind.Absolute, out target);
                    if (IsPublicRelayTarget(target, site) && !TvShowsDomains.Any(domain => IsPostVideoAddress(target, domain)))
                        targets.Add(target);
                }
            }
        }
        if (targets.Count == 0) return null;
        var packages = await DiscoverBundleTargets(targets, destination, token);
        return packages.Count > 0 ? packages : null;
    }

    private async Task<DownloadFile> ResolveQueuedTEpisodeLinks(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || source == null || !IsPublishedFileDelivery(saved.Url)) return null;
        var packages = saved.EngineHost == "tubeperverzijacom" ? await DiscoverPerverPost(source, destination, token) :
            await DiscoverTvShows(source, destination, token);
        return await MatchQueuedSCollection(saved, source, packages, probeDirect: false, token);
    }

    private async Task<DownloadFile> ResolveQueuedTSubtitleOrVideo(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null || saved.Hds != null) return null;
        bool subtitle = saved.EngineHost == "turkcealtyaziorg";
        Func<Uri, bool> isItem = subtitle ? IsTurkceSubtitle : IsTvigleSource;
        var page = isItem(saved.Url) ? saved.Url : isItem(source) ? source : null;
        if (page == null) return null;
        var package = subtitle ? await DiscoverTurkceSubtitle(page, destination, token) : await DiscoverTvigle(page, destination, token);
        if (package?.Files.Any(file => file.Hls != null) == true) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null) return null;
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), subtitle ? OpenTurkceSubtitle : OpenTvigle, token,
            !isItem(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}
