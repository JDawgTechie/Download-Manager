using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string BadJojo = "badjojo.com";
    private static readonly Uri BadJojoDelivery = new("https://media.badjojo.com/");
    private static readonly Regex BadJojoPage = new(
        @"\A/(?<id>[0-9]{1,16})(?:/[a-z0-9-]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BadJojoId = new(
        @"\A[0-9]{1,16}\z", RegexOptions.CultureInvariant);
    private static readonly Regex BadJojoSavedId = new(
        @"\Abadjojo\.com://(?<id>[0-9]{1,16})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BadJojoFile = new(
        """(?:\baddVariable\(\s*["']content_video["']\s*,\s*|(?=["']/?files/videos/))["'](?<file>/?files/[a-z0-9_/-]+\.(?:flv|mp4)(?:\?[^"'<>\s]*)?)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex BadJojoSourceLink = new(
        @"<h4\b[^>]*>\s*Source\s*</h4>\s*<a\b(?<attributes>[^>]+)>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string BadJojoPageId(Uri source)
    {
        if (!IsPostVideoAddress(source, BadJojo)) return null;
        if (BadJojoPage.Match(source.AbsolutePath) is { Success: true } path) return path.Groups["id"].Value;
        if (!source.AbsolutePath.Equals("/video_play_front.php", StringComparison.OrdinalIgnoreCase)) return null;
        string id = HttpUtility.ParseQueryString(source.Query)["Id"];
        return id != null && BadJojoId.IsMatch(id) ? id : null;
    }

    private static bool IsBadJojoPage(Uri source) => BadJojoPageId(source) != null;

    private async Task<IReadOnlyList<Package>> DiscoverBadJojo(Uri source, string destination, CancellationToken token,
        bool allowOutbound = true)
    {
        string id = BadJojoPageId(source);
        if (id == null) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, BadJojo, token);
        if (html == null || BadJojoPageId(page) != id ||
            html.IndexOf("images/unavailablevideo.jpg", StringComparison.OrdinalIgnoreCase) >= 0) return null;
        string title = FileNames.Safe(WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim());
        var package = new Package { Source = page, Name = title, Destination = destination };
        var known = new HashSet<Uri>();
        var frames = await AddPublicPostMedia(package, page, html, BadJojo, known, token);
        foreach (Match match in BadJojoFile.Matches(html))
            await AddPostVideoResource(package, new Uri(BadJojoDelivery, WebUtility.HtmlDecode(match.Groups["file"].Value)),
                known, token, referrer: page);
        if (package.Files.Count == 0)
        {
            foreach (var frame in frames.Take(5))
            {
                var (player, markup) = await ReadPublicVideoPost(frame, BadJojo, token);
                if (markup == null) continue;
                await AddPublicPostMedia(package, player, markup, BadJojo, known, token);
                foreach (Match match in BadJojoFile.Matches(markup))
                    await AddPostVideoResource(package, new Uri(BadJojoDelivery, WebUtility.HtmlDecode(match.Groups["file"].Value)),
                        known, token, referrer: player);
            }
        }
        foreach (var file in package.Files.Where(item => item.Hls == null))
            file.SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
        if (package.Files.Count > 0) return new[] { package };
        if (!allowOutbound) return null;
        var destinations = PostMediaTags.Matches(html).Cast<Match>()
            .Where(tag => tag.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase))
            .Select(tag => ReadHtmlAttribute(tag.Groups["attributes"].Value, "src"))
            .Concat(BadJojoSourceLink.Matches(html).Cast<Match>().Select(link =>
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (!Uri.TryCreate(page, href, out var relay) || !IsPostVideoAddress(relay, BadJojo) ||
                    !relay.AbsolutePath.Equals("/out.php", StringComparison.OrdinalIgnoreCase)) return null;
                var query = HttpUtility.ParseQueryString(relay.Query);
                return query["id"] is { } postId && postId != id ? null : query["url"];
            }));
        foreach (string destinationLink in destinations)
        {
            if (string.IsNullOrWhiteSpace(destinationLink) ||
                !Uri.TryCreate(page, WebUtility.HtmlDecode(destinationLink), out var player) ||
                !IsDebridPublicLink(player) || IsHost(player, BadJojo)) continue;
            if (player.Scheme == "http") player = new UriBuilder(player) { Scheme = "https", Port = -1 }.Uri;
            if (!known.Add(player)) continue;
            try
            {
                var embedded = await DiscoverPackagesCore(player, destination, null, null, token, expandModSources: false);
                if (embedded.Count > 0) return embedded;
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
            { }
        }
        return null;
    }

    private async Task<DownloadFile> ResolveQueuedBadJojo(DownloadFile file, Uri source, string destination,
        CancellationToken token)
    {
        if (file.RequiresAccount) return null;
        var properties = ReadQueuedProperties(file);
        var savedPages = ReadQueuedStreamPages(file, source, IsBadJojoPage)
            .Concat(ReadQueuedDescriptorPages(file, IsBadJojoPage))
            .GroupBy(BadJojoPageId, StringComparer.Ordinal).Take(2).ToArray();
        string savedId = BadJojoSavedId.Match(Get(properties, "LINKDUPEID") ?? "").Groups["id"].Value;
        if (savedPages.Length > 1 || savedPages.Length == 1 && savedId.Length != 0 && savedPages[0].Key != savedId)
            return null;
        var page = savedPages.Length == 1 ? savedPages[0].First() : savedId.Length > 0
            ? new Uri("https://www." + BadJojo + "/" + savedId + "/") : null;
        bool hasCachedFile = IsPostVideoAddress(file.Url, BadJojo) && !IsBadJojoPage(file.Url) &&
            FileNames.Extension(file.Url.AbsolutePath).ToLowerInvariant() is ".flv" or ".mp4";
        try
        {
            if (page != null)
            {
                try
                {
                    var packages = await DiscoverBadJojo(page, destination, token, allowOutbound: false);
                    var package = packages?.SingleOrDefault();
                    if (TryRestoreRetainedHls(file, package, out var stream)) return stream;
                    if (hasCachedFile)
                        package?.Files.RemoveAll(candidate => candidate.Url.Host != file.Url.Host ||
                            candidate.Url.AbsolutePath != file.Url.AbsolutePath);
                    if (await MatchQueuedPublishedMedia(file, package, target => IsPostVideoAddress(target, BadJojo), token,
                        allowUnknownSize: true) is { } refreshed)
                        return refreshed;
                }
                catch (Exception error) when (hasCachedFile && !token.IsCancellationRequested &&
                    error is IOException or HttpRequestException or InvalidDataException or TimeoutException or RegexMatchTimeoutException)
                { }
            }
            if (file.Hls != null || !hasCachedFile) return null;
            var cached = new Package { Source = page ?? BadJojoDelivery };
            cached.Files.Add(new DownloadFile
            {
                Name = file.Name, Category = FileCategory.Video,
                Url = new UriBuilder(file.Url) { Scheme = "https", Port = -1, Fragment = "" }.Uri
            });
            return await MatchQueuedPublishedMedia(file, cached, target => IsPostVideoAddress(target, BadJojo), token,
                allowUnknownSize: true);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or HttpRequestException or InvalidDataException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
