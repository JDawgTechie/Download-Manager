using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Facecast = "facecast.net";
    private static readonly Uri FacecastOrigin = new("https://facecast.net/");
    private static readonly Regex FacecastPath = new(@"\A/[vw]/(?<id>[a-zA-Z0-9]{1,80})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex FacecastEventId = new(@"\A[a-zA-Z0-9_-]{1,80}\z", RegexOptions.CultureInvariant);

    private static bool IsFacecastRecording(Uri source) => IsPostVideoAddress(source, Facecast) &&
        FacecastPath.IsMatch(source.AbsolutePath);

    private async Task<Package> DiscoverFacecast(Uri source, string destination, CancellationToken token, string recordingPath = null)
    {
        if (!IsFacecastRecording(source)) return null;
        var (playlist, title) = await ReadFacecastPlaylist(source, token, recordingPath);
        return playlist == null ? null : await DiscoverHlsPackage(source, playlist, title, destination, token, FacecastOrigin, ValidateFacecast);
    }

    private async Task<DownloadFile> ResolveQueuedFacecast(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = ReadQueuedProperties(saved);
        var retained = ReadRetainedLegacyHls(saved);
        var pages = ReadQueuedStreamPages(saved, source, IsFacecastRecording)
            .Concat(ReadQueuedDescriptorPages(saved, IsFacecastRecording))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")))
            .Concat(retained.Select(input => input.Referrer)).Where(IsFacecastRecording)
            .GroupBy(page => FacecastPath.Match(page.AbsolutePath).Groups["id"].Value, StringComparer.Ordinal)
            .Take(2).ToArray();
        if (pages.Length != 1 || retained.Length > 1) return null;
        var previous = saved.Hls?.Playlist ?? retained.SingleOrDefault().Playlist;
        if (previous != null && !IsPostVideoAddress(previous, Facecast)) return null;
        var package = await DiscoverFacecast(pages[0].First(), destination, token, saved.Hls?.Playlist.AbsolutePath);
        if (package == null) return null;
        if (saved.Hls != null && !package.Files.Any(file => file.Hls?.Playlist.AbsolutePath == previous?.AbsolutePath)) return null;
        if (TryRestoreRetainedHls(saved, package, out var exact) && exact != null) return exact;
        if (saved.Hls != null) return null;

        bool originalEventName = previous == null && package.Files.Count == 1 &&
            Number(properties, "width") is not > 0 && Number(properties, "height") is not > 0 &&
            Number(properties, "hlsBandwidth") is not > 0 &&
            string.Equals(saved.Name, package.Name + ".mp4", StringComparison.OrdinalIgnoreCase);
        var matches = package.Files.Where(candidate => candidate.Hls != null &&
            (previous == null || candidate.Hls.Playlist.AbsolutePath == previous.AbsolutePath) &&
            (originalEventName || LegacyHlsQualityOrName(saved, candidate, properties))).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var current = matches[0];
        current.Name = saved.Name;
        current.RelativeFolder = saved.RelativeFolder;
        current.Checksum = ReadQueuedChecksum(saved);
        return current;
    }

    private async Task<Uri> RenewFacecastPlaylist(DownloadFile file, CancellationToken token)
    {
        var (playlist, _) = await ReadFacecastPlaylist(file.Url, token, file.Hls.Playlist.AbsolutePath);
        if (playlist == null || !IsPostVideoAddress(file.Hls.Playlist, Facecast) ||
            playlist.AbsolutePath != file.Hls.Playlist.AbsolutePath)
            throw new IOException("Facecast did not return the saved recording.");
        return playlist;
    }

    private async Task<(Uri Playlist, string Title)> ReadFacecastPlaylist(Uri source, CancellationToken token, string recordingPath = null)
    {
        string code = FacecastPath.Match(source.AbsolutePath).Groups["id"].Value;
        using var servers = await GetFollowing(new Uri(FacecastOrigin, "ajaj/get_servers"), token, ValidateFacecast);
        if (!servers.IsSuccessStatusCode) return default;
        var data = Parse("{\"servers\":" + await ReadText(servers.Content, token) + "}");
        foreach (var value in ArdObjects(data, "servers").Take(8))
        {
            string host = Get(value, "src");
            if (string.IsNullOrWhiteSpace(host) || Uri.CheckHostName(host) != UriHostNameType.Dns ||
                !Uri.TryCreate("https://" + host + "/", UriKind.Absolute, out var server) || !IsPostVideoAddress(server, Facecast)) continue;
            using var eventResponse = await GetFollowing(new Uri(server, "eventdata?code=" + code + "&ref="), token, ValidateFacecast);
            if (eventResponse.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadGateway or
                HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout) continue;
            if (!eventResponse.IsSuccessStatusCode) throw new IOException($"Facecast returned HTTP {(int)eventResponse.StatusCode}.");
            var item = Parse(await ReadText(eventResponse.Content, token));
            string id = Get(item, "id");
            if (string.IsNullOrWhiteSpace(id) || !FacecastEventId.IsMatch(id) || item?.ContainsKey("error") == true) continue;
            var playlist = new Uri(server, $"public/{id}.m3u8");
            if (recordingPath != null && playlist.AbsolutePath != recordingPath) continue;
            long? start = Number(item, "date_plan_start_ts");
            if (start > DateTimeOffset.UtcNow.ToUnixTimeSeconds() || ArdFlag(item, "is_live") || Number(item, "is_live") == 1)
                throw new IOException("Facecast downloads are available for completed public broadcasts.");
            string name = Get(item, "name") ?? code;
            if (start is >= 0 and <= 253402300799)
                name = DateTimeOffset.FromUnixTimeSeconds(start.Value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "_" + name;
            using var probe = await GetFollowing(playlist, token, ValidateFacecast);
            if (probe.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                throw new IOException("Facecast did not make a public recording available.");
            if (!probe.IsSuccessStatusCode) continue;
            return (playlist, FileNames.Safe(name));
        }
        return default;
    }

    private static void ValidateFacecast(HttpRequestMessage request, Uri address)
    {
        if (address.Scheme != "https" || !IsPostVideoAddress(address, Facecast))
            throw new InvalidDataException("Facecast redirected outside its event service.");
        request.Headers.Referrer = FacecastOrigin;
    }
}
