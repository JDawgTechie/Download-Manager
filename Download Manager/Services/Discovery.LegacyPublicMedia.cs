using System.Net;
using System.Net.Http.Headers;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static Uri LegacyHlsInput(Uri source)
    {
        if (source == null) return null;
        if (IsHlsInput(source)) return source;
        if (TryParseHlsInput(source.OriginalString, out var wrapped)) return wrapped;
        if (source.Scheme is "m3u8" or "m3u8s")
        {
            string url = (source.Scheme == "m3u8s" ? "https" : "http") + source.OriginalString.Substring(source.Scheme.Length);
            return TryParseHlsInput("m3u8://" + url, out wrapped) ? wrapped : null;
        }
        return IsDebridPublicLink(source) && source.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
            ? source : null;
    }

    internal static bool IsRestartableLegacyHls(DownloadFile saved, DownloadFile current)
    {
        if (current.Hls is not { Playlist: { IsAbsoluteUri: true } playlist } || !IsWeb(playlist)) return false;
        if (current.AbstreamFile != null) return IsRestartableAbstreamHls(saved, current);
        if (saved.Hls is { Playlist: { } original })
            return original == playlist && string.Equals(saved.Hls.Variant, current.Hls.Variant, StringComparison.Ordinal) &&
                saved.Hls.Brightcove == current.Hls.Brightcove && saved.Hls.BbcVersion == current.Hls.BbcVersion;
        if (current.Hls.Brightcove) return false;
        if (current.Hls.BbcVersion is { } version)
        {
            var properties = ReadQueuedProperties(saved);
            var descriptor = ReadProviderJsonObject(saved.EngineLink);
            if (ReadQueuedBbcVersions(saved, properties, descriptor) is not { Length: 1 } versions || versions[0] != version)
                return false;
            var quality = ReadBbcSavedQuality(properties, descriptor);
            if (quality.Success) return MatchesBbcQuality(current.Hls, quality) && ReadRetainedLegacyHls(saved).Length <= 1;
        }
        if (IsArteVideo(current.Url) && ReadArteHlsProperty(ReadQueuedProperties(saved)) is { } encoded)
            return ReadArteLegacyHls(encoded) is { } selection && MatchesArteLegacyHls(selection, current.Hls);
        var retained = ReadRetainedLegacyHls(saved);
        if (retained.Length != 1 || retained[0].Referrer != null && retained[0].Referrer != current.Hls.Referrer) return false;
        if (string.IsNullOrEmpty(current.Hls.Variant)) return retained[0].Playlist == playlist;
        if (IsGenericLegacyHls(saved) && retained[0].Playlist == playlist)
        {
            var quality = LegacyManifestProperties(saved);
            return (Number(quality, "width") > 0 && Number(quality, "height") > 0 &&
                    (Number(quality, "hlsBandwidth") > 0 || Number(quality, "hlsBandwidthAverage") > 0) ||
                HasLegacyHlsAudio(quality) && Number(quality, "height") > 0) &&
                LegacyHlsQualityOrName(saved, current, quality, usePlaylistMetadata: true);
        }
        return current.Hls.RenditionPlaylist == retained[0].Playlist && playlist != retained[0].Playlist &&
            current.Hls.Variant.Split('|').Length == 4;
    }

    private static (Uri Playlist, Uri Referrer)[] ReadRetainedLegacyHls(DownloadFile saved)
    {
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = ReadQueuedProperties(saved);
        var keys = new[] { "URL_CONTENT", "URL_ORIGIN", "URL_CONTAINER", "URL", "url" }.AsEnumerable();
        if (saved.EngineHost is "orfat" or "orfmediathek") keys = keys.Append("directURL");
        var retained = keys
            .SelectMany(key => new[] { Get(properties, key), Get(descriptor, key) })
            .Select(value => Uri.TryCreate(value, UriKind.Absolute, out var address) ? address : null)
            .Prepend(saved.Url).Select(LegacyHlsInput).Where(address => address != null)
            .Select(HlsInput).Where(input => input.Playlist != null).Distinct().ToArray();
        return retained.Where(input => input.Referrer != null ||
            !retained.Any(other => other.Playlist == input.Playlist && other.Referrer != null)).Take(2).ToArray();
    }

    private static bool TryRestoreRetainedHls(DownloadFile saved, Package package, out DownloadFile match)
    {
        match = null;
        var retained = saved.Hls == null ? ReadRetainedLegacyHls(saved) : Array.Empty<(Uri Playlist, Uri Referrer)>();
        if (saved.Hls == null && retained.Length == 0) return false;
        if (retained.Length > 1 || package == null) return true;
        var matches = package.Files.Where(file => file.Hls != null && (saved.Hls != null
            ? IsMatchingPublishedHls(file.Hls, saved.Hls, null)
            : (retained[0].Referrer == null || retained[0].Referrer == file.Hls.Referrer) &&
                (IsMatchingPublishedHls(file.Hls, null, retained[0].Playlist) || file.Hls.RenditionPlaylist == retained[0].Playlist)));
        if (saved.Hls?.Playlist is { } savedMaster)
        {
            var exact = matches.Where(file => file.Hls.Playlist.GetLeftPart(UriPartial.Path) ==
                savedMaster.GetLeftPart(UriPartial.Path)).Take(2).ToArray();
            if (exact.Length > 0) matches = exact;
        }
        var candidates = matches.Take(2).ToArray();
        if (candidates.Length != 1 || saved.RequiresAccount && !candidates[0].RequiresAccount) return true;
        match = candidates[0];
        match.Name = saved.Name;
        match.RelativeFolder = saved.RelativeFolder;
        match.Checksum = ReadQueuedChecksum(saved);
        return true;
    }

    private async Task<DownloadFile> RestorePublishedHlsSelection(DownloadFile saved, Uri page, Uri[] playlists,
        string title, string destination, CancellationToken token)
    {
        if (playlists == null || playlists.Length == 0) return null;
        var retained = saved.Hls == null ? ReadRetainedLegacyHls(saved) : Array.Empty<(Uri Playlist, Uri Referrer)>();
        if (retained.Length > 1) return null;
        var preferred = saved.Hls?.Playlist ?? retained.SingleOrDefault().Playlist;
        string previousPath = preferred?.GetLeftPart(UriPartial.Path);
        if (previousPath != null)
        {
            var exact = playlists.Where(link => link.GetLeftPart(UriPartial.Path) == previousPath).ToArray();
            if (exact.Length > 0) playlists = exact;
        }

        DownloadFile restored = null;
        foreach (var playlist in playlists)
        {
            var package = await DiscoverHlsPackage(page, playlist, title, destination, token, page);
            bool foundIdentity = TryRestoreRetainedHls(saved, package, out var current);
            if (current == null && (!foundIdentity || previousPath == playlist.GetLeftPart(UriPartial.Path)))
                current = MatchQueuedHlsVariant(saved, package);
            if (current == null) continue;
            if (restored != null) return null;
            restored = current;
        }
        return restored;
    }

    private static Uri LegacyHdsInput(Uri input)
    {
        if (input == null) return null;
        if (IsHdsInput(input)) return input;
        if (TryParseHdsInput(input.OriginalString, out var wrapped)) return wrapped;
        return IsDebridPublicLink(input) && input.AbsolutePath.EndsWith(".f4m", StringComparison.OrdinalIgnoreCase) ? input : null;
    }

    private static (Uri Manifest, Uri Referrer) RetainedHdsAddress(Uri input)
    {
        var address = LegacyHdsInput(input);
        if (IsHdsInput(address) && !Uri.TryCreate(address.OriginalString.Substring("nativehds:".Length), UriKind.Absolute, out address))
            return default;
        return address == null ? default : HlsInput(address);
    }

    internal static bool IsRestartableLegacyHds(DownloadFile saved, DownloadFile current)
    {
        if (current.Hds is not { FragmentPrefix: { } prefix } track) return false;
        if (saved.Hds is { } original)
            return original.Manifest == track.Manifest && original.Referrer == track.Referrer && original.Track == track.Track;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var retained = new[] { "URL", "url", "URL_CONTENT", "URL_ORIGIN", "URL_CONTAINER" }
            .SelectMany(key => new[] { Get(properties, key), Get(descriptor, key) })
            .Select(value => Uri.TryCreate(value, UriKind.Absolute, out var address) ? address : null)
            .Prepend(saved.Url).Select(RetainedHdsAddress).Where(input => input.Manifest != null).Distinct().Take(2).ToArray();
        if (retained.Length != 1 || retained[0].Manifest != track.SourceManifest && retained[0].Manifest != track.Manifest ||
            retained[0].Referrer != null && retained[0].Referrer != track.Referrer) return false;
        var savedReferrer = DirectHttpAddress(Get(properties, "Referer") ?? Get(descriptor, "Referer") ??
            Get(properties, "URL_REFERRER") ?? Get(descriptor, "URL_REFERRER"));
        if (savedReferrer != null && savedReferrer != track.Referrer) return false;
        string savedPrefix = Get(properties, "fragmentUrl") ?? Get(descriptor, "fragmentUrl");
        string savedStream = Get(properties, "streamId") ?? Get(descriptor, "streamId");
        return HdsAddress(track.Manifest, savedPrefix) == prefix &&
            (string.IsNullOrWhiteSpace(savedStream) || string.Equals(savedStream, track.StreamId, StringComparison.Ordinal));
    }

    internal static (int Fragment, long Offset)? ReadLegacyHdsOffset(DownloadFile file)
    {
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        var values = new[] { Get(properties, "RESUME_FRAGMENT"), Get(descriptor, "RESUME_FRAGMENT") }
            .Where(value => !string.IsNullOrEmpty(value)).Distinct(StringComparer.Ordinal).ToArray();
        if (values.Length != 1 || values[0].Split(':') is not { Length: 2 } fields ||
            !int.TryParse(fields[0], out int fragment) || fragment <= 0 ||
            !long.TryParse(fields[1], out long bytes) || bytes <= 13) return null;
        return (fragment, bytes);
    }

    private async Task<DownloadFile> ResolveQueuedManifest(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool hds = saved.EngineHost is "f4m" or "genericf4m" or "genericf4mdecrypter";
        Uri ParseManifest(Uri input) => hds ? LegacyHdsInput(input) : LegacyHlsInput(input);

        if (saved.RequiresAccount) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = LegacyManifestProperties(saved);
        Uri original = ParseManifest(hds ? saved.Hds?.Manifest : saved.Hls?.Playlist) ??
            ParseManifest(saved.Url) ?? ParseManifest(source);
        if (original == null)
        {
            var manifests = new[] { "URL", "url", "URL_CONTENT", "URL_ORIGIN", "URL_CONTAINER" }
                .SelectMany(key => new[] { Get(properties, key), Get(descriptor, key) })
                .Select(value => Uri.TryCreate(value, UriKind.Absolute, out var candidate) ? ParseManifest(candidate) : null)
                .Where(candidate => candidate != null).Distinct().Take(2).ToArray();
            if (manifests.Length == 1) original = manifests[0];
        }
        if (original == null) return null;
        var referrer = hds ? saved.Hds?.Referrer : saved.Hls?.Referrer;
        referrer ??= DirectHttpAddress(Get(properties, "Referer") ?? Get(descriptor, "Referer") ?? Get(properties, "URL_REFERRER") ?? Get(descriptor, "URL_REFERRER"));
        if (!IsDebridPublicLink(referrer)) referrer = null;
        string hdsPrefix = hds ? Get(properties, "fragmentUrl") ?? Get(descriptor, "fragmentUrl") : null;
        string hdsStream = hds ? Get(properties, "streamId") ?? Get(descriptor, "streamId") : null;
        var package = hds ? await DiscoverHds(original, destination, token, referrer, hdsPrefix, hdsStream) :
            await DiscoverHlsFile(original, destination, token, referrer,
                includeAlternateAudio: HasLegacyHlsAudio(properties) || saved.Hls?.IncludeAlternateAudio == true);
        if (package == null && hds && saved.Hds == null && !string.IsNullOrWhiteSpace(hdsPrefix) &&
            !string.IsNullOrWhiteSpace(hdsStream) && Number(properties, "width") is > 0 and var width &&
            Number(properties, "height") is > 0 and var height && Number(properties, "bitrate") is > 0 and var bitrate)
        {
            package = await DiscoverHds(original, destination, token, referrer, savedStream: hdsStream);
            package?.Files.RemoveAll(file => file.Hds.Width != width || file.Hds.Height != height || file.Hds.Bitrate != bitrate);
        }
        if (package == null) return null;
        string track = hds ? saved.Hds?.Track : saved.Hls?.Variant;
        var matches = package.Files.Where(file => track != null
            ? (hds ? file.Hds?.Track : file.Hls?.Variant) == track
            : hds && (!string.IsNullOrWhiteSpace(hdsPrefix) || !string.IsNullOrWhiteSpace(hdsStream)) ||
                (!hds ? file.Hls?.Variant == "" || LegacyHlsQualityOrName(saved, file, properties, usePlaylistMetadata: true) :
                    string.Equals(saved.Name, file.Name, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        var current = matches.Length == 1 ? matches[0] : null;
        if (current == null) return null;
        current.Name = saved.Name;
        current.RelativeFolder = saved.RelativeFolder;
        current.Checksum = ReadQueuedChecksum(saved);
        return current;
    }

    private static bool IsGenericLegacyHls(DownloadFile saved) => saved.EngineHost is "m3u8" or "genericm3u8" or "genericm3u8decrypter";

    private static Dictionary<string, object> LegacyManifestProperties(DownloadFile saved)
    {
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = new Dictionary<string, object>(descriptor ?? new Dictionary<string, object>(), StringComparer.Ordinal);
        foreach (var entry in Map(descriptor, "properties") ?? new Dictionary<string, object>())
            properties[entry.Key] = entry.Value;
        return properties;
    }

    private static bool HasLegacyHlsAudio(Dictionary<string, object> properties) =>
        new[] { "m3u8_audio_group", "m3u8_audio_lng", "m3u8_audio_name" }
            .Any(key => !string.IsNullOrWhiteSpace(Get(properties, key)));

    private static bool LegacyHlsQualityOrName(DownloadFile saved, DownloadFile candidate, Dictionary<string, object> properties,
        bool usePlaylistMetadata = false)
    {
        long? width = Number(properties, "width");
        long? height = Number(properties, "height");
        long? bandwidth = Number(properties, "hlsBandwidth");
        long? average = usePlaylistMetadata ? Number(properties, "hlsBandwidthAverage") : null;
        long? frameRate = usePlaylistMetadata ? Number(properties, "framerate") : null;
        string codecs = usePlaylistMetadata ? Get(properties, "m3u8_codecs") : null;
        bool hasAudio = usePlaylistMetadata && HasLegacyHlsAudio(properties);
        if (width is not > 0 && height is not > 0 && bandwidth is not > 0 && average is not > 0 &&
            frameRate is not > 0 && string.IsNullOrWhiteSpace(codecs) && !hasAudio)
            return string.Equals(saved.Name, candidate.Name, StringComparison.OrdinalIgnoreCase);
        if (candidate.Hls?.Variant?.Split('|') is not { Length: >= 4 } fields) return false;
        var resolution = fields[0].Split('x');
        return (width is not > 0 || resolution.Length == 2 && long.TryParse(resolution[0], out long w) && w == width) &&
            (height is not > 0 || resolution.Length == 2 && long.TryParse(resolution[1], out long h) && h == height) &&
            (bandwidth is not > 0 || long.TryParse(fields[1], out long rate) && rate == bandwidth) &&
            (average is not > 0 || candidate.Hls.AverageBandwidth == average) &&
            (frameRate is not > 0 || candidate.Hls.FrameRate == frameRate) &&
            Matches(codecs, fields[2]) &&
            (!hasAudio || Matches(Get(properties, "m3u8_audio_group"), candidate.Hls.AudioGroup) &&
                Matches(Get(properties, "m3u8_audio_lng"), candidate.Hls.AudioLanguage) &&
                Matches(Get(properties, "m3u8_audio_name"), candidate.Hls.AudioName));

        bool Matches(string expected, string actual) => string.IsNullOrWhiteSpace(expected) ||
            string.Equals(expected.Trim(), actual?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private async Task<DownloadFile> ResolveQueuedPublicListing(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize || !IsDebridPublicLink(saved.Url)) return null;
        var start = source;
        DownloadFile current;
        Func<Uri, bool> allowed;
        if (saved.EngineHost == "genericramdecrypter")
        {
            if (!IsDebridPublicLink(start) || !start.AbsolutePath.EndsWith(".ram", StringComparison.OrdinalIgnoreCase)) return null;
            var package = await DiscoverRamPlaylist(start, destination, token);
            current = package?.Files.SingleOrDefault(file => file.Url == saved.Url);
            allowed = address => address == saved.Url;
        }
        else
        {
            if (IsDirectoryIndexInput(start) && !Uri.TryCreate(start.OriginalString.Substring("directoryindex:".Length), UriKind.Absolute, out start))
                return null;
            if (!IsDebridPublicLink(start) || !start.AbsolutePath.EndsWith("/", StringComparison.Ordinal) ||
                !IsDirectoryChild(start, saved.Url) || saved.Url.AbsolutePath.EndsWith("/", StringComparison.Ordinal)) return null;
            string name = FileNames.Safe(Uri.UnescapeDataString(saved.Url.Segments.Last()));
            current = new DownloadFile { Url = saved.Url, Name = name, Category = FileNames.Category(name) };
            allowed = address => IsDirectoryChild(start, address) && address.AbsolutePath == saved.Url.AbsolutePath;
        }
        return await RestorePublicListedFile(saved, current, start, allowed, token);
    }

    private async Task<DownloadFile> RestorePublicListedFile(DownloadFile saved, DownloadFile current, Uri referrer,
        Func<Uri, bool> allowed, CancellationToken token, bool allowUnknownSize = false)
    {
        if (current == null || saved.RequiresAccount || !allowUnknownSize && (saved.Size is not > 0 || saved.HasEstimatedSize) ||
            !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        using var response = await GetFollowing(current.Url, token, (request, address) =>
        {
            if (!IsDebridPublicLink(address) || !allowed(address))
                throw new System.IO.InvalidDataException("The file redirected outside the selected listing.");
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            request.Headers.Referrer = referrer;
        });
        if (IsUnexpectedHtml(response, current) ||
            response.Content.Headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))) return null;
        current.Size = response.StatusCode switch
        {
            HttpStatusCode.PartialContent when response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
            HttpStatusCode.OK => response.Content.Headers.ContentLength,
            _ => null
        };
        if (current.Size is not > 0) return null;
        current.HasEstimatedSize = false;
        current.SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = referrer.AbsoluteUri };
        if (allowUnknownSize && (saved.Size is not > 0 || saved.HasEstimatedSize) && current.Size is > 0)
        {
            current.Checksum = ReadQueuedChecksum(saved);
            return current;
        }
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }
}
