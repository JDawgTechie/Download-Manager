using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string YandeRe = "yande.re";
    private static readonly Regex YandePost = Route(@"/post/show/(?<value>[0-9]+)");
    private static readonly Regex YandePostData = new(
        """\bPost\.register_resp\(\s*(?<data>\{.*?\})\s*\)\s*;""",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static bool IsYandePost(Uri address) =>
        IsPostVideoAddress(address, YandeRe) && YandePost.IsMatch(address.AbsolutePath);

    private static bool IsYandeOriginal(Uri address) =>
        IsPostVideoAddress(address, YandeRe) && address.Scheme == "https" &&
        address.AbsolutePath.StartsWith("/image/", StringComparison.OrdinalIgnoreCase) &&
        FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".zip" or ".mp4" or ".webm";

    private static (Uri Asset, long? Size) ReadYandeOriginal(Uri page, string html, string id, string extension = null)
    {
        bool IsAsset(Uri address) => IsYandeOriginal(address) &&
            (extension == null || string.Equals(FileNames.Extension(address.AbsolutePath), extension, StringComparison.OrdinalIgnoreCase));
        string data = YandePostData.Match(html).Groups["data"].Value;
        var response = ReadProviderJsonObject(data);
        if (response == null)
            return (SPageLinks(page, html).FirstOrDefault(IsAsset), null);
        var post = AlfafileRows(response, "posts").FirstOrDefault(row => Get(row, "id") == id);
        if (post == null) return default;
        foreach (var (urlField, sizeField) in new[] { ("file_url", "file_size"), ("jpeg_url", "jpeg_file_size") })
        {
            var asset = PublicPostMediaLink(page, Get(post, urlField), YandeRe);
            if (IsAsset(asset)) return (asset, Number(post, sizeField));
        }
        return default;
    }

    private async Task<Package> DiscoverYandePost(Uri source, string destination, CancellationToken token)
    {
        if (!IsYandePost(source)) return null;
        string id = FilePageValue(YandePost, source.AbsolutePath);
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), YandeRe, token);
        if (html == null || !IsYandePost(page) || FilePageValue(YandePost, page.AbsolutePath) != id) return null;
        var (asset, size) = ReadYandeOriginal(page, html, id);
        if (asset == null) return null;
        string name = id + FileNames.Extension(asset.AbsolutePath).ToLowerInvariant();
        var package = new Package { Source = source, Name = name, Destination = destination };
        AddEGalleryFile(package, page, name, size);
        return package;
    }

    private async Task<IReadOnlyList<Package>> DiscoverYandeTags(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, YandeRe) || source.AbsolutePath.TrimEnd('/') != "/post") return null;
        string tags = HttpUtility.ParseQueryString(source.Query)["tags"];
        if (string.IsNullOrWhiteSpace(tags)) return null;

        var pending = new Queue<Uri>();
        var visited = new HashSet<Uri>();
        var posts = new Dictionary<string, Uri>(StringComparer.Ordinal);
        var first = JPublicAddress(source);
        visited.Add(first);
        pending.Enqueue(first);
        while (pending.Count > 0 && posts.Count < 700)
        {
            var listing = pending.Dequeue();
            var (page, html) = await ReadPublicVideoPost(listing, YandeRe, token);
            if (html == null) continue;
            foreach (var link in SPageLinks(page, html))
            {
                if (IsYandePost(link) && posts.Count < 700)
                    posts[FilePageValue(YandePost, link.AbsolutePath)] = link;
                else if (IsPostVideoAddress(link, YandeRe) && link.AbsolutePath.TrimEnd('/') == "/post" &&
                    HttpUtility.ParseQueryString(link.Query) is var query && query["tags"] == tags &&
                    int.TryParse(query["page"], out int pageNumber) && pageNumber > 0 && visited.Count < 40)
                {
                    var next = JPublicAddress(link);
                    if (visited.Add(next)) pending.Enqueue(next);
                }
            }
        }
        return await DiscoverBundleTargets(posts.Values, destination, token);
    }

    private async Task<HttpResponseMessage> OpenYandeOriginal(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string id = FilePageValue(YandePost, file.Url.AbsolutePath);
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(file.Url), YandeRe, token);
        if (html == null || !IsYandePost(page) || FilePageValue(YandePost, page.AbsolutePath) != id)
            throw new IOException("Yande.re did not return the queued post.");
        var (asset, _) = ReadYandeOriginal(page, html, id, FileNames.Extension(file.Name));
        if (asset == null || !FileNames.Extension(asset.AbsolutePath).Equals(FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Yande.re did not renew the selected file format.");
        return await OpenAdditionalUFile(file, page, asset, IsYandeOriginal, range, token);
    }

    private async Task<DownloadFile> ResolveQueuedYande(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || file.HasSegmentedMedia) return null;
        var post = IsYandePost(file.Url) ? file.Url : IsYandePost(source) ? source : null;
        if (post == null) return null;
        string id = FilePageValue(YandePost, post.AbsolutePath);
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(post), YandeRe, token);
        if (html == null || !IsYandePost(page) || FilePageValue(YandePost, page.AbsolutePath) != id) return null;
        var (asset, size) = ReadYandeOriginal(page, html, id, FileNames.Extension(file.Name));
        if (asset == null || IsYandeOriginal(file.Url) && asset.AbsolutePath != file.Url.AbsolutePath) return null;
        var package = new Package { Source = page, Destination = destination };
        AddEGalleryFile(package, page, file.Name, size);
        var current = package.Files[0];
        current.RelativeFolder = file.RelativeFolder;
        if (size.HasValue) return RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file));
        return await ProbeQueuedFile(file, current, OpenYandeOriginal, token, IsYandeOriginal(file.Url) ? asset : null);
    }
}
