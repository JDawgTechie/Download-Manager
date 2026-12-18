using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex YandexAlbumPhoto = Route(@"/a/[a-zA-Z0-9_-]+/(?<value>[a-fA-F0-9]{24})");
    private static readonly Regex YapFilePath = Route(@"/(?:show|files)/(?<value>[0-9]+/[a-fA-F0-9]{32}\.(?:mp4|flv))(?:\.html)?");
    private static readonly Regex YPublishedTitle = new(
        """<title>\s*(?<value>[^<]+)</title>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsYandexAlbumPhoto(Uri address) =>
        IsYandexDiskHost(address) && YandexAlbumPhoto.IsMatch(address.AbsolutePath);

    private static bool IsYandexAlbumDelivery(Uri address) =>
        address is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        (IsHost(address, "disk.yandex.net") || IsHost(address, "disk.yandex.ru") ||
         IsHost(address, "disk.yandex.com") || IsHost(address, "storage.yandexcloud.net")) &&
        !IsYandexAlbumPhoto(address);

    private static readonly Regex YandexPhotoDownloadControl = new(
        """<button\b[^>]*\b(?:aria-label|data-testid|data-qa)\s*=\s*["'](?:download|download-button|file-download)["'][^>]*>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<(Uri Page, Uri Asset, bool HasDownloadControl)> ReadYandexAlbumPhoto(Uri source, CancellationToken token)
    {
        using var response = await GetFollowing(JPublicAddress(source), token, (_, address) =>
        {
            if (address.Scheme != "https" || !IsYandexAlbumPhoto(address) ||
                FilePageValue(YandexAlbumPhoto, address.AbsolutePath) != FilePageValue(YandexAlbumPhoto, source.AbsolutePath))
                throw new InvalidDataException("The Yandex album redirected away from the selected photo.");
        });
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return default;
        var page = response.RequestMessage.RequestUri;
        string html = await ReadText(response.Content, token);
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = link.Groups["attributes"].Value;
            if (!Regex.IsMatch(attrs, """(?:^|\s)download(?:\s|=|$)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)) ||
                string.Equals(ReadHtmlAttribute(attrs, "aria-disabled"), "true", StringComparison.OrdinalIgnoreCase))
                continue;
            var asset = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
            if (IsYandexAlbumDelivery(asset)) return (page, asset, false);
        }
        return (page, null, YandexPhotoDownloadControl.IsMatch(html));
    }

    private async Task<Package> DiscoverYandexAlbumPhoto(Uri source, string destination, CancellationToken token, bool allowBrowser = false)
    {
        if (!IsYandexAlbumPhoto(source)) return null;
        var (page, asset, hasDownloadControl) = await ReadYandexAlbumPhoto(source, token);
        bool browser = asset == null && allowBrowser && hasDownloadControl && RequestBrowserLink != null;
        if (browser) (asset, _) = await RequestBrowserLink(page, token);
        if (!IsYandexAlbumDelivery(asset)) return null;
        var package = await ProbeYandexAlbumDelivery(page, asset, destination, token);
        if (package == null) return null;
        var file = package.Files[0];
        if (browser)
        {
            file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(asset.AbsoluteUri);
            file.BrowserRelayFileName = file.Name;
        }
        file.Url = page;
        package.Source = source;
        return package;
    }

    private Task<Package> ProbeYandexAlbumDelivery(Uri page, Uri asset, string destination, CancellationToken token) =>
        DiscoverHttpAttachment(page, asset, destination, token, IsYandexAlbumDelivery,
            getOnUnsupportedHead: true, savedHeaders: new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, allowInline: true);

    private async Task<HttpResponseMessage> OpenYandexAlbumPhoto(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var cached = DirectHttpAddress(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery));
        if (IsYandexAlbumDelivery(cached))
        {
            try
            {
                var response = await OpenAdditionalUFile(file, file.Url, cached, IsYandexAlbumDelivery, range, token);
                if (response.StatusCode is not (System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized or
                    System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone))
                    return RequireSavedDeliverySize(response, file, "Yandex Disk");
                response.Dispose();
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
            { }
        }
        var (page, asset, hasDownloadControl) = await ReadYandexAlbumPhoto(file.Url, token);
        if (asset == null && hasDownloadControl && file.BrowserRelayFileName != null && RequestBrowserLink != null)
        {
            var (link, _) = await RequestBrowserLink(page, token);
            if (IsYandexAlbumDelivery(link) && file.Size is > 0 &&
                MatchesBrowserRelayFile(file, (await ProbeYandexAlbumDelivery(page, link, "", token))?.Files.SingleOrDefault()))
            {
                asset = link;
                file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(link.AbsoluteUri);
            }
        }
        if (asset == null) throw new IOException("Yandex Disk did not publish a download for the selected photo.");
        return RequireSavedDeliverySize(await OpenAdditionalUFile(file, page, asset, IsYandexAlbumDelivery, range, token),
            file, "Yandex Disk");
    }

    private static string YapFilesSite(Uri address) =>
        IsPostVideoAddress(address, "yapfiles.ru") ? "yapfiles.ru" :
        IsPostVideoAddress(address, "yapfiles.com") ? "yapfiles.com" : null;

    private static bool IsYapFile(Uri address) =>
        YapFilesSite(address) != null && YapFilePath.IsMatch(address.AbsolutePath);

    private static bool IsYapDelivery(Uri address, string key) =>
        IsYapFile(address) && address.Scheme == "https" &&
        address.AbsolutePath.StartsWith("/files/", StringComparison.OrdinalIgnoreCase) &&
        FilePageValue(YapFilePath, address.AbsolutePath).Equals(key, StringComparison.OrdinalIgnoreCase);

    private async Task<(Uri Page, Uri Asset, string Title)> ReadYapVideo(Uri source, CancellationToken token)
    {
        string key = FilePageValue(YapFilePath, source.AbsolutePath);
        var address = new UriBuilder(JPublicAddress(source)) { Path = "/show/" + key + ".html", Query = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, YapFilesSite(source), token);
        if (html == null) return default;
        var asset = SPageLinks(page, html).Concat(SMediaCandidates(page, html, false, false).Select(item => item.Address))
            .FirstOrDefault(link => IsYapDelivery(link, key));
        return (page, asset, FilePageValue(YPublishedTitle, html));
    }

    private async Task<Package> DiscoverYapVideo(Uri source, string destination, CancellationToken token)
    {
        if (!IsYapFile(source)) return null;
        var (page, asset, title) = await ReadYapVideo(source, token);
        if (asset == null) return null;
        string extension = FileNames.Extension(asset.AbsolutePath).ToLowerInvariant();
        string name = string.IsNullOrWhiteSpace(title) ? page.Segments.Last().Replace(".html", "") :
            title.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? title : title + extension;
        var package = new Package { Source = source, Name = FileNames.Safe(name), Destination = destination };
        AddEGalleryFile(package, page, name);
        return package;
    }

    private async Task<HttpResponseMessage> OpenYapVideo(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, asset, _) = await ReadYapVideo(file.Url, token);
        if (asset == null) throw new IOException("Yapfiles did not publish the selected video.");
        string key = FilePageValue(YapFilePath, file.Url.AbsolutePath);
        return await OpenAdditionalUFile(file, page, asset, target => IsYapDelivery(target, key), range, token);
    }
}
