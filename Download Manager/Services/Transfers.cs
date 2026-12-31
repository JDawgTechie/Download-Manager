using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace DownloadManager;

internal sealed partial class Transfers
{
    private int connectionCount;
    private long payloadBytesReceived;
    private const int ReadTimeoutSeconds = 45;
    private readonly Discovery discovery;
    private readonly Func<Package, DownloadFile, SavedAccount> accountFor;
    private readonly Func<SavedAccount[]> newsAccounts;
    private readonly Func<IEnumerable<DownloadFile>> filesInDownloadOrder;
    private readonly Func<string, ConnectionLimits> connectionLimitsFor;
    private readonly Dictionary<DownloadFile, Work> pending = new();
    private readonly Dictionary<DownloadFile, Work> active = new();

    internal Transfers(Discovery discovery, Func<Package, DownloadFile, SavedAccount> accountFor,
        Func<IEnumerable<DownloadFile>> filesInDownloadOrder, Func<string, ConnectionLimits> connectionLimitsFor,
        Func<SavedAccount[]> newsAccounts = null)
    {
        (this.discovery, this.accountFor, this.filesInDownloadOrder) = (discovery, accountFor, filesInDownloadOrder);
        this.connectionLimitsFor = connectionLimitsFor;
        this.newsAccounts = newsAccounts;
    }

    public void ConnectionLimitsChanged() => FillSlots();

    public int ActiveCount => active.Count;
    public int ConnectionCount => Volatile.Read(ref connectionCount);
    public long PayloadBytesReceived => Interlocked.Read(ref payloadBytesReceived);
    public event Action<Package, DownloadFile> FileChanged;
    public event Action<string, IReadOnlyList<ConnectionLimits>> SiteDownloadCompleted;

    public void RecordWaiting()
    {
        foreach (var work in active.Values)
            if (work.File.State == TransferState.Downloading) work.RecordWaiting();
    }

    public void Start(IEnumerable<(Package Package, DownloadFile File)> selection)
    {
        foreach (var (package, file) in selection)
        {
            if (file.Busy || file.State == TransferState.Complete) continue;
            string folder = package.DestinationFor(file);
            file.State = TransferState.Queued;
            file.Error = null;
            file.Speed = 0;
            var work = new Work(package, file, folder);
            work.Record("Queued.");
            pending.Add(file, work);
            package.Started = true;
        }
        FillSlots();
    }

    public void Stop(IEnumerable<DownloadFile> files)
    {
        foreach (var file in files)
        {
            if (pending.TryGetValue(file, out Work queued))
            {
                pending.Remove(file);
                file.State = TransferState.Stopped;
                queued.Record("Removed from the download queue.");
            }
            if (!active.TryGetValue(file, out Work item)) continue;
            file.State = TransferState.Stopping;
            item.Record("Stopping download.");
            item.Cancellation.Cancel();
        }
    }

    public Task StopAndWait(IReadOnlyCollection<DownloadFile> files)
    {
        var running = files.Where(active.ContainsKey).Select(file => active[file].Completion).ToArray();
        Stop(files);
        return Task.WhenAll(running);
    }

    private void FillSlots()
    {
        while (pending.Count > 0)
        {
            var (work, limits) = NextQueuedDownload();
            if (work == null) return;
            pending.Remove(work.File);
            work.SiteActivity = work.Site == null ? new() :
                active.Values.FirstOrDefault(item => item.Site == work.Site)?.SiteActivity ?? new();
            active.Add(work.File, work);
            work.File.State = TransferState.Downloading;
            work.Completion = Run(work, limits);
        }
    }

    private (Work Work, ConnectionLimits Limits) NextQueuedDownload()
    {
        var activeBySite = active.Values.ToLookup(work => work.Site, StringComparer.Ordinal);
        foreach (var file in filesInDownloadOrder())
        {
            if (!pending.TryGetValue(file, out var work)) continue;
            var siteLimits = connectionLimitsFor(work.Site);
            if (activeBySite[work.Site].Count() < siteLimits.SimultaneousDownloads)
                return (work, siteLimits);
        }
        return default;
    }

    private async Task Run(Work work, ConnectionLimits limits)
    {
        DownloadFile file = work.File;
        SavedAccount account = accountFor(work.Package, file);
        work.NewsAccounts = newsAccounts?.Invoke();
        work.Cancellation = new CancellationTokenSource();
        var token = work.Cancellation.Token;
        work.Begin();
        var progress = new Progress<(long Received, long? Size, double Speed, bool Verifying)>(value =>
        {
            if (file.State != TransferState.Downloading) return;
            file.Received = value.Received;
            file.Size = value.Size;
            file.Speed = value.Speed;
            work.RecordProgress(value.Received, value.Size);
            if (value.Verifying)
            {
                file.State = TransferState.Verifying;
                work.Record("Checking the received file.");
            }
        });
        var accountStatus = new Progress<AccountTransferStatus>(status =>
        {
            if (active.TryGetValue(file, out Work current) && current == work && work.Package.Account == account)
                work.Package.SetAccountStatus(status.State, status.Error);
        });

        try
        {
            var result = await Task.Run(() => DownloadWithRetry(work, account, limits.ChunksPerDownload, progress, accountStatus, token));
            file.CompletedPath = result.Path;
            file.Size = result.Size;
            file.Received = result.Size;
            file.State = TransferState.Complete;
            work.Record($"Saved {Display.Bytes(result.Size)}.");
            if (work.Site != null)
                SiteDownloadCompleted?.Invoke(work.Site, work.ObservedConnections);
        }
        catch (AllDebridPreparationPendingException) when (!token.IsCancellationRequested)
        {
            file.State = TransferState.Ready;
            work.Record("AllDebrid is preparing the link. Download Manager will check again.");
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            file.State = TransferState.Stopped;
            file.Received = SavedBytes(file);
            work.Record("Download stopped.");
        }
        catch (Exception ex)
        {
            file.State = TransferState.Failed;
            file.Error = string.IsNullOrEmpty(file.Url.UserInfo) ? ex.Message : ex.Message.Replace(file.Url.UserInfo + "@", "");
            file.Received = SavedBytes(file);
            if (ex is DownloadReadException or TimeoutException or PostimagesUnavailableException)
                work.Record(file.Error);
            else
                work.Record($"Download failed ({ex.GetType().Name}). See the file error for details.");
        }
        finally
        {
            file.Speed = 0;
            active.Remove(file);
            work.Cancellation.Dispose();
            FileChanged?.Invoke(work.Package, file);
            FillSlots();
        }
    }

