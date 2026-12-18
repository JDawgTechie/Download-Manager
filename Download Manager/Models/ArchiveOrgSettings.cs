namespace DownloadManager;

public enum ArchiveFileType
{
    Original, Derivative, Metadata, Torrent, Thumbnail, Cover, Spectrogram, Peaks
}

public enum ArchiveBookMode { PreferFiles, FilesAndPages, PagesOnly }

public enum ArchivePlaylistMode { Auto, PlaylistOnly, PlaylistAndFiles, FilesOnly }

public sealed class ArchiveOrgSettings
{
    public List<ArchiveFileType> FileTypes { get; set; } =
        Enum.GetValues(typeof(ArchiveFileType)).Cast<ArchiveFileType>().ToList();
    public bool SkipDeselectedTypes { get; set; }
    public bool MissingPathIsOffline { get; set; }
    public bool FlattenSingleFile { get; set; }
    public ArchivePlaylistMode PlaylistMode { get; set; }
    public bool OriginalPlaylistFilenames { get; set; }
    public ArchiveBookMode BookMode { get; set; }
    public int BookImageQuality { get; set; }
    public bool ShowUnavailableBookPagesOnline { get; set; }
    public int SearchResultLimit { get; set; } = 100;

    internal ArchiveOrgSettings Copy()
    {
        var copy = (ArchiveOrgSettings)MemberwiseClone();
        copy.FileTypes = FileTypes?.ToList() ?? new ArchiveOrgSettings().FileTypes;
        return copy;
    }

    internal static string Label(ArchiveFileType type) => type switch
    {
        ArchiveFileType.Original => "Original files",
        ArchiveFileType.Derivative => "Derivatives and transcoded audio or video",
        ArchiveFileType.Metadata => "Metadata files",
        ArchiveFileType.Torrent => "Torrent metadata",
        ArchiveFileType.Thumbnail => "Thumbnails",
        ArchiveFileType.Cover => "Decorative covers",
        ArchiveFileType.Spectrogram => "Spectrograms",
        ArchiveFileType.Peaks => "Columbia Peaks audio fingerprints",
        _ => type.ToString()
    };
}
