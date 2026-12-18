using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Dlive = "dlive.tv";
    private static readonly Uri DliveGraph = new("https://graphigo.prd.dlive.tv/");
    private static readonly Regex DliveReplay = new(
        @"\A/p/(?:dlive-)?(?<key>[a-z0-9_.-]+\+[a-z0-9_-]+)/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DlivePublicPlayback = new(
        """["'](?:playbackUrl|contentUrl)["']\s*:\s*["'](?<url>https://[^"'<>\s]+\.m3u8(?:\?[^"'<>\s]*)?)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsDliveReplay(Uri address) => IsPostVideoAddress(address, Dlive) &&
        DliveReplay.IsMatch(Uri.UnescapeDataString(address.AbsolutePath));

    private async Task<Package> DiscoverDlive(Uri source, string destination, CancellationToken token)
    {
        if (!IsDliveReplay(source)) return null;
        var replay = DliveReplay.Match(Uri.UnescapeDataString(source.AbsolutePath));
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Query = "", Fragment = "" }.Uri;
        string title = replay.Groups["key"].Value;
        var (_, html) = await ReadPublicVideoPost(page, Dlive, token);
        if (html != null && ShareChallenge.IsMatch(html)) return null;
        if (html != null)
        {
            string published = DlivePublicPlayback.Match(WebUtility.HtmlDecode(html)).Groups["url"].Value;
            string label = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
            if (TryDlivePlaylist(published, out var publicPlaylist))
                return await DiscoverHlsPackage(page, publicPlaylist, FileNames.Safe(label.Length > 0 ? label : title),
                    destination, token, page);
        }
        string playback = null;
        using var request = new HttpRequestMessage(HttpMethod.Post, DliveGraph);
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = new StringContent(new JavaScriptSerializer().Serialize(new
        {
            query = "query Replay($id: String!) { pastBroadcastV2(permlink: $id) { title playbackUrl creator { username } } }",
            variables = new { id = replay.Groups["key"].Value }
        }), Encoding.UTF8, "application/json");
        using (var response = await SendForHeaders(request, token))
        {
            if ((int)response.StatusCode == 429) return null;
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                var data = Map(Map(Parse(await ReadText(response.Content, token)), "data"), "pastBroadcastV2");
                string label = Get(data, "title");
                string creator = Get(Map(data, "creator"), "username");
                if (!string.IsNullOrWhiteSpace(label))
                    title = string.IsNullOrWhiteSpace(creator) ? label : creator + " - " + label;
                playback = Get(data, "playbackUrl");
            }
        }
        return TryDlivePlaylist(playback, out var playlist)
            ? await DiscoverHlsPackage(page, playlist, FileNames.Safe(title), destination, token, page) : null;
    }

    private static bool TryDlivePlaylist(string value, out Uri playlist) =>
        Uri.TryCreate(value, UriKind.Absolute, out playlist) && playlist.Scheme == "https" &&
        IsDebridPublicLink(playlist) && playlist.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    private async Task<DownloadFile> ResolveQueuedDlive(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var replays = ReadQueuedStreamPages(saved, source, IsDliveReplay)
            .GroupBy(address => DliveReplay.Match(Uri.UnescapeDataString(address.AbsolutePath)).Groups["key"].Value,
                StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (replays.Length != 1) return null;
        var original = replays[0].First();
        var package = await DiscoverDlive(original, destination, token);
        if (package == null) return null;
        var streams = package.Files.Where(file => file.Hls != null);
        if (saved.Hls != null || TryDlivePlaylist(saved.Url?.AbsoluteUri, out _))
            streams = streams.Where(file => IsMatchingPublishedHls(file.Hls, saved.Hls, saved.Url));
        else if (IsDliveReplay(saved.Url) && (saved.Size is not > 0 || saved.HasEstimatedSize))
        {
            var preferred = streams.GroupBy(file =>
            {
                var fields = (file.Hls.Variant ?? "").Split('|');
                return fields.Length > 1 && long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long bitrate)
                    ? bitrate : 0L;
            }).OrderByDescending(group => group.Key).FirstOrDefault();
            streams = (IEnumerable<DownloadFile>)preferred ?? Enumerable.Empty<DownloadFile>();
        }
        else return null;
        var matches = streams.Take(2).ToArray();
        if (matches.Length != 1) return null;
        var selected = matches[0];
        selected.Name = saved.Name;
        selected.RelativeFolder = saved.RelativeFolder;
        selected.Checksum = ReadQueuedChecksum(saved);
        return selected;
    }
}
