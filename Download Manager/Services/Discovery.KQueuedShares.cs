namespace DownloadManager;

internal sealed partial class Discovery
{
    private async Task<DownloadFile> ResolveQueuedKShare(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.RequiresAccount && account == null || saved.FileAccount?.Matches(account) == false ||
            saved.Size is not > 0 || saved.HasEstimatedSize) return null;

        Uri SelectPage(Func<Uri, bool> matches) => matches(saved.Url) ? saved.Url : matches(source) ? source : null;
        Package package;
        switch (saved.EngineHost)
        {
            case Kshared:
                if (account != null && account.Provider != Kshared) return null;
                var shared = SelectPage(address => KsharedId(address, "file").Length > 0);
                if (shared == null) return null;
                package = await DiscoverKshared(shared, destination, account, false, token);
                break;
            case Kraken:
            case "krakenfilescom":
                if (account != null && account.Provider != Kraken) return null;
                var kraken = SelectPage(address => KrakenId(address).Length > 0);
                if (kraken == null) return null;
                package = await DiscoverKraken(kraken, destination, account, false, token);
                break;
            case "koofrnet":
            case "koofrnetfolder":
            case "koofr.net":
                if (account != null) return null;
                var entry = SelectPage(IsKoofrFile);
                var share = entry ?? SelectPage(IsKoofrHost);
                if (share == null) return null;
                if (entry == null && KoofrId(share).Length > 0 && ReadQueuedChecksum(saved) == null) return null;
                package = await DiscoverKoofr(share, destination, false, token, allowPrompt: false);
                break;
            default:
                if (account != null && KeepShareAccountHost(account.Provider) != KeepShare) return null;
                var file = SelectPage(address => KeepShareSite(address) == KeepShare && KeepShareFile.IsMatch(address.AbsolutePath));
                if (file == null) return null;
                package = await DiscoverKeepShare(file, destination, account, false, token);
                break;
        }
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase) ||
            current.RequiresAccount && account == null) return null;
        current.RequiresAccount |= saved.RequiresAccount;
        current.FileAccount = account == null ? null : new DownloadAccount(account.Provider, account.Name);
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }
}
