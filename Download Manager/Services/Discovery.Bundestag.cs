using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Bundestag = "bundestag.de";
    private static readonly Uri BundestagPlayer = new("https://webtv.bundestag.de/");
    private static readonly Regex BundestagVideoId = new(@"\A[0-9]{1,18}\z", RegexOptions.CultureInvariant);
    private static readonly Regex BundestagPublishedMp4 = new(
        """["'](?<url>https?://[^"'<>\s]+/ondemand/[^"'<>\s]+\.mp4(?:\?[^"'<>\s]*)?)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsBundestagMedia(Uri address) => address is { Scheme: "https" } &&
        (IsPostVideoAddress(address, Bundestag) || IsPostVideoAddress(address, "dbtg.tv"));

    private static bool IsBundestagPage(Uri source) => IsPostVideoAddress(source, Bundestag) &&
        source.AbsolutePath.StartsWith("/mediathek", StringComparison.OrdinalIgnoreCase);

    private static string BundestagId(Uri page)
    {
        var query = HttpUtility.ParseQueryString(page.Query);
        return new[] { query["ids"], query["id"], query["videoid"] }.FirstOrDefault(value =>
            BundestagVideoId.IsMatch(value ?? "")) ?? "";
    }

    private async Task<Package> DiscoverBundestag(Uri source, string destination, CancellationToken token, bool allowBrowser = true)
    {
        if (!IsBundestagPage(source)) return null;
        var canonical = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(canonical, Bundestag, token);
        if (html == null) return null;
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        string id = BundestagId(page);
        if (BundestagId(canonical) is { Length: > 0 } requested && id.Length > 0 && id != requested) return null;
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(title.Length > 0 ? title : "Bundestag") };
        var known = new HashSet<Uri>();
        await AddPublicPostMedia(package, page, html, Bundestag, known, token);
        await AddBundestagDownloads(package, page, html, known, token);
        if (package.Files.Count == 0 && BundestagVideoId.IsMatch(id))
        {
            var overlay = new Uri(page, "/mediathekoverlay?view=main&videoid=" + id);
            var (overlayPage, markup) = await ReadPublicVideoPost(overlay, Bundestag, token);
            if (markup != null) await AddBundestagDownloads(package, overlayPage, markup, known, token);
        }
        if (package.Files.Count == 0 && BundestagVideoId.IsMatch(id))
        {
            var manifest = new Uri(BundestagPlayer,
                "player/macros/_v_q_0_de/_s_embed_fade_old/pl/data/playlist_html.json?playout=hls&noflash=true&theov=2.83.1&singleton=" + id);
            using var response = await GetFollowing(manifest, token, (_, uri) =>
            {
                if (!IsTakefileOrigin(BundestagPlayer, uri)) throw new InvalidDataException("The Bundestag player redirected outside its service.");
            });
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                var listing = Map(Parse(await ReadText(response.Content, token)), "pl");
                foreach (var entry in ArdObjects(listing, "entries"))
                {
                    if (!Uri.TryCreate(BundestagPlayer, Get(Map(entry, "video"), "src"), out var media) ||
                        !IsBundestagMedia(media)) continue;
                    package.Name = FileNames.Safe(Get(entry, "title") ?? package.Name);
                    if (FileNames.Extension(media.AbsolutePath).Length == 0)
                    {
                        if (known.Add(media) && await DiscoverHlsPackage(page, media, package.Name, destination, token, page) is { } stream)
                            package.Files.AddRange(stream.Files);
                    }
                    else await AddPostVideoResource(package, media, known, token, referrer: page);
                }
            }
        }
        if (package.Files.Count > 0) return package;
        if (!allowBrowser || RequestBrowserLink == null) return null;
        var (download, _) = await RequestBrowserLink(page, token);
        token.ThrowIfCancellationRequested();
        return IsBundestagMedia(download) ? await DiscoverHttpAttachment(page, download, destination, token,
            IsBundestagMedia, getOnUnsupportedHead: true, allowInline: true) : null;
    }

    private async Task AddBundestagDownloads(Package package, Uri page, string html, HashSet<Uri> known, CancellationToken token)
    {
        var explicitLinks = TakefileInputs.Matches(html).Cast<Match>().Select(match => match.Groups["attributes"].Value)
            .Where(attributes => string.Equals(ReadHtmlAttribute(attributes, "name"), "data-downloadUrl", StringComparison.OrdinalIgnoreCase))
            .Select(attributes => ReadHtmlAttribute(attributes, "value"));
        foreach (string link in explicitLinks.Concat(BundestagPublishedMp4.Matches(html).Cast<Match>().Select(match => match.Groups["url"].Value)))
        {
            if (!Uri.TryCreate(page, WebUtility.HtmlDecode(link), out var media) ||
                !(IsPostVideoAddress(media, Bundestag) || IsPostVideoAddress(media, "dbtg.tv"))) continue;
            await AddPostVideoResource(package, new UriBuilder(media) { Scheme = "https", Port = -1, Fragment = "" }.Uri,
                known, token, referrer: page);
        }
    }

    private async Task<DownloadFile> ResolveQueuedBundestag(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        var properties = ReadQueuedProperties(file);
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        if (file.RequiresAccount) return null;
        var pages = ReadQueuedStreamPages(file, source, IsBundestagPage).Concat(ReadQueuedDescriptorPages(file, IsBundestagPage))
            .GroupBy(address => BundestagId(address) is { Length: > 0 } id ? id : address.PathAndQuery)
            .Take(2).ToArray();
        if (pages.Length > 1) return null;
        var page = pages.SingleOrDefault()?.First();
        var direct = DirectHttpAddress(Get(properties, "directurl") ?? Get(descriptor, "directurl")) ??
            DirectHttpAddress(file.Url?.OriginalString);
        if (direct is { Scheme: "http" } &&
            (IsPostVideoAddress(direct, Bundestag) || IsPostVideoAddress(direct, "dbtg.tv")))
            direct = new UriBuilder(direct) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var package = page == null ? null : await DiscoverBundestag(page, destination, token, allowBrowser: false);
        if (file.Hls == null && TryRestoreRetainedHls(file, package, out var retained)) return retained;
        if (file.Hls != null || IsBundestagMedia(direct) && direct.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var matches = package?.Files.Where(item => IsMatchingPublishedHls(item.Hls, file.Hls, direct)).Take(2).ToArray();
            if (matches?.Length != 1) return null;
            matches[0].Name = file.Name;
            matches[0].RelativeFolder = file.RelativeFolder;
            matches[0].Checksum = ReadQueuedChecksum(file);
            return matches[0];
        }
        if (await MatchQueuedPublishedMedia(file, package, IsBundestagMedia, token) is { } renewed) return renewed;
        if (IsBundestagMedia(direct) && !IsBundestagPage(direct) &&
            direct.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            var cached = new Package { Source = page ?? BundestagPlayer };
            cached.Files.Add(new DownloadFile { Url = direct, Name = file.Name, Category = FileCategory.Video });
            if (await MatchQueuedPublishedMedia(file, cached, IsBundestagMedia, token, allowUnknownSize: true) is { } existing)
                return existing;
        }
        if (package == null && page != null && RequestBrowserLink != null && file.Size is > 0 && !file.HasEstimatedSize)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsBundestagMedia(selected) && !IsBundestagPage(selected))
            {
                var attachment = (await DiscoverHttpAttachment(page, selected, destination, token, IsBundestagMedia,
                    getOnUnsupportedHead: true, allowInline: true))?.Files.SingleOrDefault();
                if (attachment?.Size == file.Size && string.Equals(attachment.Name, file.Name, StringComparison.OrdinalIgnoreCase))
                {
                    attachment.RelativeFolder = file.RelativeFolder;
                    return RestoreIdentifiedQueuedFile(file, attachment, ReadQueuedChecksum(file));
                }
            }
        }
        return null;
    }
}
