using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal static class ResumeQueue
{
    internal static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Download Manager", "Resume Queue");
    private const int MaximumJobJsonLength = 8 * 1024 * 1024;

    internal static void Save(Package package, DownloadFile file, string folder, string publishing = null, string input = null)
    {
        var verified = input == null ? null : new FileInfo(input);
        var job = new Job
        {
            PackageName = package.Name, Source = package.Source, PackageIdentity = package.QueueIdentity,
            Folder = folder, PartialFolder = file.ResumeFolder, File = file, Publishing = publishing, Input = input,
            PublishingLength = verified?.Length, PublishingWriteTicks = verified?.LastWriteTimeUtc.Ticks,
            PackageDestination = package.Destination, PackageUsesSubfolder = package.UseSubfolder
        };
        Directory.CreateDirectory(DirectoryPath);
        byte[] json = Encoding.UTF8.GetBytes(new JavaScriptSerializer { MaxJsonLength = MaximumJobJsonLength }.Serialize(job));
        WriteAtomic(JobPath(file.ResumeId), ProtectedData.Protect(json, null, DataProtectionScope.CurrentUser));
    }

    internal static IEnumerable<Job> Load()
    {
        if (!Directory.Exists(DirectoryPath)) yield break;
        string[] paths;
        try { paths = Directory.GetFiles(DirectoryPath, "*.job*"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }

        var ids = paths.Select(Path.GetFileName).Where(name => name.EndsWith(".job", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".job.tmp", StringComparison.OrdinalIgnoreCase))
            .Select(name => name.Substring(0, name.IndexOf('.'))).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (string id in ids)
        {
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            Job job;
            try
            {
                using var locked = Lock(id);
                string path = JobPath(id);
                bool pending = !File.Exists(path);
                string record = pending ? path + ".tmp" : path;
                var info = new FileInfo(record);
                if (!info.Exists || info.Length > MaximumJobJsonLength * 4L + 65536 ||
                    (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                byte[] data = ProtectedData.Unprotect(File.ReadAllBytes(record), null, DataProtectionScope.CurrentUser);
                job = new JavaScriptSerializer { MaxJsonLength = MaximumJobJsonLength }.Deserialize<Job>(Encoding.UTF8.GetString(data));
                if (job?.File == null || string.IsNullOrEmpty(job.Folder) ||
                    string.IsNullOrEmpty(job.PartialFolder)) continue;
                if (job.File.Url == null || job.Source == null)
                {
                    var restored = Discovery.ReadSavedAbstreamJobAddress(job.File, job.Source) ??
                        Discovery.ReadSavedAdultEmpireJobAddress(job.File, job.Source) ??
                        Discovery.ReadSavedArchiveJobAddress(job.File, job.Source) ??
                        Discovery.ReadSavedUsenetJobAddress(job.File, job.Source) ??
                        Discovery.ReadSavedFilemailJobAddress(job.File, job.Source) ??
                        Discovery.ReadSavedFileTransferIoJobAddress(job.File, job.Source) ??
                        Discovery.ReadSavedHightailJobAddress(job.File, job.Source) ??
                        Discovery.ReadSavedIcloudJobAddress(job.File, job.Source) ??
                        Discovery.ReadSavedOneDriveJobAddress(job.File) ??
                        Discovery.ReadSavedYoutubeJobAddress(job.File, job.Source) ??
                        Discovery.ReadSavedDirectJobAddress(job.File);
                    if (restored == null) continue;
                    job.File.Url ??= restored;
                    job.Source ??= restored;
                }
                job.File.ResumeId = id;
                job.File.ResumeFolder = job.PartialFolder;
                if (pending) File.Move(record, path);
                if (WasPublished(job))
                {
                    CompletePublication(job.File, job.Input);
                    continue;
                }
                job.File.State = job.File.HasPendingCloudTransfer ? TransferState.Ready : TransferState.Stopped;
                job.File.Speed = 0;
                job.File.Error = null;
                job.File.Received = Transfers.SavedBytes(job.File);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or
                ArgumentException or InvalidOperationException or FormatException) { continue; }
            yield return job;
        }
    }

    internal static string PartialPath(DownloadFile file) =>
        Path.Combine(file.ResumeFolder, ".download-manager-" + file.ResumeId + ".part");

    internal static string EnginePath(DownloadFile file) =>
        Path.Combine(file.ResumeFolder, ".download-manager-engine-" + file.ResumeId);

    internal static IDisposable Lock(DownloadFile file) => Lock(file.ResumeId);

    private static IDisposable Lock(string id)
    {
        Directory.CreateDirectory(DirectoryPath);
        return new FileStream(JobPath(id) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 4096, FileOptions.DeleteOnClose);
    }

    private static bool WasPublished(Job job)
    {
        if (job.Publishing == null || job.Input == null || File.Exists(job.Input)) return false;
        var output = new FileInfo(job.Publishing);
        string input = Path.GetFullPath(job.Input);
        string partial = Path.GetFullPath(PartialPath(job.File));
        bool knownInput = string.Equals(input, partial, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(input, partial + ".verified", StringComparison.OrdinalIgnoreCase) ||
            job.File.EngineLink != null && string.Equals(Path.GetDirectoryName(input),
                Path.GetFullPath(EnginePath(job.File)), StringComparison.OrdinalIgnoreCase);
        return knownInput && string.Equals(output.FullName, Path.GetFullPath(Path.Combine(job.Folder, output.Name)),
                StringComparison.OrdinalIgnoreCase) &&
            output.Exists && (output.Attributes & FileAttributes.ReparsePoint) == 0 &&
            (job.PublishingLength == null || output.Length == job.PublishingLength) &&
            (job.PublishingWriteTicks == null || output.LastWriteTimeUtc.Ticks == job.PublishingWriteTicks);
    }

    internal static void CompletePublication(DownloadFile file, string input)
    {
        try
        {
            string partial = PartialPath(file);
            if (file.EngineLink != null || file.ImportedEngineCheckpoint) DeleteEngineStage(file);
            if (Directory.Exists(file.ResumeFolder))
            {
                if (string.Equals(input, partial + ".verified", StringComparison.OrdinalIgnoreCase)) File.Delete(partial);
                if (file.EngineLink == null)
                {
                    File.Delete(partial + ".json.tmp");
                    File.Delete(partial + ".json");
                }
                if (file.HasSegmentedMedia) DeleteCheckpoint(partial + ".hls.json");
                if (file.Usenet != null) DeleteCheckpoint(partial + Transfers.UsenetCheckpointSuffix);
                if (file.FireFile != null)
                {
                    File.Delete(partial + ".firefile.json");
                    File.Delete(partial + ".firefile");
                }
            }
            Forget(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static void Forget(DownloadFile file)
    {
        if (file.ResumeId != null)
        {
            string path = JobPath(file.ResumeId);
            File.Delete(path + ".tmp");
            File.Delete(path);
        }
        Discovery.ForgetDailyLeechDraft(file);
    }

    internal static void Discard(DownloadFile file)
    {
        if (file.ResumeId == null) return;
        using var locked = Lock(file);
        if (file.EngineLink != null || file.ImportedEngineCheckpoint)
            DeleteEngineStage(file);
        if (file.EngineLink == null && Directory.Exists(file.ResumeFolder))
        {
            File.Delete(PartialPath(file));
            File.Delete(PartialPath(file) + ".json.tmp");
            File.Delete(PartialPath(file) + ".json");
            if (file.MegaPublicFile || file.Hls != null || file.ConvertArdSubtitle) File.Delete(PartialPath(file) + ".verified");
            if (file.HasSegmentedMedia) DeleteCheckpoint(PartialPath(file) + ".hls.json");
            if (file.Usenet != null) DeleteCheckpoint(PartialPath(file) + Transfers.UsenetCheckpointSuffix);
        }
        Forget(file);
    }

    internal static void DeleteEngineStage(DownloadFile file)
    {
        if (!Guid.TryParseExact(file.ResumeId, "N", out _)) throw new IOException("Invalid plug-in staging folder.");
        string stage = EnginePath(file);
        if (!Directory.Exists(stage)) return;
        bool reparsePoint = (File.GetAttributes(stage) & FileAttributes.ReparsePoint) != 0;
        Directory.Delete(stage, recursive: !reparsePoint);
    }

    internal static void DeleteCheckpoint(string path)
    {
        File.Delete(path + ".tmp");
        File.Delete(path);
    }

    internal static void WriteAtomic(string path, byte[] contents)
    {
        string temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(contents, 0, contents.Length);
            stream.Flush(true);
        }
        if (File.Exists(path)) File.Replace(temporary, path, null);
        else File.Move(temporary, path);
    }

    private static string JobPath(string id) => Path.Combine(DirectoryPath, id + ".job");

    internal sealed class Job
    {
        public Job() { }
        public string PackageName { get; set; }
        public Uri Source { get; set; }
        public string PackageIdentity { get; set; }
        public string Folder { get; set; }
        public string PartialFolder { get; set; }
        public DownloadFile File { get; set; }
        public string Publishing { get; set; }
        public string Input { get; set; }
        public long? PublishingLength { get; set; }
        public long? PublishingWriteTicks { get; set; }
        public string PackageDestination { get; set; }
        public bool PackageUsesSubfolder { get; set; }
    }
}