    private async Task<(string Path, long Size)> DownloadWithRetry(Work work, SavedAccount account, int chunks,
        IProgress<(long, long?, double, bool)> progress, IProgress<AccountTransferStatus> accountStatus, CancellationToken token)
    {
        work.File.ResumeId ??= Guid.NewGuid().ToString("N");
        work.File.ResumeFolder ??= work.Folder;
        using var jobLock = ResumeQueue.Lock(work.File);
        ResumeQueue.Save(work.Package, work.File, work.Folder);
        if (await ReadCompletedEngineFile(work.File, token) is { } completed)
        {
            token.ThrowIfCancellationRequested();
            work.Record("Recovering a completed download from its staging folder.");
            return PublishRecoveredFile(work, completed.Path, completed.Size, completed.Name);
        }
        if (work.File.AlphaTvPending)
        {
            var playlist = await discovery.PrepareListedAlphaEpisode(work.File, work.Folder, token);
            var original = work.File.Hls;
            work.File.Hls = playlist;
            work.File.AlphaTvPending = false;
            try { ResumeQueue.Save(work.Package, work.File, work.Folder); }
            catch
            {
                work.File.Hls = original;
                work.File.AlphaTvPending = true;
                throw;
            }
        }
        if (work.File.EngineLink == null && (work.File.DoodListed ||
            Discovery.IsDoodFolder(work.Source) && work.File.Hls == null && work.File.ProtectedDoodDelivery == null))
        {
            var file = work.File;
            if (await discovery.PrepareListedDoodFile(file, account, token) is { } current &&
                (current.Hls != null || current.ProtectedDoodDelivery != null))
            {
                var original = (file.DoodListed, file.Hls, file.DoodReferrer, file.ProtectedDoodDelivery, file.Size);
                (file.DoodListed, file.Hls, file.DoodReferrer, file.ProtectedDoodDelivery, file.Size) =
                    (false, current.Hls, current.DoodReferrer, current.ProtectedDoodDelivery, current.Size ?? file.Size);
                try { ResumeQueue.Save(work.Package, file, work.Folder); }
                catch
                {
                    (file.DoodListed, file.Hls, file.DoodReferrer, file.ProtectedDoodDelivery, file.Size) = original;
                    throw;
                }
            }
        }
        if (await discovery.ResolveQueuedCloudFile(work.File, work.Folder, account, token, work.Source) is { } replacement)
        {
            DownloadFile prepared = null;
            var migration = await PrepareNativeCheckpoint(work.File, replacement, token, async (size, cancellation) =>
                {
                    var (digest, delivery) = await ReadNativeRepresentationDigest(replacement, account, size, cancellation);
                    prepared = delivery;
                    return digest;
                });
            if (replacement.Hds != null && File.Exists(LegacyHdsPartialPath(work.File)) &&
                (migration == false || migration == null && Discovery.IsRestartableLegacyHds(work.File, replacement) &&
                    ReadSegmentCheckpoint(ResumeQueue.PartialPath(work.File)) != null))
            {
                try
                {
                    var sequence = await discovery.ResolveHdsSequence(replacement, token);
                    if (await TryImportLegacyHdsCheckpoint(work.File, sequence, Discovery.ReadLegacyHdsOffset(work.File), token))
                    {
                        migration = true;
                        work.PreparedHds = sequence;
                    }
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is IOException or InvalidDataException or HttpRequestException or TimeoutException or UnauthorizedAccessException) { }
            }
            if (migration is bool imported)
            {
                if (!imported && Directory.Exists(ResumeQueue.EnginePath(work.File)) &&
                    (replacement.Hls != null || replacement.Hds != null || replacement.Usenet != null ||
                        Discovery.IsRestartableLegacySingleStream(work.File, replacement)))
                    work.Record("Starting the selected download again. The older partial files are kept.");
                UpdateQueuedFile(work, replacement, imported);
                if (prepared != null)
                {
                    prepared.Checksum = replacement.Checksum;
                    work.PreparedDelivery = prepared;
                }
                work.Record("Using the built-in downloader for this file.");
            }
            else if (replacement.Usenet != null)
                throw new IOException("The saved Usenet partial could not be migrated. Open the original NZB to start a separate download.");
        }
        TimeSpan retryDelay;
        bool usedPreparedPremiumizeLink = work.File.PremiumizeExternalFile && work.File.PremiumizePreparedDownload != null;
        try
        {
            return await Download(work, account, chunks, progress, accountStatus, token);
        }
        catch (DownloadReadException ex) when (!token.IsCancellationRequested && work.File.HttpPolicy?.UsePost != true &&
            work.File.Url.Scheme is ("https" or "ftp"))
        {
            work.Record(ex.Message);
            retryDelay = TimeSpan.FromSeconds(2);
        }
        catch (PostimagesUnavailableException ex) when (!token.IsCancellationRequested && ex.RetryDelay <= TimeSpan.FromSeconds(30))
        {
            retryDelay = ex.RetryDelay > TimeSpan.Zero ? ex.RetryDelay : TimeSpan.Zero;
            chunks = 1;
        }
        catch (PremiumizeDownloadExpiredException ex) when (usedPreparedPremiumizeLink && !token.IsCancellationRequested)
        {
            work.Record(ex.Message + " Requesting a fresh link.");
            work.File.PremiumizePreparedDownload = null;
            ResumeQueue.Save(work.Package, work.File, work.Folder);
            return await Download(work, account, chunks, progress, accountStatus, token);
        }
        catch (Discovery.AllDebridLinkExpiredException ex) when (work.File.AllDebridFile != null && !token.IsCancellationRequested)
        {
            work.Record(ex.Message + " Requesting a fresh link.");
            var original = work.File.AllDebridFile;
            work.File.AllDebridFile = await discovery.RefreshAllDebridDownload(work.File, account, token);
            try { ResumeQueue.Save(work.Package, work.File, work.Folder); }
            catch
            {
                work.File.AllDebridFile = original;
                throw;
            }
            if (work.File.HasPendingCloudTransfer) throw new AllDebridPreparationPendingException();
            return await Download(work, account, chunks, progress, accountStatus, token);
        }
        catch (Discovery.RealDebridLinkExpiredException ex) when (work.File.RealDebrid != null && !token.IsCancellationRequested)
        {
            work.Record(ex.Message + " Requesting a fresh link.");
            var original = work.File.RealDebrid;
            work.File.RealDebrid = await discovery.RefreshRealDebridDownload(work.File, account, token);
            try { ResumeQueue.Save(work.Package, work.File, work.Folder); }
            catch
            {
                work.File.RealDebrid = original;
                throw;
            }
            return await Download(work, account, chunks, progress, accountStatus, token);
        }

        work.Record($"Retrying in {retryDelay.TotalSeconds:0.#} seconds.");
        progress.Report((SavedBytes(work.File), work.File.Size, 0, false));
        await Task.Delay(retryDelay, token);
        return await Download(work, account, chunks, progress, accountStatus, token);
    }

