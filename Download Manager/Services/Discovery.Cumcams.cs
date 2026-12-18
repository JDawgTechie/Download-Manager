using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Cumcams = "cumcams.cc";
    private static readonly Regex CumcamsPath = new(
        @"\A/video/(?<id>[0-9]{1,24})(?:/play)?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CumcamsAttributes = new(
        @"<(?<tag>[a-z0-9]+)\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string CumcamsId(Uri address) => IsPostVideoAddress(address, Cumcams)
        ? CumcamsPath.Match(address.AbsolutePath).Groups["id"].Value : "";

    private async Task<(Uri Playlist, string Title)> ReadCumcamsPlaylist(Uri source, CancellationToken token)
    {
        string id = CumcamsId(source);
        if (id.Length == 0) return default;
        var watch = new Uri($"https://{Cumcams}/video/{id}/play");
        var (page, html) = await ReadPublicVideoPost(watch, Cumcams, token);
        if (html == null || CumcamsId(page) != id) return default;
        string playback = null;
        foreach (Match node in CumcamsAttributes.Matches(html))
        {
            string attributes = node.Groups["attrs"].Value;
            string takedown = ReadHtmlAttribute(attributes, "data-dmca");
            if (takedown.Length > 0 && takedown is not ("0" or "false"))
                throw new IOException("This video has been removed.");
            if (ReadHtmlAttribute(attributes, "id") == "play_button")
                playback = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "data-token"));
        }
        var published = ParseCumcamsPlaylist(page, html);
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        title = FileNames.Safe(title.Length == 0 ? id : title);
        if (published != null) return (published, title);
        if (string.IsNullOrEmpty(playback) || playback.Length > 4096) return default;
        var endpoint = new Uri(watch, "/api/video/" + id + "?token=" + Uri.EscapeDataString(playback));
        using var response = await GetFollowing(endpoint, token, (request, target) =>
        {
            if (!IsTakefileOrigin(watch, target)) throw new InvalidDataException("The video API redirected outside Cumcams.");
            request.Headers.Referrer = page;
        });
        if (!response.IsSuccessStatusCode) return default;
        string markup = await ReadText(response.Content, token);
        return (ParseCumcamsPlaylist(page, markup), title);
    }

    private static Uri ParseCumcamsPlaylist(Uri page, string html)
    {
        foreach (Match item in PostMediaTags.Matches(html))
        {
            if (!item.Groups["tag"].Value.Equals("source", StringComparison.OrdinalIgnoreCase)) continue;
            string url = WebUtility.HtmlDecode(ReadHtmlAttribute(item.Groups["attributes"].Value, "src"));
            if (url.Length == 0 || !Uri.TryCreate(page, url, out var playlist) ||
                playlist.Scheme != "https" || !IsDebridPublicLink(playlist) ||
                !playlist.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)) continue;
            return playlist;
        }
        return null;
    }

    private async Task<Package> DiscoverCumcams(Uri source, string destination, CancellationToken token)
    {
        string id = CumcamsId(source);
        if (id.Length == 0) return null;
        var (playlist, title) = await ReadCumcamsPlaylist(source, token);
        var watch = new Uri($"https://{Cumcams}/video/{id}/play");
        return playlist == null ? null : await DiscoverHlsPackage(watch, playlist, title, destination, token, referrer: watch);
    }

    private async Task<DownloadFile> ResolveQueuedCumcams(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || !FileNames.Extension(saved.Name).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            return null;
        bool IsWatch(Uri address) => CumcamsId(address).Length > 0;
        var pages = ReadQueuedStreamPages(saved, source, IsWatch)
            .Concat(ReadQueuedDescriptorPages(saved, IsWatch)).GroupBy(CumcamsId, StringComparer.Ordinal).Take(2).ToArray();
        if (pages.Length != 1) return null;
        var page = pages[0].First();
        var package = await DiscoverCumcams(page, destination, token);
        if (package == null) return null;
        if (saved.Hls == null && TryRestoreRetainedHls(saved, package, out var retained)) return retained;
        var direct = DirectHttpAddress(saved.Url?.OriginalString);
        bool exactPlaylist = saved.Hls != null || direct is { Scheme: "https" } && direct.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
        var matches = package.Files.Where(candidate => candidate.Hls != null && (exactPlaylist
            ? IsMatchingPublishedHls(candidate.Hls, saved.Hls, direct)
            : string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (matches.Length != 1) return null;
        string checksum = ReadQueuedChecksum(saved);
        if (checksum != null && !exactPlaylist) return null;
        matches[0].Name = saved.Name;
        matches[0].RelativeFolder = saved.RelativeFolder;
        matches[0].Checksum = checksum;
        return matches[0];
    }
}
