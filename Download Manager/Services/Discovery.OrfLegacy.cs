using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri OrfCollector = new("https://collector.orf.at/api/frontend/collections/");
    private static readonly Uri OrfProgramApi = new("https://api-tvthek.orf.at/api/v4.2/public/content-by-dds-programplanguid/");
    private static readonly Regex OrfCollectionPath = new(
        @"\A/(?:collection|podcast/highlights)/(?<id>[0-9]{1,18})(?:/(?<item>[0-9]{1,18}))?(?:/[a-z0-9-]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OrfBroadcastPath = new(
        @"\A/radio/(?<station>[a-z0-9-]+)/sendung/(?<id>[0-9]{1,18})(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OrfLegacyPlayerPath = new(
        @"\A/(?:(?<station>[a-z0-9]{2,20})|player|programm)/(?<date>[0-9]{8})/(?<id>[a-z0-9]{1,24})(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OrfProgramId = new("""\bdata-ppid\s*=\s*["'](?<value>[a-f0-9-]{8,50})["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex OrfStreamPlaceholder = new(@"\{&[^}]{1,100}\}", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex OrfRadioId = new(@"\A[a-z0-9_-]{1,90}\z", RegexOptions.IgnoreCase);
    private static readonly Regex OrfLoopStreamHost = new(@"\Aloopstream[0-9]{0,3}\.apa\.at\z", RegexOptions.IgnoreCase);
    private static readonly Dictionary<string, (string Api, string Stream)> OrfStations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fm4"] = ("fm4", "fm4"), ["oe1"] = ("oe1", "oe1"), ["oe3"] = ("oe3", "oe3"),
        ["noe"] = ("noe", "oe2n"), ["ooe"] = ("ooe", "oe2o"), ["wien"] = ("wie", "oe2w"),
        ["burgenland"] = ("bgl", "oe2b"), ["steiermark"] = ("stm", "oe2st"), ["kaernten"] = ("ktn", "oe2k"),
        ["salzburg"] = ("sbg", "oe2s"), ["tirol"] = ("tir", "oe2t"), ["vorarlberg"] = ("vbg", "oe2v")
    };

    private static (string Api, string Stream) OrfStation(string value)
    {
        if (string.IsNullOrEmpty(value)) return default;
        if (OrfStations.TryGetValue(value, out var station)) return station;
        return OrfStations.Values.FirstOrDefault(item => string.Equals(item.Api, value, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.Stream, value, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<(string Title, List<OrfPublishedAsset> Assets)> ReadOrfLegacyRadio(Uri page, CancellationToken token)
    {
        var collection = OrfCollectionPath.Match(page.AbsolutePath);
        if (collection.Success)
        {
            string id = collection.Groups["id"].Value;
            var body = ReadProviderJsonObject(await ReadOrfApi(new Uri(OrfCollector, id + "?_o=sound.orf.at"), token));
            var content = Map(Map(body, "payload"), "content");
            string title = Get(content, "title") ?? "ORF collection " + id;
            string selected = collection.Groups["item"].Value;
            var assets = new List<OrfPublishedAsset>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in ArdObjects(content, "items"))
            {
                token.ThrowIfCancellationRequested();
                string item = Get(entry, "id");
                if (!OrfRadioId.IsMatch(item ?? "") || selected.Length > 0 && selected != item || !seen.Add(item)) continue;
                var target = Map(entry, "target");
                if (ArdFlag(target, "isGone")) continue;
                string kind = Get(target, "type");
                var parameters = Map(target, "params");
                var description = Map(entry, "content");
                string sourceId = kind == "podcast-episode" ? Get(parameters, "guid") : Get(parameters, "id");
                string station = Get(description, "station") ?? Get(parameters, "station");
                var result = await ReadOrfRadioItem(page, kind, station, sourceId, "collection-" + item.ToLowerInvariant(), token);
                if (result.Assets != null) assets.AddRange(result.Assets);
            }
            return (FileNames.Safe(title), assets);
        }

        var broadcast = OrfBroadcastPath.Match(page.AbsolutePath);
        if (broadcast.Success)
        {
            string id = broadcast.Groups["id"].Value;
            return await ReadOrfRadioItem(page, "broadcast", broadcast.Groups["station"].Value, id, "broadcast-" + id, token);
        }

        var player = OrfLegacyPlayerPath.Match(page.AbsolutePath);
        if (!player.Success || !DateTime.TryParseExact(player.Groups["date"].Value, "yyyyMMdd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return default;
        string stationName = player.Groups["station"].Success ? player.Groups["station"].Value : page.Host.Split('.')[0];
        var stationInfo = OrfStation(stationName);
        if (stationInfo.Api == null) return default;
        string program = player.Groups["id"].Value;
        string day = player.Groups["date"].Value;
        var address = new Uri(OrfAudio, stationInfo.Api + "/api/json/current/broadcast/" + program + "/" + day);
        var response = ReadProviderJsonObject(await ReadOrfApi(address, token));
        return ReadOrfBroadcastAssets(page, Map(response, "payload") ?? response, null, stationInfo.Stream,
            "broadcast-" + day + "-" + program.ToLowerInvariant());
    }

    private async Task<(string Title, List<OrfPublishedAsset> Assets)> ReadOrfRadioItem(Uri page, string kind, string stationName,
        string id, string prefix, CancellationToken token)
    {
        if (!OrfRadioId.IsMatch(id ?? "")) return default;
        var station = OrfStation(stationName);
        string route = kind switch
        {
            "podcast-episode" => "radiothek/api/2.0/episode/",
            "upload" => "radiothek/api/2.0/upload/",
            "broadcast" or "broadcastitem" when station.Api != null => station.Api + "/api/json/5.0/" + kind + "/",
            _ => null
        };
        if (route == null) return default;
        var body = ReadProviderJsonObject(await ReadOrfApi(new Uri(OrfAudio, route + Uri.EscapeDataString(id) + "?_o=sound.orf.at"), token));
        var payload = Map(body, "payload");
        if (payload == null || string.Equals(Get(payload, "isOnline"), "false", StringComparison.OrdinalIgnoreCase)) return default;
        string actualId = Get(payload, "id") ?? Get(payload, "guid");
        if (actualId != null && !string.Equals(actualId, id, StringComparison.OrdinalIgnoreCase)) return default;
        if (kind == "broadcast") return ReadOrfBroadcastAssets(page, payload, null, station.Stream, prefix);
        if (kind == "broadcastitem")
            return ReadOrfBroadcastAssets(page, Map(payload, "broadcast"), Map(payload, "stream"), station.Stream, prefix);

        string title = Get(payload, "title") ?? Get(Map(payload, "podcast"), "title") ?? "ORF " + id;
        string date = OrfDate.Match(Get(payload, "published") ?? Get(payload, "postDate") ?? "").Groups["value"].Value;
        if (date.Length > 0) title = date + " - " + title;
        var list = new List<OrfPublishedAsset>();
        foreach (var enclosure in ArdObjects(payload, "enclosures"))
        {
            string extension = Get(enclosure, "type") switch
            {
                "audio/mpeg" => ".mp3",
                "audio/mp4" or "audio/x-m4a" => ".m4a",
                _ => null
            };
            var address = ReadMediaLink(page, Get(enclosure, "url"));
            if (extension == null || !IsPublishedFileDelivery(address) || list.Any(item => item.Address == address)) continue;
            long? size = Number(enclosure, "length");
            list.Add(new OrfPublishedAsset(OrfAssetKey(prefix, address.AbsolutePath), address, FileNames.Safe(title),
                extension, size is > 0 ? size : null));
        }
        return (FileNames.Safe(title), list);
    }

    private static (string Title, List<OrfPublishedAsset> Assets) ReadOrfBroadcastAssets(Uri page,
        Dictionary<string, object> broadcast, Dictionary<string, object> stream, string channel, string prefix)
    {
        string title = Get(broadcast, "title") ?? Get(broadcast, "programTitle") ?? "ORF broadcast";
        string date = OrfDate.Match(Get(broadcast, "start") ?? Get(broadcast, "startISO") ?? "").Groups["value"].Value;
        string station = Get(broadcast, "station");
        if (!string.IsNullOrWhiteSpace(station)) title = station + " - " + title;
        if (date.Length > 0) title = date + " - " + title;
        var assets = new List<OrfPublishedAsset>();
        var seen = new HashSet<Uri>();
        var items = stream == null ? ArdObjects(broadcast, "streams") : new[] { stream };
        foreach (var item in items)
        {
            if (ArdFlag(item, "is_drm_protected")) continue;
            string id = Get(item, "loopStreamId");
            string link = Get(Map(item, "urls"), "progressive");
            var address = ReadMediaLink(page, string.IsNullOrEmpty(link) ? null : OrfStreamPlaceholder.Replace(link, ""));
            if (address == null && !string.IsNullOrEmpty(id) && id.Length <= 256 && !id.Any(char.IsControl) && channel != null)
            {
                string host = Get(item, "host") ?? "loopstream01.apa.at";
                if (!OrfLoopStreamHost.IsMatch(host)) continue;
                var query = HttpUtility.ParseQueryString("");
                query["channel"] = channel;
                query["id"] = id;
                if (Number(item, "startOffset") is long startOffset && Number(item, "endOffset") is long endOffset &&
                    startOffset >= 0 && endOffset >= 0)
                    query["offset"] = (startOffset - endOffset).ToString(CultureInfo.InvariantCulture);
                if (Number(item, "start") is long start && Number(item, "end") is long end && start > 0 && end > start)
                    query["offsetende"] = (end - start).ToString(CultureInfo.InvariantCulture);
                address = new UriBuilder("https", host) { Query = query.ToString() }.Uri;
            }
            if (!IsPublishedFileDelivery(address) || !seen.Add(address)) continue;
            string name = Get(item, "title") ?? (items.Length == 1 ? title : title + " - " +
                (assets.Count + 1).ToString(CultureInfo.InvariantCulture));
            string identity = id == null ? address.PathAndQuery : id + "|" +
                (Get(item, "startISO") ?? Get(item, "start") ?? "") + "|" + (Get(item, "end") ?? "");
            string extension = IsPlaylist(address) ? ".m3u8" : ".mp3";
            assets.Add(new OrfPublishedAsset(OrfAssetKey(prefix, identity), address, FileNames.Safe(name), extension));
        }
        return (FileNames.Safe(title), assets);
    }

    private static string OrfAssetKey(string prefix, string identity)
    {
        using var sha = SHA256.Create();
        string digest = Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(identity))).Substring(0, 24);
        return prefix + "-" + digest.ToLowerInvariant();
    }

    private static bool MatchesOrfAudioAddress(Uri previous, Uri current)
    {
        if (previous == current) return true;
        if (!OrfLoopStreamHost.IsMatch(previous.Host) || !OrfLoopStreamHost.IsMatch(current.Host) ||
            previous.AbsolutePath != current.AbsolutePath) return false;
        var left = HttpUtility.ParseQueryString(previous.Query);
        var right = HttpUtility.ParseQueryString(current.Query);
        return !string.IsNullOrEmpty(left["id"]) && !string.IsNullOrEmpty(left["channel"]) &&
            new[] { "channel", "id", "offset", "offsetende" }.All(key => string.Equals(left[key], right[key], StringComparison.Ordinal));
    }

    private async Task<List<(string Key, Dictionary<string, object> Data)>> ReadOrfLegacyPrograms(string html, CancellationToken token)
    {
        var programs = new List<(string Key, Dictionary<string, object> Data)>();
        foreach (string id in OrfProgramId.Matches(html).Cast<Match>().Select(match => match.Groups["value"].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var body = ReadProviderJsonObject(await ReadOrfApi(new Uri(OrfProgramApi, id), token));
            var item = Map(body, "episode");
            if (item == null || ArdFlag(item, "has_active_youth_protection") || ArdFlag(item, "is_drm_protected")) continue;
            string key = Get(item, "encrypted_id");
            if (OrfEpisodeKey.IsMatch(key ?? ""))
                item = ReadProviderJsonObject(await ReadOrfApi(new Uri(OrfEpisodes, key), token)) ?? item;
            programs.Add(("program-" + id.ToLowerInvariant(), item));
        }
        return programs;
    }
}
