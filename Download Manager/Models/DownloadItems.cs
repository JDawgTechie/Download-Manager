using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace DownloadManager;

internal enum FileCategory { Archives, AppPackages, Documents, Images, Audio, Video, Subtitles, SiteMetadata, Other }
internal enum TransferState { Ready, Queued, Downloading, Verifying, Stopping, Stopped, Complete, Failed }
internal enum AccountState { None, Connected, Rejected, Attention }
internal readonly record struct AccountTransferStatus(AccountState State, string Error = null);

internal sealed record PeerTubeFile(long? FileId, bool Fragmented, string DefaultName, long? PlaylistId = null, string StreamVariant = null)
{
    public PeerTubeFile() : this(null, false, null) { }
}

internal sealed record RealDebridDownload(string Id, string OriginalName, string Quality, Uri Address, int MaximumChunks)
{
    public RealDebridDownload() : this(null, null, null, null, 1) { }
}

internal sealed record RealDebridTorrentLink(string TorrentId, string DefaultName)
{
    public RealDebridTorrentLink() : this(null, null) { }
}

internal sealed record SavedHttpPolicy(bool Resume, bool Parallel, int RequestIntervalMilliseconds, int MaximumActiveFiles = 0,
    bool UsePost = false, bool ProbeRanges = true, int MaximumChunks = 0, bool AcceptShortRanges = false, string SchedulingHost = null)
{
    public SavedHttpPolicy() : this(true, true, 0) { }
}

internal sealed record NexusModDownload(string Game, long ModId, long FileId, string AccountName, string ProtectedTicket)
{
    public NexusModDownload() : this(null, 0, 0, null, null) { }
}

internal sealed record RapidGatorDownload(string FileId, string AccountName, string ListedName = null)
{
    public RapidGatorDownload() : this(null, null) { }
}

internal sealed record AllDebridDownload(string AccountName, string OriginalName, Uri Address, long? DelayedId = null,
    string ProtectedPassword = null, long? MagnetId = null, AllDebridStream Stream = null)
{
    public AllDebridDownload() : this(null, null, null) { }
    internal bool Pending => DelayedId.HasValue || MagnetId.HasValue;
}

internal sealed record AllDebridStream(string Id, string Extension, string Quality)
{
    public AllDebridStream() : this(null, null, null) { }
}

internal sealed record DatoidDownload(string AccountName)
{
    public DatoidDownload() : this((string)null) { }
    public string Provider { get; init; }
    public string ProtectedDelivery { get; set; }
    internal SemaphoreSlim Gate { get; } = new(1, 1);
}

internal sealed record DanbooruDownload(long Id, string AccountName)
{
    public DanbooruDownload() : this(0, null) { }
}

internal sealed record DeviantArtDownload(Guid? Id, string AccountName)
{
    public DeviantArtDownload() : this(null, null) { }
}
internal sealed record DailyMotionDownload(string VideoId, string Marker, string AccountName)
{
    public DailyMotionDownload() : this(null, null, null) { }
}

internal sealed class DailyLeechDownload
{
    public string AccountName { get; set; }
    public string SubmissionId { get; set; }
    public string JobId { get; set; }
    public string ProtectedFileToken { get; set; }
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal Action Persist { get; set; }
}

internal sealed record CzechMediaDownload(Uri Gallery, string Marker, string AccountName)
{
    public CzechMediaDownload() : this(null, null, null) { }
}

internal sealed record CopyCaseDownload(string AccountName, string Provider, string ProtectedPassword, bool NeedsPassword)
{
    public CopyCaseDownload() : this(null, null, null, false) { }
}

internal sealed record SwissTransferDownload(string LinkId, string ContainerId, string FileId, string ProtectedPassword, bool Modern = false)
{
    public SwissTransferDownload() : this(null, null, null, null) { }
}

internal sealed record WeTransferDownload(string FileId, string OriginalName, long? OriginalSize, string ProtectedPassword,
    string OriginalChecksum = null, bool BrowserVerification = false)
{
    public WeTransferDownload() : this(null, null, null, null) { }
}

internal sealed record PutIoDownload(string AccountName, string ProtectedToken)
{
    public PutIoDownload() : this(null, null) { }
}

internal sealed record SmashDownload(string TransferId, string FileId, string ProtectedPassword)
{
    public SmashDownload() : this(null, null, null) { }
}

internal sealed record AbbyWintersDownload(string AccountName, int PictureIndex, string OriginalName)
{
    public AbbyWintersDownload() : this(null, -1, null) { }
    public string MediaPathDigest { get; init; }
}

internal sealed record AbstreamDownload(string Quality, string AccountName)
{
    public AbstreamDownload() : this(null, null) { }
}

internal sealed record PortalDownload(string VideoId, string Quality, bool Full, string AccountName, string AccountProvider)
{
    public PortalDownload() : this(null, null, false, null, null) { }
    public string ImageKey { get; init; }
    public string ImagePath { get; init; }
    public bool? OfficialDownload { get; init; }
}

