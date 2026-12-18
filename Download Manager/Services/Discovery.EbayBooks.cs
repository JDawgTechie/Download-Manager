using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Ebiblioteca = "ebiblioteca.org";
    private static readonly Regex EbayPath = new(@"\A/itm/(?:[^/]+/)?(?<id>[0-9]{5,18})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex EbayHost = new(@"\A(?:www\.|m\.)?ebay\.(?:com(?:\.[a-z]{2})?|co\.[a-z]{2}|[a-z]{2})\z", RegexOptions.CultureInvariant);
    private static readonly Regex EbayPicture = new("\\\"(?:maxImageUrl|imageUrl|URL)\\\"\\s*:\\s*\\\"(?<url>https[^\\\"\\s]+)\\\"",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex EbaySize = new(@"/s-l(?<size>[0-9]+)\.[a-z]+\z", RegexOptions.IgnoreCase);
    private static readonly Regex BookMirror = new(@"\bopenUnload\s*\(\s*(?<x>[0-9]{1,18})\s*,\s*(?<kind>[0-9]{1,8})\s*\)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsEbayPage(Uri uri) => uri is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } && IsWeb(uri) && EbayHost.IsMatch(uri.Host);

    private async Task<Package> DiscoverEbayPictures(Uri source, string destination, CancellationToken token)
    {
        if (!IsEbayPage(source)) return null;
        var item = EbayPath.Match(source.AbsolutePath);
        if (!item.Success) return null;
        string id = item.Groups["id"].Value;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var response = await GetFollowing(address, token, (_, target) =>
        {
            if (!IsEbayPage(target) || target.Scheme != "https") throw new InvalidDataException("The item redirected outside eBay.");
        });
        if (!response.IsSuccessStatusCode) return null;
        if (EbayPath.Match(response.RequestMessage.RequestUri.AbsolutePath).Groups["id"].Value != id) return null;
        string html = await ReadText(response.Content, token);
        string title = FileNames.Safe(WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim());
        var package = new Package { Source = source, Destination = destination, Name = title };
        var images = new List<(string Key, Uri Uri, int Size)>();
        foreach (Match entry in EbayPicture.Matches(html.Replace(@"\/", "/").Replace(@"\u002F", "/").Replace(@"\u003A", ":")))
            AddImage(entry.Groups["url"].Value);
        foreach (Match tag in EasyuploadMeta.Matches(html))
            if (ReadHtmlAttribute(tag.Groups["attrs"].Value, "property") is "og:image" or "og:image:secure_url")
                AddImage(ReadHtmlAttribute(tag.Groups["attrs"].Value, "content"));
        foreach (var best in images.GroupBy(image => image.Key, StringComparer.Ordinal).Select(group => group.OrderByDescending(image => image.Size).First()))
        {
            string name = $"{id}-{package.Files.Count + 1:D3}{FileNames.Extension(best.Uri.AbsolutePath)}";
            package.Files.Add(new DownloadFile { Url = best.Uri, Name = name, Category = FileCategory.Images });
        }
        return package.Files.Count == 0 ? null : package;

        void AddImage(string value)
        {
            if (!Uri.TryCreate(WebUtility.HtmlDecode(value), UriKind.Absolute, out var image) ||
                image.Scheme != "https" || !IsDebridPublicLink(image) || !IsHost(image, "ebayimg.com") ||
                FileNames.Category(image.AbsolutePath) != FileCategory.Images) return;
            var match = EbaySize.Match(image.AbsolutePath);
            string key = match.Success ? image.AbsolutePath.Substring(0, match.Index) : image.AbsolutePath;
            images.Add((key, image, int.TryParse(match.Groups["size"].Value, out int size) ? size : 0));
        }
    }

    private async Task<IReadOnlyList<Package>> DiscoverEbiblioteca(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Ebiblioteca)) return null;
        bool collection = source.AbsolutePath == "/lecturas/" && Regex.IsMatch(source.Query, @"\A\?/v/[0-9]+/?\z");
        if (!collection && (source.AbsolutePath != "/descargar.php" || source.Query.Length < 2)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var targets = new HashSet<Uri>();
        if (!collection)
        {
            if (await ReadBookDestination(address, token) is { } link) targets.Add(link);
        }
        else
        {
            var (_, html) = await ReadPublicVideoPost(address, Ebiblioteca, token);
            if (html == null) return null;
            var mirrors = BookMirror.Matches(html).Cast<Match>().Select(item => (item.Groups["x"].Value, item.Groups["kind"].Value)).Distinct();
            foreach (var (id, kind) in mirrors.Take(256))
            {
                var mirror = new Uri(address, $"/descargar.php?x={id}&cual={kind}&sec={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
                if (await ReadBookDestination(mirror, token) is { } link) targets.Add(link);
            }
        }
        return await DiscoverBundleTargets(targets, destination, token);
    }

    private async Task<Uri> ReadBookDestination(Uri page, CancellationToken token)
    {
        var visited = new HashSet<Uri>();
        while (visited.Count < 5 && visited.Add(page))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, page);
            using var response = await SendForHeaders(request, token);
            Uri redirect = null;
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                redirect = new Uri(page, location);
            else if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html")
                redirect = ReadLiteralRedirect(page, await ReadText(response.Content, token));
            if (!IsDebridPublicLink(redirect)) return null;
            if (!IsHost(redirect, Ebiblioteca)) return redirect;
            if (redirect.Scheme != "https" || redirect.AbsolutePath != "/descargar.php") return null;
            page = redirect;
        }
        return null;
    }
}
