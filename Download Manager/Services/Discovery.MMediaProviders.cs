using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex MediaDeliveryEmbed = new(@"\A/embed/[0-9]+/(?<id>[a-f0-9-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MediaDeliveryPlaylist = new("""["'](?<url>https://[^"']+playlist\.m3u8(?:\?[^"']*)?)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MediasetClip = new(@"\A/video/[^/]+/[\w-]+_(?<id>FD[0-9]{14})/?\z", RegexOptions.IgnoreCase);
    private static readonly string[] MediasetHosts = { "mediasetplay.mediaset.it", "mediasetinfinity.mediaset.it" };

    private static bool IsMediaDelivery(Uri source) => IsPostVideoAddress(source, "mediadelivery.net") &&
        source.Host == "iframe.mediadelivery.net" && MediaDeliveryEmbed.IsMatch(source.AbsolutePath);
    private static bool IsMediaset(Uri source) => MediasetHosts.Any(site => IsPostVideoAddress(source, site)) && MediasetClip.IsMatch(source.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedMediaset(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var page = IsMediaset(saved.Url) ? saved.Url : IsMediaset(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverMediaset(page, destination, token);
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (package.Files.Any(file => file.Dash != null)) return MatchQueuedDashTracks(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        var previousAsset = !IsMediaset(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(), OpenMediasetFile, token, previousAsset);
    }

    private async Task<(Uri Page, Uri Playlist, string Title)> ReadMediaDelivery(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), "mediadelivery.net", token);
        if (html == null || !IsMediaDelivery(page)) return default;
        var stream = ReadMediaLink(page, MediaDeliveryPlaylist.Match(html).Groups["url"].Value);
        if (stream == null) return default;
        return (page, stream, EGalleryTitle(page, html));
    }

    private async Task<Package> DiscoverMediaDelivery(Uri source, string destination, CancellationToken token)
    {
        if (!IsMediaDelivery(source)) return null;
        var (page, stream, title) = await ReadMediaDelivery(source, token);
        return stream == null ? null : await DiscoverHlsPackage(page, stream, title, destination, token, page);
    }

    private async Task<(Uri Media, string Title)> ReadMediasetMedia(Uri source, CancellationToken token)
    {
        string id = MediasetClip.Match(source.AbsolutePath).Groups["id"].Value;
        if (id.Length == 0) return default;
        var endpoint = new Uri("https://feed.entertainment.tv.theplatform.eu/f/PR1GhC/mediaset-prod-ext-programs/guid/-/" + id);
        var entry = await ReadMProviderJson(endpoint, JPublicAddress(source), token);
        string title = FileNames.Safe(WebUtility.HtmlDecode(Get(entry, "title") ?? id));
        foreach (var item in ArdObjects(entry, "media"))
        {
            if (item.ContainsKey("key_systems") || KFileTrue(item, "drm")) continue;
            var media = ReadMediaLink(endpoint, Get(item, "publicUrl"));
            if (media == null) continue;
            string extension = FileNames.Extension(media.AbsolutePath).ToLowerInvariant();
            if (extension is ".mpd" or ".m3u8" or ".mp4") return (media, title);
            using var response = await GetFollowing(media, token, (request, target) =>
            {
                if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("The media server redirected to an invalid address.");
                request.Headers.Referrer = JPublicAddress(source);
            });
            if (!response.IsSuccessStatusCode) continue;
            var final = response.RequestMessage.RequestUri;
            string type = response.Content.Headers.ContentType?.MediaType;
            if (type is "application/dash+xml" or "application/vnd.apple.mpegurl" or "application/x-mpegurl" or "video/mp4")
                return (final, title);
            if (type is not ("application/smil+xml" or "text/xml" or "application/xml")) continue;
            using var reader = XmlReader.Create(new StringReader(await ReadText(response.Content, token)),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 2000000 });
            try
            {
                var manifest = XDocument.Load(reader);
                foreach (var rendition in manifest.Descendants().Where(node => node.Name.LocalName is "video" or "ref"))
                {
                    if (rendition.Attributes().Any(attr => attr.Name.LocalName.IndexOf("drm", StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                    var asset = ReadMediaLink(final, (string)rendition.Attribute("src"));
                    if (asset != null && FileNames.Extension(asset.AbsolutePath).ToLowerInvariant() is ".mpd" or ".m3u8" or ".mp4")
                        return (asset, title);
                }
            }
            catch (XmlException) { }
        }
        return (null, title);
    }

    private async Task<Package> DiscoverMediaset(Uri source, string destination, CancellationToken token)
    {
        if (!IsMediaset(source)) return null;
        var (media, title) = await ReadMediasetMedia(source, token);
        if (media == null) return null;
        var page = JPublicAddress(source);
        if (FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            return await DiscoverHlsPackage(page, media, title, destination, token, page);
        if (FileNames.Extension(media.AbsolutePath).Equals(".mpd", StringComparison.OrdinalIgnoreCase))
            return await DiscoverDashPackage(page, media, title, destination, token);
        var package = new Package { Source = source, Name = title, Destination = destination };
        AddEGalleryFile(package, page, title + ".mp4");
        return package;
    }

    private async Task<HttpResponseMessage> OpenMediasetFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (media, _) = await ReadMediasetMedia(file.Url, token);
        if (media == null) throw new IOException("Mediaset did not renew the media address.");
        return await OpenKFileDelivery(file, media, range, token, JPublicAddress(file.Url));
    }
}
