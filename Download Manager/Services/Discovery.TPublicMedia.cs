using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex TedTalk = Route(@"/talks/(?:lang/[a-z-]+/)?(?<value>[a-z0-9_-]+)");
    private static readonly Regex TedList = Route(@"/playlists/[0-9]+/[a-z0-9_-]+");
    private static readonly Regex Tf1Video = Route(@"/(?:[^/]+/)+videos/[a-z0-9_-]+\.html");
    private static readonly Regex TNextState = new("""
        <script\b(?=[^>]*\bid\s*=\s*["']__NEXT_DATA__["'])[^>]*>\s*(?<value>\{.*?)</script\s*>
        """, RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex TPlayerId = new("""
        ["'](?:videoId|mediaId|video_id|watId)["']\s*:\s*["']?(?<value>[0-9]{4,20})\b
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TMediaFragment = new(@"\A#media-(?<value>[a-z0-9_-]+)\z", RegexOptions.IgnoreCase);
    private static readonly Regex YouTubeVideoKey = new(@"\A[a-zA-Z0-9_-]{11}\z");
    private static readonly Regex YoutubeRenderer = new("""
        ["'](?:videoId|contentId)["']\s*:\s*["'](?<value>[a-zA-Z0-9_-]{11})["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex YoutubePlayerStart = new(@"\bytInitialPlayerResponse\s*=\s*", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex YoutubeCaptionTranslation = new(
        @"\A#media-youtube-caption-[a-f0-9]{24}-to-(?<value>[a-z0-9-]{1,40})\z", RegexOptions.CultureInvariant);
    private static readonly Regex YoutubeCaptionLanguage = new(@"\A[a-zA-Z0-9]+(?:-[a-zA-Z0-9]+)*\z", RegexOptions.CultureInvariant);
    private static readonly Regex YoutubeThumbnailPath = new(
        @"\A/(?:vi|vi_webp)/(?<id>[a-zA-Z0-9_-]{11})/(?<quality>maxresdefault|hqdefault|mqdefault|default)\.(?<type>jpg|webp)\z",
        RegexOptions.CultureInvariant);

    private sealed record TMediaOption(string Key, Uri Address, string Extension, long? Size, DashTrack Track = null,
        YoutubeCaption Caption = null, bool AudioOnly = false);

    private sealed record YoutubeCaption(string Language, string Kind, string Name, string SourceLanguage = null);

    private static bool IsTedTalk(Uri source) => IsPostVideoAddress(source, "ted.com") && TedTalk.IsMatch(source.AbsolutePath);
    private static bool IsTf1Video(Uri source) => IsPostVideoAddress(source, "tf1.fr") && Tf1Video.IsMatch(source.AbsolutePath);

    private static bool IsYoutubeWeb(Uri source) =>
        IsPostVideoAddress(source, "youtube.com") || IsPostVideoAddress(source, "youtube-nocookie.com") ||
        IsPostVideoAddress(source, "youtu.be") || IsPostVideoAddress(source, "youtube.googleapis.com");

    private static string YoutubeMediaId(Uri source)
    {
        if (!IsYoutubeWeb(source)) return null;
        var parts = source.AbsolutePath.Trim('/').Split('/');
        string id = source.Host == "youtu.be" ? parts.FirstOrDefault() :
            parts.Length == 2 && parts[0] is "embed" or "shorts" or "live" or "v" ? parts[1] :
            HttpUtility.ParseQueryString(source.Query)["v"];
        return id != null && YouTubeVideoKey.IsMatch(id) ? id : null;
    }

    private static Dictionary<string, object> ReadTNextState(string html)
    {
        var value = TNextState.Match(html).Groups["value"].Value;
        return value.Length > 0 ? ReadProviderJsonObject(value) : null;
    }

    private async Task<(Uri Page, string Title, List<TMediaOption> Options, Uri External)> ReadTedMedia(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), "ted.com", token);
        if (html == null) return default;
        var props = Map(Map(ReadTNextState(html), "props"), "pageProps");
        var data = Map(props, "videoData");
        var player = Map(data, "videoPlayerData");
        if (player == null && Get(data, "playerData") is { Length: > 0 } encoded)
            player = ReadProviderJsonObject(encoded);
        string title = FileNames.Safe(Get(data, "title") ?? EGalleryTitle(page, html));
        var options = new List<TMediaOption>();
        var unique = new HashSet<Uri>();
        foreach (var row in ArdObjects(Map(player, "resources"), "h264"))
        {
            var address = ReadMediaLink(page, Get(row, "file"));
            if (!IsPublishedFileDelivery(address) || !address.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                !unique.Add(address)) continue;
            string bitrate = Get(row, "bitrate");
            string key = bitrate != null && SaveTvId.IsMatch(bitrate) ? "video-" + bitrate : "video-" + options.Count;
            options.Add(new TMediaOption(key, address, ".mp4", Number(row, "size")));
        }
        var hls = Map(player, "hls");
        var playlist = ReadMediaLink(page, Get(hls, "stream") ?? Get(hls, "url"));
        if (IsPublishedFileDelivery(playlist) && IsPlaylist(playlist))
            options.Add(new TMediaOption("hls", playlist, ".mp4", null));
        var audio = ReadMediaLink(page, Get(Map(player, "downloads"), "audio") ?? Get(Map(data, "downloads"), "audio"));
        if (IsPublishedFileDelivery(audio) && audio.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
            options.Add(new TMediaOption("audio", audio, ".mp3", null));
        foreach (var item in IJsonObjects(player))
        {
            string language = Get(item, "languageCode") ?? Get(item, "language");
            var captions = ReadMediaLink(page, Get(item, "subtitleUrl") ?? Get(item, "vtt"));
            if (language == null || !Regex.IsMatch(language, @"\A[a-z-]{2,16}\z", RegexOptions.IgnoreCase) ||
                !IsPublishedFileDelivery(captions) || !captions.AbsolutePath.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase) || !unique.Add(captions)) continue;
            options.Add(new TMediaOption("captions-" + language, captions, ".vtt", null));
        }
        foreach (var row in SMediaCandidates(page, html, false, true))
        {
            string extension = FileNames.Extension(row.Address.AbsolutePath).ToLowerInvariant();
            if (extension is not (".mp4" or ".mp3") || !unique.Add(row.Address)) continue;
            options.Add(new TMediaOption("public-" + options.Count, row.Address, extension, null));
        }
        var external = Map(player, "external");
        var target = ReadMediaLink(page, Get(external, "uri"));
        if (target == null && string.Equals(Get(external, "service"), "youtube", StringComparison.OrdinalIgnoreCase) &&
            Get(external, "code") is { } externalId && YouTubeVideoKey.IsMatch(externalId)) target = new Uri("https://www.youtube.com/watch?v=" + externalId);
        return (page, title, options, target);
    }

    private async Task<IReadOnlyList<Package>> DiscoverTed(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "ted.com")) return null;
        if (expand && TedList.IsMatch(source.AbsolutePath))
        {
            var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), "ted.com", token);
            if (html == null) return null;
            var playlist = Map(Map(Map(ReadTNextState(html), "props"), "pageProps"), "playlist");
            var candidates = SPageLinks(page, html).Concat(ArdObjects(Map(playlist, "videos"), "nodes")
                .Select(row => ReadMediaLink(page, Get(row, "canonicalUrl"))));
            return await DiscoverBundleTargets(candidates.Where(IsTedTalk).Select(link => new UriBuilder(link) { Query = "", Fragment = "" }.Uri),
                destination, token);
        }
        if (!IsTedTalk(source)) return null;
        var (publication, title, list, external) = await ReadTedMedia(source, token);
        if (list == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = title };
        foreach (var item in list.GroupBy(option => option.Key).Select(group => group.First()))
        {
            var stable = new UriBuilder(publication) { Fragment = "media-" + item.Key }.Uri;
            if (item.Key == "hls")
            {
                if (list.Any(option => option.Extension == ".mp4" && option.Key != "hls")) continue;
                if (await DiscoverHlsPackage(stable, item.Address, title, destination, token, publication) is { } stream)
                    package.Files.AddRange(stream.Files);
            }
            else AddEGalleryFile(package, stable, title + " - " + item.Key + item.Extension, item.Size);
        }
        if (package.Files.Count > 0) return new[] { package };
        return external == null ? null : await DiscoverBundleTargets(new[] { external }, destination, token);
    }

    private static bool IsTf1Dash(Uri address) => IsPublishedFileDelivery(address) && address.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);

    private async Task<(Uri Page, Uri Address, string Title)> ReadTf1Media(Uri source, CancellationToken token, bool dash = false)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), "tf1.fr", token);
        if (html == null) return default;
        string title = EGalleryTitle(page, html);
        Uri ReadDash(Uri origin, string markup) => SMediaScriptUrl.Matches(markup).Cast<Match>()
            .Select(match => ReadMediaLink(origin, SMediaJsValue(match))).FirstOrDefault(IsTf1Dash);
        var published = dash ? ReadDash(page, html) :
            SMediaCandidates(page, html, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address ?? ReadDash(page, html);
        if (published != null) return (page, published, title);
        string id = FilePageValue(TPlayerId, html);
        if (id.Length == 0) return default;
        var endpoint = new Uri("https://www.tf1.fr/get/webhtml/" + id);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Referrer = page;
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return default;
        string text = await ReadText(response.Content, token);
        if (text.TrimStart().StartsWith("{", StringComparison.Ordinal))
        {
            var data = ReadProviderJsonObject(text);
            if (IsArchiveFlagSet(Get(data, "drm")) || IsArchiveFlagSet(Get(data, "geoblocked")) ||
                !string.IsNullOrWhiteSpace(Get(data, "blockReason"))) return default;
        }
        var media = dash ? ReadDash(endpoint, text) :
            SMediaCandidates(endpoint, text, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address ?? ReadDash(endpoint, text);
        return (page, media, title);
    }

    internal const string YouTube = "youtube.com";
    private static readonly Uri YoutubeOrigin = new("https://www.youtube.com/");
    private static readonly Regex YoutubeSignedIn = new(
        """["']LOGGED_IN["']\s*:\s*true\b""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static CookieContainer YoutubeSession(SavedAccount account)
    {
        string secret = account?.Secret();
        if (account is not { Enabled: true, Provider: YouTube } || string.IsNullOrWhiteSpace(secret) ||
            !IsAbbyWintersCookie(secret) && !secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            throw new InvalidDataException("Enter browser session cookies for the YouTube account.");
        var jar = new CookieContainer();
        ImportTakefileSession(jar, YoutubeOrigin, secret, YouTube);
        return jar;
    }

    private async Task CheckYoutubeAccount(SavedAccount account, CancellationToken token)
    {
        var (_, html) = await ReadScopedMemberPage(YoutubeOrigin, new Uri(YoutubeOrigin, "feed/subscriptions"),
            YoutubeSession(account), token, siteName: YouTube);
        if (!YoutubeSignedIn.IsMatch(html)) throw new InvalidDataException("YouTube did not confirm the saved browser session.");
        account.EngineStatus = "Browser session";
    }

    private async Task<(Uri Page, string Html)> ReadYoutubePage(Uri source, SavedAccount account, CancellationToken token)
    {
        if (account == null) return await ReadPublicVideoPost(source, YouTube, token);
        var path = new Uri(YoutubeOrigin, source.PathAndQuery);
        return await ReadScopedMemberPage(YoutubeOrigin, path, YoutubeSession(account), token, siteName: YouTube);
    }

    private async Task<(Uri Page, string Title, List<TMediaOption> Options, Uri Dash)> ReadYoutubePublic(Uri source, CancellationToken token,
        SavedAccount account = null, string captionTranslation = null)
    {
        string id = YoutubeMediaId(source);
        if (id == null) return default;
        var watch = new Uri("https://www.youtube.com/watch?v=" + id);
        var (page, html) = await ReadYoutubePage(watch, account, token);
        if (html == null) return default;
        var marker = YoutubePlayerStart.Match(html);
        var options = new List<TMediaOption>();
        string title = EGalleryTitle(page, html);
        if (!marker.Success) return (page, title, options, null);
        string payload = FindTJsonObject(html, marker.Index + marker.Length);
        if (payload == null) return (page, title, options, null);
        var data = ReadProviderJsonObject(payload);
        if (!string.Equals(Get(Map(data, "playabilityStatus"), "status"), "OK", StringComparison.Ordinal)) return (page, title, options, null);
        var details = Map(data, "videoDetails");
        if (Get(details, "videoId") is { Length: > 0 } actual && actual != id) return (page, title, options, null);
        title = FileNames.Safe(Get(details, "title") ?? title);
        var streaming = Map(data, "streamingData");
        var formats = ArdObjects(streaming, "formats").Select(row => (Row: row, Adaptive: false))
            .Concat(ArdObjects(streaming, "adaptiveFormats").Select(row => (Row: row, Adaptive: true)));
        foreach (var (row, adaptive) in formats)
        {
            string code = Get(row, "itag");
            var address = ReadMediaLink(page, Get(row, "url"));
            if (code == null || !SaveTvId.IsMatch(code) || address?.Scheme != Uri.UriSchemeHttps ||
                !IsPostVideoAddress(address, "googlevideo.com") ||
                IsArchiveFlagSet(Get(row, "drm"))) continue;
            string mime = Get(row, "mimeType") ?? "";
            string extension = mime.StartsWith("video/webm", StringComparison.Ordinal) ? ".webm" :
                mime.StartsWith("video/mp4", StringComparison.Ordinal) ? ".mp4" :
                mime.StartsWith("audio/mp4", StringComparison.Ordinal) ? ".m4a" :
                mime.StartsWith("audio/webm", StringComparison.Ordinal) ? ".webm" : null;
            if (extension == null) continue;
            long? size = Number(row, "contentLength");
            var track = adaptive ? ReadYoutubeIndexedTrack(page, address, id, code, mime, size, row) : null;
            options.Add(new TMediaOption("youtube-" + code, address, extension, size, track,
                AudioOnly: mime.StartsWith("audio/", StringComparison.Ordinal)));
        }
        foreach (var row in ArdObjects(Map(details, "thumbnail"), "thumbnails"))
        {
            var address = ReadMediaLink(page, Get(row, "url"));
            string key = YoutubeThumbnailKey(address, id);
            if (key != null) options.Add(new TMediaOption(key, address, FileNames.Extension(address.AbsolutePath), null));
        }
        var captionList = Map(Map(data, "captions"), "playerCaptionsTracklistRenderer");
        string requestedTarget = captionTranslation ?? FilePageValue(YoutubeCaptionTranslation, source.Fragment);
        string target = requestedTarget.Length is > 0 and <= 40 && YoutubeCaptionLanguage.IsMatch(requestedTarget)
            ? ArdObjects(captionList, "translationLanguages").Select(row => Get(row, "languageCode"))
                .FirstOrDefault(code => string.Equals(code, requestedTarget, StringComparison.OrdinalIgnoreCase))
            : null;
        foreach (var row in ArdObjects(captionList, "captionTracks"))
        {
            var address = ReadMediaLink(page, Get(row, "baseUrl"));
            if (!IsPostVideoAddress(address, YouTube) || address.Scheme != Uri.UriSchemeHttps ||
                !address.IsDefaultPort || address.AbsolutePath is not ("/api/timedtext" or "/timedtext")) continue;
            var query = HttpUtility.ParseQueryString(address.Query);
            if (query["v"] != id || query["tlang"] != null || query["fmt"] is not (null or "srv1" or "srv3")) continue;
            string language = Get(row, "languageCode");
            string kind = Get(row, "kind") ?? "";
            string name = Get(Map(row, "name"), "simpleText") ?? "";
            if (language is not { Length: > 0 and <= 40 } || kind is not ("" or "asr") || name.Length > 256) continue;
            string key = "youtube-caption-" + MediaIdentity(language + "\n" + kind + "\n" + name).Substring(0, 24).ToLowerInvariant();
            options.Add(new TMediaOption(key, address, ".srt", null, Caption: new YoutubeCaption(language, kind, name)));
            if (target != null && !string.Equals(target, language, StringComparison.OrdinalIgnoreCase) && ArdFlag(row, "isTranslatable"))
            {
                var translated = new UriBuilder(address)
                {
                    Query = address.Query.TrimStart('?') + "&tlang=" + Uri.EscapeDataString(target)
                }.Uri;
                options.Add(new TMediaOption(key + "-to-" + target.ToLowerInvariant(), translated, ".srt", null,
                    Caption: new YoutubeCaption(target, kind, name, language)));
            }
        }
        var dash = ReadMediaLink(page, Get(streaming, "dashManifestUrl"));
        if (!IsPostVideoAddress(dash, "googlevideo.com") &&
            !(IsPostVideoAddress(dash, YouTube) && dash.AbsolutePath.StartsWith("/api/manifest/dash/", StringComparison.Ordinal))) dash = null;
        return (page, title, options, dash);
    }

    private const string YoutubeIndexedFragment = "#media-youtube-indexed";

    private static string YoutubeThumbnailKey(Uri address, string videoId)
    {
        if (!IsPostVideoAddress(address, "ytimg.com") || address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort)
            return null;
        var match = YoutubeThumbnailPath.Match(address.AbsolutePath);
        return match.Success && match.Groups["id"].Value == videoId
            ? "youtube-image-" + match.Groups["quality"].Value + "-" + match.Groups["type"].Value
            : null;
    }

    private static string LegacyYoutubeThumbnailKey(string variant) => variant switch
    {
        "IMAGE_LQ" => "youtube-image-default-jpg",
        "IMAGE_MQ" => "youtube-image-mqdefault-jpg",
        "IMAGE_HQ" => "youtube-image-hqdefault-jpg",
        "IMAGE_MAX" => "youtube-image-maxresdefault-jpg",
        _ => null
    };

    internal static bool IsYoutubeCaption(Uri page) => YoutubeMediaId(page) != null &&
        page.Fragment.StartsWith("#media-youtube-caption-", StringComparison.Ordinal);

    private static DashTrack ReadYoutubeIndexedTrack(Uri page, Uri address, string videoId, string itag, string mime, long? size,
        Dictionary<string, object> row)
    {
        bool audio = mime.StartsWith("audio/mp4; codecs=\"mp4a.", StringComparison.Ordinal);
        if ((!audio && !mime.StartsWith("video/mp4; codecs=\"avc1.", StringComparison.Ordinal) &&
             !mime.StartsWith("video/mp4; codecs=\"avc3.", StringComparison.Ordinal)) ||
            !TryReadYoutubeRange(row, "initRange", out long initStart, out long initEnd) || initStart != 0 ||
            !TryReadYoutubeRange(row, "indexRange", out long indexStart, out long indexEnd) ||
            initEnd >= indexStart || initEnd >= 1024 * 1024 || indexEnd - indexStart >= 1024 * 1024 ||
            size is not long length || length <= indexEnd)
            return null;
        var initialization = new MediaPart(address, initStart, initEnd + 1, Referrer: page, Configure: ScopeYoutubeIndexedTrack);
        var index = new MediaPart(address, indexStart, indexEnd - indexStart + 1, Referrer: page, Configure: ScopeYoutubeIndexedTrack);
        string identity = FormattableString.Invariant($"youtube:{videoId}:{itag}:{length}:{initEnd}:{indexStart}:{indexEnd}");
        return new DashTrack(itag, audio, false, Number(row, "bitrate").GetValueOrDefault(), "",
            new MediaSequence(new[] { initialization }, identity, true), index);
    }

    private static void ScopeYoutubeIndexedTrack(HttpRequestMessage request, Uri target)
    {
        if (target.Scheme != Uri.UriSchemeHttps || !IsPostVideoAddress(target, "googlevideo.com"))
            throw new InvalidDataException("The selected YouTube track redirected outside its delivery service.");
    }

    private static bool TryReadYoutubeRange(Dictionary<string, object> row, string name, out long start, out long end)
    {
        var range = Map(row, name);
        start = Number(range, "start") ?? -1;
        end = Number(range, "end") ?? -1;
        return start >= 0 && end >= start;
    }

    private async Task<MediaSequence> ResolveYoutubeIndexedSequence(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var selected = SelectBoundProviderAccount(file, account, YouTube);
        var (_, _, options, _) = await ReadYoutubePublic(file.Url, token, selected);
        var video = FindYoutubeIndexedTrack(options, file.Dash.Video, audio: false)?.Track;
        var audio = FindYoutubeIndexedTrack(options, file.Dash.Audio, audio: true)?.Track;
        if (video == null || audio == null) throw new IOException("YouTube did not renew both selected MP4 tracks.");
        var videoSequence = await ResolveDashTrack(video, token);
        var audioSequence = await ResolveDashTrack(audio, token);
        return CombineMediaSequences(videoSequence, audioSequence);
    }

    private static TMediaOption FindYoutubeIndexedTrack(List<TMediaOption> options, string id, bool audio)
    {
        var matches = options?.Where(option => option.Track is { } track && track.Audio == audio && track.Id == id)
            .GroupBy(option => option.Address.AbsoluteUri, StringComparer.Ordinal).Take(2).ToArray();
        return matches?.Length == 1 ? matches[0].First() : null;
    }

    private static string ReadLegacyYoutubeTrack(Dictionary<string, object> track, string id)
    {
        string video = Get(track, "videoID");
        if (video != id || IsArchiveFlagSet(Get(track, "drc")) || !string.IsNullOrWhiteSpace(Get(track, "lngId"))) return null;
        return YoutubeDeliveryItag(DirectHttpAddress(Get(track, "baseUrl")));
    }

    private static string YoutubeDeliveryItag(Uri address)
    {
        if (!IsPostVideoAddress(address, "googlevideo.com")) return null;
        string itag = HttpUtility.ParseQueryString(address.Query)["itag"];
        return SaveTvId.IsMatch(itag ?? "") ? itag : null;
    }

    private static TMediaOption FindYoutubeDelivery(List<TMediaOption> options, string key)
    {
        var matches = options?.Where(option => option.Key == key)
            .GroupBy(option => option.Address.AbsoluteUri, StringComparer.Ordinal).Take(2).ToArray();
        return matches?.Length == 1 ? matches[0].First() : null;
    }

    private static string FindTJsonObject(string text, int start)
    {
        while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
        if (start >= text.Length || text[start] != '{') return null;
        bool quoted = false, escaped = false;
        int depth = 0;
        for (int i = start; i < text.Length && i - start < 8 * 1024 * 1024; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return text.Substring(start, i - start + 1);
        }
        return null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverYoutubeNative(Uri source, string destination, bool expand,
        CancellationToken token, SavedAccount account = null, bool restoring = false)
    {
        if (!IsYoutubeWeb(source) || account != null && account is not { Enabled: true, Provider: YouTube }) return null;
        string id = YoutubeMediaId(source);
        string list = HttpUtility.ParseQueryString(source.Query)["list"];
        bool hasPlaylist = list != null && Regex.IsMatch(list, @"\A[a-zA-Z0-9_-]{2,128}\z");
        if (expand && id == null && (hasPlaylist || source.AbsolutePath != "/"))
        {
            var browse = hasPlaylist ? new Uri(YoutubeOrigin, "playlist?list=" + list) : JPublicAddress(source);
            if (!IsPostVideoAddress(browse, "youtube.com")) return null;
            var (_, html) = await ReadYoutubePage(browse, account, token);
            if (html == null) return null;
            var ids = YoutubeRenderer.Matches(html).Cast<Match>().Select(match => match.Groups["value"].Value).Distinct();
            var children = new List<Package>();
            foreach (string key in ids.Take(500))
            {
                var video = new Uri(YoutubeOrigin, "watch?v=" + key);
                var discovered = await DiscoverYoutubeNative(video, destination, false, token, account);
                if (discovered != null) children.AddRange(discovered);
            }
            return children;
        }
        if (id == null) return null;
        var (page, title, options, dash) = await ReadYoutubePublic(source, token, account);
        if (options == null) return null;
        var result = new Package { Source = source, Destination = destination, Name = title, Account = account };
        bool forceDash = source.Fragment == "#media-youtube-dash";
        if (forceDash || dash != null && options.All(option => option.AudioOnly || option.Caption != null ||
            option.Key.StartsWith("youtube-image-", StringComparison.Ordinal)))
        {
            if (dash == null) return null;
            var stable = new UriBuilder(page) { Fragment = "media-youtube-dash" }.Uri;
            var streams = await DiscoverDashPackage(stable, dash, title, destination, token);
            if (streams == null && forceDash) return null;
            if (streams != null) result.Files.AddRange(streams.Files);
        }
        if (!forceDash)
        {
            var variants = options.GroupBy(option => option.Key).Select(group => group.First()).ToArray();
            foreach (var variant in variants)
            {
                var address = new UriBuilder(page) { Fragment = "media-" + variant.Key }.Uri;
                string label = variant.Caption is { } caption
                    ? (caption.Name.Length == 0 ? caption.Language : caption.Name) + (caption.Kind == "asr" ? " (auto)" : "")
                    : variant.Key.Substring(8);
                AddEGalleryFile(result, address, title + " - " + label + variant.Extension, variant.Size);
                if (variant.Caption != null)
                {
                    result.Files.Last().Category = FileCategory.Subtitles;
                    result.Files.Last().ConvertArdSubtitle = true;
                }
                else if (variant.AudioOnly) result.Files.Last().Category = FileCategory.Audio;
            }

            var audio = variants.Select(option => option.Track).Where(track => track?.Audio == true)
                .OrderByDescending(track => track.Bandwidth).FirstOrDefault();
            if (audio != null)
            {
                var stable = new UriBuilder(page) { Fragment = YoutubeIndexedFragment.Substring(1) }.Uri;
                foreach (var video in variants.Select(option => option.Track).Where(track => track?.Audio == false))
                {
                    result.Files.Add(new DownloadFile
                    {
                        Name = title + " - " + video.Id + "+" + audio.Id + ".mp4", Url = stable,
                        Category = FileCategory.Video, Dash = new DashFile(stable, video.Id, audio.Id)
                    });
                }
            }
        }
        if (result.Files.Count == 0 || !restoring && !result.Files.Any(file => file.Category == FileCategory.Video)) return null;
        foreach (var file in result.Files) BindFileToAccount(file, account);
        return new[] { result };
    }

    private async Task<Package> DiscoverTf1(Uri source, string destination, CancellationToken token, bool dash = false)
    {
        if (!IsTf1Video(source)) return null;
        var (page, address, title) = await ReadTf1Media(source, token, dash);
        if (address == null) return null;
        var stable = new UriBuilder(page) { Fragment = "media-tf1" }.Uri;
        if (IsTf1Dash(address)) return await DiscoverDashPackage(stable, address, title, destination, token);
        if (IsPlaylist(address)) return await DiscoverHlsPackage(stable, address, title, destination, token, page);
        var package = new Package { Source = page, Destination = destination, Name = title };
        AddEGalleryFile(package, stable, title + FileNames.Extension(address.AbsolutePath));
        return package;
    }

    private async Task<Uri> RenewTPublicMedia(Uri source, CancellationToken token, SavedAccount account = null, bool requiresAccount = false)
    {
        string key = FilePageValue(TMediaFragment, source.Fragment);
        if (YoutubeMediaId(source) != null && requiresAccount && account is not { Enabled: true, Provider: YouTube })
            throw new IOException("Select the saved YouTube account for this video.");
        Uri media = IsTedTalk(source) ? (await ReadTedMedia(source, token)).Options?.FirstOrDefault(option => option.Key == key)?.Address :
            IsTf1Video(source) ? (await ReadTf1Media(source, token)).Address :
            FindYoutubeDelivery((await ReadYoutubePublic(source, token, requiresAccount ? account : null)).Options, key)?.Address;
        return media ?? throw new IOException("The provider did not renew this media rendition.");
    }

    private async Task<DownloadFile> ResolveQueuedTPublicMedia(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != YouTube ||
            saved.Dash != null && saved.EngineHost != "tf1fr" || saved.Hds != null) return null;
        bool IsItem(Uri address) => saved.EngineHost switch
        {
            "tedcom" => IsTedTalk(address),
            "tf1fr" => IsTf1Video(address),
            _ => false
        };
        var page = IsItem(saved.Url) ? saved.Url : IsItem(source) ? source : null;
        if (saved.EngineHost == "tf1fr")
        {
            var retained = ReadQueuedStreamPages(saved, source, IsItem)
                .Concat(ReadQueuedDescriptorPages(saved, IsItem))
                .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
            if (retained.Length != 1) return null;
            var selectors = retained[0].Where(address => TMediaFragment.IsMatch(address.Fragment))
                .Select(address => address.Fragment).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            if (selectors.Length > 1) return null;
            page = retained[0].FirstOrDefault(address => address.Fragment == selectors.FirstOrDefault()) ?? retained[0].First();
        }
        if (page == null) return null;
        IReadOnlyList<Package> packages = saved.EngineHost switch
        {
            "tedcom" => await DiscoverTed(page, destination, false, token),
            "tf1fr" => new[] { await DiscoverTf1(page, destination, token, dash: saved.Dash != null) },
            _ => null
        };
        if (saved.EngineHost == "tf1fr" && packages?.SingleOrDefault() is { } tf1)
        {
            if (tf1.Files.Any(file => !IsTf1Video(file.Url) ||
                !string.Equals(file.Url.AbsolutePath.TrimEnd('/'), page.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal))) return null;
            if (tf1.Files.Any(file => file.Dash != null)) return MatchQueuedDashTracks(saved, tf1);
            if (saved.Hls == null && TryRestoreRetainedHls(saved, tf1, out var restored)) return restored;
        }
        if (saved.Dash != null) return null;
        var matches = packages?.Where(package => package != null).SelectMany(package => package.Files)
            .Where(file => IsItem(file.Url) && (!TMediaFragment.IsMatch(page.Fragment) || page.Fragment == file.Url.Fragment) &&
                (saved.Hls?.Variant is { } variant ? file.Hls?.Variant == variant :
                    string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Hls != null)
        {
            current.Checksum = ReadQueuedChecksum(saved);
            return current;
        }
        if (current.Size.HasValue && IsItem(saved.Url)) return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        return await ProbeQueuedFile(saved, current, async (file, range, cancel) =>
            await OpenKFileDelivery(file, await RenewTPublicMedia(file.Url, cancel, account, file.RequiresAccount), range, cancel, file.Url),
            token, !IsItem(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private sealed record SavedYoutubeSelection(Uri Page, Dictionary<string, object> Video,
        Dictionary<string, object> Audio, Dictionary<string, object> Variant, Dictionary<string, object> Data);

    private static SavedYoutubeSelection ReadSavedYoutubeSelection(DownloadFile saved, Uri source)
    {
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        Dictionary<string, object> StoredTrack(string key) =>
            Map(properties, key) ?? Map(descriptor, key) ??
            ReadProviderJsonObject(Get(properties, key) ?? Get(descriptor, key));
        var storedVideo = saved.Dash == null ? StoredTrack("YT_STREAM_DATA_VIDEO") : null;
        var storedAudio = saved.Dash == null ? StoredTrack("YT_STREAM_DATA_AUDIO") : null;
        var storedData = StoredTrack("YT_STREAM_DATA_DATA");
        var variant = StoredTrack("YT_VARIANT");
        var videos = new[] { "URL", "url", "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER", "mainlink" }
            .SelectMany(key => new[] { Get(descriptor, key), Get(properties, key) }).Select(DirectHttpAddress)
            .Prepend(saved.Url).Prepend(source).Prepend(saved.Dash?.Manifest)
            .Where(address => YoutubeMediaId(address) != null).ToArray();
        var ids = new[] { Get(properties, "YT_ID"), Get(descriptor, "YT_ID"),
            Get(storedVideo, "videoID"), Get(storedAudio, "videoID"),
            LegacyYoutubeThumbnailKey(Get(variant, "id")) != null ? Get(storedData, "videoID") : null }
            .Where(value => YouTubeVideoKey.IsMatch(value ?? "")).Concat(videos.Select(YoutubeMediaId))
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (ids.Length != 1) return null;
        var selections = videos.Select(address => address.Fragment)
            .Where(fragment => fragment == YoutubeIndexedFragment || TMediaFragment.IsMatch(fragment))
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (selections.Length > 1) return null;
        var page = videos.FirstOrDefault(address => address.Fragment == selections.FirstOrDefault()) ??
            videos.FirstOrDefault() ?? new Uri(YoutubeOrigin, "watch?v=" + ids[0]);
        return new SavedYoutubeSelection(page, storedVideo, storedAudio, variant, storedData);
    }

    private static string SavedYoutubeThumbnailKey(DownloadFile saved, SavedYoutubeSelection selection)
    {
        string id = YoutubeMediaId(selection.Page);
        string fragment = FilePageValue(TMediaFragment, selection.Page.Fragment);
        string variant = LegacyYoutubeThumbnailKey(Get(selection.Variant, "id"));
        var cached = DirectHttpAddress(Get(selection.Data, "baseUrl"));
        string[] keys = new[] { variant, YoutubeThumbnailKey(saved.Url, id), YoutubeThumbnailKey(cached, id),
            fragment.StartsWith("youtube-image-", StringComparison.Ordinal) ? fragment : null }
            .Where(key => key != null).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (keys.Length != 1 || variant != null && cached != null && YoutubeThumbnailKey(cached, id) == null ||
            fragment.Length > 0 && fragment != keys[0]) return null;
        return keys[0];
    }

    internal static Uri ReadSavedYoutubeJobAddress(DownloadFile saved, Uri source)
    {
        if (saved.Offline || saved.DisabledByCrawler || saved.Hls != null || saved.Hds != null ||
            saved.EngineHost is not (YouTube or "youtubedashv2" or "tbcmv2") && YoutubeMediaId(saved.Dash?.Manifest) == null)
            return null;
        var selection = ReadSavedYoutubeSelection(saved, source);
        if (selection == null) return null;
        var (page, video, audio, variant, _) = selection;
        string id = YoutubeMediaId(page);
        string extension = FileNames.Extension(saved.Name);
        if (extension.ToLowerInvariant() is ".jpg" or ".jpeg" or ".webp")
            return SavedYoutubeThumbnailKey(saved, selection) == null ? null : page;
        if (extension.Equals(".srt", StringComparison.OrdinalIgnoreCase))
        {
            var caption = Map(variant, "data") ?? ReadProviderJsonObject(Get(variant, "data"));
            return IsYoutubeCaption(page) || Get(variant, "id") == "SUBTITLES" &&
                YoutubeCaptionLanguage.IsMatch(Get(caption, "language") ?? "") ? page : null;
        }
        if (saved.Dash != null)
            return !string.IsNullOrWhiteSpace(saved.Dash.Video) || !string.IsNullOrWhiteSpace(saved.Dash.Audio) ? page : null;
        string videoTag = ReadLegacyYoutubeTrack(video, id);
        string audioTag = ReadLegacyYoutubeTrack(audio, id);
        if (video != null && audio != null)
            return videoTag != null && audioTag != null && extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
                (page.Fragment.Length == 0 || page.Fragment == YoutubeIndexedFragment) ? page : null;

        string cachedTag = videoTag ?? audioTag;
        if (cachedTag == null && (video != null || audio != null)) return null;
        string directTag = YoutubeDeliveryItag(saved.Url);
        string tag = cachedTag ?? directTag;
        if (cachedTag != null && directTag != null && cachedTag != directTag) return null;
        if (tag == null)
            return page.Fragment.StartsWith("#media-youtube-", StringComparison.Ordinal) &&
                SaveTvId.IsMatch(page.Fragment.Substring("#media-youtube-".Length)) ? page : null;
        return page.Fragment.Length == 0 || page.Fragment == "#media-youtube-" + tag ? page : null;
    }

    private async Task<DownloadFile> ResolveQueuedYoutube(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.Hls != null || saved.Hds != null || saved.FileAccount?.Matches(account) == false ||
            saved.RequiresAccount && account is not { Enabled: true, Provider: YouTube }) return null;
        var selection = ReadSavedYoutubeSelection(saved, source);
        if (selection == null) return null;
        var (page, storedVideo, storedAudio, variant, _) = selection;
        string videoId = YoutubeMediaId(page);
        var singleTrack = storedVideo == null ? storedAudio : storedAudio == null ? storedVideo : null;
        bool legacyPair = storedVideo != null && storedAudio != null &&
            FileNames.Extension(saved.Name).Equals(".mp4", StringComparison.OrdinalIgnoreCase);
        if (FileNames.Extension(saved.Name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".webp")
        {
            string thumbnailKey = SavedYoutubeThumbnailKey(saved, selection);
            if (thumbnailKey == null) return null;
            var (_, _, options, _) = await ReadYoutubePublic(page, token, account);
            var thumbnail = FindYoutubeDelivery(options, thumbnailKey);
            if (thumbnail == null) return null;
            var image = new DownloadFile
            {
                Name = saved.Name, Url = new UriBuilder(page) { Fragment = "media-" + thumbnailKey }.Uri,
                Category = FileCategory.Images, RelativeFolder = saved.RelativeFolder
            };
            BindFileToAccount(image, account);
            if (saved.Size is > 0 && !saved.HasEstimatedSize)
                return await ProbeQueuedFile(saved, image, (file, range, cancel) =>
                    OpenKFileDelivery(file, thumbnail.Address, range, cancel, page), token);
            return RestoreIdentifiedQueuedFile(saved, image, ReadQueuedChecksum(saved));
        }
        if (FileNames.Extension(saved.Name).Equals(".srt", StringComparison.OrdinalIgnoreCase))
        {
            var subtitle = Map(variant, "data") ?? ReadProviderJsonObject(Get(variant, "data"));
            string savedKey = FilePageValue(TMediaFragment, page.Fragment);
            if (!IsYoutubeCaption(page) && Get(variant, "id") != "SUBTITLES") return null;
            string sourceLanguage = Get(subtitle, "sourceLanguage");
            if (string.IsNullOrWhiteSpace(sourceLanguage)) sourceLanguage = null;
            string language = Get(subtitle, "language");
            var (_, _, options, _) = await ReadYoutubePublic(page, token, account, sourceLanguage == null ? null : language);
            var available = options?.Where(option => option.Caption != null &&
                (IsYoutubeCaption(page) ? option.Key == savedKey :
                    string.Equals(option.Caption.Language, language, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(option.Caption.SourceLanguage, sourceLanguage, StringComparison.OrdinalIgnoreCase) &&
                    option.Caption.Kind == (Get(subtitle, "kind") ?? "") && (sourceLanguage != null ||
                        string.IsNullOrEmpty(Get(subtitle, "name")) || option.Caption.Name == Get(subtitle, "name"))))
                .GroupBy(option => option.Address.AbsoluteUri, StringComparer.Ordinal).Take(2).ToArray();
            if (available?.Length != 1) return null;
            var caption = new DownloadFile
            {
                Name = saved.Name, Url = new UriBuilder(page) { Fragment = "media-" + available[0].First().Key }.Uri,
                Category = FileCategory.Subtitles, RelativeFolder = saved.RelativeFolder, ConvertArdSubtitle = true
            };
            BindFileToAccount(caption, account);
            return caption;
        }
        if (page.Fragment == YoutubeIndexedFragment || legacyPair)
        {
            if (legacyPair && page.Fragment.Length > 0 && page.Fragment != YoutubeIndexedFragment) return null;
            string video = saved.Dash?.Video ?? ReadLegacyYoutubeTrack(storedVideo, videoId);
            string audio = saved.Dash?.Audio ?? ReadLegacyYoutubeTrack(storedAudio, videoId);
            if (video == null || audio == null) return null;
            var (_, _, options, _) = await ReadYoutubePublic(page, token, saved.RequiresAccount ? account : null);
            var videoOption = FindYoutubeIndexedTrack(options, video, audio: false);
            var audioOption = FindYoutubeIndexedTrack(options, audio, audio: true);
            long? videoLength = Number(storedVideo, "contentLength");
            long? audioLength = Number(storedAudio, "contentLength");
            if (videoOption == null || audioOption == null ||
                videoLength is > 0 && videoLength != videoOption.Size ||
                audioLength is > 0 && audioLength != audioOption.Size)
                return null;
            var stable = new UriBuilder(page) { Fragment = YoutubeIndexedFragment.Substring(1) }.Uri;
            var currentPair = new DownloadFile
            {
                Name = saved.Name, Url = stable, Category = FileCategory.Video, RelativeFolder = saved.RelativeFolder,
                Checksum = ReadQueuedChecksum(saved), Dash = new DashFile(stable, video, audio)
            };
            BindFileToAccount(currentPair, saved.RequiresAccount ? account : null);
            return currentPair;
        }
        if (saved.Dash != null)
        {
            var selectedPage = new UriBuilder(page) { Fragment = "media-youtube-dash" }.Uri;
            var streams = (await DiscoverYoutubeNative(selectedPage, destination, false, token, account, restoring: true))?.SingleOrDefault();
            return streams == null ? null : MatchQueuedDashTracks(saved, streams);
        }
        string key = FilePageValue(TMediaFragment, page.Fragment);
        string directItag = YoutubeDeliveryItag(saved.Url);
        if (singleTrack != null)
        {
            string savedItag = ReadLegacyYoutubeTrack(singleTrack, videoId);
            if (savedItag == null || directItag != null && savedItag != directItag ||
                key.Length > 0 && key != "youtube-" + savedItag) return null;
            string trackKey = "youtube-" + savedItag;
            var (_, _, options, _) = await ReadYoutubePublic(page, token, account);
            var option = FindYoutubeDelivery(options, trackKey);
            long? originalLength = Number(singleTrack, "contentLength");
            if (option == null || !string.Equals(option.Extension, FileNames.Extension(saved.Name), StringComparison.OrdinalIgnoreCase) ||
                originalLength is > 0 && originalLength != option.Size) return null;
            var currentTrack = new DownloadFile
            {
                Name = saved.Name, Url = new UriBuilder(page) { Fragment = "media-" + trackKey }.Uri,
                Category = saved.Category, RelativeFolder = saved.RelativeFolder, Size = option.Size
            };
            BindFileToAccount(currentTrack, account);
            return RestoreIdentifiedQueuedFile(saved, currentTrack, ReadQueuedChecksum(saved));
        }
        if (directItag != null && key.Length > 0 && key != "youtube-" + directItag) return null;
        if (key.Length == 0 && directItag != null) key = "youtube-" + directItag;
        var package = (await DiscoverYoutubeNative(page, destination, false, token, account, restoring: true))?.SingleOrDefault();
        var matching = package?.Files.Where(file => !file.HasSegmentedMedia &&
            string.Equals(FileNames.Extension(file.Name), FileNames.Extension(saved.Name), StringComparison.OrdinalIgnoreCase) &&
            (key.Length == 0 ? string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) :
                file.Url.Fragment == "#media-" + key)).Take(2).ToArray();
        if (matching?.Length != 1) return null;
        var current = matching[0];
        current.Name = saved.Name;
        current.RelativeFolder = saved.RelativeFolder;
        if (current.Size.HasValue) return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        return await ProbeQueuedFile(saved, current, async (file, range, cancel) =>
            await OpenKFileDelivery(file, await RenewTPublicMedia(file.Url, cancel, account, file.RequiresAccount), range, cancel, file.Url), token);
    }
}

