using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string TurboImageHost = "turboimagehost.com";
    private static readonly Regex TurboImagePage = Route(@"/p/[0-9]+/[^/]+\.html");
    private static readonly Regex TurboImageAlbum = Route(@"/album/[0-9]+/[^/]+");
    private static readonly Regex TurboImageThumbnail = Route(@"/t1/(?<id>[0-9]+)_(?<name>[^/]+\.(?:jpe?g|png|gif))");
    private static readonly Regex TurboImageAsset = new("""
        ["'](?<value>(?:https?:)?//[a-z0-9.-]+/sp/[^/"']+/[^"']+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsTurboImagePage(Uri source) =>
        IsPostVideoAddress(source, TurboImageHost) && TurboImagePage.IsMatch(source.AbsolutePath);

    private static bool IsTurboImageAlbum(Uri source) =>
        IsPostVideoAddress(source, TurboImageHost) && TurboImageAlbum.IsMatch(source.AbsolutePath);

    private static Uri CanonicalTurboImageAddress(Uri source)
    {
        if (IsPostVideoAddress(source, "turboimg.net") && TurboImageThumbnail.Match(source.AbsolutePath) is { Success: true } thumbnail)
            return new Uri("https://www." + TurboImageHost + "/p/" + thumbnail.Groups["id"].Value + "/" + thumbnail.Groups["name"].Value + ".html");

        if (!IsPostVideoAddress(source, "turboimagehost.net") && !IsPostVideoAddress(source, TurboImageHost)) return null;
        if (!TurboImagePage.IsMatch(source.AbsolutePath) && !TurboImageAlbum.IsMatch(source.AbsolutePath)) return null;
        return new UriBuilder(JPublicAddress(source)) { Host = "www." + TurboImageHost, Fragment = "" }.Uri;
    }

    private async Task<(Uri Page, Uri Asset)> ReadTurboImage(Uri address, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(address, TurboImageHost, token);
        if (html == null || !IsTurboImagePage(page) || ShareChallenge.IsMatch(html)) return default;

        var asset = TurboImageAsset.Matches(html).Cast<Match>()
            .Select(match => PublicPostMediaLink(page, match.Groups["value"].Value, "turboimg.net"))
            .FirstOrDefault(uri => uri != null && IsPublishedFileDelivery(uri));
        return (page, asset);
    }

    private async Task<Package> DiscoverTurboImage(Uri source, string destination, bool expand, CancellationToken token)
    {
        var address = CanonicalTurboImageAddress(source);
        if (address == null) return null;

        var package = new Package { Source = source, Destination = destination };
        if (IsTurboImagePage(address))
        {
            var (_, asset) = await ReadTurboImage(address, token);
            if (asset == null) return null;
            string name = Uri.UnescapeDataString(asset.Segments.Last());
            package.Name = FileNames.Safe(name);
            AddEGalleryFile(package, address, name);
            return package;
        }

        if (!expand) return null;
        var visited = new HashSet<Uri>();
        var images = new HashSet<Uri>();
        var albumPath = address.AbsolutePath.TrimEnd('/');
        while (address != null && visited.Count < 1000 && visited.Add(address))
        {
            var (page, html) = await ReadPublicVideoPost(address, TurboImageHost, token);
            if (html == null || !IsTurboImageAlbum(page) || ShareChallenge.IsMatch(html)) break;
            package.Name ??= EGalleryTitle(page, html);
            var links = SPageLinks(page, html).ToList();
            foreach (var link in links.Where(IsTurboImagePage))
            {
                var image = new UriBuilder(CanonicalTurboImageAddress(link)) { Query = "" }.Uri;
                if (!images.Add(image)) continue;
                string name = Uri.UnescapeDataString(image.Segments.Last());
                AddEGalleryFile(package, image, Path.GetFileNameWithoutExtension(name));
            }
            var query = HttpUtility.ParseQueryString(page.Query);
            int current = int.TryParse(query["p"], out int number) ? number : 1;
            address = links.Where(link => IsTurboImageAlbum(link) &&
                    link.AbsolutePath.TrimEnd('/').Equals(albumPath, StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault(link => int.TryParse(HttpUtility.ParseQueryString(link.Query)["p"], out int next) &&
                    next > current && next - current == 1);
            if (address != null) address = CanonicalTurboImageAddress(address);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<DownloadFile> ResolveQueuedTurboImage(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia) return null;
        var savedPage = CanonicalTurboImageAddress(saved.Url);
        var sourcePage = CanonicalTurboImageAddress(source);
        var page = IsTurboImagePage(savedPage) ? savedPage : sourcePage;
        if (!IsTurboImagePage(page)) return null;
        var package = await DiscoverTurboImage(page, destination, false, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), OpenTurboImage, token,
            savedPage == null && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenTurboImage(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, asset) = await ReadTurboImage(file.Url, token);
        if (asset == null) throw new IOException("TurboImageHost did not publish a full-size image.");
        return await OpenKFileDelivery(file, asset, range, token, page);
    }
}
