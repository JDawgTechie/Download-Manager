using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Bilibili = "bilibili.com";
    private static readonly Uri BilibiliApi = new("https://api.bilibili.com/");
    private static readonly Regex BilibiliVideoPath = new(
        @"\A/video/(?<id>BV[A-Za-z0-9]{10}|av[0-9]+)/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex BilibiliBvid = new(@"\ABV[A-Za-z0-9]{10}\z", RegexOptions.CultureInvariant);
    private static readonly Regex BilibiliLegacySegment = new(
        @"\.part(?<index>[1-9][0-9]*)\.flv\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsBilibiliDelivery(Uri address) =>
        address is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        (IsHost(address, "bilivideo.com") || IsHost(address, "bilivideo.cn") || IsHost(address, "hdslb.com"));

    private static long? BilibiliNumber(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long number) && number > 0 ? number : null;

    private static (string Video, long? Cid, long? Part) BilibiliSelection(Uri source)
    {
        if (!IsPostVideoAddress(source, Bilibili)) return default;
        var query = HttpUtility.ParseQueryString(source.Query);
        long? part = BilibiliNumber(query["p"]);
        if (source.Host == "player.bilibili.com" && source.AbsolutePath == "/player.html")
        {
            string bvid = query["bvid"];
            long? aid = BilibiliNumber(query["aid"]);
            string video = bvid != null && BilibiliBvid.IsMatch(bvid) ? bvid :
                aid.HasValue ? "av" + aid.Value.ToString(CultureInfo.InvariantCulture) : null;
            return (video, BilibiliNumber(query["cid"]), part);
        }
        var match = BilibiliVideoPath.Match(source.AbsolutePath);
        return (match.Success ? match.Groups["id"].Value : null, BilibiliNumber(query["cid"]), part);
    }

    private static string BilibiliVideoQuery(string id, string numericParameter) => id.StartsWith("BV", StringComparison.Ordinal)
        ? "bvid=" + id : numericParameter + "=" + id.Substring(2);

    private async Task<Dictionary<string, object>> ReadBilibili(string path, Uri page, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BilibiliApi, path));
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        string json = await ReadText(response.Content, token);
        if (!json.TrimStart().StartsWith("{", StringComparison.Ordinal)) return null;
        var result = Parse(json);
        return Number(result, "code") == 0 ? Map(result, "data") : null;
    }

    private sealed record BilibiliPart(Uri Url, long? Size);
    private sealed record BilibiliPlayback(long Quality, string Extension, BilibiliPart[] Segments);

    private async Task<BilibiliPlayback> ReadBilibiliPlayback(Uri page, string id, long cid, long quality, CancellationToken token)
    {
        var plan = id.StartsWith("ep", StringComparison.Ordinal) ? await RenewBilibiliEpisode(page, id, cid, token) :
            await ReadBilibili($"x/player/playurl?{BilibiliVideoQuery(id, "avid")}&cid={cid}&qn={quality}&fnval=1", page, token);
        return ReadBilibiliProgressivePlan(plan);
    }

    private static BilibiliPlayback ReadBilibiliProgressivePlan(Dictionary<string, object> plan)
    {
        if (plan == null || Number(plan, "is_preview") == 1 || ArdFlag(plan, "is_preview") || ArdFlag(plan, "drm") ||
            Number(plan, "drm_type") is > 0 ||
            Number(plan, "quality") is not long actualQuality || actualQuality <= 0) return null;
        var entries = ArdObjects(plan, "durl").OrderBy(item => Number(item, "order") ?? long.MaxValue).ToArray();
        if (entries.Length == 0) return null;
        string format = Get(plan, "format") ?? "";
        string extension = format.StartsWith("flv", StringComparison.OrdinalIgnoreCase) ? ".flv" : ".mp4";
        var segments = new List<BilibiliPart>(entries.Length);
        foreach (var entry in entries)
        {
            if (!Uri.TryCreate(Get(entry, "url"), UriKind.Absolute, out var address) || !IsBilibiliDelivery(address))
                return null;
            segments.Add(new BilibiliPart(address, Number(entry, "size")));
        }
        return new BilibiliPlayback(actualQuality, extension, segments.ToArray());
    }

    private async Task<Package> DiscoverBilibili(Uri source, string destination, CancellationToken token)
    {
        if (BilibiliSeriesSelection(source)?.Success == true) return await DiscoverBilibiliEpisodes(source, destination, token);
        var (id, cid, part) = BilibiliSelection(source);
        if (id == null) return null;
        var page = new Uri("https://www.bilibili.com/video/" + id + "/");
        var metadata = await ReadBilibili("x/web-interface/view?" + BilibiliVideoQuery(id, "aid"), page, token);
        if (metadata == null) return null;
        string name = FileNames.Safe(Get(metadata, "title") ?? id);
        var package = new Package { Source = source, Name = name, Destination = destination };
        var pages = ArdObjects(metadata, "pages");
        foreach (var segment in pages)
        {
            long? selectedCid = Number(segment, "cid");
            long? pageNumber = Number(segment, "page");
            if (selectedCid is not > 0 || pageNumber is not > 0 ||
                cid.HasValue && cid != selectedCid || part.HasValue && part != pageNumber) continue;
            var playback = await ReadBilibiliPlayback(page, id, selectedCid.Value, 64, token);
            string title = pages.Length == 1 ? name : $"{name} - P{pageNumber} {FileNames.Safe(Get(segment, "part"))}";
            if (playback == null)
            {
                if (await DiscoverBilibiliDash(page, id, selectedCid.Value, title, token) is { } dash)
                    package.Files.Add(dash);
                continue;
            }
            AddBilibiliSegments(package, page, id, selectedCid.Value, title, playback);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static void AddBilibiliSegments(Package package, Uri page, string id, long cid, string title, BilibiliPlayback playback)
    {
        for (int index = 0; index < playback.Segments.Length; index++)
        {
            string suffix = playback.Segments.Length > 1 ? $" - Part {index + 1}" : "";
            package.Files.Add(new DownloadFile
            {
                Url = page, Name = FileNames.Safe(title + suffix) + playback.Extension, Size = playback.Segments[index].Size,
                Category = FileCategory.Video,
                BilibiliFile = new BilibiliFile(id, cid, playback.Quality, index, playback.Segments.Length),
                HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
            });
        }
    }

    private async Task<DownloadFile> ResolveQueuedBilibili(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || file.Dash == null && (file.Size is not > 0 || file.HasEstimatedSize)) return null;
        var properties = ReadQueuedProperties(file);
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var saved = BilibiliSelection(file.Url);
        var original = BilibiliSelection(source);
        var page = original.Video != null && (saved.Video == null || saved.Video == original.Video && saved.Cid == null && saved.Part == null)
            ? source : saved.Video != null ? file.Url : null;
        bool IsVideo(Uri address) => BilibiliSelection(address).Video != null || BilibiliSeriesSelection(address)?.Success == true;
        var pages = ReadQueuedStreamPages(file, source, IsVideo).Concat(ReadQueuedDescriptorPages(file, IsVideo)).ToArray();
        var videos = pages.Select(address => BilibiliSelection(address).Video ?? BilibiliEpisodeReference(address))
            .Where(video => video != null).Distinct(StringComparer.Ordinal).ToArray();
        if (videos.GroupBy(video => video.Substring(0, 2), StringComparer.Ordinal).Any(group => group.Skip(1).Any())) return null;
        page ??= IsVideo(file.Url) ? file.Url : IsVideo(source) ? source : null;
        page ??= pages.Distinct().Take(2).ToArray() is { Length: 1 } originals ? originals[0] : null;
        if (file.Dash != null)
        {
            var retainedPage = BilibiliSelection(page);
            if (file.BilibiliFile is not { Cid: > 0, Quality: > 0 } selection) return null;
            bool episode = selection.Video?.StartsWith("ep", StringComparison.Ordinal) == true &&
                BilibiliNumber(selection.Video.Substring(2)).HasValue;
            if (!episode && !BilibiliVideoPath.IsMatch("/video/" + selection.Video) ||
                file.Dash.Video == null || videos.Any(video => video.StartsWith(selection.Video.Substring(0, 2), StringComparison.Ordinal) &&
                    video != selection.Video) ||
                retainedPage.Cid.HasValue && retainedPage.Cid != selection.Cid) return null;
            var canonical = episode ? new Uri("https://www.bilibili.com/bangumi/play/" + selection.Video) :
                new Uri("https://www.bilibili.com/video/" + selection.Video + "/");
            var (pictures, sounds, requiresAudio) = await ReadBilibiliDashTracks(canonical, selection.Video, selection.Cid,
                selection.Quality, token);
            if (pictures.Count(track => track.Id == file.Dash.Video) != 1 || requiresAudio && file.Dash.Audio == null ||
                file.Dash.Audio != null && sounds.Count(track => track.Id == file.Dash.Audio) != 1) return null;
            return new DownloadFile
            {
                Url = canonical, Name = file.Name, Category = FileCategory.Video, RelativeFolder = file.RelativeFolder,
                Checksum = ReadQueuedChecksum(file), BilibiliFile = selection, Dash = file.Dash
            };
        }
        var legacyDelivery = Uri.TryCreate(Get(properties, "mainLink") ?? Get(descriptor, "mainLink"), UriKind.Absolute, out var delivery) && IsBilibiliDelivery(delivery)
            ? delivery : IsBilibiliDelivery(file.Url) ? file.Url : null;
        if (legacyDelivery != null)
        {
            var reference = page ?? new Uri("https://www.bilibili.com/");
            var cached = new DownloadFile
            {
                Url = legacyDelivery, Name = file.Name, Size = file.Size, Category = FileCategory.Video, RelativeFolder = file.RelativeFolder,
                Checksum = ReadQueuedChecksum(file), FFilePage = new PublishedFilePage(Bilibili, reference, null, null),
                HttpPolicy = new SavedHttpPolicy(true, false, 0, ProbeRanges: false)
            };
            try
            {
                using var probe = await OpenBilibiliDelivery(cached, legacyDelivery, reference, (request, _) =>
                {
                    request.Headers.Range = new RangeHeaderValue(0, 0);
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                }, token);
                if (probe.StatusCode == HttpStatusCode.PartialContent &&
                    probe.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } contentRange && contentRange.Length == file.Size)
                    return cached;
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or InvalidDataException or HttpRequestException or TimeoutException)
            { }
        }
        if (page == null) return null;
        try
        {
            long? legacyIndex = BilibiliNumber(BilibiliLegacySegment.Match(file.Name).Groups["index"].Value);
            var package = await DiscoverBilibili(page, destination, token);
            var candidates = package?.Files.Where(item => item.Dash == null && item.Size == file.Size &&
                FileNames.Extension(item.Name).Equals(FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase) &&
                (legacyIndex == null || item.BilibiliFile is { Segments: > 1 } segment && legacyIndex == segment.Index + 1) &&
                (file.BilibiliFile == null || file.BilibiliFile == item.BilibiliFile)).ToArray();
            if (candidates?.Length > 1)
                candidates = candidates.Where(item => item.Name.Equals(file.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (candidates?.Length != 1) return null;
            var replacement = candidates[0];
            replacement.Name = file.Name;
            replacement.RelativeFolder = file.RelativeFolder;
            replacement.Checksum = ReadQueuedChecksum(file);
            return replacement;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }

    private async Task<DownloadFile> DiscoverBilibiliDash(Uri page, string id, long cid, string title, CancellationToken token)
    {
        const long requestedQuality = 64;
        var tracks = await ReadBilibiliDashTracks(page, id, cid, requestedQuality, token);
        return CreateBilibiliDashFile(page, id, cid, title, requestedQuality, tracks);
    }

    private static DownloadFile CreateBilibiliDashFile(Uri page, string id, long cid, string title, long requestedQuality,
        (DashTrack[] Video, DashTrack[] Audio, bool HasAudio) tracks)
    {
        var (video, audio, hasAudio) = tracks;
        var picture = video.OrderByDescending(track => track.Main).ThenByDescending(track => track.Bandwidth).FirstOrDefault();
        var sound = audio.OrderByDescending(track => track.Bandwidth).FirstOrDefault();
        if (picture == null || hasAudio && sound == null) return null;
        return new DownloadFile
        {
            Url = page, Name = FileNames.Safe(title) + picture.Label + ".mp4", Category = FileCategory.Video,
            BilibiliFile = new BilibiliFile(id, cid, requestedQuality, 0, 0),
            Dash = new DashFile(null, picture.Id, sound?.Id)
        };
    }

    private async Task<(DashTrack[] Video, DashTrack[] Audio, bool HasAudio)> ReadBilibiliDashTracks(
        Uri page, string id, long cid, long quality, CancellationToken token)
    {
        var plan = id.StartsWith("ep", StringComparison.Ordinal) ? await RenewBilibiliEpisode(page, id, cid, token) :
            await ReadBilibili($"x/player/playurl?{BilibiliVideoQuery(id, "avid")}&cid={cid}&qn={quality}&fnval=16", page, token);
        return ReadBilibiliDashPlan(plan, page, id, cid, quality);
    }

    private static (DashTrack[] Video, DashTrack[] Audio, bool HasAudio) ReadBilibiliDashPlan(
        Dictionary<string, object> plan, Uri page, string id, long cid, long quality)
    {
        if (plan == null || Number(plan, "is_preview") == 1 || ArdFlag(plan, "is_preview") || ArdFlag(plan, "drm") ||
            Number(plan, "drm_type") is > 0)
            return (Array.Empty<DashTrack>(), Array.Empty<DashTrack>(), false);
        var dash = Map(plan, "dash");
        var video = ArdObjects(dash, "video").Select(row => BilibiliDashTrack(row, false, page, id, cid, quality))
            .OfType<DashTrack>().ToArray();
        var audioRows = ArdObjects(dash, "audio");
        var audio = audioRows.Select(row => BilibiliDashTrack(row, true, page, id, cid, quality)).OfType<DashTrack>().ToArray();
        bool hasAudio = audioRows.Length > 0 || ArdObjects(Map(dash, "dolby"), "audio").Length > 0 ||
            Map(Map(dash, "flac"), "audio") != null;
        return (video, audio, hasAudio);
    }

    private static DashTrack BilibiliDashTrack(Dictionary<string, object> row, bool audio, Uri page, string id, long cid,
        long quality)
    {
        string mime = Get(row, "mimeType") ?? Get(row, "mime_type");
        string codec = Get(row, "codecs");
        long? trackId = Number(row, "id");
        if (mime != (audio ? "audio/mp4" : "video/mp4") || ArdFlag(row, "drm") || Number(row, "drm_type") is > 0 ||
            string.IsNullOrWhiteSpace(codec) || trackId is not > 0 || !audio && trackId > quality ||
            !Uri.TryCreate(Get(row, "baseUrl") ?? Get(row, "base_url"), UriKind.Absolute, out var delivery) ||
            !IsBilibiliDelivery(delivery)) return null;
        var ranges = Map(row, "SegmentBase") ?? Map(row, "segment_base");
        string initRange = Get(ranges, "Initialization") ?? Get(ranges, "initialization");
        string indexRange = Get(ranges, "indexRange") ?? Get(ranges, "index_range");
        if (initRange == null || indexRange == null) return null;
        try
        {
            var init = DashListedPart(delivery, null, initRange) with { Referrer = page };
            var index = DashListedPart(delivery, null, indexRange) with { Referrer = page };
            if (init.Offset != 0 || init.Length > index.Offset || index.Length is not (> 0 and <= 1048576)) return null;
            string key = trackId.Value.ToString(CultureInfo.InvariantCulture) + "/" + codec;
            string identity = MediaIdentity($"{id}\n{cid}\n{mime}\n{key}\n{delivery.AbsolutePath}\n{initRange}\n{indexRange}");
            long height = Number(row, "height") ?? 0;
            return new DashTrack(key, audio, trackId == quality, Number(row, "bandwidth") ?? 0,
                height > 0 ? $" - {height}p" : "", new MediaSequence(new[] { init }, identity, true), index);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private async Task<MediaSequence> ResolveBilibiliDash(DownloadFile file, CancellationToken token)
    {
        var selection = file.BilibiliFile;
        if ((BilibiliSelection(file.Url).Video ?? BilibiliEpisodeReference(file.Url)) != selection.Video || selection.Cid <= 0)
            throw new InvalidDataException("The saved Bilibili video reference is invalid.");
        var (video, audio, _) = await ReadBilibiliDashTracks(file.Url, selection.Video, selection.Cid, selection.Quality, token);
        var picture = video.FirstOrDefault(track => track.Id == file.Dash.Video);
        var sound = audio.FirstOrDefault(track => track.Id == file.Dash.Audio);
        if (picture == null || file.Dash.Audio != null && sound == null)
            throw new IOException("Bilibili did not publish the selected video and audio tracks.");
        var pictureSequence = await ResolveDashTrack(picture, token);
        return sound == null ? pictureSequence :
            CombineMediaSequences(pictureSequence, await ResolveDashTrack(sound, token));
    }

    private async Task<HttpResponseMessage> OpenBilibili(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FFilePage is { Provider: Bilibili } legacy)
            return await OpenBilibiliDelivery(file, file.Url, legacy.Page, range, token);
        var selection = file.BilibiliFile;
        if ((BilibiliSelection(file.Url).Video ?? BilibiliEpisodeReference(file.Url)) != selection.Video || selection.Index < 0)
            throw new InvalidDataException("The saved Bilibili video reference is invalid.");
        var playback = await ReadBilibiliPlayback(file.Url, selection.Video, selection.Cid, selection.Quality, token);
        if (playback == null || playback.Quality != selection.Quality || playback.Segments.Length != selection.Segments ||
            selection.Index >= playback.Segments.Length ||
            !playback.Extension.Equals(FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Bilibili did not publish the same video segment.");
        var media = playback.Segments[selection.Index];
        if (file.Size.HasValue && file.Size != media.Size)
            throw new IOException("Bilibili returned a different length for the selected segment.");
        return await OpenBilibiliDelivery(file, media.Url, file.Url, range, token);
    }

    private async Task<HttpResponseMessage> OpenBilibiliDelivery(DownloadFile file, Uri delivery, Uri page,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (!IsBilibiliDelivery(delivery) || !IsPostVideoAddress(page, Bilibili))
            throw new InvalidDataException("The saved Bilibili file reference is invalid.");
        var response = await GetFollowing(delivery, token, (request, address) =>
        {
            if (!IsBilibiliDelivery(address)) throw new InvalidDataException("The Bilibili video redirected outside its file servers.");
            request.Headers.Referrer = page;
            range(request, address);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Bilibili returned a page instead of the video.");
        }
        return response;
    }
}
