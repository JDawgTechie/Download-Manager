using System.Collections;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex PeerTubeVideoPath = new(
        @"\A/(?:w|videos/(?:watch|embed)|api/v1/videos)/([A-Za-z0-9-]{20,36})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex PeerTubeCollectionPath = new(
        @"\A/(c|a|video-channels|accounts)/([A-Za-z0-9_.@-]{1,160})/videos/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex PeerTubePlaylistPath = new(
        @"\A/(?:w/p|videos/watch/playlist)/([A-Za-z0-9-]{20,36})/?\z", RegexOptions.CultureInvariant);

    private sealed record PeerTubeVariant(long Id, bool Fragmented, Uri Download, string Extension,
        long? Size, long Height, long Fps, bool Complete);
    private sealed record PeerTubeStream(long PlaylistId, HlsVariant Variant, MediaSequence Sequence);

    private static bool PeerTubeHttps(Uri address) => address.Scheme == Uri.UriSchemeHttps && address.UserInfo.Length == 0;

    private static Uri PeerTubeVideoApi(Uri source, string id) => new(source, "/api/v1/videos/" + id);

    private async Task<Package> DiscoverPeerTube(Uri source, string destination, CancellationToken token)
    {
        if (!PeerTubeHttps(source)) return null;
        var videoPath = PeerTubeVideoPath.Match(source.AbsolutePath);
        if (videoPath.Success)
        {
            var api = PeerTubeVideoApi(source, videoPath.Groups[1].Value);
            var video = await ReadPeerTubeJson(api, token);
            if (video == null || !Guid.TryParseExact(Get(video, "uuid"), "D", out var uuid)) return null;
            EnsurePeerTubeDownloadAllowed(video);
            var variant = PeerTubeVariants(video).FirstOrDefault();
            bool split = HasSeparatePeerTubeTracks(video);
            var stream = variant?.Complete == true ? null : await FindPeerTubeStream(video, null, split, token);
            string title = Get(video, "name") ?? uuid.ToString("D");
            var package = new Package { Source = source, Destination = destination, Name = title };
            var address = PeerTubeVideoApi(api, uuid.ToString("D"));
            if (stream != null)
            {
                package.Files.Add(new DownloadFile
                {
                    Name = title + ".mp4", Url = address, Category = FileCategory.Video,
                    PeerTube = new PeerTubeFile(null, false, null, stream.PlaylistId, stream.Variant.Id)
                });
            }
            else if (variant != null && (variant.Complete || !split))
            {
                package.Files.Add(new DownloadFile
                {
                    Name = title + variant.Extension, Url = address, Size = variant.Size,
                    Category = PeerTubeFileCategory(variant.Extension), PeerTube = new PeerTubeFile(variant.Id, variant.Fragmented, null)
                });
            }
            else throw new InvalidDataException("PeerTube did not offer a downloadable video file.");
            return package;
        }

        var playlist = PeerTubePlaylistPath.Match(source.AbsolutePath);
        if (playlist.Success)
        {
            var playlistApi = new Uri(source, "/api/v1/video-playlists/" + playlist.Groups[1].Value);
            var metadata = await ReadPeerTubeJson(playlistApi, token);
            string title = Get(metadata, "displayName");
            if (!Guid.TryParseExact(Get(metadata, "uuid"), "D", out var id) || string.IsNullOrWhiteSpace(title)) return null;
            if (Number(Map(metadata, "privacy"), "id") != 1)
                throw new InvalidDataException("This PeerTube playlist is not public.");
            playlistApi = new Uri(playlistApi, "/api/v1/video-playlists/" + id.ToString("D"));
            return await ReadPeerTubeCollection(source, destination, playlistApi, title, true, token);
        }

        var collection = PeerTubeCollectionPath.Match(source.AbsolutePath);
        if (!collection.Success || collection.Groups[2].Value is "." or "..") return null;
        string kind = collection.Groups[1].Value is ("c" or "video-channels") ? "video-channels" : "accounts";
        string handle = Uri.EscapeDataString(collection.Groups[2].Value);
        var collectionApi = new Uri(source, $"/api/v1/{kind}/{handle}");
        var owner = await ReadPeerTubeJson(collectionApi, token);
        if (Number(owner, "id") == null || string.IsNullOrWhiteSpace(Get(owner, "name"))) return null;

        return await ReadPeerTubeCollection(source, destination, collectionApi, Get(owner, "displayName") ?? Get(owner, "name"),
            false, token);
    }

    private async Task<Package> ReadPeerTubeCollection(Uri source, string destination, Uri api, string title, bool playlist,
        CancellationToken token)
    {
        const int pageSize = 25;
        var package = new Package { Source = source, Destination = destination, Name = title };
        var seen = new HashSet<Guid>();
        for (int start = 0; start < 10000;)
        {
            string query = string.Format(CultureInfo.InvariantCulture, "/videos?start={0}&count={1}", start, pageSize);
            if (!playlist) query += "&sort=-publishedAt";
            var page = await ReadPeerTubeJson(new Uri(api.AbsoluteUri + query), token);
            if (page == null || Number(page, "total") is not long total ||
                !page.TryGetValue("data", out var data) || data is not IList entries || entries.Count > pageSize)
                throw new InvalidDataException("PeerTube did not return a complete video listing.");
            foreach (var item in entries.OfType<Dictionary<string, object>>())
            {
                var video = playlist ? Map(item, "video") : item;
                if (!Guid.TryParseExact(Get(video, "uuid"), "D", out var uuid) || !seen.Add(uuid)) continue;
                if (PeerTubeTrue(video, "isLive") || PeerTubeFalse(video, "downloadEnabled") ||
                    Number(Map(video, "privacy"), "id") is long privacy && privacy is not (1 or 2))
                    continue;
                string name = Get(video, "name") ?? uuid.ToString("D");
                package.Files.Add(new DownloadFile
                {
                    Name = name, Url = PeerTubeVideoApi(api, uuid.ToString("D")), Category = FileCategory.Video,
                    PeerTube = new PeerTubeFile(null, false, name)
                });
            }
            start += entries.Count;
            if (start >= total)
            {
                if (package.Files.Count == 0) throw new InvalidDataException("PeerTube found no downloadable videos.");
                return package;
            }
            if (entries.Count == 0) break;
        }
        throw new InvalidDataException("PeerTube did not return the full collection.");
    }

    private async Task<DownloadFile> ResolveQueuedPeerTubeFile(DownloadFile file, Uri source, CancellationToken token)
    {
        if (file.RequiresAccount || file.Size is not long size || file.HasEstimatedSize)
            return null;
        bool IsVideo(Uri url) => url is { IsAbsoluteUri: true } && PeerTubeHttps(url) && PeerTubeVideoPath.IsMatch(url.AbsolutePath);
        var page = IsVideo(file.Url) ? file.Url : IsVideo(source) ? source : null;
        if (page == null) return null;
        var path = PeerTubeVideoPath.Match(page.AbsolutePath);

        var api = PeerTubeVideoApi(page, path.Groups[1].Value);
        var video = await ReadPeerTubeJson(api, token);
        if (!Guid.TryParseExact(Get(video, "uuid"), "D", out var id)) return null;
        EnsurePeerTubeDownloadAllowed(video);
        var matching = PeerTubeVariants(video).Where(variant => variant.Size == size &&
            (file.PeerTube?.FileId == null || variant.Id == file.PeerTube.FileId && variant.Fragmented == file.PeerTube.Fragmented) &&
            (IsVideo(file.Url) || file.Url is { IsAbsoluteUri: true } && variant.Download != null &&
                variant.Download.Host == file.Url.Host && variant.Download.AbsolutePath == file.Url.AbsolutePath) &&
            string.Equals(variant.Extension, FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matching.Length != 1) return null;

        var fileVariant = matching[0];
        return new DownloadFile
        {
            Name = file.Name, Category = file.Category, Url = PeerTubeVideoApi(api, id.ToString("D")), Size = size,
            Checksum = ReadQueuedChecksum(file), RelativeFolder = file.RelativeFolder,
            PeerTube = new PeerTubeFile(fileVariant.Id, fileVariant.Fragmented, null)
        };
    }

    internal async Task<(DownloadFile File, MediaSequence Stream)> ResolvePeerTubeDownload(DownloadFile file, CancellationToken token)
    {
        if (!PeerTubeHttps(file.Url) || !file.Url.AbsolutePath.StartsWith("/api/v1/videos/", StringComparison.Ordinal) ||
            !Guid.TryParseExact(file.Url.Segments.Last(), "D", out var id))
            throw new InvalidDataException("The saved PeerTube video address is invalid.");
        var video = await ReadPeerTubeJson(file.Url, token);
        if (!Guid.TryParseExact(Get(video, "uuid"), "D", out var current) || id != current)
            throw new InvalidDataException("PeerTube no longer returns this video.");
        EnsurePeerTubeDownloadAllowed(video);
        var selection = file.PeerTube;
        var variant = PeerTubeVariants(video).FirstOrDefault(entry => selection.FileId == null ||
            entry.Id == selection.FileId && entry.Fragmented == selection.Fragmented);
        bool split = HasSeparatePeerTubeTracks(video);
        if (selection.PlaylistId.HasValue || selection.FileId == null && variant?.Complete != true)
        {
            var stream = await FindPeerTubeStream(video, selection, split, token);
            if (stream != null)
            {
                return (new DownloadFile
                {
                    Name = PeerTubeResolvedName(file, ".mp4"), Url = file.Url, Category = FileCategory.Video,
                    PeerTube = selection with { PlaylistId = stream.PlaylistId, StreamVariant = stream.Variant.Id }
                }, stream.Sequence);
            }
            if (selection.PlaylistId.HasValue || split)
                throw new InvalidDataException("PeerTube no longer offers the selected audio and video stream.");
        }
        if (variant == null || file.Size is long expected && expected != variant.Size)
            throw new InvalidDataException("The selected PeerTube file changed. Find the video again before downloading.");
        return (new DownloadFile
        {
            Name = PeerTubeResolvedName(file, variant.Extension), Url = variant.Download,
            PeerTube = selection with { FileId = variant.Id, Fragmented = variant.Fragmented },
            Category = PeerTubeFileCategory(variant.Extension),
            Size = variant.Size, Checksum = file.Checksum
        }, null);
    }

    private static string PeerTubeResolvedName(DownloadFile file, string extension) =>
        file.PeerTube.DefaultName == file.Name ? file.Name + extension : file.Name;

    private static bool HasSeparatePeerTubeTracks(Dictionary<string, object> video) =>
        PeerTubeRows(video, "streamingPlaylists").Any(playlist =>
        {
            var files = PeerTubeRows(playlist, "files").ToArray();
            return files.Any(file => PeerTubeTrue(file, "hasAudio") && PeerTubeFalse(file, "hasVideo")) &&
                files.Any(file => PeerTubeTrue(file, "hasVideo") && PeerTubeFalse(file, "hasAudio"));
        });

    private async Task<PeerTubeStream> FindPeerTubeStream(Dictionary<string, object> video, PeerTubeFile saved, bool split,
        CancellationToken token)
    {
        foreach (var playlist in PeerTubeRows(video, "streamingPlaylists"))
        {
            if (Number(playlist, "type") != 1 || Number(playlist, "id") is not long id ||
                saved?.PlaylistId is long requested && id != requested ||
                !Uri.TryCreate(Get(playlist, "playlistUrl"), UriKind.Absolute, out var address) || !PeerTubeHttps(address))
                continue;
            try
            {
                var manifest = await ReadHlsManifest(address, token);
                foreach (var variant in ReadHlsVariants(manifest).OrderByDescending(option => option.Bandwidth))
                {
                    if (split && variant.Audio == null || saved?.StreamVariant is { } selected && variant.Id != selected)
                        continue;
                    var sequence = await ReadHlsSequence(manifest, variant, token);
                    if (sequence != null && !sequence.TransportStream)
                        return new PeerTubeStream(id, variant, sequence);
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is HttpRequestException or IOException or InvalidDataException or TimeoutException)
            {
            }
        }
        return null;
    }

    private async Task<Dictionary<string, object>> ReadPeerTubeJson(Uri api, CancellationToken token)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
        probe.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var response = await GetFollowing(api, probe.Token, (_, address) =>
            {
                if (!PeerTubeHttps(address) || address.Authority != api.Authority)
                    throw new InvalidDataException("The PeerTube API redirected to another server.");
            });
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
            return Parse(await ReadText(response.Content, probe.Token));
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or ArgumentException or InvalidOperationException
                or OperationCanceledException or TimeoutException)
        {
            return null;
        }
    }

    private static IEnumerable<Dictionary<string, object>> PeerTubeRows(Dictionary<string, object> parent, string key) =>
        parent.TryGetValue(key, out var value) && value is IEnumerable rows ? rows.OfType<Dictionary<string, object>>() :
            Enumerable.Empty<Dictionary<string, object>>();

    private static bool PeerTubeTrue(Dictionary<string, object> row, string key) => row.TryGetValue(key, out var value) && value is true;
    private static bool PeerTubeFalse(Dictionary<string, object> row, string key) => row.TryGetValue(key, out var value) && value is false;

    private static void EnsurePeerTubeDownloadAllowed(Dictionary<string, object> video)
    {
        if (!PeerTubeTrue(video, "downloadEnabled") || Number(Map(video, "privacy"), "id") is not (1 or 2))
            throw new InvalidDataException("PeerTube does not allow this video to be downloaded publicly.");
        if (PeerTubeTrue(video, "isLive"))
            throw new InvalidDataException("Live PeerTube videos cannot be saved as files.");
    }

    private static FileCategory PeerTubeFileCategory(string extension) =>
        extension is ".mp3" or ".m4a" or ".opus" or ".ogg" ? FileCategory.Audio : FileCategory.Video;

    private static IEnumerable<PeerTubeVariant> PeerTubeVariants(Dictionary<string, object> video)
    {
        var rows = PeerTubeRows(video, "files").Select(file => (File: file, Fragmented: false))
            .Concat(PeerTubeRows(video, "streamingPlaylists").SelectMany(playlist =>
                PeerTubeRows(playlist, "files").Select(file => (File: file, Fragmented: true))));
        var variants = new List<PeerTubeVariant>();
        foreach (var (file, fragmented) in rows)
        {
            if (Number(file, "id") is not long id ||
                !Uri.TryCreate(Get(file, "fileDownloadUrl"), UriKind.Absolute, out var address) || !PeerTubeHttps(address))
                continue;
            string extension = Uri.TryCreate(Get(file, "fileUrl"), UriKind.Absolute, out var media)
                ? FileNames.Extension(media.AbsolutePath).ToLowerInvariant() : "";
            if (extension is not (".mp4" or ".webm" or ".m4a" or ".mp3" or ".ogv" or ".ogg" or ".opus")) extension = ".mp4";
            long height = Number(file, "height") ?? Number(Map(file, "resolution"), "id") ?? 0;
            variants.Add(new PeerTubeVariant(id, fragmented, address, extension, Number(file, "size"), height,
                Number(file, "fps") ?? 0, !PeerTubeFalse(file, "hasAudio") && !PeerTubeFalse(file, "hasVideo")));
        }
        return variants.OrderByDescending(variant => variant.Complete).ThenByDescending(variant => variant.Height)
            .ThenByDescending(variant => variant.Fps).ThenBy(variant => variant.Fragmented);
    }
}