internal sealed record CloudShareDownload(string Provider, string AccountName, string Identity = null, string ResourceKey = null, string ExportMediaType = null)
{
    public CloudShareDownload() : this(null, null) { }
    public string DropboxPath { get; init; }
    public string DropboxProtectedPassword { get; init; }
    public string DropboxFileId { get; init; }
    public string DropboxRevision { get; init; }
    public string BoxVersion { get; init; }
    public string BoxProtectedPassword { get; init; }
    public string OneDriveGraphDrive { get; init; }
    public string OneDriveVersion { get; init; }
    public string OneDriveProtectedShare { get; init; }
    public string OneDriveShareFolder { get; init; }
    public string OneDriveSharePath { get; init; }
    public string MegaProtectedNodeKey { get; init; }
    public string MegaFolderHandle { get; init; }
    public string MegaAccountUser { get; init; }
}
internal sealed record GoFileShareAccess(string FolderId, string FileId, string ProtectedPasswordHash)
{
    public GoFileShareAccess() : this(null, null, null) { }
}

internal sealed class DownloadFile
{
    public DownloadFile() { }
    private double reportedSpeed;
    private long speedReportedAt;
    private int activePayloadConnections;

    public string Name { get; set; }
    public Uri Url { get; set; }
    public Uri SourceOverride { get; set; }
    public Uri GoFileFolder { get; set; }
    public string GoFileAccountName { get; set; }
    public GoFileShareAccess GoFileAccess { get; set; }
    public string PremiumizeFileId { get; set; }
    public bool PremiumizeExternalFile { get; set; }
    public string PremiumizeExternalPath { get; set; }
    public string PremiumizeAccountName { get; set; }
    public Uri PremiumizePreparedDownload { get; set; }
    public string RealDebridPendingTorrentId { get; set; }
    public string PremiumizeTransferId { get; set; }
    public string TorBoxAccountName { get; set; }
    public long? TorBoxWebTransferId { get; set; }
    public TorBoxPendingDownload TorBoxPending { get; set; }
    public TorBoxCloudFile TorBoxFile { get; set; }
    public AllDebridDownload AllDebridFile { get; set; }
    public DailyLeechDownload DailyLeechFile { get; set; }
    public DatoidDownload DatoidFile { get; set; }
    public string GeneratedLinkProtectedDelivery { get; set; }
    public string FakirProtectedStage { get; set; }
    public string GeneratedLinkProtectedPassword { get; set; }
    public string ProtectedMegaCrypterInfo { get; set; }
    public string ProtectedArchivePassword { get; set; }
    public Uri OrangeAccessPage { get; set; }
    public string ProtectedOrangePassword { get; set; }
    public Dictionary<string, string> OrangeAccess { get; set; }
    public string BrowserRelayFileName { get; set; }
    public string DataHuAccountName { get; set; }
    public DanbooruDownload DanbooruFile { get; set; }
    public DailyMotionDownload DailyMotionFile { get; set; }
    public DeviantArtDownload DeviantArtFile { get; set; }
    public string DociFileId { get; set; }
    public string ProtectedDocumentDelivery { get; set; }
    public string ProtectedDoodDelivery { get; set; }
    public Uri DoodReferrer { get; set; }
    public bool DoodListed { get; set; }
    public string DownloadRuFolderId { get; set; }
    public CloudShareDownload CloudShareFile { get; set; }
    public Uri FMemberPage { get; set; }
    public string FMemberProvider { get; set; }
    public string FMemberAccountName { get; set; }
    public FireFileDownload FireFile { get; set; }
    public PublishedFilePage FFilePage { get; set; }
    public bool ConvertArdSubtitle { get; set; }
    public FexDownload FexFile { get; set; }
    public string FastRegionalProvider { get; set; }
    public string FastRegionalAccountName { get; set; }
    public string FastRegionalDelivery { get; set; }
    public string Fast2ShareFileId { get; set; }
    public string Fast2ShareAccountName { get; set; }
    public Uri FacebookPage { get; set; }
    public string FacebookQuality { get; set; }
    public string FacebookAccountName { get; set; }
    public bool EvilAngelAsset { get; set; }
    public string EvilAngelAccountName { get; set; }
    public string EvilAngelAccountProvider { get; set; }
    public string ExtMatrixId { get; set; }
    public string ExtMatrixAccountName { get; set; }
    public Uri EspafilesReferrer { get; set; }
    public Uri EpubBookPage { get; set; }
    public string EpubBookAccountName { get; set; }
    public Uri EromeReferrer { get; set; }
    public Uri EroProfilePage { get; set; }
    public string EroProfileAccountName { get; set; }
    public bool EmloadShare { get; set; }
    public string EmloadAccountName { get; set; }
    public Uri EmuDownloadPage { get; set; }
    public string EmuAccountName { get; set; }
    public Uri EPornerPage { get; set; }
    public string EPornerAccountName { get; set; }
    public bool EdiskShare { get; set; }
    public string EdiskAccountName { get; set; }
    public bool EasyuploadShare { get; set; }
    public bool EhImage { get; set; }
    public string EhAccountName { get; set; }
    public Uri DMediaSource { get; set; }
    public string DMediaAccountName { get; set; }
    public string DropMbShare { get; set; }
    public string ProtectedDropMbPassword { get; set; }
    public string CtDavAccountName { get; set; }
    public Uri CyberdropReferrer { get; set; }
    public CzechMediaDownload CzechMedia { get; set; }
    public CopyCaseDownload CopyCaseFile { get; set; }
    public SwissTransferDownload SwissTransferFile { get; set; }
    public WeTransferDownload WeTransferFile { get; set; }
    public RealDebridDownload RealDebrid { get; set; }
    public RealDebridTorrentLink RealDebridTorrent { get; set; }
    public string RealDebridAccountName { get; set; }
    public PCloudSharedFile PCloudShare { get; set; }
    public YandexDiskSharedFile YandexDiskShare { get; set; }
    public SavedHttpPolicy HttpPolicy { get; set; }
    public string ProtectedHttpHeaders { get; set; }
    public Dictionary<string, string> SavedHttpHeaders { get; set; }
    public RapidGatorDownload RapidGatorFile { get; set; }
    public NexusModDownload NexusMod { get; set; }
    public Uri ModDbStart { get; set; }
    public Uri MediaFirePage { get; set; }
    public string MediaFireAccountName { get; set; }
    public string PixeldrainAccountName { get; set; }
    public HlsFile Hls { get; set; }
    public HdsFile Hds { get; set; }
    public DashFile Dash { get; set; }
    public bool MegaPublicFile { get; set; }
    public bool FichierApiFile { get; set; }
    public bool FichierNeedsMetadata { get; set; }
    public bool FichierNeedsPassword { get; set; }
    public string ProtectedFichierPassword { get; set; }
    public string ProtectedAxfcPassword { get; set; }
    public string ProtectedWorkuploadPassword { get; set; }
    public string IcedriveFile { get; set; }
    public bool? FilemailArchive { get; set; }
    public PutIoDownload PutIoFile { get; set; }
    public SmashDownload SmashFile { get; set; }
    public string NaughtyAmericaAsset { get; set; }
    public string ProtectedPikPakPassword { get; set; }
    public string MultcloudFileId { get; set; }
    public string ProtectedMultcloudPassword { get; set; }
    public OdriveDownload OdriveEntry { get; set; }
    public OneDriveDownload OneDriveEntry { get; set; }
    public Pan123Download Pan123Entry { get; set; }
    public Uri[] Open3dMirrors { get; set; }
    public bool OracleLearningImage { get; set; }
    public string MooncloudKey { get; set; }
    public string ProtectedMochaPassword { get; set; }
    public string ProtectedBaiduPassword { get; set; }
    public string ProtectedDropMeFilesPassword { get; set; }
    public string ProtectedSendGbPassword { get; set; }
    public string ProtectedSproutPassword { get; set; }
    public string ProtectedStackPassword { get; set; }
    public string StackRemoteName { get; set; }
    public AbbyWintersDownload AbbyWintersFile { get; set; }
    public bool AbcMedia { get; set; }
    public AbstreamDownload AbstreamFile { get; set; }
    public string ADriveFile { get; set; }
    public PortalDownload PortalFile { get; set; }
    public string AdultTimeAccount { get; set; }
    public string AlfafileAccountName { get; set; }
    public string AlfafileBrowserName { get; set; }
    internal Uri AlfafileBrowserDelivery { get; set; }
    public AllsyncAccess Allsync { get; set; }
    public bool AlphaTvPending { get; set; }
    public string MetArtAccountName { get; set; }
    public PervCitySelection PervCity { get; set; }
    public string UltimeAccountName { get; set; }
    public string AnimeOutAccountName { get; set; }
    public AnimeOutPublicDownload AnimeOutPublicFile { get; set; }
    public string AnonfileAccountName { get; set; }
    public bool AnonymousShare { get; set; }
    public string AnonzipAccountName { get; set; }
    public string ApkadminAccountName { get; set; }
    public bool AnotepadText { get; set; }
    public FrameReviewDownload FrameReviewFile { get; set; }
    public ArdAudioSelection ArdAudioFile { get; set; }
    public MegaFolderFile MegaFolderEntry { get; set; }
    public Uri PostimagesPage { get; set; }
    public string BrightcoveRendition { get; set; }
    public PeerTubeFile PeerTube { get; set; }
    public string EngineLink { get; set; }
    public string EngineHost { get; set; }
    public bool ImportedEngineCheckpoint { get; set; }
    public bool FtpUseTls { get; set; }
    public bool WaybackCapture { get; set; }
    public string RelativeFolder { get; set; }
    public string DestinationOverride { get; set; }
    public FileCategory Category { get; set; }
    public long? Size { get; set; }
    public bool HasEstimatedSize { get; set; }
    public string Checksum { get; set; }
    public Uri[] MetalinkMirrors { get; set; }
    public MetalinkPieces MetalinkPieces { get; set; }
    public UsenetFile Usenet { get; set; }
    internal (long Begin, long End, uint Crc)?[] LegacyUsenetParts { get; set; }
    public BandcampTrack BandcampTrack { get; set; }
    public string BaixarAccountName { get; set; }
    public string BaixarAccountProvider { get; set; }
    public string GeneratedLinkAccountName { get; set; }
    public string GeneratedLinkProvider { get; set; }
    public string BoxbitAccountName { get; set; }
    public DownloadAccount MemberVideoAccount { get; set; }
    public DownloadAccount FileAccount { get; set; }
    public string ByseQuality { get; set; }
    public string CboxeraAccountName { get; set; }
    public string WebDlAccountName { get; set; }
    public BestDebridFile BestDebridFile { get; set; }
    public BentBoxFile BentBoxFile { get; set; }
    public BilibiliFile BilibiliFile { get; set; }
    public bool RequiresAccount { get; set; }
    public bool DisabledByCrawler { get; set; }
    public bool Offline { get; set; }
    public ArchiveBookPage BookPage { get; set; }
    public string ArchiveAccountName { get; set; }
    public BoxShareDownload BoxShareFile { get; set; }
    public long Received { get; set; }
    internal int ActivePayloadConnections
    {
        get => Volatile.Read(ref activePayloadConnections);
        set => Volatile.Write(ref activePayloadConnections, value);
    }
    public double Speed
    {
        get => State == TransferState.Downloading && reportedSpeed > 0
            && Stopwatch.GetTimestamp() - speedReportedAt < Stopwatch.Frequency ? reportedSpeed : 0;
        set
        {
            reportedSpeed = value;
            if (value > 0) speedReportedAt = Stopwatch.GetTimestamp();
        }
    }
    public TransferState State { get; set; }
    public string Error { get; set; }
    public string CompletedPath { get; set; }
    internal string ResumeId { get; set; }
    internal string ResumeFolder { get; set; }
    internal Uri[] MegaRaidServers { get; set; }
    internal bool HasSegmentedMedia => Hds != null || Hls != null || Dash != null || PeerTube?.PlaylistId != null;
    internal bool HasPendingCloudTransfer => AllDebridFile?.Pending == true || RealDebridPendingTorrentId != null || PremiumizeTransferId != null || TorBoxPending != null || TorBoxWebTransferId.HasValue;
    internal string SelectedCloudAccount => FileAccount?.Name ?? MemberVideoAccount?.Name ?? WebDlAccountName ?? ArchiveAccountName ?? GoFileAccountName ?? PixeldrainAccountName ?? MediaFireAccountName ?? FFilePage?.AccountName ?? FastRegionalAccountName ?? FMemberAccountName ?? Fast2ShareAccountName ?? FacebookAccountName ?? EvilAngelAccountName ?? ExtMatrixAccountName ?? EpubBookAccountName ?? EroProfileAccountName ?? EmloadAccountName ?? EmuAccountName ?? EPornerAccountName ?? EdiskAccountName ?? EhAccountName ?? DMediaAccountName ?? CloudShareFile?.AccountName ?? YandexDiskShare?.AccountName ?? DatoidFile?.AccountName ?? DataHuAccountName ?? DailyLeechFile?.AccountName ?? DailyMotionFile?.AccountName ?? DeviantArtFile?.AccountName ?? DanbooruFile?.AccountName ?? CtDavAccountName ?? CzechMedia?.AccountName ?? CopyCaseFile?.AccountName ?? BentBoxFile?.AccountName ?? BestDebridFile?.AccountName ?? GeneratedLinkAccountName ?? CboxeraAccountName ?? BoxbitAccountName ?? BaixarAccountName ?? PremiumizeAccountName ?? TorBoxAccountName ?? RealDebridAccountName ?? NexusMod?.AccountName ?? RapidGatorFile?.AccountName ?? AllDebridFile?.AccountName ?? PutIoFile?.AccountName ?? AbbyWintersFile?.AccountName ?? AbstreamFile?.AccountName ?? PortalFile?.AccountName ?? AdultTimeAccount ?? AlfafileAccountName ?? MetArtAccountName ?? PervCity?.AccountName ?? UltimeAccountName ?? AnimeOutAccountName ?? AnonfileAccountName ?? AnonzipAccountName ?? ApkadminAccountName;
    internal string SelectedCloudProvider => FileAccount?.Provider ?? MemberVideoAccount?.Provider ?? (WebDlAccountName != null ? Discovery.WebDlIndex : ArchiveAccountName != null ? Discovery.Archive : GoFileAccountName != null ? Discovery.GoFile : PixeldrainAccountName != null ? Discovery.Pixeldrain : MediaFireAccountName != null ? Discovery.MediaFireAccount : FFilePage?.AccountName != null ? FFilePage.Provider : FastRegionalAccountName != null ? FastRegionalProvider : FMemberAccountName != null ? FMemberProvider : Fast2ShareAccountName != null ? Discovery.Fast2Share : FacebookAccountName != null ? Discovery.Facebook : EvilAngelAccountName != null ? EvilAngelAccountProvider : ExtMatrixAccountName != null ? Discovery.ExtMatrix : EpubBookAccountName != null ? Discovery.EpubBooks : EroProfileAccountName != null ? Discovery.EroProfile : EmloadAccountName != null ? Discovery.Emload : EmuAccountName != null ? Discovery.EmuParadise : EPornerAccountName != null ? Discovery.EPorner : EdiskAccountName != null ? Discovery.Edisk : EhAccountName != null ? Discovery.EHentai : DMediaAccountName != null ? Discovery.DMediaProvider(DMediaSource) : CloudShareFile != null ? CloudShareFile.Provider : YandexDiskShare?.AccountName != null ? Discovery.YandexDisk : DatoidFile?.AccountName != null ? DatoidFile.Provider ?? Discovery.Datoid : DataHuAccountName != null ? Discovery.DataHu : DailyLeechFile != null ? Discovery.DailyLeech : DailyMotionFile != null ? Discovery.DailyMotion : DeviantArtFile?.AccountName != null ? Discovery.DeviantArt : DanbooruFile?.AccountName != null ? Discovery.Danbooru : CtDavAccountName != null ? Discovery.CtFile : CzechMedia != null ? Discovery.CzechAv : CopyCaseFile?.AccountName != null ? CopyCaseFile.Provider : BentBoxFile != null ? Discovery.BentBox : BestDebridFile != null ? Discovery.BestDebrid : GeneratedLinkAccountName != null ? GeneratedLinkProvider : CboxeraAccountName != null ? Discovery.Cboxera : BoxbitAccountName != null ? Discovery.Boxbit : BaixarAccountName != null ? BaixarAccountProvider ?? Discovery.BaixarPremium : PremiumizeAccountName != null ? "premiumize.me" :

        TorBoxAccountName != null ? "torbox.app" : RealDebridAccountName != null ? Discovery.RealDebrid : NexusMod != null ? Discovery.NexusMods : RapidGatorFile != null ? Discovery.RapidGator : AllDebridFile != null ? Discovery.AllDebrid : PutIoFile?.AccountName != null ? Discovery.PutIo : AbbyWintersFile?.AccountName != null ? Discovery.AbbyWinters : AbstreamFile?.AccountName != null ? Discovery.Abstream : AdultTimeAccount != null ? Discovery.AdultTimeProvider(Url) ?? Discovery.AdultTime : AlfafileAccountName != null ? Discovery.Alfafile : MetArtAccountName != null ? Discovery.MetArtProvider(Url) : PervCity?.AccountName != null ? Discovery.PervCityProvider(Url) : UltimeAccountName != null ? Discovery.AnimeUltime : AnimeOutAccountName != null ? Discovery.AnimeOut : AnonfileAccountName != null ? Discovery.AnonfileDe : AnonzipAccountName != null ? Discovery.Anonzip : ApkadminAccountName != null ? Discovery.Apkadmin : PortalFile?.AccountProvider);
    internal TransferActivity Activity { get; } = new();
    public bool Busy => State is TransferState.Queued or TransferState.Downloading or TransferState.Verifying or TransferState.Stopping;
}

