using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri BbcProgrammes = new("https://www.bbc.co.uk/programmes/");
    private static readonly Uri BbcSelector = new("https://open.live.bbc.co.uk/mediaselector/6/select/version/2.0/mediaset/pc/vpid/");
    private static readonly Uri BbcTvSelector = new("https://open.live.bbc.co.uk/mediaselector/6/select/version/2.0/mediaset/iptv-all/vpid/");
    private static readonly Regex BbcProgrammePath = new(
        @"\A/(?:programmes/|(?:iplayer/episode|sounds/play|audio/play|reel/video)/)(?<id>[a-z][0-9a-z]{7})(?:/[^/]+)?/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BbcSeriesPath = new(
        @"\A/iplayer/episodes/(?<id>[a-z][0-9a-z]{7})(?:/[^/]+)?/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BbcClipsPath = new(
        @"\A/programmes/(?<id>[a-z][0-9a-z]{7})/clips/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BbcLegacyQuality = new(
        @"\Ahls_(?<dimensions>[0-9]+x[0-9]+|-1x-1)@(?<rate>[0-9]+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BbcLibraryPath = new(
        @"\A/(?:(?:news|sport|reel|archive|historyofthebbc|iplayer|sounds|audio)/[^/].*|[a-z]{2,16}/(?:news|articles|sport)[/-][a-z0-9-]+(?:/.*)?)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BbcVersionId = new(@"\A[a-z][0-9a-z]{7}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BbcArticleVersion = new(
        """(?:["'](?:vpid|versionId|versionPid)["']\s*:|\bversionID\s*:|\bdata-(?:vpid|version-id)\s*=)\s*["'](?<id>[a-z][0-9a-z]{7})["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex BbcNextData = new(
        """<script\b[^>]*\bid\s*=\s*["']__NEXT_DATA__["'][^>]*>(?<json>.*?)</script\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BbcInitialData = new(
        """\bwindow\.__INITIAL_DATA__\s*=\s*(?<json>"(?:\\.|[^"\\])*")""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BbcPagination = new(
        """<link\b(?<attributes>[^>]+)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex BbcVersionPath = new(
        @"\A/video/(?<id>[a-z][0-9a-z]{7})(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BbcEmbeddedEpisode = new(
        """(?:\bepisode_id=|["']episodeId["']\s*:\s*["']|/iplayer/episode/)(?<id>[a-z][0-9a-z]{7})(?![a-z0-9])""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BbcEmbeddedVideo = new(
        """(?<![a-z0-9./-])(?:(?:https?:)?//(?:www\.)?bbc\.(?:com|co\.uk))?/video/(?<id>[a-z][0-9a-z]{7})(?![a-z0-9])""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BbcFeed = new(
        @"\A/(?:programmes/[a-z0-9]{8}/(?:episodes/)?downloads\.rss|[^/]+\.rss|podcasts/.+(?:\.xml|\.rss))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsBbcSite(Uri uri) =>
        IsPostVideoAddress(uri, "bbc.co.uk") || IsPostVideoAddress(uri, "bbc.com") || IsPostVideoAddress(uri, "bbci.co.uk");

    private static bool IsBbcMedia(Uri uri) => uri is { Scheme: "https" } &&
        (IsBbcSite(uri) || IsPostVideoAddress(uri, "bbcmedia.co.uk"));

    private static bool IsBbcSource(Uri uri) => IsBbcSite(uri) &&
        (BbcFeed.IsMatch(uri.AbsolutePath) || BbcProgrammePath.IsMatch(uri.AbsolutePath) ||
            BbcVersionPath.IsMatch(uri.AbsolutePath) || BbcLibraryPath.IsMatch(uri.AbsolutePath));

    private static bool IsBbcPublishedConnection(Uri uri) => uri?.Scheme == "https" && IsDebridPublicLink(uri);

    private static string BbcQueuedVersionLink(Uri address) => address is not { IsAbsoluteUri: true } ? null :
        address.Host == "bbcdecrypted" ? address.AbsolutePath.Trim('/') :
        IsBbcSite(address) || address.Host == "bbc.iplayer" ? BbcVersionPath.Match(address.AbsolutePath).Groups["id"].Value : null;

    private async Task<(Uri Page, string Html)> ReadBbcPublicPage(Uri address, CancellationToken token)
    {
        using var response = await GetFollowing(address, token, (_, target) =>
        {
            if (target.Scheme != "https" || !IsBbcSite(target))
                throw new InvalidDataException("The page redirected outside the BBC.");
        });
        return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"
            ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
    }

    private async Task<Uri[]> ReadBbcSeriesEpisodes(Uri source, CancellationToken token)
    {
        if (!IsBbcSite(source)) return Array.Empty<Uri>();
        bool clips = BbcClipsPath.IsMatch(source.AbsolutePath);
        var seriesPath = clips ? BbcClipsPath : BbcSeriesPath;
        string seriesId = seriesPath.Match(source.AbsolutePath).Groups["id"].Value;
        if (seriesId.Length == 0) return Array.Empty<Uri>();
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var episodes = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<Uri>();
        while (address != null && visited.Add(address))
        {
            var (page, html) = await ReadBbcPublicPage(address, token);
            if (html == null || !seriesPath.Match(page.AbsolutePath).Groups["id"].Value.Equals(seriesId, StringComparison.OrdinalIgnoreCase))
                break;
            Uri next = null;
            foreach (Match item in AlphaEpisodeAnchors.Matches(html))
            {
                token.ThrowIfCancellationRequested();
                string attrs = item.Groups["attributes"].Value;
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href"));
                if (!Uri.TryCreate(page, href, out var episode) || !IsBbcSite(episode)) continue;
                if (next == null && episode.Scheme == "https" &&
                    episode.AbsolutePath.TrimEnd('/') == page.AbsolutePath.TrimEnd('/') &&
                    ReadHtmlAttribute(attrs, "rel").Split(' ').Contains("next", StringComparer.OrdinalIgnoreCase))
                    next = new UriBuilder(episode) { Fragment = "" }.Uri;
                string prefix = clips ? "/programmes/" : "/iplayer/episode/";
                if (!episode.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    clips && BbcClipsPath.IsMatch(episode.AbsolutePath)) continue;
                var match = BbcProgrammePath.Match(episode.AbsolutePath);
                string id = match.Groups["id"].Value;
                if (match.Success && !id.Equals(seriesId, StringComparison.OrdinalIgnoreCase) && seen.Add(id))
                    episodes.Add(new UriBuilder(episode) { Scheme = "https", Port = -1, Query = "", Fragment = "" }.Uri);
            }
            if (!clips)
                foreach (Match episode in BbcEmbeddedEpisode.Matches(WebUtility.HtmlDecode(html)))
                {
                    string id = episode.Groups["id"].Value;
                    if (seen.Add(id)) episodes.Add(new Uri(page, "/iplayer/episode/" + id));
                }
            next ??= BbcPagination.Matches(html).Cast<Match>().Select(item => item.Groups["attributes"].Value)
                .Where(attrs => ReadHtmlAttribute(attrs, "rel").Split(' ').Contains("next", StringComparer.OrdinalIgnoreCase))
                .Select(attrs => ReadMediaLink(page, ReadHtmlAttribute(attrs, "href")))
                .FirstOrDefault(link => link?.Scheme == "https" && IsBbcSite(link) &&
                    seriesPath.Match(link.AbsolutePath).Groups["id"].Value.Equals(seriesId, StringComparison.OrdinalIgnoreCase));
            if (next != null) next = new UriBuilder(next) { Fragment = "" }.Uri;
            address = next;
        }
        return episodes.ToArray();
    }

    private async Task<IReadOnlyList<Package>> DiscoverBbcSeries(Uri source, string destination, CancellationToken token)
    {
        var episodes = await ReadBbcSeriesEpisodes(source, token);
        if (episodes.Length == 0) return null;
        var packages = new List<Package>();
        foreach (var episode in episodes)
        {
            try
            {
                if (await DiscoverBbc(episode, destination, token) is { } package)
                    packages.Add(package);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
            { }
        }
        return packages.Count > 0 ? packages : null;
    }

    private async Task<Package> DiscoverBbc(Uri source, string destination, CancellationToken token)
    {
        if (!IsBbcSource(source) || BbcClipsPath.IsMatch(source.AbsolutePath)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (BbcFeed.IsMatch(address.AbsolutePath))
            return await ReadBbcPodcast(address, destination, token);
        if (BbcVersionPath.Match(address.AbsolutePath) is { Success: true } versionLink)
        {
            string version = versionLink.Groups["id"].Value;
            var item = new Package { Source = address, Name = "BBC " + version, Destination = destination };
            await AddBbcVersion(item, version, token);
            return item.Files.Count == 0 ? null : item;
        }
        var match = BbcProgrammePath.Match(address.AbsolutePath);
        if (!match.Success && !BbcLibraryPath.IsMatch(address.AbsolutePath)) return null;
        Package programme = null;
        if (match.Success)
        {
            string id = match.Groups["id"].Value;
            var playlist = await ReadBbcJson(new Uri(BbcProgrammes, id + "/playlist.json"), token);
            var result = new Package { Source = address, Name = "BBC " + id, Destination = destination };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var covers = new HashSet<Uri>();
            foreach (var version in ArdObjects(playlist, "allAvailableVersions"))
            {
                var config = Map(version, "smpConfig");
                string name = Get(config, "title");
                if (!string.IsNullOrWhiteSpace(name)) result.Name = FileNames.Safe(name);
                AddBbcCover(result, Get(config, "holdingImageURL"), covers);
                foreach (var item in ArdObjects(config, "items"))
                {
                    string vpid = Get(item, "vpid");
                    if (Get(item, "kind") is not ("programme" or "radioProgramme") || !BbcVersionId.IsMatch(vpid ?? "") ||
                        !seen.Add(vpid)) continue;
                    await AddBbcVersion(result, vpid, token);
                }
            }
            AddBbcCover(result, Get(playlist, "holdingImage"), covers);
            if (result.Files.Any(file => file.Category is FileCategory.Audio or FileCategory.Video)) return result;
            programme = result;
        }

        var (page, html) = await ReadBbcPublicPage(address, token);
        if (html == null) return programme?.Files.Count > 0 ? programme : null;
        var published = new Package { Source = page, Name = "BBC", Destination = destination };
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        if (title.Length > 0) published.Name = FileNames.Safe(title);
        var articleVersions = ReadBbcEmbeddedVersions(html).Where(item => BbcVersionId.IsMatch(item.Id ?? ""))
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Title, StringComparer.OrdinalIgnoreCase);
        html = WebUtility.HtmlDecode(html).Replace("\\\"", "\"").Replace("\\/", "/");
        foreach (string id in BbcArticleVersion.Matches(html).Cast<Match>()
            .Concat(BbcEmbeddedVideo.Matches(html).Cast<Match>()).Select(item => item.Groups["id"].Value)
            .Concat(articleVersions.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!articleVersions.TryGetValue(id, out var mediaTitle) || string.IsNullOrWhiteSpace(mediaTitle))
                await AddBbcVersion(published, id, token);
            else
            {
                var item = new Package { Source = page, Name = FileNames.Safe(mediaTitle), Destination = destination };
                await AddBbcVersion(item, id, token);
                published.Files.AddRange(item.Files);
            }
        }
        if (published.Files.Count == 0)
        {
            var direct = new Package();
            AddPublishedMedia(direct, html, page, new HashSet<Uri>());
            foreach (var file in direct.Files.Where(item => IsBbcMedia(item.Url) &&
                item.Category is FileCategory.Video or FileCategory.Audio))
                published.Files.Add(file);
        }
        if (published.Files.Count == 0)
            foreach (var episode in BbcEmbeddedEpisode.Matches(html).Cast<Match>()
                .Select(item => item.Groups["id"].Value).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var episodePage = new Uri(page, "/iplayer/episode/" + episode);
                var playlist = await ReadBbcJson(new Uri(BbcProgrammes, episode + "/playlist.json"), token);
                var versions = ArdObjects(playlist, "allAvailableVersions")
                    .SelectMany(item => ArdObjects(Map(item, "smpConfig"), "items"))
                    .Where(item => Get(item, "kind") is "programme" or "radioProgramme")
                    .Select(item => Get(item, "vpid")).Where(version => BbcVersionId.IsMatch(version ?? ""))
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                var itemPackage = new Package { Source = episodePage, Name = published.Name, Destination = destination };
                foreach (var version in versions) await AddBbcVersion(itemPackage, version, token);
                published.Files.AddRange(itemPackage.Files);
            }
        if (programme != null)
            published.Files.AddRange(programme.Files.Where(file => published.Files.All(item => item.Url != file.Url)));
        return published.Files.Count == 0 ? null : published;
    }

    private static IEnumerable<(string Id, string Title)> ReadBbcEmbeddedVersions(string html)
    {
        string next = BbcNextData.Match(html).Groups["json"].Value;
        foreach (var entry in IJsonObjects(ReadProviderJsonObject(next)))
            if (string.Equals(Get(entry, "type"), "playable_item", StringComparison.OrdinalIgnoreCase))
                yield return (Get(entry, "id"), Get(Map(entry, "titles"), "entity_title"));

        var initial = BbcInitialData.Match(html);
        if (!initial.Success) yield break;
        var wrapper = ReadProviderJsonObject("{\"data\":" + initial.Groups["json"].Value + "}");
        foreach (var entry in IJsonObjects(ReadProviderJsonObject(Get(wrapper, "data"))))
            foreach (var media in ArdObjects(Map(Map(entry, "mediaItem"), "media"), "items"))
                yield return (Get(media, "id"), Get(media, "title"));
    }

    private static void AddBbcCover(Package package, string value, HashSet<Uri> seen)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(package.Source, value.Replace("$recipe", "976x549"), out var address) ||
            !IsBbcMedia(address) || !seen.Add(address)) return;
        string extension = FileNames.Extension(address.AbsolutePath).ToLowerInvariant();
        if (extension is not ("" or ".jpg" or ".jpeg" or ".png" or ".webp")) return;
        string suffix = seen.Count == 1 ? "" : " " + seen.Count;
        package.Files.Add(new DownloadFile
        {
            Name = package.Name + " Cover" + suffix + (extension.Length == 0 ? ".jpg" : extension),
            Url = address, Category = FileCategory.Images
        });
    }

    private async Task<DownloadFile> ResolveQueuedBbc(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        var properties = ReadQueuedProperties(file);
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var page = IsBbcSource(file.Url) ? file.Url : IsBbcSource(source) ? source :
            (ReadQueuedStreamPages(file, source, IsBbcSource).Concat(ReadQueuedDescriptorPages(file, IsBbcSource))
                .Distinct().Take(2).ToArray() is { Length: 1 } originals ? originals[0] : null);
        var versions = ReadQueuedBbcVersions(file, properties, descriptor);
        if (versions.Length > 1) return null;
        string version = versions.FirstOrDefault();
        if (BbcVersionId.IsMatch(version ?? "") && page == null)
            page = new Uri("https://www.bbc.co.uk/video/" + version);
        if (page == null) return null;
        try
        {
            Package package;
            if (BbcVersionId.IsMatch(version ?? ""))
            {
                package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(Get(properties, "title") ?? file.Name) };
                await AddBbcVersion(package, version, token);
            }
            else package = await DiscoverBbc(page, destination, token);
            var quality = ReadBbcSavedQuality(properties, descriptor);
            if (file.Hls == null && TryRestoreRetainedHls(file, package, out var retained))
            {
                if (retained != null) return !quality.Success || MatchesBbcQuality(retained.Hls, quality) ? retained : null;
                if (!quality.Success || version == null || ReadRetainedLegacyHls(file).Length != 1) return null;
            }
            if (file.Hls != null || FileNames.Category(file.Name) != FileCategory.Subtitles &&
                (!string.IsNullOrEmpty(BbcQueuedVersionLink(file.Url)) || quality.Success ||
                    FileNames.Extension(file.Url?.AbsolutePath ?? "").Equals(".m3u8", StringComparison.OrdinalIgnoreCase)))
            {
                var matches = package?.Files.Where(candidate => IsMatchingPublishedHls(candidate.Hls, file.Hls, file.Url) &&
                    (!quality.Success || MatchesBbcQuality(candidate.Hls, quality))).Take(2).ToArray();
                if (matches is { Length: 0 } && file.Hls == null && version != null &&
                    (quality.Success || !string.IsNullOrEmpty(BbcQueuedVersionLink(file.Url))))
                    matches = package.Files.Where(candidate => candidate.Hls != null && candidate.Hls.BbcVersion == version &&
                        (!quality.Success || MatchesBbcQuality(candidate.Hls, quality))).Take(2).ToArray();
                if (matches?.Length != 1) return null;
                matches[0].Name = file.Name;
                matches[0].RelativeFolder = file.RelativeFolder;
                matches[0].Checksum = ReadQueuedChecksum(file);
                return matches[0];
            }
            bool caption = FileNames.Category(file.Name) == FileCategory.Subtitles;
            if (caption && IsBbcPublishedConnection(file.Url) && !IsBbcSource(file.Url))
                package?.Files.RemoveAll(candidate => candidate.Category == FileCategory.Subtitles &&
                    candidate.Url.GetLeftPart(UriPartial.Path) != file.Url.GetLeftPart(UriPartial.Path));
            return await MatchQueuedPublishedMedia(file, package, IsBbcPublishedConnection, token,
                requireName: BbcFeed.IsMatch(page.AbsolutePath) || BbcSeriesPath.IsMatch(page.AbsolutePath),
                allowUnknownSize: caption && version != null);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static Match ReadBbcSavedQuality(Dictionary<string, object> properties, Dictionary<string, object> descriptor) =>
        BbcLegacyQuality.Match(Get(properties, "quality_identificator") ?? Get(descriptor, "quality_identificator") ?? "");

    private static bool MatchesBbcQuality(HlsFile file, Match quality)
    {
        string resolution = file.Variant?.Split('|')[0];
        return string.Equals(string.IsNullOrEmpty(resolution) ? "-1x-1" : resolution,
            quality.Groups["dimensions"].Value, StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(quality.Groups["rate"].Value, out int rate) && (file.FrameRate ?? 25) == rate;
    }

    private static string[] ReadQueuedBbcVersions(DownloadFile file, Dictionary<string, object> properties,
        Dictionary<string, object> descriptor)
    {
        return new[] { file.Hls?.BbcVersion, Get(properties, "videoid"), Get(properties, "vpid"),
                Get(descriptor, "videoid"), Get(descriptor, "vpid"), BbcQueuedVersionLink(file.Url),
                BbcQueuedVersionLink(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"))) }
            .Where(value => BbcVersionId.IsMatch(value ?? "")).Select(id => id.ToLowerInvariant()).Distinct().Take(2).ToArray();
    }

    private async Task<Package> ReadBbcPodcast(Uri feed, string destination, CancellationToken token)
    {
        using var response = await GetFollowing(feed, token, (_, uri) =>
        {
            if (!IsBbcMedia(uri)) throw new InvalidDataException("The podcast feed redirected outside the BBC.");
        });
        if (!response.IsSuccessStatusCode) return null;
        var package = new Package { Source = feed, Name = "BBC", Destination = destination };
        var known = new HashSet<Uri>();
        ReadPodcastFeed(await ReadText(response.Content, token), response.RequestMessage.RequestUri, package, token,
            (address, title, size, _) =>
            {
                if (!IsBbcMedia(address) || !known.Add(address)) return;
                string filename = FileNames.Safe(Uri.UnescapeDataString(address.Segments.Last()));
                string extension = FileNames.Extension(filename);
                if (FileNames.Category(filename) != FileCategory.Audio) return;
                if (!string.IsNullOrWhiteSpace(title)) filename = FileNames.Safe(title) + extension;
                package.Files.Add(new DownloadFile { Url = address, Name = filename, Size = size, Category = FileCategory.Audio });
            });
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<Dictionary<string, object>> ReadBbcJson(Uri endpoint, CancellationToken token, bool readNotFound = false)
    {
        using var response = await GetFollowing(endpoint, token, (request, site) =>
        {
            if (!IsBbcMedia(site) || site.Host != endpoint.Host)
                throw new InvalidDataException("BBC metadata redirected outside its API.");
            request.Headers.Accept.ParseAdd("application/json");
        });
        if (!response.IsSuccessStatusCode && !(readNotFound && response.StatusCode == HttpStatusCode.NotFound)) return null;
        return ReadProviderJsonObject(await ReadText(response.Content, token));
    }

    private async Task AddBbcVersion(Package package, string vpid, CancellationToken token)
    {
        string path = vpid + "/format/json";
        var data = await ReadBbcJson(new Uri(BbcSelector, path), token, readNotFound: true);
        if (string.Equals(Get(data, "result"), "selectionunavailable", StringComparison.OrdinalIgnoreCase))
            data = await ReadBbcJson(new Uri(BbcTvSelector, path), token);
        if (data == null || Get(data, "result")?.ToLowerInvariant() is "geolocation" or "notukerror" or "selectionunavailable") return;
        var known = new HashSet<Uri>();
        foreach (var media in ArdObjects(data, "media"))
        {
            string kind = Get(media, "kind");
            if (ArdFlag(media, "drm") || !string.IsNullOrEmpty(Get(media, "drmType"))) continue;
            foreach (var connection in ArdObjects(media, "connection"))
            {
                if (ArdFlag(connection, "drm") || !string.IsNullOrEmpty(Get(connection, "drmType")) ||
                    !Uri.TryCreate(Get(connection, "href"), UriKind.Absolute, out var url) || !IsBbcPublishedConnection(url) ||
                    !known.Add(url)) continue;
                string title = FileNames.Safe(package.Name + " [" + vpid + "]");
                string extension = FileNames.Extension(url.AbsolutePath).ToLowerInvariant();
                if (kind == "captions" && extension is "" or ".vtt" or ".ttml" or ".xml")
                    package.Files.Add(new DownloadFile
                    {
                        Url = url, Name = title + (extension == ".vtt" ? ".vtt" : ".ttml"), Category = FileCategory.Subtitles
                    });
                else if (kind == "audio" && extension is ".mp3" or ".m4a")
                    package.Files.Add(new DownloadFile { Url = url, Name = title + extension, Category = FileCategory.Audio });
                else if (kind == "video" && extension == ".mp4")
                    package.Files.Add(new DownloadFile { Url = url, Name = title + extension, Category = FileCategory.Video });
                else if (kind is "video" or "audio" && Get(connection, "transferFormat") == "hls" && extension == ".m3u8")
                {
                    Package streams;
                    try { streams = await DiscoverHlsPackage(package.Source, url, title, package.Destination, token, package.Source); }
                    catch (Exception error) when (!token.IsCancellationRequested &&
                        error is IOException or InvalidDataException or HttpRequestException or TimeoutException) { continue; }
                    if (streams == null) continue;
                    foreach (var stream in streams.Files)
                    {
                        stream.Hls = stream.Hls with { BbcVersion = vpid };
                        if (kind == "audio")
                        {
                            stream.Name = Path.ChangeExtension(stream.Name, ".m4a");
                            stream.Category = FileCategory.Audio;
                        }
                        package.Files.Add(stream);
                    }
                }
            }
        }
    }

    private async Task<Uri> RenewBbcPlaylist(DownloadFile file, CancellationToken token)
    {
        string version = file.Hls.BbcVersion;
        if (!IsBbcSource(file.Url) || !BbcVersionId.IsMatch(version ?? ""))
            throw new IOException("The saved BBC episode is unavailable.");
        var package = new Package { Source = file.Url, Name = file.Name };
        await AddBbcVersion(package, version, token);
        var matches = package.Files.Where(item => item.Hls != null && item.Hls.Variant == file.Hls.Variant)
            .Select(item => item.Hls.Playlist).Distinct().ToArray();
        if (matches.Length > 1)
            matches = matches.Where(playlist => playlist.AbsolutePath == file.Hls.Playlist?.AbsolutePath).ToArray();
        if (matches.Length != 1) throw new IOException("BBC did not publish the saved playlist.");
        return matches[0];
    }
}
