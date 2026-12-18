using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Dctp = "dctp.tv";
    private static readonly Regex DctpPage = new(@"\A/filme/[a-zA-Z0-9_-]+/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DctpState = new(
        """(?:window\.__PRELOADED_STATE__\s*=\s*(?<json>\{.*?\})\s*;|<script\b[^>]*\btype\s*=\s*["']application/json["'][^>]*>\s*(?<json>\{.*?\})\s*</script>)""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DctpUuid = new(@"\A[a-zA-Z0-9-]{8,80}\z", RegexOptions.CultureInvariant);

    private static bool IsDctpPage(Uri address) =>
        IsPostVideoAddress(address, Dctp) && DctpPage.IsMatch(address.AbsolutePath);

    private async Task<Package> DiscoverDctp(Uri source, string destination, CancellationToken token)
    {
        if (!IsDctpPage(source)) return null;
        var original = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(original, Dctp, token);
        if (html == null) return null;
        var package = new Package { Source = page, Destination = destination,
            Name = FileNames.Safe(WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value)) };
        await AddPublicPostMedia(package, page, html, Dctp, new HashSet<Uri>(), token);
        if (package.Files.Count > 0) return package;
        foreach (Match match in DctpState.Matches(html))
        {
            Dictionary<string, object> state;
            try { state = Parse(match.Groups["json"].Value); }
            catch (ArgumentException) { continue; }
            var metadata = Map(Map(Map(state, "props"), "pageProps"), "media") ??
                ArdObjects(Map(state, "ivms"), "media_items").FirstOrDefault();
            string id = Get(metadata, "uuid") ?? "";
            if (!DctpUuid.IsMatch(id)) continue;
            string title = Get(metadata, "title") ?? page.Segments.Last().Trim('/');
            string date = Get(metadata, "airdate") ?? Get(metadata, "web_airdate");
            string quality = ArdFlag(metadata, "is_wide") ? "720p" : "0500_4x3";
            var playlist = new Uri($"https://cdn-segments.dctp.tv/{id}_dctp_{quality}.m4v/playlist.m3u8");
            string name = FileNames.Safe((string.IsNullOrWhiteSpace(date) ? "" : date + "_") + title);
            return await DiscoverHlsPackage(page, playlist, name, destination, token);
        }
        return null;
    }

    private async Task<DownloadFile> ResolveQueuedDctp(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var page = IsDctpPage(saved.Url) ? saved.Url : IsDctpPage(source) ? source :
            (ReadQueuedStreamPages(saved, source, IsDctpPage) is { Length: 1 } originals ? originals[0] : null);
        if (page == null) return null;
        var package = await DiscoverDctp(page, destination, token);
        if (package == null) return null;

        var original = DirectHttpAddress(saved.Url?.OriginalString);
        bool knownPlaylist = IsPostVideoAddress(original, Dctp) &&
            original.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
        if (saved.Hls != null || knownPlaylist ||
            IsDctpPage(saved.Url) && (saved.Size is not > 0 || saved.HasEstimatedSize))
        {
            var candidates = saved.Hls != null || knownPlaylist
                ? package.Files.Where(file => IsMatchingPublishedHls(file.Hls, saved.Hls, original)).Take(2).ToArray()
                : package.Files.Where(file => file.Hls != null).Take(2).ToArray();
            if (candidates.Length != 1) return null;
            candidates[0].Name = saved.Name;
            candidates[0].RelativeFolder = saved.RelativeFolder;
            candidates[0].Checksum = ReadQueuedChecksum(saved);
            return candidates[0];
        }

        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        return await MatchQueuedPublishedMedia(saved, package, address => IsPostVideoAddress(address, Dctp),
            token, requireName: true);
    }
}
