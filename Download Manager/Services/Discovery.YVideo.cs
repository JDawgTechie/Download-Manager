using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string YouNow = "younow.com";
    private static readonly Regex YogaPornPage = Route(@"/(?:(?:[a-z]{2}/)?[a-z0-9-]+|embed/[0-9]+)");
    private static readonly Regex YouJizzPage = Route(@"/videos/(?:embed/[0-9]+|[^/]+-[0-9]+\.html)");
    private static readonly Regex YouPornPage = Route(@"/(?:watch|embed)/[0-9]+(?:/[a-z0-9-]+)?");
    private static readonly Regex YourAmateurPage = Route(@"/(?:video/[\w-]+-[0-9]+\.html|embed/[0-9]+)");
    private static readonly Regex YourLustPage = Route(@"/videos/(?:[a-z0-9-]+\.html|embed/[0-9]+)");
    private static readonly Regex YourPornTubePage = Route(@"/(?:video/[0-9]+(?:/[a-z0-9-]+)?|embed/[a-f0-9]{20})");
    private static readonly Regex YouPornDefinition = new(
        """\bmediaDefinition["']?\s*[=:]\s*(?<rows>\[[^\]]{0,131072}\])""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly string[] YouPornHosts = { "youporn.com", "youpornru.com", "youporngay.com", "yourporn.sexy" };

    private async Task<List<(Uri Address, int Height)>> ReadYouPornSources(Uri page, string html, string provider, CancellationToken token)
    {
        string json = YouPornDefinition.Match(html).Groups["rows"].Value;
        var media = new List<(Uri Address, int Height)>();
        if (json.Length == 0) return media;
        object body;
        try { body = ParseSProviderBody(json); }
        catch (InvalidDataException) { return media; }
        foreach (var format in SProviderRows(body).Take(20))
        {
            var address = ReadMediaLink(page, Get(format, "videoUrl"));
            if (IsSMediaDelivery(address, false, false))
                media.Add((address, YouPornQuality(format)));
            else if (address is { Scheme: "https" } && IsPostVideoAddress(address, provider) &&
                     string.Equals(Get(format, "format"), "mp4", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var row in SProviderRows(await ReadSProviderJson(address, token)).Take(30))
                {
                    var asset = ReadMediaLink(page, Get(row, "videoUrl"));
                    if (IsSMediaDelivery(asset, false, false)) media.Add((asset, YouPornQuality(row)));
                }
            }
        }
        return media;
    }

    private static int YouPornQuality(Dictionary<string, object> variant) =>
        int.TryParse(Get(variant, "quality"), out int height) && height > 0 ? height : SMediaHeight(Get(variant, "quality"));

    private static readonly Regex YuvutuPage = Route(@"/video/[0-9]+(?:/[\w-]+)?");
    private static readonly Regex YuvutuLegacyPage = Route(@"/modules\.php");
    private static readonly Regex YoukuWatchPage = Route(@"/v_show/id_[a-z0-9=]+(?:\.html)?");
    private static readonly Regex TudouWatchPage = Route(@"/(?:v/[a-z0-9=]+|programs/view/[a-z0-9_-]+)");
    private static readonly Regex YoukuLegacyPlaylist = new(@"\A/playlist/m3u8(?:/|$)", RegexOptions.IgnoreCase);
    private static readonly Regex YoukuLegacyFile = new(@"\A/player/getFlvPath/(?:[^/]+/)*fileid/[a-f0-9-]+(?:/|$)", RegexOptions.IgnoreCase);
    private static readonly Regex YouNowChannel = Route(@"/(?<value>[a-z0-9_.-]{1,80})(?:/channel)?");
    private static readonly Regex YouNowReplay = Route(@"/(?<value>[a-z0-9_.-]{1,80})/(?<id>[0-9]{1,18})");
    private static readonly Uri YouNowWeb = new("https://www.younow.com/");

    private static bool IsYoukuLegacyPlaylist(Uri address) => IsPostVideoAddress(address, "youku.com") &&
        YoukuLegacyPlaylist.IsMatch(address.AbsolutePath) && HttpUtility.ParseQueryString(address.Query)["psid"] is { Length: 32 } key &&
        key.All(Uri.IsHexDigit);

    private static bool IsYoukuLegacyFile(Uri address) =>
        IsPostVideoAddress(address, "k.youku.com") && YoukuLegacyFile.IsMatch(address.AbsolutePath);

    private async Task<Package> DiscoverYoukuLegacy(Uri source, string destination, CancellationToken token)
    {
        if (IsYoukuLegacyPlaylist(source))
            return await DiscoverHlsPackage(JPublicAddress(source), JPublicAddress(source), "Youku video", destination, token);
        if (!IsYoukuLegacyFile(source)) return null;
        return await DiscoverHttpAttachment(source, JPublicAddress(source), destination, token, target =>
            target.Scheme == "https" && (IsPostVideoAddress(target, "youku.com") || IsPostVideoAddress(target, "ykimg.com")),
            getOnUnsupportedHead: true, allowInline: true);
    }

    private static bool IsYouNowReplay(Uri address) => (IsPostVideoAddress(address, YouNow) ||
        IsPostVideoAddress(address, "younowdecrypted.com")) && YouNowReplay.IsMatch(address.AbsolutePath);

    private async Task<(Uri Page, Uri Media, string Title)> ReadYouNowReplay(Uri source, CancellationToken token)
    {
        var replay = YouNowReplay.Match(source.AbsolutePath);
        string id = replay.Groups["id"].Value;
        string username = replay.Groups["value"].Value;
        var page = new Uri(YouNowWeb, username + "/" + id);
        var metadata = await ReadSProviderJson(new Uri("https://cdn2.younow.com/php/api/broadcast/videoPath/broadcastId=" + id), token)
            as Dictionary<string, object>;
        if (metadata == null || Number(metadata, "errorCode").GetValueOrDefault() != 0 ||
            !string.Equals(Get(metadata, "videoAvailable"), "true", StringComparison.OrdinalIgnoreCase)) return default;
        var media = ReadMediaLink(page, Get(metadata, "hls"));
        if (!IsSMediaDelivery(media, false, false) || !IsPlaylist(media)) return default;
        string title = Get(metadata, "title");
        if (string.IsNullOrWhiteSpace(title)) title = Get(metadata, "broadcastTitle");
        return (page, media, FileNames.Safe(username + " " + id + (string.IsNullOrWhiteSpace(title) ? "" : " - " + title)));
    }

    private async Task<Package> DiscoverYouNowReplay(Uri source, string destination, CancellationToken token)
    {
        if (!IsYouNowReplay(source)) return null;
        var (page, media, title) = await ReadYouNowReplay(source, token);
        return media == null ? null : await DiscoverHlsPackage(page, media, title, destination, token, page);
    }

    private async Task<IReadOnlyList<Package>> DiscoverYouNowChannel(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, YouNow) || !YouNowChannel.IsMatch(source.AbsolutePath)) return null;
        string username = FilePageValue(YouNowChannel, source.AbsolutePath);
        if (username.ToLowerInvariant() is "about" or "discover" or "login" or "privacy" or "terms" or "trending" or "signup") return null;
        var profile = await ReadSProviderJson(new Uri("https://api.younow.com/php/api/broadcast/info/user=" +
            Uri.EscapeDataString(username) + "/curId=0"), token) as Dictionary<string, object>;
        if (profile == null || Number(profile, "userId") is not long userId || userId <= 0) return null;
        var packages = new List<Package>();
        var seen = new HashSet<long>();
        long cursor = 0;
        for (int page = 0; page < 25; page++)
        {
            string path = string.Format(CultureInfo.InvariantCulture,
                "https://cdn.younow.com/php/api/moment/profile/channelId={0}/createdBefore={1}/records=20", userId, cursor);
            var feed = await ReadSProviderJson(new Uri(path), token) as Dictionary<string, object>;
            if (feed == null) break;
            long next = cursor == 0 ? long.MaxValue : cursor;
            foreach (var row in AlfafileRows(feed, "items"))
            {
                if (Number(row, "created") is long date && date > 0 && date < next) next = date;
                if (!string.Equals(Get(row, "type"), "collection", StringComparison.OrdinalIgnoreCase) ||
                    Number(row, "broadcastId") is not long id || id <= 0 || !seen.Add(id)) continue;
                var replay = new Uri(YouNowWeb, username + "/" + id.ToString(CultureInfo.InvariantCulture));
                if (await DiscoverYouNowReplay(replay, destination, token) is { } package) packages.Add(package);
            }
            if (!string.Equals(Get(feed, "hasMore"), "true", StringComparison.OrdinalIgnoreCase) || next == cursor || next == long.MaxValue)
                break;
            cursor = next;
        }
        return packages.Count == 0 ? null : packages;
    }
}
