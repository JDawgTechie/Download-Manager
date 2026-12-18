using System.IO;
using System.Globalization;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] RaiDomains = { "raiplay.it", "raiplay.tv", "rai.it", "rai.tv", "rainews.it", "raiplaysound.it" };
    private static readonly Regex RaiSeriesPath = Route(@"/programmi/(?<value>[a-z0-9_-]+)");
    private static readonly Regex RaiBlock = new(
        """\bblock\s*=\s*["'](?<value>PublishingBlock-[a-f0-9-]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RaiSet = new(
        """(?:\bset\s*=|["']id["']\s*:)\s*["'](?<value>ContentSet-[a-f0-9-]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RaiPageVideo = new(
        """(?:\bvideoURL\s*=|["']content_url["']\s*:)\s*["'](?<value>[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RaiRelinkerResult = new(
        """<url\b[^>]*\btype\s*=\s*["']content["'][^>]*>\s*(?:<!\[CDATA\[)?(?<value>[^<\]]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RaiLegacyItem = new(@"ContentItem-(?<value>[a-f0-9-]{36})", RegexOptions.IgnoreCase);
    private static readonly Regex RaiLegacyCatalog = new(
        """\A/dl/RaiTV/ondemand/ContentSet-[a-f0-9-]{36}\.html\z""", RegexOptions.IgnoreCase);
    private static readonly Regex RaiMetadataUrl = new(
        """\bdata-video-json\s*=\s*["'](?<value>/video/[^"'<>]+\.json)["']""", RegexOptions.IgnoreCase);
    private const string RaiLegacySchedule = "/dl/palinsesti/Page-e120a813-1b92-4057-a214-15943d95aa68-json.html";
    private static readonly Uri RaiLegacyOrigin = new("https://www.rai.it/");

    private static string RaiDomain(Uri source) => RaiDomains.FirstOrDefault(host => IsPostVideoAddress(source, host));
    private static bool IsRaiRelinker(Uri source) => RaiDomain(source) != null &&
        source.AbsolutePath.Equals("/relinker/relinkerServlet.htm", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrEmpty(HttpUtility.ParseQueryString(source.Query)["cont"]);
    private static bool IsRaiEpisode(Uri source) => RaiDomain(source) != null &&
        (IsRaiRelinker(source) || FileNames.Extension(source.AbsolutePath).ToLowerInvariant() is ".json" or ".html");

    private async Task<Dictionary<string, object>> ReadRaiJson(Uri address, string domain, CancellationToken token)
    {
        using var response = await GetFollowing(address, token, (request, target) =>
        {
            bool schedule = address.AbsolutePath == RaiLegacySchedule;
            if (target.Scheme != "https" || !IsPostVideoAddress(target, domain) &&
                !(schedule && target.AbsolutePath == RaiLegacySchedule && RaiDomain(target) == "raiplay.it"))
                throw new IOException("The Rai catalog redirected outside its published site.");
            if (schedule) request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        });
        return response.IsSuccessStatusCode ? ReadProviderJsonObject(await ReadText(response.Content, token)) : null;
    }

    private async Task<(Uri Media, string Title)> ReadRaiMedia(Uri source, CancellationToken token)
    {
        string domain = RaiDomain(source);
        var page = JPublicAddress(source);
        Uri media = page;
        string title = FileNames.Safe(Uri.UnescapeDataString(page.Segments.Last()));
        if (!IsRaiRelinker(source))
        {
            string path = page.AbsolutePath;
            var json = path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) && !page.Query.Equals("?json", StringComparison.OrdinalIgnoreCase)
                ? new UriBuilder(page) { Path = path.Substring(0, path.Length - 5) + ".json" }.Uri : page;
            var data = await ReadRaiJson(json, domain, token);
            RequireRaiAvailable(data);
            media = ReadMediaLink(page, RaiPublishedMedia(data));
            title = Get(data, "episode_title") ?? Get(data, "name") ?? title;
            if (media == null && path.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            {
                var (address, html) = await ReadPublicVideoPost(page, domain, token);
                if (html != null)
                {
                    title = EGalleryTitle(address, html);
                    media = ReadMediaLink(address, FilePageValue(RaiPageVideo, html).Replace(@"\/", "/"));
                    if (media == null)
                    {
                        var legacy = ReadMediaLink(address, FilePageValue(RaiMetadataUrl, html));
                        string id = FilePageValue(RaiLegacyItem, path);
                        if (id.Length == 0) id = FilePageValue(RaiLegacyItem, html);
                        if (legacy == null && id.Length > 0)
                            legacy = new Uri(RaiLegacyOrigin, "/dl/RaiTV/programmi/media/ContentItem-" + id + ".html?json");
                        if (legacy != null && RaiDomain(legacy) is { } legacyDomain)
                        {
                            data = await ReadRaiJson(legacy, legacyDomain, token);
                            RequireRaiAvailable(data);
                            media = ReadMediaLink(legacy, RaiPublishedMedia(data));
                            title = Get(data, "episode_title") ?? Get(data, "name") ?? title;
                        }
                    }
                }
            }
        }
        if (IsRaiRelinker(media))
        {
            var query = HttpUtility.ParseQueryString(media.Query);
            query["output"] = "56";
            var relinker = new UriBuilder(media) { Query = query.ToString() }.Uri;
            using var request = new HttpRequestMessage(HttpMethod.Get, relinker);
            request.Headers.Referrer = page;
            using var response = await SendForHeaders(request, token);
            media = response.Headers.Location is { } redirect ? ReadMediaLink(relinker, redirect.OriginalString) :
                response.IsSuccessStatusCode ? ReadMediaLink(relinker, FilePageValue(RaiRelinkerResult, await ReadText(response.Content, token))) : null;
        }
        if (!IsPublishedFileDelivery(media) || media.AbsolutePath.EndsWith("/video_no_available.mp4", StringComparison.OrdinalIgnoreCase))
            return default;
        return (media, title);
    }

    private static void RequireRaiAvailable(Dictionary<string, object> data)
    {
        if (ArdFlag(data, "drm") || ArdFlag(data, "is_drm") || ArdFlag(Map(data, "video"), "drm") ||
            ArdFlag(data, "geoBlocked"))
            throw new IOException("Rai marks this program as restricted.");
    }

    private static string RaiPublishedMedia(Dictionary<string, object> data) =>
        Get(Map(data, "video"), "content_url") ?? Get(Map(data, "audio"), "url") ??
        Get(data, "h264") ?? Get(data, "m3u8") ?? Get(data, "wmv") ?? Get(data, "mediaUri");

    private static DateTime? RaiScheduleDay(Uri source)
    {
        string input = HttpUtility.ParseQueryString(source.Query)["day"] ??
            HttpUtility.ParseQueryString(source.Fragment.TrimStart('#'))["day"];
        return DateTime.TryParseExact(input, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverRaiLegacyCatalog(Uri source, DateTime? day,
        string destination, CancellationToken token)
    {
        var page = JPublicAddress(source);
        string selection = null;
        Dictionary<string, object> catalog;
        string title;
        if (day.HasValue)
        {
            var query = HttpUtility.ParseQueryString(source.Query);
            var fragment = HttpUtility.ParseQueryString(source.Fragment.TrimStart('#'));
            if (!int.TryParse(query["ch"] ?? fragment["ch"] ?? "1", out int channel) || channel is < 1 or > 99) return null;
            selection = query["v"] ?? fragment["v"];
            title = "Rai " + channel.ToString(CultureInfo.InvariantCulture) + " - " + day.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string channelId = "Rai" + channel.ToString(CultureInfo.InvariantCulture);
            var address = new Uri(RaiLegacyOrigin, RaiLegacySchedule + "?canale=" + channelId +
                "&giorno=" + day.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            catalog = await ReadRaiJson(address, "rai.it", token);
            if (catalog == null)
            {
                address = new Uri("https://www.raiplay.it" + RaiLegacySchedule + "?canale=" + channelId +
                    "&giorno=" + day.Value.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture));
                catalog = await ReadRaiJson(address, "raiplay.it", token);
            }
        }
        else
        {
            page = new UriBuilder(page) { Query = "json" }.Uri;
            catalog = await ReadRaiJson(page, RaiDomain(page), token);
            title = Get(catalog, "name") ?? Get(catalog, "title") ?? "Rai catalog";
        }
        if (catalog == null) return null;

        var rows = day.HasValue
            ? IJsonObjects(catalog).Where(row => DateTime.TryParseExact(Get(row, "giorno"),
                    new[] { "dd-MM-yyyy", "yyyy-MM-dd" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
                date == day.Value).SelectMany(row => ArdObjects(row, "palinsesto")).SelectMany(row => ArdObjects(row, "programmi"))
            : ArdObjects(catalog, "list").AsEnumerable();
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title) };
        var seen = new HashSet<Uri>();
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (ArdFlag(row, "is_live") || day.HasValue && !ArdFlag(row, "hasVideo") ||
                selection != null && Get(row, "id") != selection && Get(row, "itemId") != selection)
                continue;
            string link = Get(row, "webLink") ?? Get(row, "weblink") ?? Get(row, "url");
            if (link?.StartsWith("/raiplay/video/", StringComparison.OrdinalIgnoreCase) == true)
                link = "https://www.raiplay.it" + link.Substring("/raiplay".Length);
            var episode = ReadMediaLink(day.HasValue ? RaiLegacyOrigin : page, link);
            if (!IsRaiEpisode(episode) || RaiLegacyCatalog.IsMatch(episode.AbsolutePath))
            {
                string id = FilePageValue(RaiLegacyItem, Get(row, "itemId") ?? "");
                episode = id.Length > 0 ? new Uri(RaiLegacyOrigin, "/dl/RaiTV/programmi/media/ContentItem-" + id + ".html?json") : null;
            }
            if (!IsRaiEpisode(episode) || !seen.Add(episode)) continue;
            var entries = await DiscoverRaiPlay(episode, destination, false, token);
            foreach (var entry in entries ?? Array.Empty<Package>()) package.Files.AddRange(entry.Files);
        }
        return package.Files.Count > 0 ? new[] { package } : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverRaiPlay(Uri source, string destination, bool expand, CancellationToken token)
    {
        string domain = RaiDomain(source);
        if (domain == null) return null;
        var schedule = RaiScheduleDay(source);
        if (schedule.HasValue || RaiLegacyCatalog.IsMatch(source.AbsolutePath))
            return expand ? await DiscoverRaiLegacyCatalog(source, schedule, destination, token) : null;
        var page = JPublicAddress(source);
        string series = FilePageValue(RaiSeriesPath, page.AbsolutePath);
        if (series.Length > 0)
        {
            if (!expand) return null;
            var (address, html) = await ReadPublicVideoPost(page, domain, token);
            if (html == null) return null;
            string block = FilePageValue(RaiBlock, html);
            string set = FilePageValue(RaiSet, html);
            if (block.Length == 0 || set.Length == 0) return null;
            var catalog = new Uri(address, $"/programmi/{series}/{block}/{set}/episodes.json");
            var data = await ReadRaiJson(catalog, domain, token);
            var package = new Package { Source = page, Name = EGalleryTitle(address, html), Destination = destination };
            var seen = new HashSet<Uri>();
            foreach (var card in IJsonObjects(data))
            {
                if (ArdFlag(card, "is_live")) continue;
                var episode = ReadMediaLink(address, Get(card, "weblink"));
                if (!IsRaiEpisode(episode) || !seen.Add(episode)) continue;
                var selected = await DiscoverRaiPlay(episode, destination, false, token);
                foreach (var item in selected ?? Array.Empty<Package>())
                    package.Files.AddRange(item.Files);
            }
            return package.Files.Count > 0 ? new[] { package } : null;
        }
        if (!IsRaiEpisode(source)) return null;
        var (media, title) = await ReadRaiMedia(page, token);
        if (media == null) return null;
        if (IsPlaylist(media))
        {
            var hls = await DiscoverHlsPackage(page, media, title, destination, token, page);
            return hls == null ? null : new[] { hls };
        }
        if (FileNames.Category(media.AbsolutePath) is not (FileCategory.Audio or FileCategory.Video)) return null;
        var single = new Package { Source = page, Name = title, Destination = destination };
        string extension = FileNames.Extension(media.AbsolutePath);
        if (!title.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) title += extension;
        AddEGalleryFile(single, page, FileNames.Safe(title));
        return new[] { single };
    }

    private async Task<HttpResponseMessage> OpenRaiPlay(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (media, _) = await ReadRaiMedia(file.Url, token);
        if (media == null) throw new IOException("Rai did not renew the published episode.");
        return await OpenKFileDelivery(file, media, range, token, file.Url);
    }

    private async Task<DownloadFile> ResolveQueuedRai(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null) return null;
        bool IsEpisode(Uri candidate) => IsRaiEpisode(candidate) &&
            !RaiLegacyCatalog.IsMatch(candidate.AbsolutePath) && !RaiScheduleDay(candidate).HasValue;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var retained = ReadSavedCrawlerValues(descriptor, properties, "URL", "url", "mainlink", "URL_CONTENT",
            "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER").Select(DirectHttpAddress).Where(IsEpisode);
        var pages = ReadQueuedStreamPages(saved, source, IsEpisode).Concat(retained).ToArray();
        var episodes = (pages.Any(candidate => !IsRaiRelinker(candidate)) ? pages.Where(candidate => !IsRaiRelinker(candidate)) : pages)
            .GroupBy(candidate =>
            {
                string contentId = FilePageValue(RaiLegacyItem, candidate.AbsolutePath);
                if (contentId.Length != 0) return contentId.ToLowerInvariant();
                if (IsRaiRelinker(candidate)) return HttpUtility.ParseQueryString(candidate.Query)["cont"];
                string path = candidate.AbsolutePath;
                return RaiDomain(candidate) + path.Substring(0, path.LastIndexOf('.'));
            }, StringComparer.Ordinal).Take(2).ToArray();
        if (episodes.Length != 1) return null;
        var page = episodes[0].FirstOrDefault(candidate => candidate.AbsolutePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) ??
            episodes[0].First();
        var packages = await DiscoverRaiPlay(page, destination, false, token);
        var package = packages?.SingleOrDefault();
        if (package?.Files.Any(file => file.Hls != null) == true)
        {
            if (TryRestoreRetainedHls(saved, package, out var retainedStream)) return retainedStream;
            var match = MatchQueuedHlsVariant(saved, package);
            if (match != null) match.RelativeFolder = saved.RelativeFolder ?? match.RelativeFolder;
            return match;
        }
        if (saved.Hls != null || ReadRetainedLegacyHls(saved).Length != 0) return null;
        var expected = !IsRaiEpisode(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), OpenRaiPlay, token,
            expected, allowUnknownSize: expected != null && ReadQueuedChecksum(saved) != null);
    }
}
