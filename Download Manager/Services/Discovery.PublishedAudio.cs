using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Audiomack = "audiomack.com";
    private const string AudioNow = "audionow.de";
    private const string RtlPodcast = "plus.rtl.de";
    private static readonly Regex AudiomackPath = new(
        @"\A/[a-z0-9_-]+/(?<kind>song|album|playlist)/[a-z0-9_-]+/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AudiomackLegacyPath = new(
        @"\A/(?:embed/|api/music/url/)?(?<kind>song|album|playlist|(?:embed[0-9]+-)?(?:large|album))/(?<artist>[a-z0-9_-]+)/(?<slug>[a-z0-9_-]+)/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AudiomackAlbumTrackPath = new(
        @"\A/api/music/url/album/(?<artist>[a-z0-9_-]+)/(?<slug>[a-z0-9_-]+)/[0-9]+/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RtlPodcastPath = new(
        @"\A/podcast/[a-z0-9_-]+(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RtlPodcastShowPath = new(
        @"\A/[a-z0-9-]+-p_[0-9]+(?:/[a-z0-9_-]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PublishedAudioTags = new(
        @"<(?<tag>audio|source|meta|link)\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PublishedAudioJson = new(
        """<script\b[^>]*\btype\s*=\s*["']application/ld\+json["'][^>]*>(?<json>.*?)</script>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex AudiomackPageState = new(
        """<script\b[^>]*\bid\s*=\s*["']__NEXT_DATA__["'][^>]*>(?<json>.*?)</script>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static bool IsPublishedAudioPage(Uri source) =>
        AudiomackPage(source) != null ||
        IsPostVideoAddress(source, AudioNow) && RtlPodcastPath.IsMatch(source.AbsolutePath) ||
        IsPostVideoAddress(source, RtlPodcast) &&
            (RtlPodcastPath.IsMatch(source.AbsolutePath) || RtlPodcastShowPath.IsMatch(source.AbsolutePath));

    private static Uri AudiomackPage(Uri source)
    {
        if (!IsPostVideoAddress(source, Audiomack)) return null;
        string path = source.AbsolutePath.TrimEnd('/');
        if (path.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase) && AudiomackPath.IsMatch(path.Substring(6)))
            path = path.Substring(6);
        if (!AudiomackPath.IsMatch(path))
        {
            var legacy = AudiomackLegacyPath.Match(path);
            if (!legacy.Success) return null;
            string kind = legacy.Groups["kind"].Value;
            if (kind.EndsWith("large", StringComparison.OrdinalIgnoreCase)) kind = "song";
            if (kind.EndsWith("album", StringComparison.OrdinalIgnoreCase)) kind = "album";
            path = "/" + legacy.Groups["artist"].Value + "/" + kind.ToLowerInvariant() + "/" + legacy.Groups["slug"].Value;
        }
        return new UriBuilder(source) { Scheme = "https", Host = Audiomack, Port = -1, Path = path, Fragment = "", Query = "" }.Uri;
    }

    private async Task<Package> DiscoverPublishedAudio(Uri source, string destination, CancellationToken token)
    {
        if (!IsPublishedAudioPage(source)) return null;
        bool music = IsHost(source, Audiomack);
        var address = music ? AudiomackPage(source) :
            new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublishedAudioPage(address, music, token);
        if (html == null) return null;
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        var package = new Package
        {
            Source = page, Destination = destination, Name = FileNames.Safe(title.Length == 0 ? page.Segments.Last().Trim('/') : title)
        };
        var seen = new HashSet<Uri>();
        if (music && IsAudiomackSong(AudiomackPage(page)))
            await AddAudiomackTrack(package, page, html, seen, token);
        else
            await AddPublishedAudioPage(package, page, html, seen, music, token);
        if (music && !IsAudiomackSong(AudiomackPage(page)))
        {
            var tracks = new List<Uri>();
            var uniqueTracks = new HashSet<Uri>();
            void AddTrack(string value)
            {
                if (Uri.TryCreate(page, value, out var link) && AudiomackPage(link) is { } track &&
                    IsAudiomackSong(track) && uniqueTracks.Add(track)) tracks.Add(track);
            }
            foreach (var node in ReadPublishedAudioNodes(html, token))
            {
                if (Get(node, "@type") is not ("MusicAlbum" or "MusicPlaylist") ||
                    (!node.TryGetValue("track", out var trackList) && !node.TryGetValue("tracks", out trackList))) continue;
                if (trackList is Dictionary<string, object> list && list.TryGetValue("itemListElement", out var items))
                    trackList = items;
                foreach (var entry in (trackList as IList ?? new[] { trackList }).OfType<Dictionary<string, object>>())
                {
                    var track = Map(entry, "item") ?? entry;
                    AddTrack(Get(track, "url") ?? Get(track, "@id") ?? Get(track, "mainEntityOfPage"));
                }
            }
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
                AddTrack(WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href")));
            foreach (var track in tracks)
            {
                var (trackPage, trackHtml) = await ReadPublishedAudioPage(track, music, token);
                if (trackHtml != null && AudiomackPage(trackPage) == track)
                    await AddAudiomackTrack(package, trackPage, trackHtml, seen, token);
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static bool IsAudiomackSong(Uri address) => IsPostVideoAddress(address, Audiomack) &&
        AudiomackPath.Match(address.AbsolutePath).Groups["kind"].Value.Equals("song", StringComparison.OrdinalIgnoreCase);

    private async Task AddAudiomackTrack(Package package, Uri page, string html, HashSet<Uri> seen, CancellationToken token)
    {
        var song = AudiomackPage(page);
        if (!IsAudiomackSong(song)) return;
        await AddPublishedAudioPage(package, page, html, seen, music: true, token);
        AddPublishedAudiomackDownloads(package, song, html, seen, token);
        if (package.Files.Any(file => PublishedAudiomackReferrer(file) == song)) return;
        var embed = new Uri(song, "/embed" + song.AbsolutePath);
        var (playerPage, playerHtml) = await ReadPublishedAudioPage(embed, music: true, token);
        if (playerHtml == null || AudiomackPage(playerPage) != song) return;
        await AddPublishedAudioPage(package, playerPage, playerHtml, seen, music: true, token);
        AddPublishedAudiomackDownloads(package, song, playerHtml, seen, token);
    }

    private static void AddPublishedAudiomackDownloads(Package package, Uri song, string html, HashSet<Uri> seen,
        CancellationToken token)
    {
        foreach (var entry in ReadPublishedAudioNodes(html, token, AudiomackPageState))
        {
            string artist = Get(entry, "uploader_url_slug") ?? Get(Map(entry, "uploader"), "url_slug");
            string slug = Get(entry, "url_slug");
            if (!string.Equals(song.AbsolutePath, $"/{artist}/song/{slug}", StringComparison.OrdinalIgnoreCase) ||
                IsPublishedFlagSet(Get(entry, "premium_user_only")) || IsPublishedFlagSet(Get(entry, "stream_only")) ||
                IsPublishedFlagSet(Get(entry, "private")) ||
                !Uri.TryCreate(song, Get(entry, "download_url"), out var delivery)) continue;
            string title = Get(entry, "title");
            string performer = Get(entry, "artist");
            AddPublishedAudio(package, seen, delivery, string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(performer)
                ? title : $"{performer} - {title}", Number(entry, "download_size"), music: true, song,
                publishedExtension: PodcastAudioExtension(Get(entry, "download_mime_type")));
        }
    }

    private static bool IsPublishedFlagSet(string value) =>
        "yes".Equals(value, StringComparison.OrdinalIgnoreCase) || "true".Equals(value, StringComparison.OrdinalIgnoreCase) ||
        value == "1";

    private static Uri PublishedAudiomackReferrer(DownloadFile file)
    {
        if (file.Category != FileCategory.Audio || !IsPostVideoAddress(file.Url, Audiomack) || file.RequiresAccount ||
            file.SavedHttpHeaders?.TryGetValue("Referer", out string value) != true ||
            !Uri.TryCreate(value, UriKind.Absolute, out var referrer)) return null;
        var song = AudiomackPage(referrer);
        return IsAudiomackSong(song) ? song : null;
    }

    private async Task<HttpResponseMessage> OpenPublishedAudiomack(DownloadFile file, Uri page,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        Task<HttpResponseMessage> Open(Uri address) => GetFollowing(address, token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsPostVideoAddress(target, Audiomack))
                throw new InvalidDataException("The audio redirected outside Audiomack.");
            request.Headers.Referrer = page;
            range?.Invoke(request, target);
        });
        var response = await Open(file.Url);
        if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone))
            return RequireSavedDeliverySize(response, file, "Audiomack");
        response.Dispose();
        var refreshed = await DiscoverPublishedAudio(page, "", token);
        var matches = refreshed?.Files.Where(candidate =>
            candidate.Url.Host == file.Url.Host && candidate.Url.AbsolutePath == file.Url.AbsolutePath).Take(2).ToArray();
        if (matches?.Length != 1 || matches[0].Url == file.Url)
            throw new IOException("Audiomack did not publish a current address for this track.");
        return RequireSavedDeliverySize(await Open(matches[0].Url), file, "Audiomack");
    }

    private async Task<DownloadFile> ResolveQueuedPublishedAudio(DownloadFile file, Uri source, string destination,
        CancellationToken token)
    {
        if (file.Size is not > 0 || file.HasEstimatedSize) return null;
        bool music = file.EngineHost is Audiomack or "audiomackcomhoster" or "audiomackcomdecrypter";
        bool MatchesService(Uri address) => IsPublishedAudioPage(address) && music == IsHost(address, Audiomack);
        bool AllowsDelivery(Uri address) => music ? IsPostVideoAddress(address, Audiomack) : IsPublicPodcastMedia(address);
        var page = MatchesService(file.Url) ? file.Url : AllowsDelivery(file.Url) && MatchesService(source) ? source :
            (ReadQueuedStreamPages(file, source, MatchesService) is { Length: 1 } originals ? originals[0] : null);
        if (page == null)
        {
            var pages = ReadQueuedDescriptorPages(file, MatchesService)
                .GroupBy(address => JPublicAddress(address).AbsoluteUri, StringComparer.Ordinal).Take(2).ToArray();
            if (pages.Length == 1) page = pages[0].First();
        }
        if (music && IsPostVideoAddress(file.Url, Audiomack) &&
            AudiomackAlbumTrackPath.Match(file.Url.AbsolutePath) is { Success: true } albumTrack)
            page = new Uri("https://" + Audiomack + "/" + albumTrack.Groups["artist"].Value + "/album/" + albumTrack.Groups["slug"].Value);
        if (page == null) return null;
        try
        {
            var package = await DiscoverPublishedAudio(page, destination, token);
            var recovered = await MatchQueuedPublishedMedia(file, package, AllowsDelivery, token,
                requireName: !IsAudiomackSong(AudiomackPage(page)));
            if (recovered != null && music) recovered.HttpPolicy = new SavedHttpPolicy(true, false, 0);
            if (recovered != null) recovered.RelativeFolder = file.RelativeFolder;
            return recovered;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private async Task<(Uri Page, string Html)> ReadPublishedAudioPage(Uri address, bool music, CancellationToken token)
    {
        using var response = await GetFollowing(address, token, (_, uri) =>
        {
            if (uri.Scheme != "https" || !(music ? IsPostVideoAddress(uri, Audiomack) :
                IsPostVideoAddress(uri, AudioNow) || IsPostVideoAddress(uri, RtlPodcast)))
                throw new InvalidDataException("The audio page redirected outside its publishing service.");
        });
        return response.IsSuccessStatusCode && IsPublishedAudioPage(response.RequestMessage.RequestUri) &&
            response.Content.Headers.ContentType?.MediaType == "text/html"
            ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
    }

    private async Task AddPublishedAudioPage(Package package, Uri page, string html, HashSet<Uri> seen,
        bool music, CancellationToken token)
    {
        var feeds = new HashSet<Uri>();
        foreach (Match tag in PublishedAudioTags.Matches(html))
        {
            string attributes = tag.Groups["attributes"].Value;
            string type = ReadHtmlAttribute(attributes, "type");
            string element = tag.Groups["tag"].Value.ToLowerInvariant();
            string target = element switch
            {
                "meta" when ReadHtmlAttribute(attributes, "property") is "og:audio" or "og:audio:secure_url" =>
                    ReadHtmlAttribute(attributes, "content"),
                "audio" or "source" => ReadHtmlAttribute(attributes, "src"),
                "link" when !music && type is ("application/rss+xml" or "application/atom+xml") => ReadHtmlAttribute(attributes, "href"),
                _ => null
            };
            if (string.IsNullOrWhiteSpace(target) || !Uri.TryCreate(page, WebUtility.HtmlDecode(target), out var candidate)) continue;
            if (element != "link")
            {
                AddPublishedAudio(package, seen, candidate, null, null, music, page);
                continue;
            }
            if (IsPublicPodcastMedia(candidate)) feeds.Add(candidate);
        }

        foreach (var node in ReadPublishedAudioNodes(html, token))
        {
            string type = Get(node, "@type");
            if (type == "AudioObject" &&
                Uri.TryCreate(page, Get(node, "contentUrl"), out var audio))
                AddPublishedAudio(package, seen, audio, Get(node, "name"), null, music, page);
            if (music) continue;
            if (type == "PodcastSeries" && Uri.TryCreate(page, Get(node, "webFeed"), out var feed) && IsPublicPodcastMedia(feed))
                feeds.Add(feed);
            if (type != "PodcastEpisode") continue;
            var media = Map(node, "associatedMedia") ?? Map(node, "encoding");
            string url = Get(media, "contentUrl") ?? Get(node, "contentUrl");
            string mime = Get(media, "encodingFormat") ?? Get(node, "encodingFormat");
            if (Uri.TryCreate(page, url, out var episode))
                AddPublishedAudio(package, seen, episode, Get(node, "name"), null, music: false,
                    publishedExtension: PodcastAudioExtension(mime), fromPublisher: true);
        }
        foreach (var candidate in feeds)
        {
            using var feed = await GetFollowing(candidate, token, (_, uri) =>
            {
                if (!IsPublicPodcastMedia(uri)) throw new InvalidDataException("The RSS feed redirected outside the public web.");
            });
            if (feed.IsSuccessStatusCode)
                ReadPodcastFeed(await ReadText(feed.Content, token), feed.RequestMessage.RequestUri, package, token,
                    (address, name, size, mime) =>
                        AddPublishedAudio(package, seen, address, name, size, music: false,
                            publishedExtension: PodcastAudioExtension(mime), fromPublisher: true));
        }
    }

    private static IEnumerable<Dictionary<string, object>> ReadPublishedAudioNodes(string html, CancellationToken token,
        Regex script = null)
    {
        foreach (Match match in (script ?? PublishedAudioJson).Matches(html))
        {
            object json;
            try { json = new JavaScriptSerializer().DeserializeObject(WebUtility.HtmlDecode(match.Groups["json"].Value)); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException) { continue; }
            var nodes = new Stack<object>();
            nodes.Push(json);
            while (nodes.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var current = nodes.Pop();
                if (current is Dictionary<string, object> node)
                {
                    if (IsPublishedFlagSet(Get(node, "isPremium")) ||
                        "false".Equals(Get(node, "isAccessibleForFree"), StringComparison.OrdinalIgnoreCase)) continue;
                    yield return node;
                    foreach (object value in node.Values.Reverse()) if (value is IDictionary or IList) nodes.Push(value);
                }
                else if (current is IList entries)
                {
                    for (int index = entries.Count - 1; index >= 0; index--) nodes.Push(entries[index]);
                }
            }
        }
    }

    private static bool IsPodcastFeedAddress(Uri address) =>
        address is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        (IsHost(address, RtlPodcast) || IsHost(address, AudioNow) || IsHost(address, "podigee.io") ||
            IsHost(address, "podigee.com") || IsHost(address, "rtl.de"));

    private static bool IsPublicPodcastMedia(Uri address) => address?.Scheme == "https" && IsDebridPublicLink(address);

    private static string PodcastAudioExtension(string mime) => mime?.ToLowerInvariant() switch
    {
        "audio/mpeg" or "audio/mp3" => ".mp3",
        "audio/mp4" or "audio/x-m4a" => ".m4a",
        "audio/aac" => ".aac",
        "audio/ogg" => ".ogg",
        "audio/wav" or "audio/x-wav" => ".wav",
        _ => null
    };

    private static void AddPublishedAudio(Package package, HashSet<Uri> seen, Uri source, string name, long? size, bool music,
        Uri referrer = null, string publishedExtension = null, bool fromPublisher = false)
    {
        if (source is not { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } ||
            !(music ? IsHost(source, Audiomack) : fromPublisher ? IsPublicPodcastMedia(source) : IsPodcastFeedAddress(source))) return;
        string file = FileNames.Safe(Uri.UnescapeDataString(source.Segments.Last().Trim('/')));
        string extension = FileNames.Category(file) == FileCategory.Audio ? FileNames.Extension(file) : publishedExtension;
        if (extension == null || !seen.Add(source)) return;
        if (string.IsNullOrWhiteSpace(name) && !file.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name = package.Name;
        if (!string.IsNullOrWhiteSpace(name))
            file = FileNames.Safe(name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? name : name + extension);
        package.Files.Add(new DownloadFile
        {
            Url = source, Name = file, Size = size, Category = FileCategory.Audio,
            HttpPolicy = music ? new SavedHttpPolicy(true, false, 0) : null,
            SavedHttpHeaders = music && referrer != null ? new Dictionary<string, string> { ["Referer"] = referrer.AbsoluteUri } : null
        });
    }
}