    private static void UpdateQueuedFile(Work work, DownloadFile replacement, bool imported)
    {
        var file = work.File;
        Uri originalSource = work.Source;
        var originalUsenet = file.Usenet;
        var originalProviderFiles = (file.BandcampTrack, file.BentBoxFile, file.BestDebridFile, file.BilibiliFile, file.BoxbitAccountName);
        string originalBrightcoveRendition = file.BrightcoveRendition;
        string originalByseQuality = file.ByseQuality;
        var originalMemberVideoAccount = file.MemberVideoAccount;
        var originalFileAccount = file.FileAccount;
        var originalCopyCaseFile = file.CopyCaseFile;
        var originalMedia = (file.CtDavAccountName, file.CyberdropReferrer, file.CzechMedia);
        var originalDailyFiles = (file.DailyLeechFile, file.DailyMotionFile, file.DanbooruFile);
        var originalDataFiles = (file.DataHuAccountName, file.DatoidFile);
        var originalDocumentFiles = (file.DociFileId, file.ProtectedDocumentDelivery);
        var originalDoodFiles = (file.DoodReferrer, file.ProtectedDoodDelivery);
        var originalDMedia = (file.DMediaSource, file.DMediaAccountName);
        var originalDropMb = (file.DropMbShare, file.ProtectedDropMbPassword);
        var originalEFiles = (file.EdiskShare, file.EdiskAccountName, file.EasyuploadShare, file.EhImage, file.EhAccountName);
        var originalEAttachments = (file.EspafilesReferrer, file.ExtMatrixId, file.ExtMatrixAccountName);
        var originalFacebook = (file.FacebookPage, file.FacebookQuality, file.FacebookAccountName);
        var originalFMember = (file.FMemberPage, file.FMemberProvider, file.FMemberAccountName);
        var originalFast2Share = (file.Fast2ShareFileId, file.Fast2ShareAccountName);
        var originalFastRegional = (file.FastRegionalProvider, file.FastRegionalAccountName, file.FastRegionalDelivery);
        var originalFex = file.FexFile;
        var originalFireFile = file.FireFile;
        var originalHds = file.Hds;
        var originalEvilAngel = (file.EvilAngelAsset, file.EvilAngelAccountName, file.EvilAngelAccountProvider);
        var originalEPageFiles = (file.EmloadShare, file.EmloadAccountName, file.EmuDownloadPage, file.EmuAccountName,
            file.EPornerPage, file.EPornerAccountName, file.EpubBookPage, file.EpubBookAccountName,
            file.EromeReferrer, file.EroProfilePage, file.EroProfileAccountName);
        bool originalAbcMedia = file.AbcMedia;
        var originalAnimeOutPublic = file.AnimeOutPublicFile;
        var originalAlfafileBrowser = (file.AlfafileBrowserName, file.AlfafileBrowserDelivery);
        string originalAxfcPassword = file.ProtectedAxfcPassword;
        var originalLinkedAccounts = (file.CboxeraAccountName, file.WebDlAccountName);
        var originalBaixarAccount = (file.BaixarAccountName, file.BaixarAccountProvider);
        string originalMegaCrypterInfo = file.ProtectedMegaCrypterInfo;
        string originalArchivePassword = file.ProtectedArchivePassword;
        var originalOrangeAccess = (file.OrangeAccessPage, file.ProtectedOrangePassword, file.OrangeAccess);
        var originalPremiumizeAccess = (file.PremiumizeAccountName, file.PremiumizeExternalPath);
        string originalBrowserRelayName = file.BrowserRelayFileName;
        string archivePassword = Discovery.ReadNimaArchivePassword(file, work.Source);
        var original = (file.Url, file.Size, file.HasEstimatedSize, file.Checksum, file.EngineLink,
            file.ImportedEngineCheckpoint, file.PremiumizeFileId, file.PremiumizeExternalFile, file.TorBoxFile,
            file.GoFileFolder, file.GoFileAccountName, file.GoFileAccess, file.PCloudShare, file.ModDbStart, file.RapidGatorFile, file.NexusMod, file.HttpPolicy, file.SavedHttpHeaders, file.ProtectedHttpHeaders, file.MediaFirePage, file.MediaFireAccountName, file.PixeldrainAccountName, file.YandexDiskShare, file.MegaPublicFile, file.MegaFolderEntry, file.FichierApiFile, file.BookPage, file.ArchiveAccountName, file.BoxShareFile, file.CloudShareFile,
            file.ProtectedFichierPassword, file.FtpUseTls, file.PeerTube, file.WaybackCapture, file.AllDebridFile, file.SwissTransferFile, file.RealDebrid, file.RealDebridAccountName,
            file.RequiresAccount, file.WeTransferFile, file.ProtectedWorkuploadPassword, file.IcedriveFile, file.FilemailArchive, file.PutIoFile, file.SmashFile, file.ProtectedDropMeFilesPassword, file.ProtectedSendGbPassword, file.ProtectedSproutPassword, file.ProtectedStackPassword, file.StackRemoteName, file.AbbyWintersFile, file.AbstreamFile, file.ADriveFile, file.PortalFile, file.AdultTimeAccount, file.Hls, file.Dash, file.AlfafileAccountName, file.MetArtAccountName, file.PervCity, file.UltimeAccountName, file.AnimeOutAccountName, file.AnonfileAccountName, file.AnonymousShare, file.AnonzipAccountName, file.ApkadminAccountName, file.AnotepadText, file.FrameReviewFile, file.DeviantArtFile, file.DownloadRuFolderId, file.OdriveEntry, file.OneDriveEntry, file.Pan123Entry,
            file.FFilePage, file.GeneratedLinkProvider, file.GeneratedLinkAccountName, file.GeneratedLinkProtectedDelivery, file.GeneratedLinkProtectedPassword, file.FakirProtectedStage, file.ConvertArdSubtitle);
        (file.Url, file.Size, file.HasEstimatedSize, file.Checksum, file.EngineLink,
            file.ImportedEngineCheckpoint, file.PremiumizeFileId, file.PremiumizeExternalFile, file.TorBoxFile,
            file.GoFileFolder, file.GoFileAccountName, file.GoFileAccess, file.PCloudShare, file.ModDbStart, file.RapidGatorFile, file.NexusMod, file.HttpPolicy, file.SavedHttpHeaders, file.ProtectedHttpHeaders, file.MediaFirePage, file.MediaFireAccountName, file.PixeldrainAccountName, file.YandexDiskShare, file.MegaPublicFile, file.MegaFolderEntry, file.FichierApiFile, file.BookPage, file.ArchiveAccountName, file.BoxShareFile, file.CloudShareFile,
            file.ProtectedFichierPassword, file.FtpUseTls, file.PeerTube, file.WaybackCapture, file.AllDebridFile, file.SwissTransferFile, file.RealDebrid, file.RealDebridAccountName,
            file.RequiresAccount, file.WeTransferFile, file.ProtectedWorkuploadPassword, file.IcedriveFile, file.FilemailArchive, file.PutIoFile, file.SmashFile, file.ProtectedDropMeFilesPassword, file.ProtectedSendGbPassword, file.ProtectedSproutPassword, file.ProtectedStackPassword, file.StackRemoteName, file.AbbyWintersFile, file.AbstreamFile, file.ADriveFile, file.PortalFile, file.AdultTimeAccount, file.Hls, file.Dash, file.AlfafileAccountName, file.MetArtAccountName, file.PervCity, file.UltimeAccountName, file.AnimeOutAccountName, file.AnonfileAccountName, file.AnonymousShare, file.AnonzipAccountName, file.ApkadminAccountName, file.AnotepadText, file.FrameReviewFile, file.DeviantArtFile, file.DownloadRuFolderId, file.OdriveEntry, file.OneDriveEntry, file.Pan123Entry,
            file.FFilePage, file.GeneratedLinkProvider, file.GeneratedLinkAccountName, file.GeneratedLinkProtectedDelivery, file.GeneratedLinkProtectedPassword, file.FakirProtectedStage, file.ConvertArdSubtitle) =
            (replacement.Url, replacement.Size, replacement.HasEstimatedSize, replacement.Checksum, null,
             imported, replacement.PremiumizeFileId, replacement.PremiumizeExternalFile, replacement.TorBoxFile,
             replacement.GoFileFolder ?? file.GoFileFolder, replacement.GoFileAccountName, replacement.GoFileAccess, replacement.PCloudShare, replacement.ModDbStart, replacement.RapidGatorFile, replacement.NexusMod, replacement.HttpPolicy, replacement.SavedHttpHeaders, replacement.ProtectedHttpHeaders, replacement.MediaFirePage, replacement.MediaFireAccountName, replacement.PixeldrainAccountName, replacement.YandexDiskShare, replacement.MegaPublicFile,
             replacement.MegaFolderEntry, replacement.FichierApiFile, replacement.BookPage, replacement.ArchiveAccountName, replacement.BoxShareFile, replacement.CloudShareFile, replacement.ProtectedFichierPassword,
             replacement.FtpUseTls, replacement.PeerTube, replacement.WaybackCapture, replacement.AllDebridFile, replacement.SwissTransferFile, replacement.RealDebrid, replacement.RealDebridAccountName,
             file.RequiresAccount || replacement.RequiresAccount, replacement.WeTransferFile, replacement.ProtectedWorkuploadPassword,
             replacement.IcedriveFile, replacement.FilemailArchive, replacement.PutIoFile, replacement.SmashFile, replacement.ProtectedDropMeFilesPassword, replacement.ProtectedSendGbPassword, replacement.ProtectedSproutPassword, replacement.ProtectedStackPassword, replacement.StackRemoteName, replacement.AbbyWintersFile, replacement.AbstreamFile, replacement.ADriveFile, replacement.PortalFile, replacement.AdultTimeAccount, replacement.Hls, replacement.Dash, replacement.AlfafileAccountName, replacement.MetArtAccountName, replacement.PervCity, replacement.UltimeAccountName, replacement.AnimeOutAccountName, replacement.AnonfileAccountName, replacement.AnonymousShare, replacement.AnonzipAccountName, replacement.ApkadminAccountName, replacement.AnotepadText, replacement.FrameReviewFile, replacement.DeviantArtFile, replacement.DownloadRuFolderId, replacement.OdriveEntry, replacement.OneDriveEntry, replacement.Pan123Entry,
             replacement.FFilePage, replacement.GeneratedLinkProvider, replacement.GeneratedLinkAccountName,
             replacement.GeneratedLinkProtectedDelivery, replacement.GeneratedLinkProtectedPassword, replacement.FakirProtectedStage, replacement.ConvertArdSubtitle);
        try
        {
            file.Usenet = replacement.Usenet;
            (file.BandcampTrack, file.BentBoxFile, file.BestDebridFile, file.BilibiliFile, file.BoxbitAccountName) =
                (replacement.BandcampTrack, replacement.BentBoxFile, replacement.BestDebridFile, replacement.BilibiliFile, replacement.BoxbitAccountName);
            file.BrightcoveRendition = replacement.BrightcoveRendition;
            file.ByseQuality = replacement.ByseQuality;
            file.MemberVideoAccount = replacement.MemberVideoAccount;
            file.FileAccount = replacement.FileAccount;
            file.CopyCaseFile = replacement.CopyCaseFile;
            (file.CtDavAccountName, file.CyberdropReferrer, file.CzechMedia) =
                (replacement.CtDavAccountName, replacement.CyberdropReferrer, replacement.CzechMedia);
            (file.DailyLeechFile, file.DailyMotionFile, file.DanbooruFile) =
                (replacement.DailyLeechFile, replacement.DailyMotionFile, replacement.DanbooruFile);
            (file.DataHuAccountName, file.DatoidFile) = (replacement.DataHuAccountName, replacement.DatoidFile);
            (file.DociFileId, file.ProtectedDocumentDelivery) = (replacement.DociFileId, replacement.ProtectedDocumentDelivery);
            (file.DoodReferrer, file.ProtectedDoodDelivery) = (replacement.DoodReferrer, replacement.ProtectedDoodDelivery);
            (file.DMediaSource, file.DMediaAccountName) = (replacement.DMediaSource, replacement.DMediaAccountName);
            (file.DropMbShare, file.ProtectedDropMbPassword) = (replacement.DropMbShare, replacement.ProtectedDropMbPassword);
            (file.EdiskShare, file.EdiskAccountName, file.EasyuploadShare, file.EhImage, file.EhAccountName) =
                (replacement.EdiskShare, replacement.EdiskAccountName, replacement.EasyuploadShare, replacement.EhImage, replacement.EhAccountName);
            (file.EspafilesReferrer, file.ExtMatrixId, file.ExtMatrixAccountName) =
                (replacement.EspafilesReferrer, replacement.ExtMatrixId, replacement.ExtMatrixAccountName);
            (file.FacebookPage, file.FacebookQuality, file.FacebookAccountName) =
                (replacement.FacebookPage, replacement.FacebookQuality, replacement.FacebookAccountName);
            (file.FMemberPage, file.FMemberProvider, file.FMemberAccountName) =
                (replacement.FMemberPage, replacement.FMemberProvider, replacement.FMemberAccountName);
            (file.Fast2ShareFileId, file.Fast2ShareAccountName) =
                (replacement.Fast2ShareFileId, replacement.Fast2ShareAccountName);
            (file.FastRegionalProvider, file.FastRegionalAccountName, file.FastRegionalDelivery) =
                (replacement.FastRegionalProvider, replacement.FastRegionalAccountName, replacement.FastRegionalDelivery);
            file.FexFile = replacement.FexFile;
            file.FireFile = replacement.FireFile;
            file.Hds = replacement.Hds;
            (file.EvilAngelAsset, file.EvilAngelAccountName, file.EvilAngelAccountProvider) =
                (replacement.EvilAngelAsset, replacement.EvilAngelAccountName, replacement.EvilAngelAccountProvider);
            (file.EmloadShare, file.EmloadAccountName, file.EmuDownloadPage, file.EmuAccountName,
                file.EPornerPage, file.EPornerAccountName, file.EpubBookPage, file.EpubBookAccountName,
                file.EromeReferrer, file.EroProfilePage, file.EroProfileAccountName) =
                (replacement.EmloadShare, replacement.EmloadAccountName, replacement.EmuDownloadPage, replacement.EmuAccountName,
                 replacement.EPornerPage, replacement.EPornerAccountName, replacement.EpubBookPage, replacement.EpubBookAccountName,
                 replacement.EromeReferrer, replacement.EroProfilePage, replacement.EroProfileAccountName);
            file.AbcMedia = replacement.AbcMedia;
            file.AnimeOutPublicFile = replacement.AnimeOutPublicFile;
            (file.AlfafileBrowserName, file.AlfafileBrowserDelivery) =
                (replacement.AlfafileBrowserName, replacement.AlfafileBrowserDelivery);
            file.ProtectedAxfcPassword = replacement.ProtectedAxfcPassword;
            file.ProtectedMegaCrypterInfo = replacement.ProtectedMegaCrypterInfo;
            file.ProtectedArchivePassword = replacement.ProtectedArchivePassword ?? originalArchivePassword ??
                (archivePassword == null ? null : SavedAccount.ProtectValue(archivePassword));
            (file.OrangeAccessPage, file.ProtectedOrangePassword, file.OrangeAccess) =
                (replacement.OrangeAccessPage, replacement.ProtectedOrangePassword, replacement.OrangeAccess);
            (file.PremiumizeAccountName, file.PremiumizeExternalPath) =
                (replacement.PremiumizeAccountName, replacement.PremiumizeExternalPath);
            file.BrowserRelayFileName = replacement.BrowserRelayFileName;
            (file.CboxeraAccountName, file.WebDlAccountName) = (replacement.CboxeraAccountName, replacement.WebDlAccountName);
            (file.BaixarAccountName, file.BaixarAccountProvider) = (replacement.BaixarAccountName, replacement.BaixarAccountProvider);
            if (replacement.PutIoFile != null) work.Source = Discovery.PutIoQueueSource(originalSource);
            if (replacement.FireFile != null) work.Source = replacement.Url;
            ResumeQueue.Save(work.Package, file, work.Folder);
        }
        catch
        {
            (file.Url, file.Size, file.HasEstimatedSize, file.Checksum, file.EngineLink,
                file.ImportedEngineCheckpoint, file.PremiumizeFileId, file.PremiumizeExternalFile, file.TorBoxFile,
                file.GoFileFolder, file.GoFileAccountName, file.GoFileAccess, file.PCloudShare, file.ModDbStart, file.RapidGatorFile, file.NexusMod, file.HttpPolicy, file.SavedHttpHeaders, file.ProtectedHttpHeaders, file.MediaFirePage, file.MediaFireAccountName, file.PixeldrainAccountName, file.YandexDiskShare, file.MegaPublicFile, file.MegaFolderEntry, file.FichierApiFile, file.BookPage, file.ArchiveAccountName, file.BoxShareFile, file.CloudShareFile,
                file.ProtectedFichierPassword, file.FtpUseTls, file.PeerTube, file.WaybackCapture, file.AllDebridFile, file.SwissTransferFile, file.RealDebrid, file.RealDebridAccountName,
                file.RequiresAccount, file.WeTransferFile, file.ProtectedWorkuploadPassword, file.IcedriveFile, file.FilemailArchive, file.PutIoFile, file.SmashFile, file.ProtectedDropMeFilesPassword, file.ProtectedSendGbPassword, file.ProtectedSproutPassword, file.ProtectedStackPassword, file.StackRemoteName, file.AbbyWintersFile, file.AbstreamFile, file.ADriveFile, file.PortalFile, file.AdultTimeAccount, file.Hls, file.Dash, file.AlfafileAccountName, file.MetArtAccountName, file.PervCity, file.UltimeAccountName, file.AnimeOutAccountName, file.AnonfileAccountName, file.AnonymousShare, file.AnonzipAccountName, file.ApkadminAccountName, file.AnotepadText, file.FrameReviewFile, file.DeviantArtFile, file.DownloadRuFolderId, file.OdriveEntry, file.OneDriveEntry, file.Pan123Entry,
            file.FFilePage, file.GeneratedLinkProvider, file.GeneratedLinkAccountName, file.GeneratedLinkProtectedDelivery, file.GeneratedLinkProtectedPassword, file.FakirProtectedStage, file.ConvertArdSubtitle) = original;
            work.Source = originalSource;
            file.Usenet = originalUsenet;
            file.ProtectedMegaCrypterInfo = originalMegaCrypterInfo;
            file.ProtectedArchivePassword = originalArchivePassword;
            (file.OrangeAccessPage, file.ProtectedOrangePassword, file.OrangeAccess) = originalOrangeAccess;
            (file.PremiumizeAccountName, file.PremiumizeExternalPath) = originalPremiumizeAccess;
            file.BrowserRelayFileName = originalBrowserRelayName;
            (file.BandcampTrack, file.BentBoxFile, file.BestDebridFile, file.BilibiliFile, file.BoxbitAccountName) = originalProviderFiles;
            file.BrightcoveRendition = originalBrightcoveRendition;
            file.ByseQuality = originalByseQuality;
            file.MemberVideoAccount = originalMemberVideoAccount;
            file.FileAccount = originalFileAccount;
            file.CopyCaseFile = originalCopyCaseFile;
            (file.CtDavAccountName, file.CyberdropReferrer, file.CzechMedia) = originalMedia;
            (file.DailyLeechFile, file.DailyMotionFile, file.DanbooruFile) = originalDailyFiles;
            (file.DataHuAccountName, file.DatoidFile) = originalDataFiles;
            (file.DociFileId, file.ProtectedDocumentDelivery) = originalDocumentFiles;
            (file.DoodReferrer, file.ProtectedDoodDelivery) = originalDoodFiles;
            (file.DMediaSource, file.DMediaAccountName) = originalDMedia;
            (file.DropMbShare, file.ProtectedDropMbPassword) = originalDropMb;
            (file.EdiskShare, file.EdiskAccountName, file.EasyuploadShare, file.EhImage, file.EhAccountName) = originalEFiles;
            (file.EspafilesReferrer, file.ExtMatrixId, file.ExtMatrixAccountName) = originalEAttachments;
            (file.FacebookPage, file.FacebookQuality, file.FacebookAccountName) = originalFacebook;
            (file.FMemberPage, file.FMemberProvider, file.FMemberAccountName) = originalFMember;
            (file.Fast2ShareFileId, file.Fast2ShareAccountName) = originalFast2Share;
            (file.FastRegionalProvider, file.FastRegionalAccountName, file.FastRegionalDelivery) = originalFastRegional;
            file.FexFile = originalFex;
            file.FireFile = originalFireFile;
            file.Hds = originalHds;
            (file.EvilAngelAsset, file.EvilAngelAccountName, file.EvilAngelAccountProvider) = originalEvilAngel;
            (file.EmloadShare, file.EmloadAccountName, file.EmuDownloadPage, file.EmuAccountName,
                file.EPornerPage, file.EPornerAccountName, file.EpubBookPage, file.EpubBookAccountName,
                file.EromeReferrer, file.EroProfilePage, file.EroProfileAccountName) = originalEPageFiles;
            file.AbcMedia = originalAbcMedia;
            file.AnimeOutPublicFile = originalAnimeOutPublic;
            (file.AlfafileBrowserName, file.AlfafileBrowserDelivery) = originalAlfafileBrowser;
            file.ProtectedAxfcPassword = originalAxfcPassword;
            (file.CboxeraAccountName, file.WebDlAccountName) = originalLinkedAccounts;
            (file.BaixarAccountName, file.BaixarAccountProvider) = originalBaixarAccount;
            throw;
        }
    }

