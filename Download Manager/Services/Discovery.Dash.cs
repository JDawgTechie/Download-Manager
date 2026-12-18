using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly XNamespace DashNamespace = "urn:mpeg:dash:schema:mpd:2011";
    private const int MaximumDashParts = 100000;

    private sealed record DashTrack(string Id, bool Audio, bool Main, long Bandwidth, string Label, MediaSequence Sequence, MediaPart Index);
    private sealed record DashPresentation(List<DashTrack> Tracks, bool HasAudio, bool HasVideo);
    private sealed record DashSegments(MediaPart[] Parts, MediaPart Index = null);

    private static DownloadFile MatchQueuedDashTracks(DownloadFile saved, Package package)
    {
        if (saved.Hls != null || saved.Dash == null && saved.Size is > 0 && !saved.HasEstimatedSize) return null;
        var matches = package.Files.Where(file => file.Dash != null && (saved.Dash is { } tracks
            ? file.Dash.Video == tracks.Video && file.Dash.Audio == tracks.Audio
            : string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (matches.Length != 1) return null;
        matches[0].RelativeFolder = saved.RelativeFolder ?? matches[0].RelativeFolder;
        matches[0].Checksum = ReadQueuedChecksum(saved);
        return matches[0];
    }

    private async Task<Package> DiscoverDashFile(Uri source, string destination, CancellationToken token)
    {
        if (!IsMediaAddress(source) || !source.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase))
            return null;
        string title = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(source.Segments.Last()));
        return await DiscoverDashPackage(source, source, title, destination, token);
    }

    private async Task<Package> DiscoverDashPackage(Uri source, Uri manifest, string title, string destination, CancellationToken token)
    {
        var presentation = await ReadDashPresentation(manifest, token);
        var package = new Package { Source = source, Destination = destination, Name = title };
        DashTrack audio = null;
        foreach (var track in presentation.Tracks.Where(track => track.Audio).OrderByDescending(track => track.Main)
            .ThenByDescending(track => track.Bandwidth))
        {
            if (!await CanResolveDashIndex(track, token)) continue;
            audio = track;
            break;
        }
        if (presentation.HasVideo)
        {
            if (presentation.HasAudio && audio == null) return null;
            foreach (var video in presentation.Tracks.Where(track => !track.Audio))
            {
                if (!await CanResolveDashIndex(video, token)) continue;
                package.Files.Add(new DownloadFile
                {
                    Name = title + video.Label + ".mp4", Url = source, Category = FileCategory.Video,
                    Dash = new DashFile(manifest, video.Id, audio?.Id)
                });
            }
        }
        else if (audio != null)
            package.Files.Add(new DownloadFile
            {
                Name = title + ".m4a", Url = source, Category = FileCategory.Audio, Dash = new DashFile(manifest, null, audio.Id)
            });
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<bool> CanResolveDashIndex(DashTrack track, CancellationToken token)
    {
        if (track.Index == null) return true;
        try
        {
            await ResolveDashTrack(track, token);
            return true;
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is InvalidDataException or IOException or HttpRequestException or TimeoutException)
        {
            return false;
        }
    }

    internal async Task<MediaSequence> ResolveDashSequence(DownloadFile file, CancellationToken token, SavedAccount account = null)
    {
        if (file.BilibiliFile != null) return await ResolveBilibiliDash(file, token);
        if (YoutubeMediaId(file.Url) != null && file.Url.Fragment == YoutubeIndexedFragment)
            return await ResolveYoutubeIndexedSequence(file, account, token);
        var saved = file.Dash;
        var manifest = saved.Brightcove ? await ResolveBrightcoveManifest(file.Url, saved.Manifest, true, token) : saved.Manifest;
        if (IsDeluxeStream(file.Url)) manifest = await RenewDeluxeStream(file, true, token);
        if (IsArteVideo(file.Url)) manifest = await RenewArteManifest(file, manifest, token);
        if (IsMediaset(file.Url))
            manifest = (await ReadMediasetMedia(file.Url, token)).Media ?? throw new IOException("Mediaset did not renew the video manifest.");
        if (IsMixcloudTrack(file.Url))
            manifest = (await RenewMixcloudSources(file, account, token)).Dash ?? throw new IOException("Mixcloud did not renew the audio manifest.");
        if (IsShahidSource(file.Url))
        {
            var selected = SelectBoundProviderAccount(file, account, ShahidProvider);
            manifest = (await ResolveShahid(file.Url, selected, file.RequiresAccount, token, dash: true)).Media ??
                throw new IOException("Shahid did not renew the selected DASH manifest.");
        }
        if (YoutubeMediaId(file.Url) != null && file.Url.Fragment == "#media-youtube-dash")
        {
            var selected = SelectBoundProviderAccount(file, account, YouTube);
            manifest = (await ReadYoutubePublic(file.Url, token, selected)).Dash ??
                throw new IOException("YouTube did not renew the selected DASH manifest.");
        }
        if (IsTf1Video(file.Url))
            manifest = (await ReadTf1Media(file.Url, token, dash: true)).Address ?? throw new IOException("TF1 did not renew the selected DASH manifest.");
        var presentation = await ReadDashPresentation(manifest, token);
        var videoTrack = presentation.Tracks.FirstOrDefault(track => !track.Audio && track.Id == saved.Video);
        var audioTrack = presentation.Tracks.FirstOrDefault(track => track.Audio && track.Id == saved.Audio);
        var video = videoTrack == null ? null : await ResolveDashTrack(videoTrack, token);
        var audio = audioTrack == null ? null : await ResolveDashTrack(audioTrack, token);
        if (saved.Video != null && video == null || saved.Audio != null && audio == null || video == null && audio == null)
            throw new InvalidDataException("The selected DASH tracks are unavailable.");
        return video != null && audio != null ? CombineMediaSequences(video, audio) : video ?? audio;
    }

    private async Task<DashPresentation> ReadDashPresentation(Uri manifest, CancellationToken token)
    {
        if (!IsMediaAddress(manifest)) throw new InvalidDataException("The DASH manifest address is invalid.");
        using var response = await GetFollowing(manifest, token);
        response.EnsureSuccessStatusCode();
        var address = response.RequestMessage.RequestUri;
        if (!IsMediaAddress(address) || manifest.Scheme == Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("The DASH manifest redirected to an unsupported address.");
        string text = await ReadText(response.Content, token);
        using var input = new StringReader(text);
        using var xml = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var root = XDocument.Load(xml).Root;
        var tracks = new List<DashTrack>();
        bool hasAudio = false;
        bool hasVideo = false;
        if (root?.Name != DashNamespace + "MPD" || DashAttr(root, "type") is not (null or "static") ||
            root.Element(DashNamespace + "ContentProtection") != null)
            return new DashPresentation(tracks, false, false);
        var periods = root.Elements(DashNamespace + "Period").Take(2).ToArray();
        if (periods.Length != 1 || DashDuration(periods[0], "start") > 0) return new DashPresentation(tracks, false, false);

        var period = periods[0];
        decimal? duration = DashDuration(period, "duration") ?? DashDuration(root, "mediaPresentationDuration");
        string fingerprint = MediaIdentity(address.AbsoluteUri + "\n" + text);
        int index = 0;
        foreach (var adaptation in period.Elements(DashNamespace + "AdaptationSet"))
        {
            token.ThrowIfCancellationRequested();
            string group = DashAttr(adaptation, "id") ?? index.ToString(CultureInfo.InvariantCulture);
            index++;
            foreach (var representation in adaptation.Elements(DashNamespace + "Representation"))
            {
                token.ThrowIfCancellationRequested();
                string mime = DashAttr(representation, "mimeType") ?? DashAttr(adaptation, "mimeType");
                bool audio = mime == "audio/mp4";
                bool video = mime == "video/mp4";
                hasAudio |= audio || DashAttr(adaptation, "contentType") == "audio";
                hasVideo |= video || DashAttr(adaptation, "contentType") == "video";
                if (!audio && !video) continue;
                var levels = new[] { root, period, adaptation, representation };
                if (levels.Any(level => level.Element(DashNamespace + "ContentProtection") != null)) continue;

                string id = DashAttr(representation, "id");
                if (string.IsNullOrEmpty(id)) continue;
                string key = group + "/" + id;
                long bandwidth = DashInteger(DashAttr(representation, "bandwidth"), 0);
                if (bandwidth < 0) continue;
                string width = DashAttr(representation, "width") ?? DashAttr(adaptation, "width");
                string height = DashAttr(representation, "height") ?? DashAttr(adaptation, "height");
                string label = DashInteger(width, 0) > 0 && DashInteger(height, 0) > 0 ? $"_{width}x{height}" : "";
                if (bandwidth > 0) label += $"_{bandwidth / 1000}kbps";
                bool main = adaptation.Elements(DashNamespace + "Role").Any(role => DashAttr(role, "value") == "main");
                try
                {
                    var segments = ReadDashParts(address, levels, id, bandwidth, duration, token);
                    if (segments != null && !tracks.Any(track => track.Id == key && track.Audio == audio))
                        tracks.Add(new DashTrack(key, audio, main, bandwidth, label, new MediaSequence(segments.Parts,
                            MediaIdentity(fingerprint + "\n" + key + "\n" + mime), true), segments.Index));
                }
                catch (Exception ex) when (ex is InvalidDataException or OverflowException or FormatException) { }
            }
        }
        return new DashPresentation(tracks, hasAudio, hasVideo);
    }

    private static DashSegments ReadDashParts(Uri manifest, XElement[] levels, string id, long bandwidth, decimal? duration,
        CancellationToken token)
    {
        Uri basis = manifest;
        foreach (var element in levels)
        {
            var addresses = element.Elements(DashNamespace + "BaseURL").ToArray();
            if (addresses.Length == 0) continue;
            basis = addresses.Select(address => MediaResource(basis, address.Value.Trim())).FirstOrDefault(address => address != null)
                ?? throw new InvalidDataException("The DASH representation has no supported base address.");
        }
        var descriptions = levels.SelectMany(level => level.Elements().Where(element =>
            element.Name == DashNamespace + "SegmentTemplate" || element.Name == DashNamespace + "SegmentList" ||
            element.Name == DashNamespace + "SegmentBase")).ToArray();
        if (descriptions.Length == 0) return null;
        XName method = descriptions.Last().Name;
        var inherited = descriptions.Reverse().TakeWhile(element => element.Name == method).ToArray();
        long scale = DashInteger(DashInherited(inherited, "timescale"), 1);
        if (scale <= 0 || DashInteger(DashInherited(inherited, "presentationTimeOffset"), 0) != 0) return null;

        if (method == DashNamespace + "SegmentList")
        {
            var list = ReadDashList(basis, inherited, scale, duration, token);
            return list == null ? null : new DashSegments(list);
        }
        if (method == DashNamespace + "SegmentBase")
            return ReadDashIndexedMedia(basis, inherited);
        if (method != DashNamespace + "SegmentTemplate") return null;
        string initialization = DashInherited(inherited, "initialization");
        string media = DashInherited(inherited, "media");
        long first = DashInteger(DashInherited(inherited, "startNumber"), 1);
        if (initialization == null || media == null || first < 0) return null;
        var parts = new List<MediaPart> { new(DashAddress(basis, initialization, id, bandwidth, first, 0)) };
        foreach (var item in DashTimeline(inherited, scale, duration, null))
        {
            token.ThrowIfCancellationRequested();
            if (parts.Count >= MaximumDashParts) throw new InvalidDataException("The DASH manifest contains too many segments.");
            var address = DashAddress(basis, media, id, bandwidth, checked(first + parts.Count - 1), item);
            parts.Add(new MediaPart(address, Start: (decimal)item / scale));
        }
        return parts.Count > 1 ? new DashSegments(parts.ToArray()) : null;
    }

    private static DashSegments ReadDashIndexedMedia(Uri basis, XElement[] inherited)
    {
        var initialization = inherited.Select(element => element.Element(DashNamespace + "Initialization"))
            .FirstOrDefault(value => value != null);
        var representationIndex = inherited.Select(element => element.Element(DashNamespace + "RepresentationIndex"))
            .FirstOrDefault(value => value != null);
        string range = DashAttr(representationIndex, "range") ?? DashInherited(inherited, "indexRange");
        if (range == null || initialization == null) return null;
        var index = DashListedPart(basis, DashAttr(representationIndex, "sourceURL"), range);
        var setup = DashListedPart(basis, DashAttr(initialization, "sourceURL"), DashAttr(initialization, "range"));
        if (index.Address != basis || index.Length > 1024 * 1024 ||
            setup.Address == basis && (setup.Offset != 0 || setup.Length == null || setup.Length > index.Offset))
            return null;
        return new DashSegments(new[] { setup }, index);
    }

    private async Task<MediaSequence> ResolveDashTrack(DashTrack track, CancellationToken token)
    {
        if (track.Index == null) return track.Sequence;
        var indexPart = track.Index;
        using var response = await OpenMediaPart(indexPart, token);
        response.EnsureSuccessStatusCode();
        int length = (int)indexPart.Length.Value;
        if (response.Content.Headers.ContentLength is long reported && reported != length)
            throw new InvalidDataException("The DASH server returned an incomplete segment index.");

        using var stream = await response.Content.ReadAsStreamAsync();
        var bytes = new byte[length];
        for (int read = 0; read < length;)
        {
            int count = await stream.ReadAsync(bytes, read, length - read, token);
            if (count == 0) throw new InvalidDataException("The DASH segment index ended early.");
            read += count;
        }
        string validator = response.Headers.ETag is { IsWeak: false } tag ? tag.ToString() : null;
        long? mediaLength = response.Content.Headers.ContentRange?.Length;
        var segments = FragmentedMp4.ReadSegmentIndex(bytes, indexPart.Offset.Value, mediaLength);
        var initialization = track.Sequence.Parts[0];
        if (initialization.Address == indexPart.Address) initialization = initialization with { Validator = validator };
        var parts = segments.Select(segment => new MediaPart(indexPart.Address, segment.Offset, segment.Length,
            segment.Start, Validator: validator, Referrer: indexPart.Referrer, Configure: indexPart.Configure)).Prepend(initialization);
        return new MediaSequence(parts.ToArray(),
            MediaIdentity(track.Sequence.Identity + "\n" + Convert.ToBase64String(bytes) + "\n" + validator), true);
    }

    private static MediaPart[] ReadDashList(Uri basis, XElement[] inherited, long scale, decimal? duration, CancellationToken token)
    {
        var initialization = inherited.Select(element => element.Element(DashNamespace + "Initialization")).FirstOrDefault(value => value != null);
        var segments = inherited.Select(element => element.Elements(DashNamespace + "SegmentURL").ToArray())
            .FirstOrDefault(values => values.Length > 0);
        if (initialization == null || segments == null || segments.Length >= MaximumDashParts) return null;
        var parts = new List<MediaPart>
        {
            DashListedPart(basis, DashAttr(initialization, "sourceURL"), DashAttr(initialization, "range"))
        };
        using var times = DashTimeline(inherited, scale, duration, segments.Length).GetEnumerator();
        foreach (var segment in segments)
        {
            token.ThrowIfCancellationRequested();
            if (!times.MoveNext() || DashAttr(segment, "indexRange") != null) return null;
            parts.Add(DashListedPart(basis, DashAttr(segment, "media"), DashAttr(segment, "mediaRange")) with
            {
                Start = (decimal)times.Current / scale
            });
        }
        return times.MoveNext() ? null : parts.ToArray();
    }

    private static MediaPart DashListedPart(Uri basis, string resource, string range)
    {
        var address = resource == null ? basis : MediaResource(basis, resource);
        if (address == null) throw new InvalidDataException("The DASH segment address is invalid.");
        if (range == null) return new MediaPart(address);
        string[] bounds = range.Split('-');
        long start = bounds.Length == 2 ? DashInteger(bounds[0], -1) : -1;
        long end = bounds.Length == 2 ? DashInteger(bounds[1], -1) : -1;
        if (start < 0 || end < start || end == long.MaxValue)
            throw new InvalidDataException("The DASH segment byte range is invalid.");
        return new MediaPart(address, start, end - start + 1);
    }

    private static IEnumerable<long> DashTimeline(XElement[] descriptions, long timescale, decimal? duration, int? listCount)
    {
        decimal? periodEnd = duration * timescale;
        var timeline = descriptions.Select(element => element.Element(DashNamespace + "SegmentTimeline"))
            .FirstOrDefault(value => value != null);
        if (timeline == null)
        {
            long segmentDuration = DashInteger(DashInherited(descriptions, "duration"), 0);
            if (segmentDuration <= 0 && listCount != 1 || listCount == null && periodEnd == null) yield break;
            long count = (long?)listCount ?? (long)Math.Ceiling(periodEnd.Value / segmentDuration);
            for (long index = 0; index < count; index++) yield return checked(index * segmentDuration);
            yield break;
        }

        var entries = timeline.Elements(DashNamespace + "S").ToArray();
        long time = 0;
        for (int index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            long start = DashInteger(DashAttr(entry, "t"), time);
            long step = DashInteger(DashAttr(entry, "d"), 0);
            long repeat = DashInteger(DashAttr(entry, "r"), 0);
            if (start < time || step <= 0 || repeat < -1)
                throw new InvalidDataException("The DASH segment timeline is inconsistent.");
            time = start;
            long count = checked(repeat + 1);
            if (repeat == -1)
            {
                decimal? limit = index + 1 < entries.Length
                    ? DashInteger(DashAttr(entries[index + 1], "t"), -1)
                    : periodEnd;
                if (limit <= time || limit == null) throw new InvalidDataException("The DASH repeat has no known endpoint.");
                count = (long)Math.Ceiling((limit.Value - time) / step);
            }
            for (long segment = 0; segment < count; segment++)
            {
                yield return time;
                time = checked(time + step);
            }
        }
    }

    private static Uri DashAddress(Uri basis, string template, string id, long bandwidth, long number, long time)
    {
        var path = new StringBuilder();
        int index = 0;
        while (index < template.Length)
        {
            int start = template.IndexOf('$', index);
            if (start < 0) { path.Append(template.Substring(index)); break; }
            path.Append(template, index, start - index);
            int end = template.IndexOf('$', start + 1);
            if (end < 0) throw new InvalidDataException("The DASH address template is incomplete.");
            string[] substitution = template.Substring(start + 1, end - start - 1).Split('%');
            string name = substitution[0];
            int digits = 1;
            if (substitution.Length > 2 || substitution.Length == 2 &&
                (substitution[1].Length < 3 || substitution[1][0] != '0' || !substitution[1].EndsWith("d", StringComparison.Ordinal) ||
                 !int.TryParse(substitution[1].Substring(1, substitution[1].Length - 2), NumberStyles.None,
                     CultureInfo.InvariantCulture, out digits) || digits is < 1 or > 16))
                throw new InvalidDataException("The DASH address template has an unsupported number format.");
            string format = "D" + digits.ToString(CultureInfo.InvariantCulture);
            path.Append(name switch
            {
                "" when substitution.Length == 1 => "$",
                "RepresentationID" when substitution.Length == 1 => Uri.EscapeDataString(id),
                "Bandwidth" => bandwidth.ToString(format, CultureInfo.InvariantCulture),
                "Number" => number.ToString(format, CultureInfo.InvariantCulture),
                "Time" => time.ToString(format, CultureInfo.InvariantCulture),
                _ => throw new InvalidDataException("The DASH address template uses an unsupported field.")
            });
            index = end + 1;
        }
        return MediaResource(basis, path.ToString()) ?? throw new InvalidDataException("The DASH segment address is invalid.");
    }

    private static string DashAttr(XElement element, string name) => (string)element?.Attribute(name);
    private static string DashInherited(XElement[] elements, string name) =>
        elements.Select(element => DashAttr(element, name)).FirstOrDefault(value => value != null);
    private static long DashInteger(string value, long fallback) => value == null ? fallback :
        long.Parse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
    private static decimal? DashDuration(XElement element, string name) =>
        DashAttr(element, name) is { } value ? (decimal)XmlConvert.ToTimeSpan(value).Ticks / TimeSpan.TicksPerSecond : null;
}
