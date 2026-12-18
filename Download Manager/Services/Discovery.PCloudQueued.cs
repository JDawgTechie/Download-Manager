namespace DownloadManager;

internal sealed partial class Discovery
{
    private async Task<DownloadFile> ResolveQueuedPCloud(DownloadFile file, string destination, Uri source, CancellationToken token)
    {
        if (file.RequiresAccount) return null;
        var properties = ReadQueuedProperties(file);
        var storedShare = file.PCloudShare;
        string code = storedShare?.Code ?? Get(properties, "plain_code");
        if (!IsPCloudCode(code) && TryPCloudShare(file.Url, out var savedUrl, out _)) code = savedUrl.Code;
        if (!IsPCloudCode(code)) return null;

        if (Uri.TryCreate(Get(properties, "mainlink"), UriKind.Absolute, out var original) &&
            TryPCloudShare(original, out var originalShare, out _) && originalShare.Code == code)
            source = original;
        if (!TryPCloudShare(source, out _, out _) &&
            TryPCloudShare(file.Url, out var fileShare, out _) && fileShare.Code == code)
            source = file.Url;
        if (source == null || !TryPCloudShare(source, out var share, out _) || share.Code != code)
            return null;

        bool archive = storedShare?.FolderArchive ??
            (properties.TryGetValue("complete_folder", out var archiveProperty) && archiveProperty is true);
        long? id = storedShare?.FileId ?? Number(properties, "plain_fileid");
        if (archive && id.HasValue) return null;

        var package = await DiscoverPCloudShare(source, destination, token, id, archive, storedShare?.ProtectedPassword,
            allowPrompt: false);
        long? expected = Number(properties, "plain_size") ?? (file.HasEstimatedSize ? null : file.Size);
        var matches = package?.Files.Where(candidate => string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) &&
            (archive || expected.HasValue && candidate.Size == expected)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var selected = matches[0];
        selected.RelativeFolder = file.RelativeFolder ?? selected.RelativeFolder;
        if (archive)
        {
            selected.Checksum = ReadQueuedChecksum(file);
            return selected;
        }
        return RestoreIdentifiedQueuedFile(file, selected, ReadQueuedChecksum(file));
    }
}
