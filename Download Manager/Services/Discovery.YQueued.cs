using System.IO;
using System.Net.Http;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private async Task<DownloadFile> ResolveQueuedYFile(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || file.HasSegmentedMedia) return null;
        bool IsPage(Uri address) => file.EngineHost switch
        {
            "yandexalbum" => IsYandexAlbumPhoto(address),
            "yapfilesru" => IsYapFile(address),
            "youpiccom" => IsYouPic(address),
            "yourfilestorecom" => IsYourFileStore(address),
            _ => IsYourUpload(address)
        };
        var page = IsPage(file.Url) ? file.Url : IsPage(source) ? source :
            (ReadQueuedStreamPages(file, source, IsPage) is { Length: 1 } originals ? originals[0] : null);
        if (file.EngineHost is "yandexalbum" or "youpiccom")
        {
            var photos = ReadQueuedStreamPages(file, source, IsPage)
                .Concat(ReadQueuedDescriptorPages(file, IsPage)).GroupBy(address =>
                file.EngineHost == "youpiccom" ? YouPicPhotoId(address) : FilePageValue(YandexAlbumPhoto, address.AbsolutePath),
                StringComparer.Ordinal).Take(2).ToArray();
            if (photos.Length != 1) return null;
            page = photos[0].FirstOrDefault(address => address.Fragment == "#published-original") ?? photos[0].First();
        }
        if (page == null) return null;
        if (file.EngineHost == "yandexalbum" && file.Size is > 0 && !file.HasEstimatedSize)
        {
            var deliveries = new[] { DirectHttpAddress(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery)), file.Url }
                .Concat(ReadQueuedDescriptorPages(file, IsYandexAlbumDelivery))
                .Where(IsYandexAlbumDelivery).Distinct();
            foreach (var cached in deliveries)
            {
                Package attachment;
                try { attachment = await ProbeYandexAlbumDelivery(page, cached, destination, token); }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is IOException or HttpRequestException or InvalidDataException or TimeoutException) { continue; }
                var candidate = attachment?.Files.SingleOrDefault();
                if (MatchesBrowserRelayFile(file, candidate))
                {
                    candidate.Url = JPublicAddress(page);
                    candidate.BrowserRelayFileName = candidate.Name;
                    candidate.Name = file.Name;
                    candidate.RelativeFolder = file.RelativeFolder;
                    candidate.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(cached.AbsoluteUri);
                    if (RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file)) is { } restored) return restored;
                }
            }
        }
        if (file.EngineHost == "youpiccom" && IsYouPicImage(file.Url) && file.Size is > 0 && !file.HasEstimatedSize)
        {
            var (publication, preview, original, _) = await ReadYouPic(page, token);
            bool useOriginal = file.Url.AbsoluteUri == original?.AbsoluteUri &&
                (page.Fragment == "#published-original" || file.Url.AbsoluteUri != preview?.AbsoluteUri);
            if (useOriginal || page.Fragment != "#published-original" && file.Url.AbsoluteUri == preview?.AbsoluteUri)
            {
                var photo = new DownloadFile
                {
                    Url = new UriBuilder(publication) { Fragment = useOriginal ? "published-original" : "" }.Uri,
                    Name = file.Name, Category = file.Category
                };
                return await ProbeQueuedFile(file, photo, OpenYouPic, token, file.Url);
            }
        }
        var package = file.EngineHost switch
        {
            "yandexalbum" => await DiscoverYandexAlbumPhoto(page, destination, token),
            "yapfilesru" => await DiscoverYapVideo(page, destination, token),
            "youpiccom" => await DiscoverYouPic(page, destination, token),
            "yourfilestorecom" => await DiscoverYourFileStore(page, destination, token),
            _ => await DiscoverYourUpload(page, destination, token)
        };
        var current = file.EngineHost == "youpiccom" ? package?.Files.SingleOrDefault(candidate =>
            candidate.Url.Fragment == page.Fragment) : package?.Files.SingleOrDefault();
        if (current == null) return null;
        current.RelativeFolder = file.RelativeFolder;
        if (current.Size.HasValue && page == file.Url && string.Equals(current.Name, file.Name, StringComparison.OrdinalIgnoreCase))
            return RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file));
        return await ProbeQueuedFile(file, current, (candidate, range, cancel) => file.EngineHost switch
        {
            "yandexalbum" => OpenYandexAlbumPhoto(candidate, range, cancel),
            "yapfilesru" => OpenYapVideo(candidate, range, cancel),
            "youpiccom" => OpenYouPic(candidate, range, cancel),
            "yourfilestorecom" => OpenYourFileStore(candidate, cancel),
            _ => OpenYourUpload(candidate, range, cancel)
        }, token, page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedYMedia(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || file.Dash != null || file.Hds != null) return null;
        bool IsYoukuItem(Uri address) => IsYoukuLegacyFile(address) || IsYoukuLegacyPlaylist(address);
        bool IsYoukuWatch(Uri address) => SMediaProvider(address) is "v.youku.com" or "video.tudou.com" or "tudou.com";
        Uri savedWatch = null;
        if (file.EngineHost == "youkucom")
        {
            var originals = ReadQueuedStreamPages(file, source, IsYoukuWatch)
                .Concat(ReadQueuedDescriptorPages(file, IsYoukuWatch))
                .GroupBy(address => (address.Host, address.AbsolutePath.TrimEnd('/').Replace(".html", "")))
                .Take(2).ToArray();
            if (originals.Length > 1) return null;
            savedWatch = originals.SingleOrDefault()?.First();
            if (savedWatch != null && IsYoukuItem(file.Url))
            {
                var published = await DiscoverSMedia(savedWatch, destination, token);
                if (file.Hls == null && TryRestoreRetainedHls(file, published, out var retained) && retained != null) return retained;
                var files = published?.Files.Where(item => !item.HasSegmentedMedia).Take(2).ToArray();
                var recovered = file.Hls != null || IsYoukuLegacyPlaylist(file.Url)
                    ? MatchQueuedHlsVariant(file, published)
                    : files?.Length == 1 ? await ProbeQueuedFile(file, files[0], OpenSMedia, token) : null;
                if (recovered != null) return recovered;
            }
        }
        bool IsPage(Uri address)
        {
            string provider = SMediaProvider(address);
            return file.EngineHost switch
            {
                "youkucom" => IsYoukuItem(address) || provider is "v.youku.com" or "video.tudou.com" or "tudou.com",
                "youporncom" => provider == "youporn.com",
                _ => provider != null && provider.Replace(".", "") == file.EngineHost
            };
        }
        var page = IsPage(file.Url) ? file.Url : savedWatch ?? (IsPage(source) ? source : null);
        if (page == null) return null;
        bool legacy = IsYoukuItem(page);
        var package = legacy ? await DiscoverYoukuLegacy(page, destination, token) : await DiscoverSMedia(page, destination, token);
        if (file.Hls != null || file.Size is not > 0 && package?.Files.Any(item => item.Hls != null) == true)
            return MatchQueuedHlsVariant(file, package);
        var current = package?.Files.SingleOrDefault(item => !item.HasSegmentedMedia);
        if (legacy)
        {
            if (current == null || !string.Equals(current.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
            current.RelativeFolder = file.RelativeFolder;
            return RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file));
        }
        return await ProbeQueuedFile(file, current, OpenSMedia, token,
            page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedYouNow(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null || saved.Hds != null) return null;
        var page = IsYouNowReplay(saved.Url) ? saved.Url : IsYouNowReplay(source) ? source : null;
        if (page != null)
            return MatchQueuedHlsVariant(saved, await DiscoverYouNowReplay(page, destination, token));
        if (saved.EngineHost != "younowcomchannel" || !IsPublishedFileDelivery(saved.Url)) return null;
        var packages = await DiscoverYouNowChannel(source, destination, token);
        return await MatchQueuedSCollection(saved, source, packages, probeDirect: false, token);
    }
}
