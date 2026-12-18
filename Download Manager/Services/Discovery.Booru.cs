using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] BooruDomains = { "safebooru.org", "tbib.org", "booru.org", "xbooru.com" };
    private static readonly Regex BooruMediaTags = new(
        @"<(?:img|video|source)\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string BooruDomain(Uri source) =>
        BooruDomains.FirstOrDefault(domain => IsPostVideoAddress(source, domain));

    private static Uri BooruLink(Uri page, string value, string domain)
    {
        var link = PublicPostMediaLink(page, value, domain);
        if (link == null && domain == "tbib.org") link = PublicPostMediaLink(page, value, "booru.org");
        if (link == null && domain == "booru.org") link = PublicPostMediaLink(page, value, "tbib.org");
        return link;
    }

    private static long? BooruPostId(Uri source)
    {
        if (source == null || !source.AbsolutePath.EndsWith("/index.php", StringComparison.OrdinalIgnoreCase)) return null;
        var query = HttpUtility.ParseQueryString(source.Query);
        return query["page"] == "post" && query["s"] == "view" &&
            long.TryParse(query["id"], NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : null;
    }

    private async Task<(Uri Page, Uri Media)> ReadBooruPost(Uri post, string domain, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(post, domain, token);
        if (html == null) return default;
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim();
            if (label.Equals("Original image", StringComparison.OrdinalIgnoreCase) &&
                BooruLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"), domain) is { } original)
                return (page, original);
        }
        foreach (Match tag in BooruMediaTags.Matches(html))
        {
            string attributes = tag.Groups["attributes"].Value;
            if (ReadHtmlAttribute(attributes, "id").Equals("image", StringComparison.OrdinalIgnoreCase) &&
                BooruLink(page, ReadHtmlAttribute(attributes, "src"), domain) is { } media)
                return (page, media);
        }
        return default;
    }

    private async Task<Package> DiscoverBooru(Uri source, string destination, CancellationToken token)
    {
        string domain = BooruDomain(source);
        if (domain == null || !source.AbsolutePath.EndsWith("/index.php", StringComparison.OrdinalIgnoreCase)) return null;
        var first = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var query = HttpUtility.ParseQueryString(first.Query);
        var package = new Package { Source = first, Destination = destination, Name = query["tags"] ?? domain };
        if (BooruPostId(first) is long single)
        {
            await AddBooruPost(package, first, domain, single, token);
            if (package.Files.Count > 0) package.Name = package.Files[0].Name;
        }
        else if (query["page"] == "post" && query["s"] == "list" && !string.IsNullOrWhiteSpace(query["tags"]))
        {
            var seen = new HashSet<long>();
            var visited = new HashSet<Uri>();
            for (var address = first; address != null && visited.Count < 150 && seen.Count < 3000 && visited.Add(address);)
            {
                var (page, html) = await ReadPublicVideoPost(address, domain, token);
                if (html == null) break;
                address = null;
                foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
                {
                    string attributes = anchor.Groups["attributes"].Value;
                    var link = PublicPostMediaLink(page, ReadHtmlAttribute(attributes, "href"), domain);
                    if (link == null) continue;
                    if (seen.Count < 3000 && BooruPostId(link) is long id && seen.Add(id))
                    {
                        await AddBooruPost(package, link, domain, id, token);
                    }
                    else if (IsBooruNextPage(anchor, attributes))
                    {
                        var next = HttpUtility.ParseQueryString(link.Query);
                        if (link.AbsolutePath.Equals(first.AbsolutePath, StringComparison.OrdinalIgnoreCase) &&
                            next["page"] == "post" && next["s"] == "list" && next["tags"] == query["tags"])
                            address = link;
                    }
                }
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static bool IsBooruNextPage(Match anchor, string attributes)
    {
        if (ReadHtmlAttribute(attributes, "rel").Equals("next", StringComparison.OrdinalIgnoreCase)) return true;
        string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim();
        return label.Equals("next", StringComparison.OrdinalIgnoreCase) || label is "›" or ">";
    }

    private async Task AddBooruPost(Package package, Uri post, string domain, long id, CancellationToken token)
    {
        var (_, media) = await ReadBooruPost(post, domain, token);
        if (media == null) return;
        string extension = FileNames.Extension(media.AbsolutePath);
        string name = id.ToString(CultureInfo.InvariantCulture) + extension;
        var category = FileNames.Category(name);
        if (category is not (FileCategory.Images or FileCategory.Video)) return;
        package.Files.Add(new DownloadFile { Url = post, Name = name, Category = category });
    }

    private async Task<DownloadFile> ResolveQueuedBooru(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        Uri post = file.Url;
        string domain = BooruDomain(post) ?? BooruDomain(source);
        if (domain == null) return null;
        if (file.EngineHost is "xboorucom" or "xbooru.com" && domain != "xbooru.com") return null;
        long? id = BooruPostId(post);
        if (BooruDomain(source) == domain && BooruPostId(source) is long sourceId)
        {
            if (id.HasValue && id != sourceId) return null;
            post = source;
            id = sourceId;
        }
        if (!id.HasValue) return null;
        var (page, media) = await ReadBooruPost(post, domain, token);
        if (media == null) return null;
        var package = new Package { Source = page, Destination = destination };
        package.Files.Add(new DownloadFile { Url = media, Name = FileNames.Safe(Path.GetFileName(media.AbsolutePath)) });
        var replacement = await MatchQueuedPublishedMedia(file, package, address => BooruLink(page, address.AbsoluteUri, domain) == address, token);
        if (replacement != null)
        {
            replacement.Url = new UriBuilder(post) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            replacement.SavedHttpHeaders = null;
        }
        return replacement;
    }

    private async Task<HttpResponseMessage> OpenBooruPost(DownloadFile file, string domain, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var (page, media) = await ReadBooruPost(file.Url, domain, token);
        if (media == null || !string.Equals(FileNames.Extension(media.AbsolutePath), FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The post no longer contains the saved image or video.");
        var response = await GetFollowing(media, token, (request, address) =>
        {
            if (BooruLink(page, address.AbsoluteUri, domain) != address)
                throw new InvalidDataException("The image redirected outside its gallery.");
            request.Headers.Referrer = page;
            range(request, address);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The gallery returned a page instead of the file.");
        }
        return response;
    }
}
