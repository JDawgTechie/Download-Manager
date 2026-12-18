using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string DeluxeMusic = "deluxemusic.de";
    private const string ThreeQ = "3qsdn.com";
    private const string DeluxeStreamFragment = "#deluxe-stream";
    private static readonly Regex DeluxePlayerId = new(
        """(?:(?:\bdataId|\bplayoutId)\s*["']?\s*:\s*["']|\bdata-id\s*=\s*["']|(?<![\w.])(?:https:)?//playout\.3qsdn\.com/(?:embed/|config/)?)(?<id>[a-fA-F0-9]{8}(?:-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12})(?![a-fA-F0-9-])""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsDeluxeMusicPage(Uri address) =>
        (IsPostVideoAddress(address, DeluxeMusic) || IsPostVideoAddress(address, "deluxemusic.tv")) && address.AbsolutePath != "/";

    private static bool IsDeluxeStream(Uri address) => IsThreeQSource(address) && address.Fragment == DeluxeStreamFragment;

    private async Task<Dictionary<string, object>> ReadDeluxeConfig(Uri endpoint, Uri page, CancellationToken token)
    {
        if (!IsThreeQSource(endpoint)) return null;
        var target = new UriBuilder(endpoint) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        if (page is { Scheme: "https" }) request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (string.Equals(Get(data, "streamContent"), "live", StringComparison.OrdinalIgnoreCase) ||
            Map(data, "drm") is { Count: > 0 } || IsArchiveFlagSet(Get(data, "drm")) || ArdFlag(data, "protected"))
            return null;
        return data;
    }

    private async Task<IReadOnlyList<Package>> DiscoverDeluxeMusic(Uri source, string destination, CancellationToken token)
    {
        string domain = IsPostVideoAddress(source, DeluxeMusic) ? DeluxeMusic :
            IsPostVideoAddress(source, "deluxemusic.tv") ? "deluxemusic.tv" : null;
        if (domain == null || source.AbsolutePath == "/") return null;
        var original = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (domain == "deluxemusic.tv")
            original = new UriBuilder(original) { Host = DeluxeMusic }.Uri;
        var (page, html) = await ReadPublicVideoPost(original, DeluxeMusic, token);
        if (html == null) return null;
        var packages = new List<Package>();
        var ids = DeluxePlayerId.Matches(html).Cast<Match>()
            .Select(match => match.Groups["id"].Value).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (string id in ids)
        {
            token.ThrowIfCancellationRequested();
            var config = new Uri("https://playout.3qsdn.com/config/" + id + "?key=0&timestamp=0" + DeluxeStreamFragment);
            var data = await ReadDeluxeConfig(config, page, token);
            if (data == null) continue;
            var sources = Map(data, "sources");
            string title = Get(data, "title") ?? Get(Map(data, "metadata"), "title") ??
                WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
            title = FileNames.Safe(string.IsNullOrWhiteSpace(title) ? id : title);
            var package = new Package { Name = title, Destination = destination, Source = page };
            var known = new HashSet<Uri>();
            foreach (var option in ArdObjects(sources, "progressive"))
            {
                var media = DeluxeMedia(Get(option, "src"));
                if (media == null || !media.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                    IsArchiveFlagSet(Get(option, "drm")) || !known.Add(media)) continue;
                string label = Number(option, "height") is > 0 and <= 4320 ? " - " + Get(option, "height") + "p" : "";
                package.Files.Add(new DownloadFile
                {
                    Name = title + label + ".mp4", Url = media, Category = FileCategory.Video,
                    SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }
                });
            }
            if (package.Files.Count > 0) packages.Add(package);
            else
            {
                if (DeluxeMedia(Get(sources, "hls")) is { } hls &&
                    await DiscoverHlsPackage(config, hls, title, destination, token, page) is { } stream)
                {
                    stream.Source = page;
                    packages.Add(stream);
                }
                if (DeluxeMedia(Get(sources, "dash")) is { } dash &&
                    await DiscoverDashPackage(config, dash, title, destination, token) is { } dashPackage)
                {
                    dashPackage.Source = page;
                    foreach (var file in dashPackage.Files)
                        file.SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
                    packages.Add(dashPackage);
                }
            }
        }
        return packages.Count == 0 ? null : packages;
    }

    private static Uri DeluxeMedia(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var candidate) && candidate.Scheme == "https" &&
        IsDebridPublicLink(candidate) && IsHost(candidate, ThreeQ) ? candidate : null;

    private async Task<Uri> RenewDeluxeStream(DownloadFile file, bool dash, CancellationToken token)
    {
        Uri page = file.Hls?.Referrer;
        if (page == null && file.SavedHttpHeaders?.TryGetValue("Referer", out string referer) == true &&
            Uri.TryCreate(referer, UriKind.Absolute, out var savedPage) && IsDeluxeMusicPage(savedPage))
            page = savedPage;
        var data = await ReadDeluxeConfig(file.Url, page, token);
        return DeluxeMedia(Get(Map(data, "sources"), dash ? "dash" : "hls")) ??
            throw new IOException("Deluxe Music did not renew the selected stream.");
    }

    private async Task<DownloadFile> ResolveQueuedDeluxeMusic(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        var pages = ReadQueuedStreamPages(saved, source, IsDeluxeMusicPage)
            .GroupBy(address => address.PathAndQuery, StringComparer.Ordinal).Take(2).ToArray();
        if (pages.Length != 1) return null;
        var page = pages[0].First();
        var packages = await DiscoverDeluxeMusic(page, destination, token);
        var original = DeluxeMedia(saved.Url?.AbsoluteUri);
        bool hls = saved.Hls != null || original?.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) == true;
        bool dash = saved.Dash != null || original?.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase) == true;
        if (hls || dash)
        {
            var streams = (packages ?? Array.Empty<Package>()).SelectMany(package => package.Files)
                .Where(file => !IsDeluxeStream(saved.Url) || SameDeluxeResource(file.Url, saved.Url))
                .Where(file => hls ? IsMatchingPublishedHls(file.Hls, saved.Hls, original) &&
                    (saved.Hls == null || IsDeluxeStream(saved.Url) || SameDeluxeResource(file.Hls.Playlist, saved.Hls.Playlist)) :
                    file.Dash is { } candidate && (saved.Dash is { } old
                        ? candidate.Video == old.Video && candidate.Audio == old.Audio &&
                            (IsDeluxeStream(saved.Url) || SameDeluxeResource(candidate.Manifest, old.Manifest))
                        : SameDeluxeResource(candidate.Manifest, original))).Take(2).ToArray();
            if (streams.Length != 1) return null;
            streams[0].Name = saved.Name;
            streams[0].RelativeFolder = saved.RelativeFolder;
            streams[0].Checksum = ReadQueuedChecksum(saved);
            return streams[0];
        }
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        DownloadFile selected = null;
        foreach (var package in packages ?? Array.Empty<Package>())
        {
            var match = await MatchQueuedPublishedMedia(saved, package, address => IsHost(address, ThreeQ),
                token, requireName: true);
            if (match == null) continue;
            if (selected != null) return null;
            selected = match;
        }
        return selected;
    }

    private static bool SameDeluxeResource(Uri left, Uri right) =>
        left != null && right != null && left.Host == right.Host && left.AbsolutePath == right.AbsolutePath;
}