internal sealed record DownloadAccount(string Provider, string Name)
{
    public DownloadAccount() : this(null, null) { }

    internal bool Matches(SavedAccount account) => account is { Enabled: true } && account.Provider == Provider &&
        string.Equals(account.Name, Name, StringComparison.OrdinalIgnoreCase);
}

internal sealed record FireFileDownload(string Link, string Hash, string ProtectedKey)
{
    public FireFileDownload() : this(null, null, null) { }
}

internal sealed record PublishedFilePage(string Provider, Uri Page, string AccountName, string ProtectedPassword)
{
    public PublishedFilePage() : this(null, null, null, null) { }
    public bool BrowserDelivery { get; init; }
    public string OriginalFilename { get; init; }
}

internal sealed record FexDownload(string Share, long Id, long? ParentId, Uri Delivery, string ProtectedPassword)
{
    public FexDownload() : this(null, 0, null, null, null) { }
}

internal sealed record BoxShareDownload(Uri Page, string OriginalName)
{
    public BoxShareDownload() : this(null, null) { }
}

internal sealed record ArchiveBookPage(string Identifier, Uri ReaderUrl, int Index, int Total, bool RequiresLoan)
{
    public ArchiveBookPage() : this(null, null, 0, 0, false) { }
}

internal sealed record Pan123Download(string Share, long Id, long Bytes, string ETag, string StorageFlag, string ProtectedDelivery)
{
    public Pan123Download() : this(null, 0, 0, null, null, null) { }
}

