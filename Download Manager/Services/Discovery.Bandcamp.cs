using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Bandcamp = "bandcamp.com";
    private static readonly Regex BandcampMusicPage = new(@"\A/(?:album|track)/[a-z0-9_-]+/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BandcampPlayerData = new(
        """\bdata-tralbum\s*=\s*(?:"(?<json>[^"]+)"|'(?<json>[^']+)')""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex BandcampCatalogMarker = new(
        """\bdata-(?:band|tralbum)\s*=""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex BandcampCatalogItems = new(
        """\bdata-client-items\s*=\s*(?:"(?<json>[^"]+)"|'(?<json>[^']+)')""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BandcampEmbedId = new(@"/(?<kind>track|album)=(?<id>[0-9]+)(?=/|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BandcampSavedTrackId = new(
        @"\Abandcamp://(?:album/[0-9]+/)?track/(?<id>[0-9]+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] BandcampFormats = { "mp3-128", "mp3-v0", "flac", "aac-hi" };

    private static bool IsBandcampPage(Uri url) => IsPostVideoAddress(url, Bandcamp) &&
        (BandcampMusicPage.IsMatch(url.AbsolutePath) || url.Host != Bandcamp && url.Host != "www.bandcamp.com" &&
            url.AbsolutePath is "/" or "/music" or "/music/");

    private static bool IsBandcampAudio(Uri uri) => uri is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        (IsHost(uri, "bcbits.com") || IsHost(uri, Bandcamp));

    private static bool IsBandcampArtwork(Uri uri) => IsBandcampAudio(uri) && IsHost(uri, "bcbits.com") &&
        uri.AbsolutePath.StartsWith("/img/", StringComparison.Ordinal) &&
        FileNames.Extension(uri.AbsolutePath).Equals(".jpg", StringComparison.OrdinalIgnoreCase);

    private static bool IsBandcampVideo(Uri uri) => uri is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        (IsBandcampAudio(uri) || IsHost(uri, "23video.com")) &&
        FileNames.Extension(uri.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm";

    private static string BandcampArtworkIdentity(Uri address) =>
        Regex.Replace(address.AbsolutePath, @"_[0-9]+(?=\.jpg\z)", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsBandcampEmbed(Uri source) => IsPostVideoAddress(source, Bandcamp) &&
        source.Host == Bandcamp && source.AbsolutePath.StartsWith("/EmbeddedPlayer/", StringComparison.OrdinalIgnoreCase);

    private static bool IsBandcampReleaseCandidate(Uri source) => IsDebridPublicLink(source) &&
        BandcampMusicPage.IsMatch(source.AbsolutePath);

    private static bool IsBandcampReceipt(Uri source) => source is { Scheme: "https" } && IsPostVideoAddress(source, Bandcamp) &&
        source.AbsolutePath.TrimEnd('/').Equals("/download", StringComparison.OrdinalIgnoreCase) && source.Query.Length > 1;

    private sealed record BandcampMedia(string Title, Uri Address, long Id, string Format);

    private async Task<(Uri Page, string Name, BandcampMedia[] Tracks, Uri Cover, (Uri Address, string Title)[] Videos)>
        ReadBandcampAlbum(Uri source, CancellationToken token,
        long? trackId = null, long? albumId = null)
    {
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadBandcampReleasePage(address, token);
        if (html == null) return default;
        var album = ParseBandcampData(html);
        var current = Map(album, "current");
        bool single = page.AbsolutePath.StartsWith("/track/", StringComparison.OrdinalIgnoreCase);
        long? currentId = Number(current, "id");
        if (albumId.HasValue && (currentId != albumId || !page.AbsolutePath.StartsWith("/album/", StringComparison.OrdinalIgnoreCase)) ||
            single && trackId.HasValue && currentId != trackId) return default;
        long? selectedId = trackId ?? currentId;
        var tracks = new List<BandcampMedia>();
        var videos = new List<(Uri Address, string Title)>();
        var seen = new HashSet<long>();
        foreach (var row in ArdObjects(album, "trackinfo").OrderBy(row => Number(row, "track_num") ?? long.MaxValue))
        {
            long? id = Number(row, "track_id") ?? Number(row, "id");
            if (id is not > 0 || (single || trackId.HasValue) && id != selectedId || !seen.Add(id.Value)) continue;
            string title = FileNames.Safe(WebUtility.HtmlDecode(Get(row, "title") ?? $"Track {id}"));
            if (Uri.TryCreate(page, WebUtility.HtmlDecode(Get(row, "video_mobile_url")), out var video) && IsBandcampVideo(video))
                videos.Add((video, title));
            var files = Map(row, "file");
            if (files == null) continue;
            foreach (string format in BandcampFormats)
            {
                if (!Uri.TryCreate(page, Get(files, format), out var audio) || !IsBandcampAudio(audio)) continue;
                tracks.Add(new BandcampMedia(title, audio, id.Value, format));
            }
        }
        var cover = current == null ? null : AlphaEpisodeAnchors.Matches(html).Cast<Match>()
            .Select(match => match.Groups["attributes"].Value)
            .Where(attributes => ReadHtmlAttribute(attributes, "class").Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
                .Contains("popupImage", StringComparer.OrdinalIgnoreCase))
            .Select(attributes => WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href")))
            .Select(link => Uri.TryCreate(page, link, out var artwork) && IsBandcampArtwork(artwork) ? artwork : null)
            .FirstOrDefault(artwork => artwork != null);
        return (page, FileNames.Safe(WebUtility.HtmlDecode(Get(current, "title") ?? "Bandcamp")), tracks.ToArray(), cover, videos.ToArray());
    }

    private async Task<(Uri Page, string Html)> ReadBandcampReleasePage(Uri address, CancellationToken token)
    {
        if (IsPostVideoAddress(address, Bandcamp)) return await ReadPublicVideoPost(address, Bandcamp, token);
        using var response = await GetFollowing(address, token, (_, uri) =>
        {
            if (uri.Scheme != "https" || !IsBandcampReleaseCandidate(uri) ||
                uri.Host != address.Host && !IsPostVideoAddress(uri, Bandcamp))
                throw new InvalidDataException("The release redirected outside its music site.");
        });
        return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"
            ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
    }

    private static Dictionary<string, object> ParseBandcampData(string html)
    {
        string data = BandcampPlayerData.Match(html).Groups["json"].Value;
        if (data.Length == 0) return null;
        try { return Parse(WebUtility.HtmlDecode(data)); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return null; }
    }

    private async Task<IReadOnlyList<Package>> DiscoverBandcamp(Uri source, string destination, CancellationToken token,
        bool allowBrowser = false)
    {
        if (BandcampShowId(source) is long show)
        {
            var episode = await DiscoverBandcampShow(show, destination, token);
            return episode == null ? null : new[] { episode };
        }
        if (IsBandcampEmbed(source))
        {
            var embedded = await DiscoverBandcampEmbed(source, destination, token);
            return embedded == null ? null : new[] { embedded };
        }
        if (IsBandcampReceipt(source))
        {
            var receipt = await DiscoverBandcampReceipt(source, destination, token, allowBrowser);
            return receipt == null ? null : new[] { receipt };
        }
        if (IsBandcampReleaseCandidate(source))
        {
            try
            {
                var package = await DiscoverBandcampAlbum(source, destination, token);
                return package == null ? null : new[] { package };
            }
            catch (Exception error) when (!IsPostVideoAddress(source, Bandcamp) && !token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
            {
                return null;
            }
        }
        bool customCatalog = IsDebridPublicLink(source) && source.AbsolutePath.TrimEnd('/') == "/music" &&
            !IsPostVideoAddress(source, Bandcamp);
        if (!IsBandcampPage(source) && !customCatalog) return null;

        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Path = "/music", Fragment = "" }.Uri;
        Uri page;
        string html;
        if (customCatalog)
        {
            try
            {
                using var response = await GetFollowing(address, token, (_, target) =>
                {
                    if (target.Scheme != "https" || !IsDebridPublicLink(target) ||
                        target.Host != address.Host || target.AbsolutePath.TrimEnd('/') != "/music")
                        throw new InvalidDataException("The music listing redirected outside its publishing site.");
                });
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return null;
                page = response.RequestMessage.RequestUri;
                html = await ReadText(response.Content, token);
                if (!BandcampCatalogMarker.IsMatch(html) && !BandcampCatalogItems.IsMatch(html)) return null;
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
            {
                return null;
            }
        }
        else (page, html) = await ReadPublicVideoPost(address, Bandcamp, token);
        if (html == null) return null;
        var releases = new List<Package>();
        var seen = new HashSet<Uri>();
        var catalog = ReadProviderJsonObject("{\"items\":" +
            WebUtility.HtmlDecode(BandcampCatalogItems.Match(html).Groups["json"].Value) + "}");
        var links = ArdObjects(catalog, "items").Where(item => Get(item, "type") is "album" or "track")
            .Select(item => Get(item, "page_url"))
            .Concat(AlphaEpisodeAnchors.Matches(html).Cast<Match>()
                .Select(anchor => ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href")));
        foreach (string link in links)
        {
            string href = WebUtility.HtmlDecode(link);
            if (!Uri.TryCreate(page, href, out var uri) ||
                (uri.Host != page.Host && !(customCatalog && IsPostVideoAddress(uri, Bandcamp))) ||
                !IsBandcampReleaseCandidate(uri)) continue;
            var release = new UriBuilder(uri) { Scheme = "https", Port = -1, Query = "", Fragment = "" }.Uri;
            if (seen.Add(release) && await DiscoverBandcampAlbum(release, destination, token) is { } package)
                releases.Add(package);
        }
        return releases.Count == 0 ? null : releases;
    }

    private async Task<Package> DiscoverBandcampReceipt(Uri source, string destination, CancellationToken token,
        bool allowBrowser, string selectedFormat = null)
    {
        var receipt = await DiscoverHttpAttachment(source, source, destination, token, IsBandcampAudio,
            getOnUnsupportedHead: true, allowInline: true);
        if (receipt?.Files.SingleOrDefault() is { } initial && selectedFormat != null && BandcampPurchaseFormat(initial.Url) != selectedFormat)
            receipt = null;
        if (receipt == null)
        {
            Uri address = null;
            try { address = await ReadBandcampReceiptLink(source, selectedFormat, token); }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException or RegexMatchTimeoutException) { }
            if (address != null) receipt = await DiscoverHttpAttachment(source, address, destination, token, IsBandcampAudio,
                getOnUnsupportedHead: true, allowInline: true);
        }
        if (receipt == null && allowBrowser && RequestBrowserLink != null)
        {
            var selected = await RequestBrowserLink(source, token);
            if (!IsBandcampAudio(selected.Address) || IsBandcampReceipt(selected.Address))
                throw new IOException("Select the file download from the Bandcamp receipt page in your browser.");
            receipt = await DiscoverHttpAttachment(source, selected.Address, destination, token, IsBandcampAudio,
                getOnUnsupportedHead: true, allowInline: true);
        }
        if (receipt?.Files.SingleOrDefault() is { } file)
        {
            if (selectedFormat != null && BandcampPurchaseFormat(file.Url) != selectedFormat) return null;
            file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(file.Url.AbsoluteUri);
            file.Url = source;
            file.FFilePage = new PublishedFilePage(Bandcamp, source, null, null) { OriginalFilename = file.Name };
        }
        return receipt;
    }

    private async Task<Uri> ReadBandcampReceiptLink(Uri source, string selectedFormat, CancellationToken token)
    {
        using var response = await GetFollowing(source, token, (_, address) =>
        {
            if (!IsBandcampAudio(address)) throw new InvalidDataException("Bandcamp redirected outside its receipt service.");
        });
        if (!response.IsSuccessStatusCode || !IsBandcampReceipt(response.RequestMessage.RequestUri) ||
            response.Content.Headers.ContentType?.MediaType is not ("text/html" or "application/xhtml+xml")) return null;
        var page = response.RequestMessage.RequestUri;
        var links = AlphaEpisodeAnchors.Matches(await ReadText(response.Content, token)).Cast<Match>()
            .Select(match => WebUtility.HtmlDecode(ReadHtmlAttribute(match.Groups["attributes"].Value, "href")))
            .Select(link => Uri.TryCreate(page, link, out var address) ? address : null)
            .Where(address => IsBandcampAudio(address) && address.AbsolutePath.StartsWith("/download/", StringComparison.OrdinalIgnoreCase) &&
                (selectedFormat == null || BandcampPurchaseFormat(address) == selectedFormat))
            .Distinct().Take(2).ToArray();
        return links.Length == 1 ? links[0] : null;
    }

    private static string BandcampPurchaseFormat(Uri address)
    {
        if (address == null) return null;
        var query = HttpUtility.ParseQueryString(address.Query);
        return (query["enc"] ?? query["format"])?.Trim().ToLowerInvariant() switch
        {
            var format and ("flac" or "mp3-v0" or "mp3-320" or "aac-hi" or "vorbis" or "alac" or "wav" or "aiff") => format,
            _ => null
        };
    }

    private async Task<HttpResponseMessage> OpenBandcampReceipt(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        Task<HttpResponseMessage> Open(Uri address) => GetFollowing(address, token, (request, target) =>
        {
            if (!IsBandcampAudio(target)) throw new InvalidDataException("Bandcamp redirected outside its delivery service.");
            range(request, target);
        });
        var cached = DirectHttpAddress(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery));
        if (IsBandcampAudio(cached))
        {
            var existing = await Open(cached);
            if (existing.IsSuccessStatusCode && !IsUnexpectedHtml(existing, file))
                return RequireSavedDeliverySize(existing, file, "Bandcamp");
            existing.Dispose();
        }
        if (!IsBandcampReceipt(file.Url)) throw new IOException("The original Bandcamp receipt is missing.");
        var renewed = (await DiscoverBandcampReceipt(file.Url, "", token, allowBrowser: true,
            selectedFormat: BandcampPurchaseFormat(cached)))?.Files.SingleOrDefault();
        if (renewed == null || !string.Equals(renewed.Name, file.FFilePage?.OriginalFilename ?? file.Name, StringComparison.OrdinalIgnoreCase) ||
            file.Size is long size && renewed.Size != size ||
            DirectHttpAddress(SavedAccount.ReadProtectedValue(renewed.GeneratedLinkProtectedDelivery)) is not { } delivery)
            throw new IOException("Bandcamp did not return the selected purchase in the saved format.");
        var response = await Open(delivery);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Bandcamp returned a page instead of the purchase.");
        }
        if (response.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = renewed.GeneratedLinkProtectedDelivery;
        return RequireSavedDeliverySize(response, file, "Bandcamp");
    }

    private async Task<Package> DiscoverBandcampEmbed(Uri source, string destination, CancellationToken token)
    {
        var ids = BandcampEmbedId.Matches(Uri.UnescapeDataString(source.AbsolutePath)).Cast<Match>();
        var track = ids.FirstOrDefault(match => match.Groups["kind"].Value.Equals("track", StringComparison.OrdinalIgnoreCase));
        var album = ids.FirstOrDefault(match => match.Groups["kind"].Value.Equals("album", StringComparison.OrdinalIgnoreCase));
        if (!long.TryParse((track ?? album)?.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
            return null;

        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, Bandcamp, token);
        if (html == null) return null;
        var visited = new HashSet<Uri>();
        foreach (Match item in AlphaEpisodeAnchors.Matches(html))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(item.Groups["attributes"].Value, "href"));
            if (!Uri.TryCreate(page, href, out var release) || !IsBandcampReleaseCandidate(release) ||
                track == null && !release.AbsolutePath.StartsWith("/album/", StringComparison.OrdinalIgnoreCase)) continue;
            release = new UriBuilder(release) { Scheme = "https", Port = -1, Query = "", Fragment = "" }.Uri;
            if (!visited.Add(release)) continue;
            try
            {
                var package = await DiscoverBandcampAlbum(release, destination, token, track != null ? id : null, track == null ? id : null);
                if (package != null) return package;
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException) { }
        }
        return null;
    }

    private static string BandcampExtension(string format) => format.StartsWith("mp3", StringComparison.Ordinal) ? ".mp3" :
        format == "flac" ? ".flac" : ".m4a";

    private async Task<Package> DiscoverBandcampAlbum(Uri source, string destination, CancellationToken token,
        long? trackId = null, long? albumId = null)
    {
        var (page, name, tracks, cover, videos) = await ReadBandcampAlbum(source, token, trackId, albumId);
        if (tracks == null || tracks.Length == 0 && videos.Length == 0 && cover == null) return null;
        var package = new Package { Source = page, Name = name, Destination = destination };
        if (tracks.Length == 0 && videos.Length == 0)
            package.Files.Add(new DownloadFile { Name = name + ".jpg", Url = cover, Category = FileCategory.Images });
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var video in videos.GroupBy(item => item.Address).Select(group => group.First()))
        {
            string extension = FileNames.Extension(video.Address.AbsolutePath);
            string filename = video.Title + extension;
            for (int index = 2; !names.Add(filename); index++)
                filename = $"{video.Title} ({index}){extension}";
            package.Files.Add(new DownloadFile
            {
                Name = filename, Url = video.Address, Category = FileCategory.Video,
                SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }
            });
        }
        foreach (var group in tracks.GroupBy(track => track.Id))
        {
            var track = group.First();
            string extension = BandcampExtension(track.Format);
            string filename = track.Title + extension;
            if (!names.Add(filename))
            {
                filename = $"{track.Title} ({track.Id}){extension}";
                names.Add(filename);
            }
            package.Files.Add(new DownloadFile
            {
                Name = filename, Url = page, Category = FileCategory.Audio,
                BandcampTrack = new BandcampTrack(track.Id, track.Format)
            });
        }
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedBandcamp(DownloadFile file, Uri originalSource, string destination,
        CancellationToken token)
    {
        var properties = ReadQueuedProperties(file);
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        if (FileNames.Extension(file.Name).Equals(".mp3", StringComparison.OrdinalIgnoreCase) &&
            Number(properties, "album_track_number") == 0 && Number(properties, "show_numberof_tracks") >= 0 &&
            Number(properties, "content_id") == null && Number(properties, "show_track_number") == null)
        {
            var shows = ReadQueuedStreamPages(file, originalSource, address => BandcampShowId(address).HasValue)
                .Concat(ReadQueuedDescriptorPages(file, address => BandcampShowId(address).HasValue))
                .Select(BandcampShowId).Distinct().Take(2).ToArray();
            if (shows.Length == 1 && shows[0] is long show)
            {
                try { return await ResolveQueuedBandcampEpisode(file, show, token); }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
                { return null; }
            }
        }
        if (file.Size is not > 0 || file.HasEstimatedSize) return null;
        var releases = ReadQueuedStreamPages(file, originalSource, IsBandcampReleaseCandidate)
            .Concat(ReadQueuedDescriptorPages(file, IsBandcampReleaseCandidate))
            .GroupBy(address => (address.Host, address.AbsolutePath.TrimEnd('/'))).Take(2).ToArray();
        var source = releases.Length == 1 ? releases[0].First() : null;
        long? trackId = file.BandcampTrack?.Id ?? Number(properties, "content_id") ?? Number(descriptor, "content_id");
        if (trackId == null &&
            long.TryParse(BandcampSavedTrackId.Match(Get(properties, "LINKDUPEID") ?? "").Groups["id"].Value,
                NumberStyles.None, CultureInfo.InvariantCulture, out long recordedId))
            trackId = recordedId;
        try
        {
            if (source != null)
            {
                var (page, name, tracks, cover, videos) = await ReadBandcampAlbum(source, token, trackId);
                var package = new Package { Source = page, Name = name, Destination = destination };
                if (cover != null && FileNames.Extension(file.Name).Equals(".jpg", StringComparison.OrdinalIgnoreCase))
                {
                    var images = new[] { file.Url, DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")),
                        DirectHttpAddress(Get(properties, "directurl")) }.Where(IsBandcampArtwork).Distinct().Take(2).ToArray();
                    if (images.Length > 1 || images.Length == 1 &&
                        BandcampArtworkIdentity(images[0]) != BandcampArtworkIdentity(cover)) return null;
                    package.Files.Add(new DownloadFile
                    {
                        Name = file.Name, Url = images.FirstOrDefault() ?? cover, Category = FileCategory.Images
                    });
                    return await MatchQueuedPublishedMedia(file, package, IsBandcampArtwork, token);
                }
                if (FileNames.Category(file.Name) == FileCategory.Video)
                {
                    var original = new[] { file.Url, DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")) }
                        .Where(IsBandcampVideo).Distinct().Take(2).ToArray();
                    if (original.Length > 1) return null;
                    foreach (var video in videos ?? Array.Empty<(Uri Address, string Title)>())
                    {
                        if (original.Length == 1 && video.Address.GetLeftPart(UriPartial.Path) !=
                            original[0].GetLeftPart(UriPartial.Path)) continue;
                        package.Files.Add(new DownloadFile
                        {
                            Name = video.Title + FileNames.Extension(video.Address.AbsolutePath),
                            Url = video.Address, Category = FileCategory.Video
                        });
                    }
                    return await MatchQueuedPublishedMedia(file, package, IsBandcampVideo, token,
                        requireName: original.Length == 0 && !trackId.HasValue);
                }
                foreach (var track in tracks ?? Array.Empty<BandcampMedia>())
                {
                    string extension = BandcampExtension(track.Format);
                    if (!FileNames.Extension(file.Name).Equals(extension, StringComparison.OrdinalIgnoreCase)) continue;
                    if (file.BandcampTrack is { } saved && track.Format != saved.Format) continue;
                    if (!trackId.HasValue && !string.Equals(file.Name, track.Title + extension, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(file.Name, $"{track.Title} ({track.Id}){extension}", StringComparison.OrdinalIgnoreCase))
                        continue;
                    package.Files.Add(new DownloadFile
                    {
                        Name = file.Name, Url = track.Address, Category = FileCategory.Audio,
                        BandcampTrack = new BandcampTrack(track.Id, track.Format)
                    });
                }
                if (await MatchQueuedPublishedMedia(file, package, IsBandcampAudio, token) is { } match)
                {
                    match.Url = page;
                    match.SavedHttpHeaders = null;
                    return match;
                }
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        { }
        var receipts = ReadQueuedStreamPages(file, originalSource, IsBandcampReceipt)
            .Concat(ReadQueuedDescriptorPages(file, IsBandcampReceipt)).Distinct().Take(2).ToArray();
        var receipt = receipts.Length == 1 ? receipts[0] : null;
        if (receipt != null)
        {
            try
            {
                var retained = DirectHttpAddress(Get(properties, "directurl") ?? Get(descriptor, "directurl")) ?? file.Url;
                var purchase = await DiscoverBandcampReceipt(receipt, destination, token, allowBrowser: false,
                    selectedFormat: BandcampPurchaseFormat(retained));
                var candidate = purchase?.Files.SingleOrDefault();
                if (candidate?.Name == file.Name && MatchesQueuedMetadata(file, candidate, null))
                {
                    candidate.Checksum = ReadQueuedChecksum(file);
                    candidate.RelativeFolder = file.RelativeFolder;
                    return candidate;
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
            { }
        }
        var address = Uri.TryCreate(Get(properties, "directurl") ?? Get(descriptor, "directurl"), UriKind.Absolute, out var direct) && IsBandcampAudio(direct)
            ? direct : IsBandcampAudio(file.Url) && !IsBandcampPage(file.Url) && !IsBandcampReceipt(file.Url) ? file.Url : null;
        if (address == null || FileNames.Category(file.Name) != FileCategory.Audio) return null;
        var cached = new Package { Source = source ?? new Uri("https://bandcamp.com/") };
        cached.Files.Add(new DownloadFile { Name = file.Name, Url = address, Category = FileCategory.Audio });
        return await MatchQueuedPublishedMedia(file, cached, IsBandcampAudio, token);
    }

    private async Task<HttpResponseMessage> OpenBandcamp(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        Uri page;
        BandcampMedia track;
        if (BandcampShowId(file.Url) is long show)
        {
            page = BandcampShowPage(show);
            track = ReadBandcampEpisode(await ReadBandcampShow(show, token), show);
        }
        else
        {
            var album = await ReadBandcampAlbum(file.Url, token);
            page = album.Page;
            track = album.Tracks?.SingleOrDefault(candidate => candidate.Id == file.BandcampTrack.Id &&
                candidate.Format == file.BandcampTrack.Format);
        }
        if (track == null || track.Id != file.BandcampTrack.Id || track.Format != file.BandcampTrack.Format)
            throw new IOException("Bandcamp did not publish the saved track in the selected format.");
        var response = await GetFollowing(track.Address, token, (request, address) =>
        {
            if (!IsBandcampAudio(address)) throw new InvalidDataException("The track redirected outside Bandcamp's delivery service.");
            request.Headers.Referrer = page;
            range(request, address);
        });
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is { } media &&
            !media.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) && media != "application/octet-stream")
        {
            using (response) throw new IOException("Bandcamp returned a page instead of the track.");
        }
        return response;
    }
}