    private async Task<(string Path, long Size)> Download(Work work, SavedAccount account, int chunks,
        IProgress<(long, long?, double, bool)> progress, IProgress<AccountTransferStatus> accountStatus, CancellationToken token)
    {
        work.ObservedConnections.Clear();
        var file = work.File;
        var preparedDelivery = work.PreparedDelivery;
        work.PreparedDelivery = null;
        if ((Discovery.RetiredDownloadMessage(work.Source) ?? Discovery.RetiredDownloadMessage(file.Url)) is { } retired)
            throw new InvalidDataException(retired);
        if (file.EngineHost == "amazon.com" && Discovery.IsRetiredAmazonDrive(file.Url))
            throw new InvalidDataException(Discovery.AmazonDriveEnded);
        if (file.EngineLink != null && (Discovery.IsRetiredGfycat(work.Source) || Discovery.IsRetiredGfycat(file.Url)))
            throw new InvalidDataException("Gfycat discontinued hosting these clips.");
        if (file.EngineLink != null && (Discovery.IsRetiredBato(work.Source) || Discovery.IsRetiredBato(file.Url)))
            throw new InvalidDataException(Discovery.BatoEnded);
        if (file.EngineLink != null && file.EngineHost == Discovery.Astraweb)
            throw new IOException("Recovery requires an enabled Astraweb account and either saved article IDs or a unique file match in the original NZB.");
        if (file.EngineLink != null && file.EngineHost == "filesystem")
            throw new IOException("This saved local-file entry contains file information only and cannot be downloaded.");
        if (file.EngineLink != null)
            throw new IOException("The saved download could not be matched to a file supported by the built-in downloader.");
        string partial = ResumeQueue.PartialPath(file);
        string publishing = partial;
        bool transportStream = false;

        bool saving = true;
        bool transferring = false;
        var dailyLeech = file.DailyLeechFile;
        if (dailyLeech != null)
            dailyLeech.Persist = () => ResumeQueue.Save(work.Package, work.File, work.Folder);
        try
        {
            Directory.CreateDirectory(work.Folder);
            Directory.CreateDirectory(file.ResumeFolder);
            saving = false;
            MediaSequence peerTubeStream = null;
            if (file.PeerTube != null)
            {
                work.Record("Requesting the selected PeerTube download.");
                var resolved = await discovery.ResolvePeerTubeDownload(file, token);
                if (file.PeerTube != resolved.File.PeerTube)
                {
                    file.PeerTube = resolved.File.PeerTube;
                    file.Size = resolved.File.Size;
                    ResumeQueue.Save(work.Package, file, work.Folder);
                }
                file = resolved.File;
                peerTubeStream = resolved.Stream;
            }
            long bytes;
            if (file.Usenet != null)
            {
                transferring = true;
                bytes = await DownloadUsenet(file, partial, account, work.NewsAccounts, progress, accountStatus, work.Record, token, work);
                if (CanVerifyChecksum(file.Checksum))
                    await VerifySavedFile(partial, bytes, file.Checksum, token);
            }
            else if (file.MetalinkMirrors != null)
            {
                transferring = true;
                bytes = await DownloadMetalink(file, partial, chunks, progress, accountStatus, work.Record, token, work);
            }
            else if (file.Hds != null)
            {
                var sequence = work.PreparedHds ?? await discovery.ResolveHdsSequence(file, token);
                work.PreparedHds = null;
                transferring = true;
                bytes = await DownloadHds(sequence, partial, progress, work.Record, token, work);
            }
            else if (file.HasSegmentedMedia)
            {
                var sequence = peerTubeStream ?? (file.Dash != null ? await discovery.ResolveDashSequence(file, token, account) :
                    await discovery.ResolveHlsSequenceForAccount(file, account, token));
                transferring = true;
                bytes = await DownloadSegmentedMedia(sequence, partial, progress, work.Record, token, work);
                if (sequence.TransportStream)
                {
                    transportStream = true;
                    publishing = partial + ".verified";
                    work.Record("Assembling the MPEG transport segments into an MP4.");
                    bytes = await WriteTransportMp4(partial, publishing, sequence, token, work);
                }
            }
            else if (Discovery.IsMegaCrypter(file.Url))
            {
                work.Record("Requesting a current MegaCrypter download link.");
                var prepared = await discovery.ResolveMegaCrypterDownload(file, token);
                file = prepared.File;
                transferring = true;
                bytes = await DownloadMegaContent(file, prepared.Key, partial, chunks, progress, accountStatus, work.Record, token, work);
                publishing = partial + ".verified";
            }
            else if (file.MegaPublicFile)
            {
                var link = MegaPublicLink.FromQueuedFile(file) ?? throw new InvalidDataException("The saved MEGA link is invalid.");
                work.Record("Requesting a current MEGA download link.");
                file = await discovery.ResolveMegaDownload(file, account, token);
                if (account?.Provider == Discovery.Mega) accountStatus.Report(new AccountTransferStatus(AccountState.Connected));
                transferring = true;
                bytes = await DownloadMegaContent(file, link, partial, chunks, progress, accountStatus, work.Record, token, work);
                publishing = partial + ".verified";
            }
            else if (file.Url.Scheme == Uri.UriSchemeFtp)
            {
                transferring = true;
                bytes = await DownloadFtp(file, partial, progress, work.Record, token, work);
            }
            else
            {
                if (file.PostimagesPage != null)
                {
                    work.Record("Opening the Postimages page to resolve the original image.");
                    file = await discovery.ResolvePostimagesDownload(file, token);
                }
                if (file.FichierApiFile)
                {
                    work.Record("Requesting a fresh 1fichier download link.");
                    bool saveMetadata = file.FichierNeedsMetadata;
                    file = await discovery.ResolveFichierDownload(file, account, token);
                    if (saveMetadata) ResumeQueue.Save(work.Package, work.File, work.Folder);
                    accountStatus.Report(new AccountTransferStatus(AccountState.Connected));
                }
                if (file.BrightcoveRendition != null)
                {
                    work.Record("Requesting a current Brightcove link for the selected resolution.");
                    file = preparedDelivery ?? await ResolveCurrentDelivery(file, account, token);
                }
                if (file.PremiumizeFileId != null)
                {
                    work.Record("Requesting a current Premiumize download link.");
                    file = await discovery.ResolvePremiumizeDownload(file, account, token);
                    accountStatus.Report(new AccountTransferStatus(AccountState.Connected));
                }
                if (file.PremiumizeExternalFile)
                {
                    work.Record("Requesting a current Premiumize link for the queued external file.");
                    file = await discovery.ResolvePremiumizeExternalDownload(file, account, token);
                    if (work.File.PremiumizePreparedDownload != file.Url)
                    {
                        work.File.PremiumizePreparedDownload = file.Url;
                        ResumeQueue.Save(work.Package, work.File, work.Folder);
                    }
                    accountStatus.Report(new AccountTransferStatus(AccountState.Connected));
                }
                if (file.RealDebridTorrent != null && file.RealDebrid == null)
                {
                    work.Record("Preparing the selected Real-Debrid torrent download.");
                    var prepared = await discovery.PrepareRealDebridTorrentDownload(file, account, token);
                    var saved = (file.RealDebrid, file.Size, file.Name);
                    file.RealDebrid = prepared.Download;
                    file.Size = prepared.Size;
                    if (file.Name == file.RealDebridTorrent.DefaultName) file.Name = prepared.Download.OriginalName;
                    try { ResumeQueue.Save(work.Package, file, work.Folder); }
                    catch
                    {
                        (file.RealDebrid, file.Size, file.Name) = saved;
                        throw;
                    }
                }
                if (file.RealDebrid != null)
                {
                    work.Record("Opening the saved Real-Debrid download link.");
                    file = Discovery.ResolveRealDebridDownload(file, account);
                    accountStatus.Report(new AccountTransferStatus(AccountState.Connected));
                }
                if (file.TorBoxFile != null)
                {
                    work.Record("Requesting a current TorBox download link.");
                    file = await discovery.ResolveTorBoxDownload(file, account, token);
                    accountStatus.Report(new AccountTransferStatus(AccountState.Connected));
                }
                if (file.AllDebridFile != null)
                {
                    if (file.AllDebridFile.Address == null)
                    {
                        work.Record("Preparing the selected link through AllDebrid.");
                        var current = await discovery.PrepareListedAllDebridLink(file, account, token);
                        var original = (file.AllDebridFile, file.Size, file.HasEstimatedSize);
                        (file.AllDebridFile, file.Size, file.HasEstimatedSize) =
                            (current.AllDebridFile, current.Size ?? file.Size, current.Size == null && file.HasEstimatedSize);
                        try { ResumeQueue.Save(work.Package, file, work.Folder); }
                        catch
                        {
                            (file.AllDebridFile, file.Size, file.HasEstimatedSize) = original;
                            throw;
                        }
                        if (file.HasPendingCloudTransfer) throw new AllDebridPreparationPendingException();
                    }
                    file = Discovery.ResolveAllDebridDownload(file, account);
                    accountStatus.Report(new AccountTransferStatus(AccountState.Connected));
                }
                if (file.RapidGatorFile != null)
                {
                    if (file.RapidGatorFile.ListedName is { } defaultName)
                    {
                        work.Record("Checking the file selected from the Rapidgator folder.");
                        var current = await discovery.ReadRapidGatorFolderFile(file, account, token);
                        var saved = (file.Name, file.Size, file.Checksum, file.RapidGatorFile, file.HasEstimatedSize);
                        if (file.Name == defaultName) file.Name = current.Name;
                        (file.Size, file.Checksum, file.RapidGatorFile, file.HasEstimatedSize) =
                            (current.Size, current.Checksum, current.RapidGatorFile, false);
                        try { ResumeQueue.Save(work.Package, file, work.Folder); }
                        catch
                        {
                            (file.Name, file.Size, file.Checksum, file.RapidGatorFile, file.HasEstimatedSize) = saved;
                            throw;
                        }
                    }
                    work.Record("Requesting a current Rapidgator download link.");
                    file = preparedDelivery ?? await ResolveCurrentDelivery(file, account, token);
                    accountStatus.Report(new AccountTransferStatus(AccountState.Connected));
                }
                if (file.NexusMod != null)
                {
                    work.Record("Requesting a current Nexus Mods download link.");
                    file = preparedDelivery ?? await ResolveCurrentDelivery(file, account, token);
                    if (file.NexusMod.AccountName != null) accountStatus.Report(new AccountTransferStatus(AccountState.Connected));
                }
                if (file.YandexDiskShare != null)
                {
                    work.Record("Requesting a current Yandex Disk download link.");
                    file = preparedDelivery ?? await ResolveCurrentDelivery(file, account, token);
                }
                if (Discovery.IsModDbItem(file.Url))
                {
                    work.Record("Opening the ModDB download mirrors.");
                    file = await discovery.PrepareModDbDownload(file, token);
                }
                if (Discovery.IsMegaloadFile(file.Url))
                    file = await discovery.ResolveMegaloadDownload(file, account, token);
                if (Discovery.IsAlfafileBrowserJob(file, work.Source))
                {
                    work.Record("Checking the Alfafile browser download link.");
                    var delivery = await discovery.PrepareAlfafileBrowserJob(file, work.Source, work.Folder, token);
                    if (delivery.Size.HasValue && (!file.Size.HasValue || file.HasEstimatedSize))
                    {
                        var saved = (file.Size, file.HasEstimatedSize);
                        (file.Size, file.HasEstimatedSize) = (delivery.Size, false);
                        try { ResumeQueue.Save(work.Package, file, work.Folder); }
                        catch
                        {
                            (file.Size, file.HasEstimatedSize) = saved;
                            throw;
                        }
                    }
                    file = delivery;
                }
                if (file.GoFileAccess?.ProtectedPasswordHash != null || file.PCloudShare != null || file.MediaFirePage != null)
                {
                    work.Record(preparedDelivery != null ? "Using the file link verified for resume." :
                        file.GoFileAccess?.ProtectedPasswordHash != null ? "Requesting a current GoFile download link." :
                        file.PCloudShare != null ? "Requesting a current pCloud download link." : "Opening the MediaFire download page.");
                    file = preparedDelivery ?? await ResolveCurrentDelivery(file, account, token);
                }
                transferring = true;
                bytes = await DownloadHttp(file, partial, account, chunks, progress, accountStatus, work.Record, token, work);
                if (Discovery.IsJdLogAddress(file.Url)) Discovery.ValidateJdLog(file.Url, partial, bytes);
                if (file.WeTransferFile is { OriginalSize: long originalSize } selection)
                {
                    if (bytes != originalSize)
                    {
                        publishing = partial + ".verified";
                        work.Record("Checking the file inside the WeTransfer ZIP.");
                        bytes = await UnpackWeTransferFile(partial, publishing, selection, progress, token);
                    }
                    else if (selection.OriginalChecksum != null)
                    {
                        await VerifySavedFile(partial, originalSize, selection.OriginalChecksum, token);
                    }
                }
            }

            string outputName = FileNames.Safe(file.Name);
            if (file.ConvertArdSubtitle)
            {
                publishing = partial + ".verified";
                work.Record("Converting timed-text captions to SRT.");
                bytes = Discovery.IsYoutubeCaption(file.Url)
                    ? ConvertYoutubeSubtitle(partial, publishing, token)
                    : ConvertArdSubtitle(partial, publishing, token,
                        file.Url?.Fragment.StartsWith("#zdf-", StringComparison.Ordinal) != true);
                outputName = Path.ChangeExtension(outputName, ".srt");
            }
            token.ThrowIfCancellationRequested();
            saving = true;
            string path = MoveVerified(publishing, work.Folder, outputName,
                target => ResumeQueue.Save(work.Package, work.File, work.Folder, target, publishing));
            ResumeQueue.CompletePublication(work.File, publishing);
            return (path, bytes);
        }
        catch (InvalidDataException) when (transferring)
        {
            TryDelete(partial + ".json");
            if (file.HasSegmentedMedia)
            {
                TryDelete(partial + ".hls.json.tmp");
                TryDelete(partial + ".hls.json");
            }
            if (file.Usenet != null)
            {
                TryDelete(partial + UsenetCheckpointSuffix + ".tmp");
                TryDelete(partial + UsenetCheckpointSuffix);
            }
            if (file.FireFile != null) ResetPartial(partial + ".firefile");
            TryDelete(partial);
            throw;
        }
        catch (Exception ex) when (saving && (ex is IOException or UnauthorizedAccessException))
        {
            throw new IOException($"Could not save the file to the destination folder. {ex.Message}", ex);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new IOException("The connection was interrupted while opening the download stream.", ex);
        }
        finally
        {
            if (dailyLeech != null) dailyLeech.Persist = null;
            if (publishing != partial || file.MegaPublicFile || transportStream) TryDelete(partial + ".verified");
            if (ReadResumeMap(partial) == null && ReadMetalinkPieces(partial, file) == null &&
                (!file.HasSegmentedMedia || ReadSegmentCheckpoint(partial) == null) &&
                (file.Usenet == null || ReadUsenetCheckpoint(partial, file.Usenet) == null)) TryDelete(partial);
        }
    }