internal sealed record OneDriveDownload(string Drive, string Item, string ProtectedAuthKey)
{
    public OneDriveDownload() : this(null, null, null) { }
}

internal sealed record OdriveDownload(string Folder, string Identity, string ProtectedPassword)
{
    public OdriveDownload() : this(null, null, null) { }
}

internal sealed record PCloudSharedFile(string Code, bool Europe, long? FileId, bool FolderArchive = false, string ProtectedPassword = null)
{
    public PCloudSharedFile() : this(null, false, null) { }
}

internal sealed record TorBoxCloudFile(string Kind, long DownloadId, long FileId)
{
    public TorBoxCloudFile() : this(null, 0, 0) { }
}

internal sealed record TorBoxPendingDownload(string Kind, long Id)
{
    public TorBoxPendingDownload() : this(null, 0) { }
}

internal sealed record MegaFolderFile(string FolderHandle, string FileHandle, string FileKey)
{
    public MegaFolderFile() : this(null, null, null) { }
}

internal sealed record PervCitySelection(string AccountName, string Quality)
{
    public PervCitySelection() : this(null, null) { }
}

internal sealed record AllsyncAccess(Uri Root, string ProtectedAuthorization)
{
    public AllsyncAccess() : this(null, null) { }
}

internal sealed record HdsFile(Uri Manifest, string Track, Uri Referrer)
{
    public HdsFile() : this(null, null, null) { }
    public Uri SourceManifest { get; init; }
    public Uri FragmentPrefix { get; init; }
    public string StreamId { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Bitrate { get; init; }
}

internal sealed record FrameReviewDownload(Uri Review, string OriginalName)
{
    public FrameReviewDownload() : this(null, null) { }
    public string RenditionPath { get; init; }
}

internal sealed record ArdAudioSelection(string EpisodeId, string Extension, string Distribution, long? Bitrate)
{
    public ArdAudioSelection() : this(null, null, null, null) { }
}

internal sealed record HlsFile(Uri Playlist, string Variant, bool Brightcove = false)
{
    public HlsFile() : this(null, null) { }
    public Uri Referrer { get; init; }
    public Uri RenditionPlaylist { get; init; }
    public int? FrameRate { get; init; }
    public long? AverageBandwidth { get; init; }
    public string AudioGroup { get; init; }
    public string AudioLanguage { get; init; }
    public string AudioName { get; init; }
    public bool IncludeAlternateAudio { get; init; }
    public string BbcVersion { get; init; }
    public Uri ArteSubtitle { get; init; }
}

internal sealed record DashFile(Uri Manifest, string Video, string Audio, bool Brightcove = false)
{
    public DashFile() : this(null, null, null) { }
}

internal sealed record YandexDiskSharedFile(string PublicKey, string Path, string AccountName = null)
{
    public YandexDiskSharedFile() : this(null, null) { }
    public bool UseBrowser { get; init; }
    public string ProtectedDelivery { get; set; }
}

internal sealed class Package
{
    public string Name { get; set; }
    public Uri Source { get; set; }
    public string QueueIdentity { get; set; }
    public string Destination { get; set; }
    public bool UseSubfolder { get; set; }
    public bool Expanded { get; set; } = true;
    public bool Started { get; set; }
    public SavedAccount Account { get; set; }
    public AccountState AccountState { get; private set; }
    public string AccountError { get; private set; }
    public List<DownloadFile> Files { get; } = new();

