using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Xiaoshenke = "xiaoshenke.net";
    private static readonly Uri XiaoshenkeOrigin = new("https://xiaoshenke.net/");
    private static readonly Uri XkcdOrigin = new("https://xkcd.com/");
    private static readonly Regex XiaoshenkeVideo = Route(@"/video[a-z]?/[a-f0-9]{4,80}(?:/[^?#]+)?");
    private static readonly Regex XiaoshenkeRelay = Route(@"/video(?<kind>h|videotr|x)/(?<id>[a-f0-9]{4,80})");
    private static readonly Regex XiaoshenkePlayer = new("""\bvar\s+id\s*=\s*["'](?<value>[a-zA-Z0-9_-]{4,160})["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex XiaoshenkeQuality = new("""\bvar\s+quality\s*=\s*parseInt\(\s*["'](?<value>[0-9]{1,6})["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex XkcdPage = Route(@"/(?<value>[1-9][0-9]{0,8})");

    private static bool IsXiaoshenkeVideo(Uri address) => IsPostVideoAddress(address, Xiaoshenke) && XiaoshenkeVideo.IsMatch(address.AbsolutePath);
    private static bool IsXkcdComic(Uri address) => IsPostVideoAddress(address, "xkcd.com") &&
        address.Host is ("xkcd.com" or "www.xkcd.com" or "m.xkcd.com") &&
        (address.AbsolutePath == "/" || XkcdPage.IsMatch(address.AbsolutePath));
    private static bool IsXkcdImage(Uri address) => IsPublishedFileDelivery(address) && address.Host == "imgs.xkcd.com" &&
        address.AbsolutePath.StartsWith("/comics/", StringComparison.Ordinal) &&
        FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp";

    private async Task<Package> DiscoverXkcd(Uri source, string destination, CancellationToken token)
    {
        if (!IsXkcdComic(source)) return null;
        string id = FilePageValue(XkcdPage, source.AbsolutePath);
        var data = await ReadSProviderJson(new Uri(XkcdOrigin, (id.Length == 0 ? "" : id + "/") + "info.0.json"), token)
            as Dictionary<string, object>;
        string number = Get(data, "num");
        var image = ReadMediaLink(XkcdOrigin, Get(data, "img"));
        if (!IsXkcdImage(image) || !XkcdPage.IsMatch("/" + number) || id.Length > 0 && id != number) return null;
        var canonical = new Uri(XkcdOrigin, number + "/");
        var package = new Package { Source = canonical, Destination = destination, Name = FileNames.Safe(Get(data, "title") ?? number) };
        AddEGalleryFile(package, image);
        return package;
    }

    private async Task<IReadOnlyList<Package>> DiscoverXiaoshenkeRelay(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Xiaoshenke)) return null;
        var redirect = XiaoshenkeRelay.Match(source.AbsolutePath);
        if (!redirect.Success) return null;
        string id = redirect.Groups["id"].Value;
        var relay = redirect.Groups["kind"].Value.ToLowerInvariant() switch
        {
            "h" => new Uri("https://mydaddy.cc/video/" + id + "/"),
            "videotr" => new Uri("https://www.porntrex.com/embed/" + id),
            "x" => new Uri("https://sxyprn.com/post/" + id + ".html"),
            _ => null
        };
        if (relay == null) return null;
        var packages = await DiscoverBundleTargets(new[] { relay }, destination, token);
        return packages.Count == 0 ? null : packages;
    }

    private async Task<(Uri Page, Uri Asset, string Name)> ReadXiaoshenkeVideo(Uri source, CancellationToken token)
    {
        if (!IsXiaoshenkeVideo(source)) return default;
        var (page, markup) = await ReadPublicVideoPost(JPublicAddress(source), Xiaoshenke, token);
        if (markup == null || !IsXiaoshenkeVideo(page) || ShareChallenge.IsMatch(markup)) return default;
        var asset = SMediaCandidates(page, markup, false, false).Where(item => !IsPlaylist(item.Address))
            .OrderByDescending(item => item.Height).Select(item => item.Address).FirstOrDefault();
        if (asset == null)
        {
            string player = FilePageValue(XiaoshenkePlayer, markup);
            if (player.Length == 0 || !int.TryParse(FilePageValue(XiaoshenkeQuality, markup), out int mask)) return default;
            int height = (mask & 8) != 0 ? 1080 : (mask & 4) != 0 ? 720 : (mask & 2) != 0 ? 480 : (mask & 1) != 0 ? 360 : 0;
            if (height == 0) return default;
            asset = new Uri(XiaoshenkeOrigin, "vid/" + new string(player.Reverse().ToArray()) + "/" + height);
        }
        return (page, asset, EGalleryTitle(page, markup));
    }

    private async Task<Package> DiscoverXiaoshenkeVideo(Uri source, string destination, CancellationToken token)
    {
        var (page, asset, title) = await ReadXiaoshenkeVideo(source, token);
        if (!IsPublishedFileDelivery(asset)) return null;
        string extension = FileNames.Extension(asset.AbsolutePath);
        if (extension.Length == 0) extension = ".mp4";
        string name = title.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? title : title + extension;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title) };
        AddEGalleryFile(package, page, name);
        return package;
    }

    private async Task<HttpResponseMessage> OpenXiaoshenkeVideo(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, asset, _) = await ReadXiaoshenkeVideo(file.Url, token);
        if (!IsPublishedFileDelivery(asset)) throw new IOException("Xiaoshenke did not renew the selected video.");
        return await OpenKFileDelivery(file, asset, range, token, page);
    }
}
