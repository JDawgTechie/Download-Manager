using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex FfetishPost = new(@"\A/[0-9]+[a-z0-9-]{1,200}\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex FfetishRelay = new("""["'](?<url>(?:https?://[^/"']+)?/video/[^"'<>\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string FfetishDomain(Uri source) => IsPostVideoAddress(source, "ffetish.photos") ? "ffetish.photos" :
        IsPostVideoAddress(source, "ffetish.video") ? "ffetish.video" : null;

    private async Task<DownloadFile> ResolveQueuedFfetish(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || FfetishDomain(source) is not { } domain || !FfetishPost.IsMatch(source.AbsolutePath))
            return null;
        var gallery = (await DiscoverFfetish(source, destination, token, includeRelays: false))?.SingleOrDefault();
        if (gallery == null) return null;
        if (FfetishDomain(file.Url) != null && file.Url.AbsolutePath.StartsWith("/uploads/posts/", StringComparison.OrdinalIgnoreCase))
            gallery.Files.RemoveAll(candidate => candidate.Url.AbsolutePath != file.Url.AbsolutePath);
        return await MatchQueuedPublishedMedia(file, gallery,
            address => FfetishDomain(address) == domain && address.AbsolutePath.StartsWith("/uploads/posts/", StringComparison.OrdinalIgnoreCase),
            token, requireName: true);
    }

    private async Task<IReadOnlyList<Package>> DiscoverFfetish(Uri source, string destination, CancellationToken token,
        bool includeRelays = true)
    {
        string domain = FfetishDomain(source);
        if (domain == null || !FfetishPost.IsMatch(source.AbsolutePath)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, domain, token);
        if (html == null) return null;
        var gallery = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        var images = new HashSet<Uri>();
        foreach (Match element in EhTags.Matches(html))
        {
            string attributes = element.Groups["attrs"].Value;
            string src = ReadHtmlAttribute(attributes, "data-src");
            if (src.Length == 0) src = ReadHtmlAttribute(attributes, "src");
            var image = PublicPostMediaLink(page, src, domain);
            if (image is { } && image.AbsolutePath.StartsWith("/uploads/posts/", StringComparison.OrdinalIgnoreCase) &&
                FileNames.Category(image.AbsolutePath) == FileCategory.Images && images.Add(image))
                AddEGalleryFile(gallery, image);
        }
        var result = new List<Package>();
        if (gallery.Files.Count != 0) result.Add(gallery);
        if (!includeRelays) return result;
        var links = new HashSet<Uri>();
        bool interactive = html.IndexOf("/antibot/antibot.php", StringComparison.OrdinalIgnoreCase) >= 0 || ShareChallenge.IsMatch(html);
        if (!interactive)
        {
            foreach (Match match in FfetishRelay.Matches(html).Cast<Match>().Take(24))
            {
                var relay = PublicPostMediaLink(page, WebUtility.HtmlDecode(match.Groups["url"].Value), domain);
                if (relay == null) continue;
                using var request = new HttpRequestMessage(HttpMethod.Get, relay);
                request.Headers.Referrer = page;
                using var response = await SendForHeaders(request, token);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location &&
                    Uri.TryCreate(relay, location, out var target) && IsDebridPublicLink(target) && !IsHost(target, domain))
                    links.Add(target);
            }
        }
        if (interactive && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsDebridPublicLink(selected) && !IsHost(selected, domain)) links.Add(selected);
        }
        if (links.Count > 0) result.AddRange(await DiscoverBundleTargets(links, destination, token));
        return result.Count == 0 ? null : result;
    }
}