    public void SetAccountStatus(AccountState state, string error = null)
    {
        AccountState = state;
        AccountError = error;
    }

    public string EffectiveDestination => UseSubfolder ? Path.Combine(Destination, FileNames.Safe(Name)) : Destination;

    public Uri SourceFor(DownloadFile file) => file?.SourceOverride ?? Source;

    public string DestinationFor(DownloadFile file)
    {
        if (!string.IsNullOrEmpty(file.DestinationOverride)) return file.DestinationOverride;
        return string.IsNullOrEmpty(file.RelativeFolder) ? EffectiveDestination : Path.Combine(EffectiveDestination, file.RelativeFolder);
    }
}

internal static class FileNames
{
    public static string Safe(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string result = new string((name ?? "").Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (result.Length == 0) return "Download";
        string stem = result.Split('.')[0].TrimEnd();
        if (System.Text.RegularExpressions.Regex.IsMatch(stem, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return "_" + result;
        return result;
    }

    public static string Extension(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        int dot = name.LastIndexOf('.');
        int separator = Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\'));
        return dot > separator && dot < name.Length - 1 ? name.Substring(dot) : "";
    }

    public static FileCategory Category(string name, bool archiveMetadata = false)
    {
        if (archiveMetadata) return FileCategory.SiteMetadata;
        return Extension(name).ToLowerInvariant() switch
        {
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".bz2" or ".xz" or ".tgz" or ".zst" or ".cab" => FileCategory.Archives,
            ".ipa" or ".apk" or ".msi" or ".msix" or ".appx" or ".deb" or ".rpm" or ".aab" => FileCategory.AppPackages,
            ".txt" or ".md" or ".pdf" or ".epub" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".csv" or ".xml" or ".nfo" or ".odt" or ".pptx" => FileCategory.Documents,
            ".jpeg" or ".jpg" or ".png" or ".gif" or ".svg" or ".webp" or ".avif" or ".bmp" or ".tif" or ".tiff" or ".ico" => FileCategory.Images,
            ".mp3" or ".flac" or ".wav" or ".ogg" or ".m4a" or ".aac" or ".opus" or ".aiff" or ".wma" => FileCategory.Audio,
            ".mp4" or ".mkv" or ".webm" or ".avi" or ".mov" or ".wmv" or ".m4v" or ".mpeg" or ".mpg" => FileCategory.Video,
            ".srt" or ".vtt" or ".ass" or ".ssa" or ".sub" => FileCategory.Subtitles,
            _ => FileCategory.Other
        };
    }

    public static string CategoryLabel(FileCategory value) => value switch
    {
        FileCategory.AppPackages => "App packages",
        FileCategory.SiteMetadata => "Archive.org metadata",
        _ => value.ToString()
    };
}

internal static class Display
{
    public static string Bytes(double bytes)
    {
        var (scale, unit) = ByteUnit(bytes);
        return scale == 1 ? $"{bytes:0} {unit}" : $"{bytes / scale:0.##} {unit}";
    }

    public static double RoundDownToWholeByteUnit(double bytes)
    {
        var (scale, _) = ByteUnit(bytes);
        return Math.Floor(bytes / scale) * scale;
    }

    private static (double Scale, string Unit) ByteUnit(double bytes)
    {
        if (bytes < 1_000) return (1, "B");
        if (bytes < 1_000_000) return (1_000, "KB");
        if (bytes < 1_000_000_000) return (1_000_000, "MB");
        return (1_000_000_000, "GB");
    }

    public static string Time(double seconds) => seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds
        ? TimeSpan.FromSeconds(Math.Ceiling(seconds)).ToString(@"hh\:mm\:ss")
        : "—";

    public static string Source(Uri url) => new UriBuilder(url) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri.AbsoluteUri;
    public static string Folder(string path) => string.IsNullOrWhiteSpace(path) ? "" : path.Trim();
}

internal sealed class DownloadRow : INotifyPropertyChanged
{
    private readonly Func<IEnumerable<DownloadFile>> packageSizeFiles;
    private readonly Func<Package, DownloadFile, SavedAccount> accountFor;
    private long? measuredPackageSize;
    private string packageEta = "—";

    public DownloadRow(Package package, DownloadFile file, Func<Package, DownloadFile, SavedAccount> accountFor) =>
        (Package, File, this.accountFor) = (package, file, accountFor);
    public DownloadRow(Package package, Func<IEnumerable<DownloadFile>> packageSizeFiles) =>
        (Package, this.packageSizeFiles) = (package, packageSizeFiles);
    public Package Package { get; }
    public DownloadFile File { get; }
    public bool IsPackage => File == null;
    public string Name => File?.Name ?? Package.Name;
    public string DisplayName => IsPackage ? (Package.Source.IsFile ? Package.Name : $"{Package.Name} ({Package.Source.Host})") : File.Name;
    public string Account => IsPackage ? Package.Account?.Provider ?? "—" : "";
    public bool HasAccount => IsPackage && Package.Account != null;
    public AccountState AccountState => !IsPackage || Package.Account == null ? AccountState.None
        : Package.AccountState == AccountState.None && Package.Account.Status == "Needs attention" ? AccountState.Rejected
        : Package.AccountState;
    public string Destination => IsPackage ? Package.EffectiveDestination : Package.DestinationFor(File);
    public string Size => IsPackage ? GetPackageSize(Package.Started)
        : File.Size is long size ? Display.Bytes(size) : "—";

    public void CapturePackageSize() => GetPackageSize(true);

    private string GetPackageSize(bool capture)
    {
        if (measuredPackageSize is long measured) return Display.Bytes(measured);

        long total = 0;
        bool hasFiles = false;
        bool unknown = false;
        foreach (var file in packageSizeFiles())
        {
            hasFiles = true;
            if (file.Size is long bytes) total += bytes;
            else unknown = true;
        }
        if (capture && hasFiles && !unknown) measuredPackageSize = total;
        return total == 0 && unknown ? "—" : Display.Bytes(total) + (unknown ? "+" : "");
    }
    public long Received => IsPackage ? Package.Files.Sum(f => f.Received) : File.Received;
    public double SpeedValue => IsPackage ? Package.Files.Sum(f => f.Speed) : File.Speed;
    public string Speed => SpeedValue > 0 ? Display.Bytes(SpeedValue) + "/s" : "—";
    public string Connections
    {
        get
        {
            if (!IsPackage)
            {
                int active = File.ActivePayloadConnections;
                return active > 0 || File.State is TransferState.Downloading or TransferState.Stopping ? active.ToString() : "—";
            }

            int total = Package.Files.Sum(file => file.ActivePayloadConnections);
            return total > 0 || Package.Files.Any(file => file.State is TransferState.Downloading or TransferState.Stopping)
                ? total.ToString() : "—";
        }
    }
    public double? FileEtaSeconds
    {
        get
        {
            double speed = File?.Speed ?? 0;
            return speed > 0 && File.Size is long size ? Math.Max(0, size - File.Received) / speed : null;
        }
    }
    public string Eta => IsPackage ? packageEta : FileEtaSeconds is double seconds ? Display.Time(seconds) : "—";

    public double AveragePackageSpeed { get; private set; }

    public void SamplePackageSpeed(double? speed)
    {
        AveragePackageSpeed = speed is double sample
            ? AveragePackageSpeed > 0 ? AveragePackageSpeed + (sample - AveragePackageSpeed) / 5 : sample
            : 0;
    }

    public bool SetPackageEta(string eta)
    {
        if (packageEta == eta) return false;
        packageEta = eta;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Eta)));
        return true;
    }
    public string Loaded => Received > 0 ? Display.Bytes(Received) : "—";
    public double Progress
    {
        get
        {
            if (!IsPackage) return File.State == TransferState.Complete ? 100 : UnverifiedProgress(File.Received, File.Size.GetValueOrDefault());
            var started = Package.Files.Where(f => f.State != TransferState.Ready).ToArray();
            if (started.Length == 0) return 0;
            if (started.All(f => f.State == TransferState.Complete)) return 100;
            return KnownSizeProgress(started);
        }
    }
    internal static double UnverifiedProgress(long received, long size) => size > 0 ? Math.Min(99, received * 100.0 / size) : 0;

