using System.Collections;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private sealed record BrightcovePlayer(Uri Configuration, Uri Playback);
    private sealed record BrightcoveVariant(string Key, Uri Url, string Name, long? Size);

    private static Uri ReadBrightcoveEmbed(Uri page, string attributes)
    {
        var source = ReadMediaLink(page, ReadHtmlAttribute(attributes, "src"));
        if (TryBrightcovePlayer(source, out _)) return source;
        string account = ReadHtmlAttribute(attributes, "data-account");
        string video = ReadHtmlAttribute(attributes, "data-video-id");
        string player = ReadHtmlAttribute(attributes, "data-player");
        string embed = ReadHtmlAttribute(attributes, "data-embed");
        if (embed.Length == 0) embed = "default";
        if (!LNumericId.IsMatch(account) || !BrightcoveName.IsMatch(player) || !BrightcoveName.IsMatch(embed) ||
            !Regex.IsMatch(video, @"\A(?:[0-9]{1,24}|ref:[A-Za-z0-9_.-]{1,128})\z")) return null;
        return new Uri($"https://players.brightcove.net/{account}/{player}_{embed}/index.html?videoId={Uri.EscapeDataString(video)}");
    }

    private static bool TryBrightcovePlayer(Uri url, out BrightcovePlayer player)
    {
        player = null;
        if (url is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } ||
            !IsWeb(url) || url.Host != "players.brightcove.net") return false;
        var match = Regex.Match(url.AbsolutePath, @"\A/(\d+)/([A-Za-z0-9_-]+)/index\.html\z", RegexOptions.CultureInvariant);
        string video = HttpUtility.ParseQueryString(url.Query)["videoId"];
        if (!match.Success || video == null || !Regex.IsMatch(video, @"\A(?:[0-9]{1,24}|ref:[A-Za-z0-9_.-]{1,128})\z")) return false;

        string account = match.Groups[1].Value;
        player = new BrightcovePlayer(
            new Uri($"https://players.brightcove.net/{account}/{match.Groups[2].Value}/config.json"),
            new Uri($"https://edge.api.brightcove.com/playback/v1/accounts/{account}/videos/{video}"));
        return true;
    }

    private async Task<Dictionary<string, object>> ReadBrightcoveVideo(BrightcovePlayer player, CancellationToken token)
    {
        var config = await GetJson(player.Configuration, token);
        string key = Get(Map(config, "video_cloud"), "policy_key");
        if (string.IsNullOrEmpty(key) || !Regex.IsMatch(key, @"\A[A-Za-z0-9_+=/-]+\z"))
            throw new InvalidDataException("Brightcove did not publish a policy key for this player.");

        using var request = new HttpRequestMessage(HttpMethod.Get, player.Playback);
        request.Headers.TryAddWithoutValidation("Accept", "application/json;pk=" + key);
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode is 401 or 403)
            throw new InvalidDataException("Brightcove did not allow access to this video.");
        response.EnsureSuccessStatusCode();
        return Parse(await ReadText(response.Content, token));
    }

    private static (string Title, List<BrightcoveVariant> Variants) GetBrightcoveVariants(Dictionary<string, object> video)
    {
        string title = Get(video, "name") ?? "Brightcove";
        var variants = new List<BrightcoveVariant>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (video != null && video.TryGetValue("sources", out var sources) && sources is IEnumerable entries)
        {
            foreach (var entry in entries.OfType<Dictionary<string, object>>())
            {
                if (Get(entry, "container") != "MP4" || entry.ContainsKey("key_systems") ||
                    !Uri.TryCreate(Get(entry, "src"), UriKind.Absolute, out Uri media) ||
                    media.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(media.UserInfo))
                    continue;

                long? width = Number(entry, "width");
                long? height = Number(entry, "height");
                long? size = Number(entry, "size");
                string resolution = width > 0 && height > 0 ? $"{width}x{height}" : null;
                string rendition = $"{resolution}:{Number(entry, "encoding_rate")}:{size}";
                if (seen.Add(rendition))
                    variants.Add(new BrightcoveVariant(rendition, media,
                        string.IsNullOrEmpty(resolution) ? title + ".mp4" : $"{title}_{resolution}.mp4", size));
            }
        }
        return (title, variants);
    }

    private static IEnumerable<Uri> BrightcovePlaylists(Dictionary<string, object> video, bool dash = false)
    {
        if (video?.TryGetValue("sources", out object sources) != true || sources is not IEnumerable entries) yield break;
        foreach (var entry in entries.OfType<Dictionary<string, object>>())
        {
            string type = Get(entry, "type")?.ToLowerInvariant();
            bool supported = dash ? type == "application/dash+xml" : type is ("application/x-mpegurl" or "application/vnd.apple.mpegurl");
            if (entry.ContainsKey("key_systems") || !supported ||
                !Uri.TryCreate(Get(entry, "src"), UriKind.Absolute, out var playlist) ||
                playlist.Scheme != Uri.UriSchemeHttps || playlist.UserInfo.Length > 0)
                continue;
            yield return playlist;
        }
    }

    private static IEnumerable<BrightcoveVariant> BrightcoveArtwork(Dictionary<string, object> video)
    {
        var seen = new HashSet<Uri>();
        string title = Get(video, "name") ?? "Brightcove";
        foreach (string kind in new[] { "poster", "thumbnail" })
        {
            if (!Uri.TryCreate(Get(video, kind), UriKind.Absolute, out var image) ||
                image.Scheme != "https" || !IsDebridPublicLink(image) || !seen.Add(image)) continue;
            string extension = FileNames.Extension(image.AbsolutePath).ToLowerInvariant();
            if (extension is not ("" or ".jpg" or ".jpeg" or ".png" or ".webp")) continue;
            yield return new BrightcoveVariant("image:" + kind, image,
                FileNames.Safe(title + " " + kind) + (extension.Length == 0 ? ".jpg" : extension), null);
        }
    }

    private static void AddBrightcoveArtwork(Package package, Dictionary<string, object> video)
    {
        foreach (var image in BrightcoveArtwork(video))
            package.Files.Add(new DownloadFile
            {
                Name = image.Name, Url = package.Source, Category = FileCategory.Images, BrightcoveRendition = image.Key
            });
    }

    private async Task<Package> DiscoverBrightcove(Uri url, BrightcovePlayer player, string destination, CancellationToken token)
    {
        var video = await ReadBrightcoveVideo(player, token);
        var (title, variants) = GetBrightcoveVariants(video);
        if (variants.Count == 0)
        {
            foreach (var playlist in BrightcovePlaylists(video).Distinct())
            {
                if (await DiscoverHlsPackage(url, playlist, title, destination, token) is not { } streaming) continue;
                foreach (var file in streaming.Files) file.Hls = file.Hls with { Brightcove = true };
                AddBrightcoveArtwork(streaming, video);
                return streaming;
            }
            foreach (var manifest in BrightcovePlaylists(video, true).Distinct())
            {
                if (await DiscoverDashPackage(url, manifest, title, destination, token) is not { } streaming) continue;
                foreach (var file in streaming.Files) file.Dash = file.Dash with { Brightcove = true };
                AddBrightcoveArtwork(streaming, video);
                return streaming;
            }
            var images = new Package { Source = url, Name = title, Destination = destination };
            AddBrightcoveArtwork(images, video);
            if (images.Files.Count > 0) return images;
            throw new InvalidDataException("Brightcove did not offer a supported MP4 or streaming playlist for this video.");
        }
        var package = new Package { Source = url, Name = title, Destination = destination };
        foreach (var variant in variants)
            package.Files.Add(new DownloadFile
            {
                Name = variant.Name, Url = url, Size = variant.Size, Category = FileCategory.Video, BrightcoveRendition = variant.Key
            });
        AddBrightcoveArtwork(package, video);
        return package;
    }

    internal async Task<DownloadFile> ResolveBrightcoveDownload(DownloadFile file, CancellationToken token)
    {
        if (!TryBrightcovePlayer(file.Url, out var player))
            throw new InvalidDataException("The Brightcove player link is invalid.");
        var video = await ReadBrightcoveVideo(player, token);
        var (_, variants) = GetBrightcoveVariants(video);
        var variant = variants.Concat(BrightcoveArtwork(video)).FirstOrDefault(candidate => candidate.Key == file.BrightcoveRendition);
        if (variant == null) throw new InvalidDataException("The selected Brightcove video resolution is no longer available.");
        return new DownloadFile
        {
            Name = file.Name, Url = variant.Url, Size = variant.Size ?? file.Size, Category = file.Category,
            Checksum = file.Checksum, HttpPolicy = file.HttpPolicy
        };
    }

    private async Task<DownloadFile> ResolveQueuedBrightcove(DownloadFile file, Uri source, CancellationToken token)
    {
        if (file.RequiresAccount) return null;
        bool IsPlayer(Uri address) => TryBrightcovePlayer(address, out _);
        var pages = ReadQueuedStreamPages(file, source, IsPlayer).Concat(ReadQueuedDescriptorPages(file, IsPlayer))
            .GroupBy(address => TryBrightcovePlayer(address, out var saved) ? saved : null).Take(2).ToArray();
        if (pages.Length != 1) return null;
        var page = pages[0].First();
        if (!TryBrightcovePlayer(page, out var player)) return null;
        var video = await ReadBrightcoveVideo(player, token);
        var (title, variants) = GetBrightcoveVariants(video);
        var delivery = DirectHttpAddress(file.Url?.OriginalString);
        if (FileNames.Category(file.Name) == FileCategory.Images)
        {
            var artwork = BrightcoveArtwork(video).Where(item => file.BrightcoveRendition != null
                ? item.Key == file.BrightcoveRendition : SameBrightcoveMedia(item.Url, delivery)).Take(2).ToArray();
            if (artwork.Length != 1) return null;
            var image = artwork[0];
            var package = new Package { Source = page };
            package.Files.Add(new DownloadFile { Name = image.Name, Url = image.Url, Category = FileCategory.Images });
            var restored = await MatchQueuedPublishedMedia(file, package, candidate => SameBrightcoveMedia(candidate, image.Url),
                token, allowUnknownSize: true);
            if (restored != null)
            {
                restored.Url = page;
                restored.BrightcoveRendition = image.Key;
                restored.SavedHttpHeaders = null;
            }
            return restored;
        }
        var retained = file.Hls == null ? ReadRetainedLegacyHls(file) : [];
        if (retained.Length > 1) return null;
        var queuedPlaylist = file.Hls?.Playlist ?? retained.SingleOrDefault().Playlist ?? (delivery is { Scheme: "https" } &&
            delivery.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ? delivery : null);
        if (queuedPlaylist != null)
        {
            var published = BrightcovePlaylists(video).Where(uri => SameBrightcoveMedia(uri, queuedPlaylist)).Distinct().Take(2).ToArray();
            if (published.Length != 1) return null;
            var package = await DiscoverHlsPackage(page, published[0], title, "", token);
            var streams = package?.Files.Where(item => IsMatchingPublishedHls(item.Hls, file.Hls, queuedPlaylist)).Take(2).ToArray();
            if (streams?.Length != 1) return null;
            var stream = streams[0];
            stream.Name = file.Name;
            stream.RelativeFolder = file.RelativeFolder;
            stream.Hls = stream.Hls with { Brightcove = true };
            stream.Checksum = ReadQueuedChecksum(file);
            return stream;
        }
        if (file.Dash is { } savedDash)
        {
            var published = BrightcovePlaylists(video, true).Where(uri => SameBrightcoveMedia(uri, savedDash.Manifest)).Distinct().Take(2).ToArray();
            if (published.Length != 1) return null;
            var tracks = (await ReadDashPresentation(published[0], token)).Tracks;
            if (savedDash.Video != null && !tracks.Any(track => !track.Audio && track.Id == savedDash.Video) ||
                savedDash.Audio != null && !tracks.Any(track => track.Audio && track.Id == savedDash.Audio) ||
                savedDash.Video == null && savedDash.Audio == null) return null;
            return new DownloadFile
            {
                Name = file.Name, Url = page, Category = file.Category, Checksum = ReadQueuedChecksum(file),
                RelativeFolder = file.RelativeFolder,
                Dash = savedDash with { Manifest = published[0], Brightcove = true }
            };
        }
        if (file.Size is not > 0 || file.HasEstimatedSize ||
            !FileNames.Extension(file.Name).Equals(".mp4", StringComparison.OrdinalIgnoreCase)) return null;
        var matches = variants.Where(item => item.Size == file.Size &&
            (file.BrightcoveRendition == null || file.BrightcoveRendition == item.Key)).Take(2).ToArray();
        if (matches.Length != 1) return null;
        return new DownloadFile
        {
            Name = file.Name, Url = page, Size = file.Size, Category = FileCategory.Video, RelativeFolder = file.RelativeFolder,
            BrightcoveRendition = matches[0].Key, Checksum = ReadQueuedChecksum(file)
        };
    }

    private Task<Uri> ResolveBrightcovePlaylist(DownloadFile file, CancellationToken token) =>
        ResolveBrightcoveManifest(file.Url, file.Hls.Playlist, false, token);

    private async Task<Uri> ResolveBrightcoveManifest(Uri source, Uri previous, bool dash, CancellationToken token)
    {
        if (!TryBrightcovePlayer(source, out var player))
            throw new InvalidDataException("The saved Brightcove player link is invalid.");
        var video = await ReadBrightcoveVideo(player, token);
        return BrightcovePlaylists(video, dash).FirstOrDefault(playlist => SameBrightcoveMedia(playlist, previous)) ??
            throw new InvalidDataException("The selected Brightcove streaming playlist is no longer available.");
    }

    private static bool SameBrightcoveMedia(Uri address, Uri saved) => saved != null && address.Host == saved.Host &&
        address.AbsolutePath == saved.AbsolutePath;
}