    private async Task<DownloadFile> ResolveCurrentDelivery(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (file.BrightcoveRendition != null) return await discovery.ResolveBrightcoveDownload(file, token);
        if (file.GoFileAccess != null) return await discovery.ResolveGoFileShareDownload(file, account, token);
        if (file.RapidGatorFile != null) return await discovery.ResolveRapidGatorDownload(file, account, token);
        if (file.NexusMod != null) return await discovery.ResolveNexusDownload(file, account, token);
        if (file.YandexDiskShare != null) return await discovery.ResolveYandexAccountDownload(file, account, token);
        if (file.PCloudShare != null) return await discovery.ResolvePCloudDownload(file, token);
        if (file.MediaFirePage == null) return null;
        if (file.RequiresAccount && account?.Provider != Discovery.MediaFireAccount)
            throw new IOException("Select the MediaFire account for this file.");
        return account?.Provider == Discovery.MediaFireAccount
            ? await discovery.ResolveAccountMediaFireDownload(file, account, token)
            : await discovery.ResolveMediaFireDownload(file, token);
    }

    private static (string Path, long Size) PublishRecoveredFile(Work work, string source, long bytes, string name)
    {
        Directory.CreateDirectory(work.Folder);
        string path = MoveVerified(source, work.Folder, FileNames.Safe(name),
            target => ResumeQueue.Save(work.Package, work.File, work.Folder, target, source));
        ResumeQueue.CompletePublication(work.File, source);
        return (path, bytes);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task<long> CopyVerified(Stream source, string target, long? expected, string checksum,
        IProgress<(long, long?, double, bool)> progress, CancellationToken token, ResumeMap checkpoint = null, Work work = null)
    {
        using HashAlgorithm hash = CreateChecksum(checksum);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        var watch = Stopwatch.StartNew();
        long lastBytes = 0;
        double lastUpdate = 0;
        long receivedBytes = 0;
        void SaveCheckpoint()
        {
            output.Flush(true);
            checkpoint.Written[0] = receivedBytes;
            SaveResumeMap(target, checkpoint);
        }
        if (checkpoint != null)
        {
            output.SetLength(checkpoint.Total);
            SaveCheckpoint();
        }
        long bytes;
        try
        {
            using var payload = work?.ReadPayload();
            bytes = await CopyBytes(source, output, expected, (buffer, size, received) =>
            {
                receivedBytes = received;
                hash?.TransformBlock(buffer, 0, size, null, 0);
                if (checkpoint != null && received - checkpoint.Written[0] >= ResumeCheckpointBytes)
                    SaveCheckpoint();
                double elapsed = watch.Elapsed.TotalSeconds;
                if (elapsed - lastUpdate < .20) return;
                progress?.Report((received, expected, (received - lastBytes) / (elapsed - lastUpdate), false));
                lastBytes = received;
                lastUpdate = elapsed;
            }, token);
        }
        finally
        {
            if (checkpoint != null && receivedBytes > checkpoint.Written[0]) SaveCheckpoint();
        }
        progress?.Report((bytes, expected, 0, true));
        VerifyChecksum(hash, checksum, bytes);
        await FlushOutput(output, token);
        return bytes;
    }

    private async Task<long> CopyBytes(Stream source, Stream output, long? expected,
        Action<byte[], int, long> written, CancellationToken token)
    {
        long bytes = 0;
        var buffer = new byte[65536];
        using var inactivity = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var abortRead = inactivity.Token.Register(source.Dispose);
        while (true)
        {
            int size;
            try
            {
                inactivity.CancelAfter(TimeSpan.FromSeconds(ReadTimeoutSeconds));
                size = await source.ReadAsync(buffer, 0, buffer.Length, inactivity.Token);
                inactivity.CancelAfter(Timeout.Infinite);
                inactivity.Token.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (inactivity.IsCancellationRequested && !token.IsCancellationRequested)
            {
                throw new DownloadReadException(bytes, expected, ex, $"No file data arrived for {ReadTimeoutSeconds} seconds.");
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is ObjectDisposedException or IOException or OperationCanceledException)
            {
                throw new DownloadReadException(bytes, expected, ex);
            }
            if (size == 0) break;
            Interlocked.Add(ref payloadBytesReceived, size);
            token.ThrowIfCancellationRequested();
            bytes += size;
            if (expected.HasValue && bytes > expected.Value) throw new InvalidDataException($"Size check failed. {DescribeReceivedBytes(bytes, expected)}");
            await output.WriteAsync(buffer, 0, size, token);
            written(buffer, size, bytes);
        }
        if (expected.HasValue && bytes != expected.Value) throw new DownloadReadException(bytes, expected, new EndOfStreamException());
        return bytes;
    }

    private static bool IsWhirlpool(string checksum) => checksum?.Length == Discovery.WhirlpoolPrefix.Length + 128 &&
        checksum.StartsWith(Discovery.WhirlpoolPrefix, StringComparison.Ordinal) &&
        checksum.Skip(Discovery.WhirlpoolPrefix.Length).All(Uri.IsHexDigit);

    private static bool CanVerifyChecksum(string checksum) =>
        (checksum?.Length is 32 or 40 or 64 or 96 or 128 && checksum.All(Uri.IsHexDigit)) ||
        IsWhirlpool(checksum) || DropboxContentHash.IsDigest(checksum);

    private static HashAlgorithm CreateChecksum(string checksum) => IsWhirlpool(checksum) ? new WhirlpoolHash() :
        DropboxContentHash.IsDigest(checksum) ? new DropboxContentHash() : checksum?.Length switch
    {
        32 => MD5.Create(),
        40 => SHA1.Create(),
        64 => SHA256.Create(),
        96 => SHA384.Create(),
        128 => SHA512.Create(),
        _ => null
    };

    private static void VerifyChecksum(HashAlgorithm hash, string expected, long bytes)
    {
        if (hash == null) return;
        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        if (hash is WhirlpoolHash) expected = expected.Substring(Discovery.WhirlpoolPrefix.Length);
        if (hash is DropboxContentHash) expected = expected.Substring(DropboxContentHash.Prefix.Length);
        if (!string.Equals(expected, Discovery.Hex(hash.Hash), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Checksum verification failed after receiving all {bytes:N0} bytes.");
    }

    private static async Task FlushOutput(Stream output, CancellationToken token)
    {
        try
        {
            await output.FlushAsync(token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Windows could not finish writing the received file to disk. {ex.Message}", ex);
        }
    }

    private sealed class Connection : IDisposable
    {
        private readonly Transfers owner;

        internal Connection(Transfers owner)
        {
            this.owner = owner;
            Interlocked.Increment(ref owner.connectionCount);
        }

        public void Dispose() => Interlocked.Decrement(ref owner.connectionCount);
    }

    internal static string MoveVerified(string partial, string folder, string name, Action<string> publishing = null)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);
        for (int number = 1; ; number++)
        {
            string target = Path.Combine(folder, number == 1 ? name : $"{stem} ({number}){extension}");
            if (File.Exists(target)) continue;
            publishing?.Invoke(target);
            try
            {
                File.Move(partial, target);
                return target;
            }
            catch (IOException) when (File.Exists(target) || Directory.Exists(target)) { }
        }
    }

    private static string DescribeReceivedBytes(long received, long? expected) => expected.HasValue
        ? $"Received {received:N0} of {expected.Value:N0} expected bytes."
        : $"Received {received:N0} bytes.";

    private sealed class DownloadReadException : IOException
    {
        public DownloadReadException(long received, long? expected, Exception cause, string message = null)
            : base((message ?? (expected == received
                ? "The connection closed while finishing the transfer."
                : "The connection closed while receiving the file.")) + " " + DescribeReceivedBytes(received, expected), cause) { }
    }

    private sealed class AllDebridPreparationPendingException : Exception { }

    private sealed class Work
    {
        private readonly Stopwatch clock = new();
        private long received;
        private long lastDataAt;
        private long lastProgressReport;
        private long lastWaitReport;

        public Work(Package package, DownloadFile file, string folder)
        {
            (Package, File, Folder) = (package, file, folder);
            Site = ProfileSiteFor(package, file);
        }

        public Package Package { get; }
        public DownloadFile File { get; }
        public Uri Source
        {
            get => Package.SourceFor(File);
            set
            {
                if (File.SourceOverride != null) File.SourceOverride = value;
                else Package.Source = value;
            }
        }
        public string Folder { get; }
        public string Site { get; }
        public SiteTransferActivity SiteActivity { get; set; }
        public List<ConnectionLimits> ObservedConnections { get; } = new();
        public IDisposable ReadPayload() => SiteActivity?.BeginRead(this);
        public CancellationTokenSource Cancellation { get; set; }
        public Task Completion { get; set; } = Task.CompletedTask;
        public SavedAccount[] NewsAccounts { get; set; }
        public DownloadFile PreparedDelivery { get; set; }
        public MediaSequence PreparedHds { get; set; }

        public void Begin()
        {
            clock.Start();
            Record("Starting download.");
        }

        public void Record(string message) => File.Activity.Add(message);

        public void RecordProgress(long bytes, long? total)
        {
            long now = clock.ElapsedMilliseconds;
            if (bytes < received)
            {
                received = bytes;
                lastDataAt = lastWaitReport = now;
                return;
            }
            if (bytes == received) return;
            bool first = received == 0;
            received = bytes;
            lastDataAt = now;
            if (!first && now - lastProgressReport < 5000) return;
            lastProgressReport = now;
            Record(total is long size
                ? $"Received {Display.Bytes(bytes)} of {Display.Bytes(size)}."
                : $"Received {Display.Bytes(bytes)}.");
        }

        public void RecordWaiting()
        {
            long elapsed = clock.ElapsedMilliseconds;
            int seconds = (int)((elapsed - lastDataAt) / 1000);
            if (seconds < 15 || elapsed - lastWaitReport < 15000) return;
            lastWaitReport = elapsed;
            Record(received == 0 ? $"Waiting for the first file data ({seconds} seconds)."
                : $"No new file data for {seconds} seconds.");
        }
    }
}