    internal static double KnownSizeProgress(IEnumerable<DownloadFile> files)
    {
        long received = 0;
        long size = 0;
        foreach (var file in files)
        {
            if (file.Size is not long bytes || bytes <= 0) continue;
            size += bytes;
            received += Math.Min(file.Received, bytes);
        }
        return UnverifiedProgress(received, size);
    }

    public bool ShowProgress => IsPackage ? Package.Started : File.State != TransferState.Ready;
    public string Status => File != null ? FileStatus(File)
        : Package.Files.Any(f => f.Busy) ? "Downloading"
        : Package.Files.All(f => f.State == TransferState.Complete) ? "Complete"
        : Package.Files.Any(f => f.State == TransferState.Failed) ? "Needs attention"
        : Package.Files.FirstOrDefault(f => f.HasPendingCloudTransfer) is { } pending ? FileStatus(pending)
        : Package.Files.Any(f => f.State == TransferState.Stopped) ? "Stopped" : "Ready";
    private string FileStatus(DownloadFile file)
    {
        if (file.Offline) return "Offline";
        if (file.State != TransferState.Ready) return file.State.ToString();
        if (file.AllDebridFile?.Pending == true) return "Waiting for AllDebrid";
        if (file.RealDebridPendingTorrentId != null) return "Waiting for Real-Debrid";
        if (file.PremiumizeTransferId != null) return "Waiting for Premiumize";
        if (file.TorBoxPending != null || file.TorBoxWebTransferId.HasValue) return "Waiting for TorBox";
        if (file.DisabledByCrawler) return "Disabled";
        return file.RequiresAccount && accountFor?.Invoke(Package, file) == null ? "Account required" : "Ready";
    }
    public string FailureDetails => IsPackage
        ? AccountState switch
        {
            AccountState.Attention => Package.AccountError,
            AccountState.Rejected => Package.Account.CheckError ?? "Check this account in Settings for the latest error details.",
            _ => null
        }
        : File.State == TransferState.Failed ? File.Error : null;
    public string ExpandLabel => Package.Expanded ? "▾" : "▸";
    public event PropertyChangedEventHandler PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

internal sealed record CloudTransferResult(string Id, string Error, IReadOnlyList<DownloadFile> Files);

internal sealed record MetalinkPieces(long Length, string[] Hashes)
{
    public MetalinkPieces() : this(0, null) { }
}

internal sealed record UsenetFile(string AccountName, string[] Articles, string[] Groups, string Provider = null, string Crc32 = null)
{
    public UsenetFile() : this(null, null, null) { }
    public long PostedAt { get; init; }
}

internal sealed record BandcampTrack(long Id, string Format)
{
    public BandcampTrack() : this(0, null) { }
}

internal sealed record BestDebridFile(string AccountName, Uri Delivery)
{
    public BestDebridFile() : this(null, null) { }
    public string ProtectedPassword { get; init; }
}

internal sealed record BentBoxFile(string AccountName, string AssetIdentity)
{
    public BentBoxFile() : this(null, null) { }
}

internal sealed record BilibiliFile(string Video, long Cid, long Quality, int Index, int Segments)
{
    public BilibiliFile() : this(null, 0, 0, 0, 0) { }
}
