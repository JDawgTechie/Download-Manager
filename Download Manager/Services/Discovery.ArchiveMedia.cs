using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static IReadOnlyList<Package> ArchiveItemPackages(Package files, Dictionary<string, object> metadata,
        string identifier, string path, bool downloadPage, ArchiveOrgSettings options)
    {
        if (path.Length > 0 || options.PlaylistMode == ArchivePlaylistMode.FilesOnly)
            return new[] { files };

        var item = Map(metadata, "metadata");
        string mediaType = Get(item, "mediatype");
        bool restrictedVideo = mediaType == "movies" && IsArchiveFlagSet(Get(item, "access-restricted-item"));
        if (options.PlaylistMode == ArchivePlaylistMode.Auto && downloadPage && !restrictedVideo)
            return new[] { files };

        var playlist = new Package
        {
            Name = files.Name + " - playlist", Source = files.Source, Destination = files.Destination, Account = files.Account
        };
        var all = new Package { Name = files.Name, Source = files.Source };
        ReadArchive(all, metadata, identifier, "", new ArchiveOrgSettings());
        int filePathStart = ("/download/" + Uri.EscapeDataString(identifier) + "/").Length;
        var fileByName = all.Files.GroupBy(file => Uri.UnescapeDataString(file.Url.AbsolutePath.Substring(filePathStart)), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var metadataFiles = ArchiveMetadataFiles(metadata).ToArray();
        if (mediaType == "movies" && fileByName.TryGetValue(identifier + ".mp4", out var mp4))
        {
            var original = metadataFiles.FirstOrDefault(row => Get(row, "source") == "original" && Get(row, "length") != null);
            var derivative = metadataFiles.FirstOrDefault(row => Get(row, "name") == identifier + ".mp4");
            double duration = 0;
            if (!double.TryParse(Get(original, "length"), NumberStyles.Float, CultureInfo.InvariantCulture, out duration) || duration <= 0)
                double.TryParse(Get(derivative, "length"), NumberStyles.Float, CultureInfo.InvariantCulture, out duration);
            if (duration > 0 && duration <= int.MaxValue)
            {
                int count = (int)Math.Ceiling(duration / 60);
                int digits = count.ToString(CultureInfo.InvariantCulture).Length;
                for (int i = 0; i < count; i++)
                {
                    long start = i * 60L;
                    playlist.Files.Add(new DownloadFile
                    {
                        Name = identifier + "_" + i.ToString("D" + digits, CultureInfo.InvariantCulture) + ".mp4",
                        Url = new UriBuilder(mp4.Url) { Query = $"t={start}/{start + 60}&ignore=x.mp4" }.Uri,
                        Category = FileCategory.Video,
                        RequiresAccount = mp4.RequiresAccount
                    });
                }
            }
        }
        else
        {
            AddArchiveAudioTracks(playlist, fileByName, metadataFiles, options);
        }

        if (playlist.Files.Count == 0) return new[] { files };
        if (options.PlaylistMode == ArchivePlaylistMode.PlaylistOnly ||
            options.PlaylistMode == ArchivePlaylistMode.Auto && restrictedVideo)
            return new[] { playlist };
        return new[] { files, playlist };
    }

    private static IEnumerable<Dictionary<string, object>> ArchiveMetadataFiles(Dictionary<string, object> metadata) =>
        metadata.TryGetValue("files", out object raw) && raw is System.Collections.IEnumerable entries
            ? entries.OfType<Dictionary<string, object>>().Where(row => !IsArchiveFlagSet(Get(row, "old_version")))
            : Enumerable.Empty<Dictionary<string, object>>();

    private static void AddArchiveAudioTracks(Package playlist, Dictionary<string, DownloadFile> files,
        Dictionary<string, object>[] metadata, ArchiveOrgSettings options)
    {
        var tracks = metadata.Where(row => Get(row, "format")?.IndexOf("MP3", StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
        var details = metadata.Where(row => !string.IsNullOrEmpty(Get(row, "name")))
            .ToLookup(row => WebUtility.HtmlDecode(Get(row, "name")), StringComparer.Ordinal);
        bool originalsOnly = options.FileTypes?.Count == 1 && options.FileTypes[0] == ArchiveFileType.Original;
        int digits = tracks.Length.ToString(CultureInfo.InvariantCulture).Length;
        for (int i = 0; i < tracks.Length; i++)
        {
            string name = WebUtility.HtmlDecode(Get(tracks[i], "name"));
            string original = WebUtility.HtmlDecode(Get(tracks[i], "original"));
            string[] sources = original == null ? new[] { name } :
                originalsOnly ? new[] { original } : new[] { original, name };
            foreach (string source in sources.Distinct(StringComparer.Ordinal))
            {
                if (source == null || !files.TryGetValue(source, out var file)) continue;
                var entry = details[source].FirstOrDefault();
                string trackTitle = Get(entry, "title") ?? Path.GetFileNameWithoutExtension(file.Name);
                string artist = Get(entry, "artist");
                string numberedName = (i + 1).ToString("D" + digits, CultureInfo.InvariantCulture) + "." + trackTitle +
                    (string.IsNullOrWhiteSpace(artist) ? "" : " - " + artist) + FileNames.Extension(file.Name);
                playlist.Files.Add(new DownloadFile
                {
                    Name = options.OriginalPlaylistFilenames ? file.Name : FileNames.Safe(numberedName),
                    Url = file.Url, Size = file.Size, Checksum = file.Checksum, Category = FileCategory.Audio,
                    RequiresAccount = file.RequiresAccount
                });
            }
        }
    }
}
