using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Transfers
{
    private const long MinimumChunkBytes = 4_000_000;
    private const long MinimumUnadvertisedRangeBytes = 64 * 1024;
    private const long ResumeCheckpointBytes = 16 * 1024 * 1024;

    private async Task<long> UnpackWeTransferFile(string partial, string destination, WeTransferDownload selection,
        IProgress<(long, long?, double, bool)> progress, CancellationToken token)
    {
        using var input = File.OpenRead(partial);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        var entries = archive.Entries.Where(entry => entry.Name.Length > 0).Take(2).ToArray();
        if (entries.Length != 1 || entries[0].Name != selection.OriginalName || entries[0].Length != selection.OriginalSize)
            throw new InvalidDataException("The WeTransfer archive does not contain the selected file.");

        TryDelete(destination);
        using var content = entries[0].Open();
        return await CopyVerified(content, destination, selection.OriginalSize, selection.OriginalChecksum, progress, token);
    }

    private async Task<long> DownloadHttp(DownloadFile file, string partial, SavedAccount account, int chunks,
        IProgress<(long, long?, double, bool)> progress, IProgress<AccountTransferStatus> accountStatus,
        Action<string> activity, CancellationToken token, Work work)
    {
        if (file.FireFile != null) return await DownloadFireFile(file, partial, chunks, progress, accountStatus, activity, token, work);
        long bytes = await DownloadHttpContent(file, partial, account, chunks, progress, accountStatus, activity, token, work);
        if (file.FilemailArchive == true || Discovery.IsFilebinZip(file.Url) || Discovery.IsMailCloudArchive(file.Url))
        {
            using var input = File.OpenRead(partial);
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            if (zip.Entries.Count == 0) throw new InvalidDataException("The download service returned an empty ZIP archive.");
        }
        return bytes;
    }

    private async Task<long> DownloadHttpContent(DownloadFile file, string partial, SavedAccount account, int chunks,
        IProgress<(long, long?, double, bool)> progress, IProgress<AccountTransferStatus> accountStatus,
        Action<string> activity, CancellationToken token, Work work, string contentTag = null, Uri mirror = null)
    {
        RecoverHttpReplacement(partial);
        long? expected = file.HasEstimatedSize ? null : file.Size;
        bool canResume = file.HttpPolicy?.Resume != false;
        bool probeRanges = file.BookPage == null && file.HttpPolicy?.UsePost != true &&
            (chunks > 1 || (file.SwissTransferFile == null && file.HttpPolicy?.ProbeRanges != false));
        var saved = canResume ? ReadResumeMap(partial, commitPending: true) : null;
        if (saved != null && saved.FtpModifiedTicks == null && string.Equals(saved.Checksum, file.Checksum, StringComparison.OrdinalIgnoreCase) &&
            (contentTag == null || contentTag == saved.Tag) &&
            (!expected.HasValue || expected == saved.Total))
        {
            activity($"Resuming from {Display.Bytes(saved.Written.Sum())} saved.");
            long rangeLength = saved.Total / saved.Written.Length;
            int unfinishedRanges = saved.Written.Where((written, index) => written <
                (index == saved.Written.Length - 1 ? saved.Total - index * rangeLength : rangeLength)).Count();
            if (unfinishedRanges < chunks)
                activity($"The saved download has {unfinishedRanges} unfinished file ranges.");
            try
            {
                return await DownloadChunks(file, partial, account, saved, chunks, progress, accountStatus, activity, token, work);
            }
            catch (HttpRangeIntegrityException) when (!token.IsCancellationRequested)
            {
                return await ReplaceRejectedHttpPartial(file, partial, account, progress, accountStatus, activity, token, work,
                    "The resumed file failed verification.");
            }
            catch (RangeRejectedException) when (!token.IsCancellationRequested)
            {
                if (saved.Written.Any(written => written > 0))
                    return await ReplaceRejectedHttpPartial(file, partial, account, progress, accountStatus, activity, token, work);
                work.ObservedConnections.Clear();
                activity("The server no longer accepts the saved ranges. Checking the current file.");
            }
        }
        ResetPartial(partial);
        if (canResume && probeRanges)
        {
            long? length = null;
            EntityTagHeaderValue validator = null;
            activity($"Checking whether {file.Url.Host} supports file ranges.");
            using (var connection = new Connection(this))
            using (var probe = await discovery.OpenHttp(file, account, accountStatus.Report, token, new RangeHeaderValue(0, 0), activity: activity))
            {
                if (probe.StatusCode == HttpStatusCode.OK)
                {
                    activity("The server returned the whole file to the range probe. Downloading it on one connection.");
                    return await ReadWholeFile(probe, file, partial, progress, token, work);
                }

                if (!RangeWasRejected(probe))
                {
                    probe.EnsureSuccessStatusCode();
                    var range = probe.Content.Headers.ContentRange;
                    length = range?.Length;
                    if (length == null || !MatchesRange(probe, 0, 0, length.Value) ||
                        (expected.HasValue && expected != length))
                        length = null;
                    if (probe.Headers.ETag is { IsWeak: false } tag) validator = tag;
                    if (contentTag != null) validator = EntityTagHeaderValue.Parse(contentTag);
                }
            }

            if (length is long total && total > 0 &&
                (validator != null || CanVerifyChecksum(file.Checksum)))
            {
                int count = (int)Math.Max(1, Math.Min(chunks, total / MinimumChunkBytes));
                var map = new ResumeMap
                {
                    Total = total, Tag = validator?.ToString(), Checksum = file.Checksum, Written = new long[count],
                    Origin = mirror?.AbsoluteUri
                };
                using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.SetLength(total);
                    output.Flush(true);
                }
                SaveResumeMap(partial, map);
                try
                {
                    activity(count == 1 ? "Requesting a resumable file stream." : $"Requesting {count} resumable file ranges.");
                    return await DownloadChunks(file, partial, account, map, chunks, progress, accountStatus, activity, token, work);
                }
                catch (HttpRangeIntegrityException error)
                {
                    throw new InvalidDataException(error.Message, error);
                }
                catch (RangeRejectedException) when (!token.IsCancellationRequested)
                {
                    if (map.Written.Any(written => written > 0))
                        return await ReplaceRejectedHttpPartial(file, partial, account, progress, accountStatus, activity, token, work);
                    work.ObservedConnections.Clear();
                    activity("The server rejected a file range. Requesting the full file.");
                    ResetPartial(partial);
                    progress.Report((0, file.Size, 0, false));
                }
            }
            else if (length is > 0)
                activity("The range response had no usable file validator or checksum. Downloading on one connection.");
        }

        using var wholeConnection = new Connection(this);
        activity($"Requesting the full file from {file.Url.Host}.");
        using var response = await discovery.OpenHttp(file, account, accountStatus.Report, token, activity: activity);
        return await ReadWholeFile(response, file, partial, progress, token, work, checkpointFullResponse: canResume && !probeRanges);
    }

    private async Task<long> ReplaceRejectedHttpPartial(DownloadFile file, string partial, SavedAccount account,
        IProgress<(long, long?, double, bool)> progress, IProgress<AccountTransferStatus> accountStatus,
        Action<string> activity, CancellationToken token, Work work, string reason = "The server rejected a file range.")
    {
        work.ObservedConnections.Clear();
        string replacement = partial + ".retry";
        string mapPath = partial + ".json";
        activity(reason + " Keeping the saved bytes while requesting the full file.");
        progress.Report((0, file.Size, 0, false));
        try
        {
            using var connection = new Connection(this);
            using var response = await discovery.OpenHttp(file, account, accountStatus.Report, token, activity: activity);
            long bytes = await ReadWholeFile(response, file, replacement, progress, token, work);
            token.ThrowIfCancellationRequested();
            File.Move(mapPath, mapPath + ".retry");
            File.Replace(replacement, partial, null);
            return bytes;
        }
        catch (InvalidDataException error)
        {
            throw new HttpReplacementIntegrityException(error);
        }
        finally { RecoverHttpReplacement(partial); }
    }

    private static void RecoverHttpReplacement(string partial)
    {
        string replacement = partial + ".retry";
        string map = partial + ".json";
        string backup = map + ".retry";
        if (File.Exists(backup))
        {
            if (File.Exists(replacement) && !File.Exists(map)) File.Move(backup, map);
            else File.Delete(backup);
        }
        File.Delete(replacement);
    }

    private sealed class HttpReplacementIntegrityException(InvalidDataException error) :
        IOException("The replacement file could not be verified. The saved download is still available.", error);

    private async Task<long> ReadWholeFile(HttpResponseMessage response, DownloadFile file, string partial,
        IProgress<(long, long?, double, bool)> progress, CancellationToken token, Work work, bool checkpointFullResponse = false)
    {
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.PartialContent) throw new InvalidDataException("The server returned only part of the file.");
        if (Discovery.IsUnexpectedHtml(response, file)) throw new InvalidDataException("The server returned a web page instead of the file.");
        if (file.BookPage != null && response.Headers.Contains("X-Obfuscate"))
            throw new InvalidDataException("Archive.org returned a protected book page. This page cannot be saved as an image yet.");
        using var stream = await response.Content.ReadAsStreamAsync();
        long? expected = (file.HasEstimatedSize ? null : file.Size) ?? response.Content.Headers.ContentLength;
        ResumeMap map = null;
        if (checkpointFullResponse && expected is > 0 && response.Content.Headers.ContentLength == expected &&
            response.Headers.AcceptRanges.Contains("bytes", StringComparer.OrdinalIgnoreCase))
        {
            string tag = response.Headers.ETag is { IsWeak: false } validator ? validator.ToString() : null;
            if (tag != null || CanVerifyChecksum(file.Checksum))
                map = new ResumeMap { Total = expected.Value, Tag = tag, Checksum = file.Checksum, Written = new long[1] };
        }
        return await CopyVerified(stream, partial, expected, file.Checksum, progress, token, map, work);
    }

    private async Task<long> DownloadChunks(DownloadFile file, string partial, SavedAccount account, ResumeMap map, int connectionLimit,
        IProgress<(long, long?, double, bool)> progress,
        IProgress<AccountTransferStatus> accountStatus, Action<string> activity, CancellationToken token, Work work)
    {
        int count = map.Written.Length;
        long total = map.Total;
        var validator = map.Tag == null ? null : EntityTagHeaderValue.Parse(map.Tag);
        using var group = CancellationTokenSource.CreateLinkedTokenSource(token);
        ExceptionDispatchInfo failure = null;
        var clock = Stopwatch.StartNew();
        var progressLock = new object();
        var originalRanges = (long[])map.Written.Clone();
        long received = originalRanges.Sum();
        long lastBytes = received;
        double lastUpdate = 0;
        progress.Report((received, total, 0, false));

        void RecordBytes(int size)
        {
            lock (progressLock)
            {
                received += size;
                double elapsed = clock.Elapsed.TotalSeconds;
                if (elapsed - lastUpdate < .20) return;
                progress.Report((received, total, (received - lastBytes) / (elapsed - lastUpdate), false));
                lastBytes = received;
                lastUpdate = elapsed;
            }
        }

        async Task DownloadChunk(int index, long start, long end)
        {
            long written = map.Written[index];
            start += written;
            if (start > end) return;
            try
            {
                while (start <= end)
                {
                    using var connection = new Connection(this);
                    using var response = await discovery.OpenHttp(file, account, accountStatus.Report, group.Token,
                        new RangeHeaderValue(start, end), validator, activity, reportSuccess: false);
                    if (response.StatusCode == HttpStatusCode.OK || RangeWasRejected(response))
                        throw new RangeRejectedException();
                    response.EnsureSuccessStatusCode();

                    long returnedEnd = response.Content.Headers.ContentRange?.To ?? end;
                    if (returnedEnd < start || returnedEnd > end || !MatchesRange(response, start, returnedEnd, total) ||
                        returnedEnd != end && file.HttpPolicy?.AcceptShortRanges != true && returnedEnd - start + 1 < MinimumUnadvertisedRangeBytes ||
                        Discovery.IsUnexpectedHtml(response, file) ||
                        validator != null && response.Headers.ETag != null && !validator.Equals(response.Headers.ETag))
                        throw new RangeRejectedException();

                    using var input = await response.Content.ReadAsStreamAsync();
                    using var output = new FileStream(partial, FileMode.Open, FileAccess.Write, FileShare.Write, 65536,
                        FileOptions.Asynchronous | FileOptions.RandomAccess);
                    output.Position = start;

                    void Checkpoint()
                    {
                        if (written == map.Written[index]) return;
                        output.Flush(true);
                        lock (progressLock)
                        {
                            map.Written[index] = written;
                            SaveResumeMap(partial, map);
                        }
                    }

                    try
                    {
                        using var payload = work.ReadPayload();
                        await CopyBytes(input, output, returnedEnd - start + 1, (_, size, _) =>
                        {
                            written += size;
                            RecordBytes(size);
                            if (written - map.Written[index] >= ResumeCheckpointBytes) Checkpoint();
                        }, group.Token);
                    }
                    finally { Checkpoint(); }
                    start = returnedEnd + 1;
                }
            }
            catch (Exception ex)
            {
                if (Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(ex), null) == null)
                    group.Cancel();
            }
        }

        long partLength = total / count;
        int next = -1;
        async Task DownloadRanges()
        {
            while (!group.IsCancellationRequested)
            {
                int index = Interlocked.Increment(ref next);
                if (index >= count) return;
                long start = index * partLength;
                long end = index == count - 1 ? total - 1 : start + partLength - 1;
                await DownloadChunk(index, start, end);
            }
        }
        var tasks = new Task[Math.Min(count, connectionLimit)];
        for (int index = 0; index < tasks.Length; index++) tasks[index] = DownloadRanges();
        await Task.WhenAll(tasks);
        token.ThrowIfCancellationRequested();
        failure?.Throw();

        progress.Report((received, total, 0, true));
        try
        {
            if (received != total)
                throw new InvalidDataException($"Size check failed. {DescribeReceivedBytes(received, total)}");
            await VerifySavedFile(partial, total, file.Checksum, token);
        }
        catch (InvalidDataException error)
        {
            if (originalRanges.Any(written => written > 0))
            {
                map.Written = originalRanges;
                SaveResumeMap(partial, map);
                throw new HttpRangeIntegrityException(error);
            }
            ResetPartial(partial);
            throw;
        }
        return total;
    }

    private sealed class HttpRangeIntegrityException(InvalidDataException error) : IOException(error.Message, error);

    private static async Task VerifySavedFile(string partial, long total, string checksum, CancellationToken token)
    {
        using var verified = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (verified.Length != total)
            throw new InvalidDataException($"Size check failed. {DescribeReceivedBytes(verified.Length, total)}");

        using var hash = CreateChecksum(checksum);
        if (hash == null) return;
        var buffer = new byte[65536];
        int size;
        while ((size = await verified.ReadAsync(buffer, 0, buffer.Length, token)) > 0)
            hash.TransformBlock(buffer, 0, size, null, 0);
        VerifyChecksum(hash, checksum, total);
    }

    internal static long SavedBytes(DownloadFile file)
    {
        if (file.ResumeId == null) return 0;
        if (file.EngineLink == null)
        {
            string partial = ResumeQueue.PartialPath(file);
            if (file.Usenet != null) return ReadUsenetCheckpoint(partial, file.Usenet)?.Bytes ?? 0;
            if (file.MetalinkPieces != null)
            {
                var pieces = ReadMetalinkPieces(partial, file);
                return pieces.HasValue ? MetalinkVerifiedBytes(pieces.Value.Total, file.MetalinkPieces.Length, pieces.Value.Verified) : 0;
            }
            return file.HasSegmentedMedia ? ReadSegmentCheckpoint(partial)?.Bytes ?? 0 : ReadResumeMap(partial)?.Written.Sum() ?? 0;
        }
        var state = ReadLegacyCheckpoint(ResumeQueue.EnginePath(file));
        return state != null && state.Bytes > 0 && state.Bytes <= state.Size ? state.Bytes : 0;
    }

    private static ResumeMap ReadResumeMap(string partial, bool commitPending = false)
    {
        if (!File.Exists(partial)) return null;
        try
        {
            string path = partial + ".json";
            bool pending = !File.Exists(path);
            if (pending && File.Exists(path + ".retry")) return null;
            string record = pending ? path + ".tmp" : path;
            var info = new FileInfo(record);
            if (!info.Exists || info.Length > 16384 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            var map = new JavaScriptSerializer().Deserialize<ResumeMap>(File.ReadAllText(record));
            if (map?.Written == null || map.Total <= 0 || map.Written.Length < 1 ||
                map.Written.Length > AppSettings.MaximumChunksPerDownload || map.Total < map.Written.Length) return null;
            long length = new FileInfo(partial).Length;
            if (map.FtpModifiedTicks.HasValue)
            {
                if (map.Written.Length != 1 || length > map.Total || map.Written[0] < 0 ||
                    map.Written[0] > length || map.FtpModifiedTicks < 0 ||
                    map.FtpModifiedTicks == 0 && !CanVerifyChecksum(map.Checksum) ||
                    !Uri.TryCreate(map.Origin, UriKind.Absolute, out var ftp) || ftp.Scheme != Uri.UriSchemeFtp) return null;
            }
            else
            {
                if (length != map.Total || map.Tag != null && (!EntityTagHeaderValue.TryParse(map.Tag, out var tag) || tag.IsWeak) ||
                    map.Tag == null && !CanVerifyChecksum(map.Checksum)) return null;
                long part = map.Total / map.Written.Length;
                for (int i = 0; i < map.Written.Length; i++)
                    if (map.Written[i] < 0 || map.Written[i] > (i == map.Written.Length - 1 ? map.Total - i * part : part)) return null;
            }
            if (pending && commitPending) File.Move(record, path);
            return map;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return null; }
    }

    private static void SaveResumeMap(string partial, ResumeMap map) =>
        ResumeQueue.WriteAtomic(partial + ".json", Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(map)));

    private static void ResetPartial(string partial)
    {
        File.Delete(partial + ".json.tmp");
        File.Delete(partial + ".json");
        File.Delete(partial);
    }

    private sealed class ResumeMap
    {
        public ResumeMap() { }
        public long Total { get; set; }
        public string Tag { get; set; }
        public string Checksum { get; set; }
        public string Origin { get; set; }
        public long? FtpModifiedTicks { get; set; }
        public bool FtpUseTls { get; set; }
        public long[] Written { get; set; }
    }

    private static bool RangeWasRejected(HttpResponseMessage response) =>
        response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestedRangeNotSatisfiable;

    private static bool MatchesRange(HttpResponseMessage response, long start, long end, long total)
    {
        var range = response.Content.Headers.ContentRange;
        return response.StatusCode == HttpStatusCode.PartialContent && range != null &&
            range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) &&
            range.From == start && range.To == end && range.Length == total &&
            response.Content.Headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase)) &&
            (response.Content.Headers.ContentLength == null || response.Content.Headers.ContentLength == end - start + 1);
    }

    private sealed class RangeRejectedException : Exception { }
}
