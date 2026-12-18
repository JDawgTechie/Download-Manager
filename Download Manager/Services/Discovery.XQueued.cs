namespace DownloadManager;

internal sealed partial class Discovery
{
    private async Task<DownloadFile> ResolveQueuedXPublicMedia(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null || saved.Hds != null) return null;
        bool IsPage(Uri address)
        {
            string provider = SMediaProvider(address);
            return provider != null && (provider.Replace(".", "") == saved.EngineHost ||
                saved.EngineHost == "xxxtube" && provider == "x-x-x.tube" ||
                saved.EngineHost == "xtitscom" && provider == "xtits.xxx");
        }
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverSMedia(page, destination, token);
        if (saved.Hls != null || saved.Size is not > 0 && package?.Files.Any(item => item.Hls != null) == true)
            return MatchQueuedHlsVariant(saved, package);
        var current = package?.Files.SingleOrDefault(item => !item.HasSegmentedMedia);
        var result = await ProbeQueuedFile(saved, current, OpenSMedia, token,
            page != saved.Url && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
        if (result != null || saved.EngineHost != "xxxbunkercom" || !IsPublishedFileDelivery(saved.Url)) return result;
        var relays = await DiscoverXxxBunkerRelays(page, destination, token);
        return await MatchQueuedSCollection(saved, page, relays, probeDirect: false, token);
    }

    private async Task<DownloadFile> ResolveQueuedXCollection(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || !IsPublishedFileDelivery(file.Url)) return null;
        if (file.EngineHost == "xchinacocrawler" && !IsXChinaEntry(source))
        {
            var pages = ReadQueuedStreamPages(file, source, IsXChinaEntry)
                .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
            if (pages.Length != 1) return null;
            source = pages[0].First();
        }
        if (source == null) return null;
        var packages = file.EngineHost switch
        {
            "xchinacocrawler" => await DiscoverXChina(source, destination, true, token),
            "xiaoshenkenetcrawler" => await DiscoverXiaoshenkeRelay(source, destination, token),
            _ => await DiscoverXPornTo(source, destination, token)
        };
        return await MatchQueuedSCollection(file, source, packages, probeDirect: false, token);
    }

    private async Task<DownloadFile> ResolveQueuedXPlayerOrImage(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || file.Dash != null || file.Hds != null) return null;
        bool image = file.EngineHost is XImageSharing or "ximagesharingcom";
        bool xiaoshenke = file.EngineHost is Xiaoshenke or "xiaoshenkenet";
        bool xtreme = file.EngineHost is XtremeStream or "xtremestreamco";
        bool IsPage(Uri address) => image ? IsXImageSharing(address) : xiaoshenke ? IsXiaoshenkeVideo(address) :
            file.EngineHost == "xporniumnet" ? IsXpornium(address) : IsXtremeStream(address);
        var page = IsPage(file.Url) ? file.Url : IsPage(source) ? source : null;
        if (xtreme)
        {
            var players = ReadQueuedStreamPages(file, source, IsXtremeStream)
                .Concat(ReadQueuedDescriptorPages(file, IsXtremeStream))
                .GroupBy(XtremeStreamId, StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            if (players.Length != 1) return null;
            page = players[0].First();
        }
        if (page == null) return null;
        bool? playlist = xtreme && (file.Hls != null || ReadRetainedLegacyHls(file).Length > 0) ? true :
            xtreme && file.Size is > 0 && !file.HasEstimatedSize ? false : null;
        var package = image ? await DiscoverXImageSharing(page, destination, token) :
            xiaoshenke ? await DiscoverXiaoshenkeVideo(page, destination, token) :
            await DiscoverXLinkedVideo(page, IsXPornTo(source) ? source : file.FFilePage?.Page, destination, token, playlist: playlist);
        if (xtreme && file.Hls == null && TryRestoreRetainedHls(file, package, out var restored)) return restored;
        if (file.Hls != null || file.Size is not > 0 && package?.Files.Any(item => item.Hls != null) == true)
            return MatchQueuedHlsVariant(file, package);
        return await ProbeQueuedFile(file, package?.Files.SingleOrDefault(item => !item.HasSegmentedMedia),
            image ? OpenXImageSharing : xiaoshenke ? OpenXiaoshenkeVideo : OpenXLinkedVideo, token,
            page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedXkcd(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || file.HasSegmentedMedia) return null;
        var page = IsXkcdComic(file.Url) ? file.Url : IsXkcdComic(source) ? source : null;
        if (page != null)
        {
            var package = await DiscoverXkcd(page, destination, token);
            if (IsXkcdImage(file.Url))
                return await MatchQueuedSCollection(file, page, [package], probeDirect: true, token);
            return await MatchQueuedPublishedMedia(file, package, IsXkcdImage, token, requireName: true);
        }
        if (!IsXkcdImage(file.Url)) return null;
        var direct = new Package { Source = XkcdOrigin, Destination = destination };
        AddEGalleryFile(direct, file.Url);
        return await MatchQueuedPublishedMedia(file, direct, IsXkcdImage, token, requireName: true);
    }
}
