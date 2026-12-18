using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Eltrece = "eltrecetv.com.ar";
    private static readonly Regex EltrecePlayer = new(@"\bplayerId/[a-zA-Z0-9_-]{1,80}/contentId/[0-9]{1,18}\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex EltreceContent = new("""\bdata-content-id\s*=\s*["'](?<id>[0-9]{1,18})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex EltreceSubtitle = new(
        """<[^>]+\bclass\s*=\s*["'][^"']*\barticle__dropline\b[^"']*["'][^>]*>(?<title>.*?)</""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static bool IsEltrecePage(Uri source) => IsPostVideoAddress(source, Eltrece) &&
        FileNames.Extension(source.AbsolutePath).ToLowerInvariant() is not (".mp4" or ".m3u8" or ".webm") &&
        Regex.IsMatch(source.AbsolutePath, @"[0-9]+/?\z", RegexOptions.None, TimeSpan.FromSeconds(1));

    private async Task<Package> DiscoverEltrece(Uri source, string destination, CancellationToken token, DownloadFile saved = null)
    {
        if (!IsEltrecePage(source)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, Eltrece, token);
        if (html == null) return null;
        string player = EltrecePlayer.Match(html).Value;
        string content = EltreceContent.Match(html).Groups["id"].Value;
        string title = EGalleryTitle(page, html);
        var candidates = new List<Uri>();
        var playlists = new HashSet<Uri>();
        if (player.Length > 0 || content.Length > 0)
        {
            var configuration = new Uri(player.Length > 0 ? "https://api.vodgc.net/player/conf/" + player :
                "https://genoa-player-api.vodgc.net/content/" + content);
            using var request = new HttpRequestMessage(HttpMethod.Get, configuration);
            request.Headers.Referrer = new Uri(page.GetLeftPart(UriPartial.Authority) + "/");
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) return null;
            var document = DocumentData(await ReadText(response.Content, token));
            if (document == null || DownloadProhibited(document) || DownloadProhibited(Map(document, "permissions"))) return null;
            if (Get(document, "video_name") is { Length: > 0 } name) title = FileNames.Safe(WebUtility.HtmlDecode(name).Trim());
            var sources = ArdObjects(document, "sources").Concat(ArdObjects(document, "qualities_array"))
                .Select(item => (Address: Get(item, "src"), Type: Get(item, "type")));
            foreach (var (value, type) in sources.Prepend((Get(document, "m3u8_url"), "application/vnd.apple.mpegurl")))
                if (!string.IsNullOrWhiteSpace(value) && Uri.TryCreate(configuration, value, out var candidate) &&
                    candidate.Scheme == "https" && IsDebridPublicLink(candidate))
                {
                    candidates.Add(candidate);
                    if (type?.IndexOf("mpegurl", StringComparison.OrdinalIgnoreCase) >= 0) playlists.Add(candidate);
                }
        }
        else
        {
            foreach (Match entry in PostMediaTags.Matches(html))
            {
                if (entry.Groups["tag"].Value.ToLowerInvariant() is not ("source" or "video")) continue;
                string value = WebUtility.HtmlDecode(ReadHtmlAttribute(entry.Groups["attributes"].Value, "src"));
                if (value.Length > 0 && Uri.TryCreate(page, value, out var candidate) && candidate.Scheme == "https" &&
                    (IsPostVideoAddress(candidate, Eltrece) || IsPostVideoAddress(candidate, "vodgc.net")))
                {
                    candidates.Add(candidate);
                    if (ReadHtmlAttribute(entry.Groups["attributes"].Value, "type")
                        .IndexOf("mpegurl", StringComparison.OrdinalIgnoreCase) >= 0) playlists.Add(candidate);
                }
            }
        }
        string subtitle = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(EltreceSubtitle.Match(html).Groups["title"].Value, "")).Trim();
        if (saved != null && subtitle.Length > 0 &&
            string.Equals(saved.Name, FileNames.Safe(title + " - " + subtitle + ".mp4"), StringComparison.OrdinalIgnoreCase))
            title = FileNames.Safe(title + " - " + subtitle);
        var package = new Package { Source = source, Destination = destination, Name = title };
        var previous = DirectHttpAddress(saved?.Url?.OriginalString);
        foreach (var media in candidates.Distinct())
        {
            if (playlists.Contains(media) || FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var stream = await DiscoverHlsPackage(page, media, title, destination, token, page);
                if (stream == null) continue;
                if (saved == null) return stream;
                package.Files.AddRange(stream.Files);
            }
            else if (FileNames.Extension(media.AbsolutePath).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                if (previous != null && !IsEltrecePage(previous) &&
                    media.GetLeftPart(UriPartial.Path) != previous.GetLeftPart(UriPartial.Path)) continue;
                AddEGalleryFile(package, media, title + ".mp4");
                package.Files.Last().SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
                if (saved == null) return package;
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedEltrece(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var pages = ReadQueuedStreamPages(saved, source, IsEltrecePage)
            .Concat(ReadQueuedDescriptorPages(saved, IsEltrecePage))
            .GroupBy(address => address.PathAndQuery.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        var page = pages.Length == 1 ? pages[0].First() : null;
        if (page == null) return null;
        var package = await DiscoverEltrece(page, destination, token, saved);
        var previous = DirectHttpAddress(saved.Url?.OriginalString);
        if (TryRestoreRetainedHls(saved, package, out var stream)) return stream;
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var choices = package?.Files.Where(file => file.Hls == null && (previous == null || IsEltrecePage(previous) ||
            previous.GetLeftPart(UriPartial.Path) == file.Url.GetLeftPart(UriPartial.Path))).Take(2).ToArray();
        var candidate = choices?.Length == 1 ? choices[0] : null;
        if (candidate == null || candidate.Hls != null ||
            previous != null && !IsEltrecePage(previous) &&
            previous.GetLeftPart(UriPartial.Path) != candidate.Url.GetLeftPart(UriPartial.Path)) return null;
        return await MatchQueuedPublishedMedia(saved, package, address => IsPostVideoAddress(address, Eltrece) ||
            IsPostVideoAddress(address, "vodgc.net") || address.Host == candidate.Url.Host, token, requireName: true);
    }
}
