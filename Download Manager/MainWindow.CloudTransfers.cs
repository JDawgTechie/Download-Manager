using System.IO;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace DownloadManager;

public partial class MainWindow
{
    private async void CheckCloudTransfers()
    {
        if (checkingCloudTransfers || lifetime.IsCancellationRequested || DateTimeOffset.UtcNow < nextCloudCheck)
            return;
        var pending = packages.SelectMany(package => package.Files
            .Where(file => file.HasPendingCloudTransfer && !file.Busy).Select(file => (Package: package, File: file))).ToArray();
        nextCloudCheck = DateTimeOffset.UtcNow.AddSeconds(20);
        if (pending.Length == 0) return;

        checkingCloudTransfers = true;
        try
        {
            foreach (var group in pending.GroupBy(item =>
                (Provider: item.File.SelectedCloudProvider, Account: item.File.SelectedCloudAccount?.ToUpperInvariant())))
            {
                var account = CloudAccountFor(group.Key.Provider, group.Key.Account);
                if (account == null)
                {
                    foreach (var item in group)
                        SetCloudTransferError(item.Package, item.File, "Enable the saved cloud account to check this transfer.");
                    continue;
                }
                CloudTransferResult[] results;
                try
                {
                    string[] ids = group.Select(item => PendingCloudId(item.File)).ToArray();
                    results = account.Provider switch
                    {
                        Discovery.AllDebrid => await discovery.PollAllDebridTransfers(group.Select(item => item.File).ToArray(), account, lifetime.Token),
                        Discovery.RealDebrid => await discovery.PollRealDebridTransfers(ids, account, lifetime.Token),
                        "torbox.app" => await discovery.PollTorBoxTransfers(ids, account, lifetime.Token),
                        _ => await discovery.PollPremiumizeTransfers(ids, account, lifetime.Token)
                    };
                }
                catch (Exception) when (lifetime.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException or InvalidDataException or
                    ArgumentException or InvalidOperationException or CryptographicException or FormatException)
                {
                    foreach (var item in group)
                        SetCloudTransferError(item.Package, item.File, "Could not check this transfer. Download Manager will try again.");
                    continue;
                }
                if (lifetime.IsCancellationRequested) return;
                var completed = results.ToDictionary(result => result.Id, StringComparer.Ordinal);
                foreach (var item in group)
                {
                    if (removingDownloads.Contains(item.File) || !packages.Contains(item.Package) || !item.Package.Files.Contains(item.File)) continue;
                    if (!completed.TryGetValue(PendingCloudId(item.File), out var result))
                    {
                        SetCloudTransferError(item.Package, item.File, null);
                        continue;
                    }
                    if (result.Files == null)
                    {
                        SetCloudTransferError(item.Package, item.File, result.Error);
                        continue;
                    }
                    try { FinishCloudTransfer(item.Package, item.File, result.Files); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
                    {
                        SetCloudTransferError(item.Package, item.File, "Unable to save the files in the local download queue.");
                    }
                }
            }
        }
        finally { checkingCloudTransfers = false; }
    }

    private static string PendingCloudId(DownloadFile file)
    {
        if (file.AllDebridFile?.Pending == true) return file.ResumeId;
        if (file.RealDebridPendingTorrentId != null) return file.RealDebridPendingTorrentId;
        if (file.PremiumizeTransferId != null) return file.PremiumizeTransferId;
        if (file.TorBoxPending is { } pending)
            return pending.Kind + ":" + pending.Id.ToString(CultureInfo.InvariantCulture);
        return "webdl:" + file.TorBoxWebTransferId?.ToString(CultureInfo.InvariantCulture);
    }

    private void FinishCloudTransfer(Package package, DownloadFile pending, IReadOnlyList<DownloadFile> resolved,
        Func<DownloadFile, string> identifyFile = null)
    {
        using var locked = ResumeQueue.Lock(pending);
        if (pending.AllDebridFile?.DelayedId != null)
        {
            var file = resolved.Single();
            var previous = (pending.Name, pending.Category, pending.AllDebridFile, pending.Size, pending.State, pending.Error);
            if (pending.Name == pending.AllDebridFile.OriginalName)
                (pending.Name, pending.Category) = (file.Name, file.Category);
            (pending.AllDebridFile, pending.Size, pending.State, pending.Error) =
                (file.AllDebridFile, file.Size, TransferState.Ready, null);
            try { ResumeQueue.Save(package, pending, pending.ResumeFolder ?? package.DestinationFor(pending)); }
            catch
            {
                (pending.Name, pending.Category, pending.AllDebridFile, pending.Size, pending.State, pending.Error) = previous;
                throw;
            }
            if (!settings.IncludesFileType(pending.Category)) excluded[package].Add(pending.Category);
            RefreshPackageRows(package, DownloadGrid.SelectedItems.OfType<DownloadRow>().Any(row => row.Package == package));
            return;
        }

        var added = new List<DownloadFile>();
        using var hash = SHA256.Create();
        foreach (var file in resolved)
        {
            string fileId = identifyFile?.Invoke(file) ?? file.PremiumizeFileId ?? file.TorBoxFile?.FileId.ToString(CultureInfo.InvariantCulture) ??
                file.Url.AbsoluteUri;
            file.ResumeId = Discovery.Hex(hash.ComputeHash(Encoding.UTF8.GetBytes(pending.ResumeId + "/" + fileId)))
                .Substring(0, 32);
            if (package.Files.Any(existing => existing.ResumeId == file.ResumeId)) continue;
            if (!string.IsNullOrEmpty(pending.DestinationOverride))
                file.DestinationOverride = Path.Combine(pending.DestinationOverride, file.RelativeFolder ?? "");
            file.ResumeFolder = package.DestinationFor(file);
            ResumeQueue.Save(package, file, file.ResumeFolder);
            added.Add(file);
        }
        ResumeQueue.Forget(pending);
        package.Files.Remove(pending);
        package.Files.AddRange(added);
        excluded[package].UnionWith(added.Select(file => file.Category).Where(category => !settings.IncludesFileType(category)));
        bool selected = DownloadGrid.SelectedItems.OfType<DownloadRow>().Any(row => row.Package == package);
        RefreshPackageRows(package, selected);
    }

    private void SetCloudTransferError(Package package, DownloadFile file, string error)
    {
        if (!packages.Contains(package) || !package.Files.Contains(file) || file.Error == error) return;
        file.Error = error;
        file.State = error == null ? TransferState.Ready : TransferState.Failed;
        foreach (var row in rows.Where(row => row.Package == package && (row.IsPackage || row.File == file)))
            row.Refresh();
    }
}
