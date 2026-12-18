namespace DownloadManager;

internal sealed partial class Discovery
{
    private async Task<DownloadFile> ResolveQueuedZCloud(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        string provider = file.EngineHost == "premiumizemezeverafolder" ? Zevera : file.EngineHost;
        string owner = file.GeneratedLinkAccountName ?? file.FFilePage?.AccountName;
        if (file.HasSegmentedMedia || account is not { Enabled: true } || account.Provider != provider ||
            file.FileAccount?.Matches(account) == false || owner != null &&
            !string.Equals(owner, account.Name, StringComparison.OrdinalIgnoreCase)) return null;
        bool IsPage(Uri address) => provider switch
        {
            Zapisz => IsZapiszFile(address),
            Zbigz => IsZbigzFile(address),
            _ => ZeveraFileId(address) != null
        };
        var page = IsPage(file.Url) ? file.Url : IsPage(source) ? source : null;
        if (provider == Zevera)
        {
            var retained = ReadQueuedStreamPages(file, source, IsPage)
                .Concat(ReadQueuedDescriptorPages(file, IsPage))
                .GroupBy(ZeveraFileId, StringComparer.Ordinal).Take(2).ToArray();
            if (retained.Length > 1) return null;
            if (retained.Length == 1) page = retained[0].First();
            else if (file.EngineHost == "premiumizemezeverafolder") return null;
        }
        else if (provider == Zapisz || !IsPage(file.Url))
        {
            var retained = ReadQueuedStreamPages(file, source, IsPage)
                .Concat(provider == Zapisz ? ReadQueuedDescriptorPages(file, IsPage) : Array.Empty<Uri>())
                .GroupBy(address => provider == Zapisz ? FilePageValue(ZapiszFile, address.AbsolutePath) :
                    JPublicAddress(address).AbsoluteUri, StringComparer.Ordinal).Take(2).ToArray();
            if (retained.Length > 1) return null;
            if (retained.Length == 1) page = retained[0].First();
        }
        if (provider is Zapisz or Zevera && page == null && file.Size is > 0 && !file.HasEstimatedSize)
        {
            var original = IsDebridPublicLink(source) ? source : file.GeneratedLinkProvider == provider ? file.Url : null;
            if (IsDebridPublicLink(original) && !IsPostVideoAddress(original, provider)) page = original;
        }
        if (page == null) return null;
        var package = provider switch
        {
            Zapisz => await DiscoverZapisz(page, destination, account, !IsPage(page), token),
            Zbigz => await DiscoverZbigzFile(page, destination, account, token),
            _ => await DiscoverZevera(page, destination, account, !IsPage(page), token)
        };
        var candidates = package?.Files.Take(2).ToArray();
        var current = candidates?.Length == 1 ? candidates[0] : null;
        if (current == null || !string.Equals(current.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RelativeFolder = file.RelativeFolder;
        return RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file));
    }

    private async Task<DownloadFile> ResolveQueuedZPublicFile(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || file.HasSegmentedMedia) return null;
        bool zap = file.EngineHost is Zapupload or "zapuploadtop";
        bool zerofs = file.EngineHost is Zerofs or "zerofslink";
        bool IsPage(Uri address) => zap ? IsZapupload(address) : zerofs ? IsZerofs(address) : IsZaycevTrack(address);
        var page = IsPage(file.Url) ? file.Url : IsPage(source) ? source : null;
        if (!zap && !zerofs)
        {
            var retained = ReadQueuedStreamPages(file, source, IsZaycevTrack)
                .Concat(ReadQueuedDescriptorPages(file, IsZaycevTrack))
                .GroupBy(address => FilePageValue(ZaycevTrack, address.AbsolutePath), StringComparer.Ordinal).Take(2).ToArray();
            if (retained.Length > 1) return null;
            if (retained.Length == 1) page = retained[0].First();
        }
        if (page == null)
        {
            if (file.EngineHost != "zaycevnetcrawler" || !IsPublishedFileDelivery(file.Url)) return null;
            var listing = await DiscoverZaycevArtist(source, destination, token);
            return await MatchQueuedSCollection(file, source, listing, probeDirect: false, token);
        }
        var package = zap ? await DiscoverZapupload(page, destination, token) :
            zerofs ? await DiscoverZerofs(page, destination, token) : await DiscoverZaycevTrack(page, destination, token);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RelativeFolder = file.RelativeFolder;
        if (zerofs) current.GeneratedLinkProtectedDelivery = file.GeneratedLinkProtectedDelivery;
        if (page == file.Url && file.Size is not > 0 && ReadQueuedChecksum(file) == null) return current;
        return await ProbeQueuedFile(file, current, (candidate, range, cancel) => zap ?
            OpenZapupload(candidate, range, cancel, allowBrowser: false) :
            zerofs ? OpenZerofs(candidate, range, cancel, allowBrowser: false) : OpenZaycevTrack(candidate, range, cancel), token,
            page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedZPublication(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || file.HasSegmentedMedia) return null;
        bool IsPage(Uri address)
        {
            string provider = ZPublicationProvider(address);
            return file.EngineHost switch
            {
                "zmagscom" => provider == Zmags,
                "zoomus" => provider is "zoom.us" or "zoom.com",
                _ => provider is "zincdrive.com" or "zdrive.to"
            };
        }
        var page = IsPage(file.Url) ? file.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverZPublication(page, destination, token);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
        candidate.RelativeFolder = file.RelativeFolder;
        if (page == file.Url && file.Size is not > 0 && ReadQueuedChecksum(file) == null) return candidate;
        return await ProbeQueuedFile(file, candidate, (item, range, cancel) => OpenZPublication(item, range, cancel, allowBrowser: false),
            token, page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedZCollection(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || !IsPublishedFileDelivery(file.Url)) return null;
        if (file.EngineHost == "zpastenet")
        {
            var paste = await DiscoverZpaste(source, destination, token);
            return await MatchQueuedSCollection(file, source, paste, probeDirect: false, token);
        }
        var page = IsZopharAsset(file.Url) && ZopharFile.IsMatch(file.Url.AbsolutePath) ? file.Url : source;
        var catalog = await DiscoverZophar(page, destination, true, token);
        if (page == file.Url && catalog?.SingleOrDefault()?.Files.SingleOrDefault() is { } candidate &&
            string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase))
        {
            candidate.RelativeFolder = file.RelativeFolder;
            return RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file));
        }
        return await MatchQueuedSCollection(file, source, catalog, probeDirect: true, token);
    }
}
