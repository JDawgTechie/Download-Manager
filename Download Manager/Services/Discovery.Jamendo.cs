using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri JamendoOrigin = new("https://www.jamendo.com/");
    private static readonly Regex JamendoPath = new(
        @"\A/(?:[a-z]{2}/)?(?<kind>track|t|album|playlist|artist|user)/(?<id>[0-9]+)(?:/[^/]+)?(?<favorites>/favorites)?/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static Match JamendoRoute(Uri source) =>
        IsPostVideoAddress(source, "jamendo.com") || IsPostVideoAddress(source, "jamen.do") ? JamendoPath.Match(source.AbsolutePath) : null;

    private static bool IsJamendoFile(Uri address) => address.Scheme == "https" && IsPostVideoAddress(address, "jamendo.com");

    private async Task<Dictionary<string, object>[]> ReadJamendo(string path, CancellationToken token)
    {
        var address = new Uri(JamendoOrigin, "api/" + path);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var sha = SHA1.Create();
        string time = timestamp.ToString(CultureInfo.InvariantCulture);
        string hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(address.AbsolutePath + time))).Replace("-", "").ToLowerInvariant();
        using var response = await GetFollowing(address, token, (request, target) =>
        {
            if (target.Scheme != "https" || target.Host != JamendoOrigin.Host || target.AbsolutePath != address.AbsolutePath)
                throw new InvalidDataException("The request redirected outside the Jamendo catalog.");
            request.Headers.Add("X-Jam-Call", "$" + hash + "*" + time + "~");
        });
        if (!response.IsSuccessStatusCode) return Array.Empty<Dictionary<string, object>>();
        string json = await ReadText(response.Content, token);
        return json.TrimStart().StartsWith("[", StringComparison.Ordinal)
            ? ArdObjects(Parse("{\"items\":" + json + "}"), "items") : Array.Empty<Dictionary<string, object>>();
    }

    private static string JamendoId(Dictionary<string, object> entry) =>
        Number(entry, "id") is { } id && id > 0 ? id.ToString(CultureInfo.InvariantCulture) : "";

    private async Task<IReadOnlyList<Package>> DiscoverJamendo(Uri source, string destination, bool expand, CancellationToken token)
    {
        var route = JamendoRoute(source);
        if (route?.Success != true) return null;
        string kind = route.Groups["kind"].Value.ToLowerInvariant();
        string id = route.Groups["id"].Value;
        var packages = new List<Package>();
        if (kind is "track" or "t")
        {
            await AddCollection(new[] { new Dictionary<string, object> { ["id"] = id } }, "", false);
            return packages;
        }
        if (!expand) return null;
        if (kind == "user")
        {
            bool favorites = route.Groups["favorites"].Success;
            var user = (await ReadJamendo("users?id%5B%5D=" + id, token)).FirstOrDefault();
            string userName = Get(user, "dispname");
            var seen = new HashSet<string>();
            for (int offset = 0; ; offset += 100)
            {
                string endpoint = favorites ? "favorites/track?type=track&order=dateFavorite_desc" : "playlists?order=dateCreated_desc";
                var items = await ReadJamendo(endpoint + "&userId=" + id + "&limit=100&offset=" + offset.ToString(CultureInfo.InvariantCulture), token);
                var fresh = items.Where(item => seen.Add(JamendoId(item))).ToArray();
                if (favorites) await AddCollection(fresh, userName, false);
                else foreach (var playlist in fresh) await AddPlaylist(playlist, userName);
                if (items.Length < 100 || fresh.Length == 0) break;
            }
        }
        else
        {
            var collection = (await ReadJamendo(kind + "s?id%5B%5D=" + id, token)).FirstOrDefault();
            if (collection == null || !string.IsNullOrEmpty(Get(Map(collection, "status"), "nonAvailabilityReason"))) return null;
            string title = Get(collection, "name");
            if (kind == "artist")
            {
                foreach (var album in ArdObjects(collection, "albums"))
                {
                    string albumId = JamendoId(album);
                    if (albumId.Length > 0)
                        packages.AddRange(await DiscoverJamendo(new Uri(JamendoOrigin, "album/" + albumId), destination, true, token)
                            ?? Array.Empty<Package>());
                }
                await AddCollection(ArdObjects(collection, "singles"), title + " - Singles", false);
            }
            else if (kind == "playlist")
            {
                string userId = Get(collection, "userId");
                var owner = long.TryParse(userId, NumberStyles.None, CultureInfo.InvariantCulture, out _)
                    ? (await ReadJamendo("users?id%5B%5D=" + userId, token)).FirstOrDefault() : null;
                await AddPlaylist(collection, Get(owner, "dispname"));
            }
            else await AddCollection(ArdObjects(collection, "tracks"), title, true);
        }
        return packages;

        Task AddPlaylist(Dictionary<string, object> playlist, string owner)
        {
            string name = Get(playlist, "name");
            return AddCollection(ArdObjects(playlist, "tracks"), string.IsNullOrWhiteSpace(owner) ? name : owner + " - " + name, true);
        }

        async Task AddCollection(Dictionary<string, object>[] entries, string title, bool numbered)
        {
            var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title ?? "") };
            bool zeroBased = entries.Any(track => Number(track, "position") == 0);
            foreach (var batch in entries.Select((entry, position) => (Entry: entry, Index: position)).GroupBy(item => item.Index / 50))
            {
                string ids = string.Join("&", batch.Select(item => JamendoId(item.Entry)).Where(value => value.Length > 0)
                    .Distinct().Select(value => "id%5B%5D=" + value));
                if (ids.Length == 0) continue;
                var tracks = await ReadJamendo("tracks?" + ids, token);
                foreach (var item in batch)
                {
                    string trackId = JamendoId(item.Entry);
                    var track = tracks.FirstOrDefault(match => JamendoId(match) == trackId);
                    if (JamendoDownload(track) == null) continue;
                    string name = Get(track, "name");
                    if (string.IsNullOrWhiteSpace(name)) name = trackId;
                    if (numbered)
                    {
                        long position = Number(item.Entry, "position") ?? item.Index + (zeroBased ? 0 : 1);
                        name = (position + (zeroBased ? 1 : 0)).ToString(CultureInfo.InvariantCulture) + ". " + name;
                    }
                    var address = new Uri(JamendoOrigin, "track/" + trackId);
                    AddEGalleryFile(package, address, name + ".mp3");
                    package.Files.Last().HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
                }
            }
            if (package.Files.Count > 0)
            {
                if (string.IsNullOrWhiteSpace(title)) package.Name = Path.GetFileNameWithoutExtension(package.Files[0].Name);
                packages.Add(package);
            }
        }
    }

    private static Uri JamendoDownload(Dictionary<string, object> track)
    {
        if (track == null || Number(track, "isDownloadable") == 0 ||
            !string.IsNullOrEmpty(Get(Map(track, "status"), "nonAvailabilityReason"))) return null;
        var address = ReadMediaLink(JamendoOrigin, Get(Map(track, "download"), "mp3"));
        return address != null && IsJamendoFile(address) ? address : null;
    }

    private async Task<HttpResponseMessage> OpenJamendoTrack(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string id = JamendoRoute(file.Url).Groups["id"].Value;
        var tracks = await ReadJamendo("tracks?id%5B%5D=" + id, token);
        var delivery = JamendoDownload(tracks.FirstOrDefault(track => JamendoId(track) == id));
        if (delivery == null) throw new IOException("Jamendo did not publish an MP3 download for this track.");
        return await GetFollowing(delivery, token, (request, address) =>
        {
            if (!IsJamendoFile(address)) throw new InvalidDataException("The MP3 redirected outside Jamendo.");
            range(request, address);
        });
    }
}