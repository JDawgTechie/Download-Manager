using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Transfers
{
    private static async Task<(string Path, long Size, string Name)?> ReadCompletedEngineFile(DownloadFile file, CancellationToken token)
    {
        if (file.EngineLink == null) return null;
        string stage = Path.GetFullPath(ResumeQueue.EnginePath(file));
        string marker = Path.Combine(stage, ".completed.json");
        string checksum = Discovery.ReadQueuedChecksum(file);
        if (File.Exists(marker)) return await ReadLegacyCompletion(file, stage, marker, checksum, token);

        string pending = marker + ".tmp";
        if (CanVerifyChecksum(checksum) && File.Exists(pending))
        {
            try { return await ReadLegacyCompletion(file, stage, pending, checksum, token); }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
        }
        return await ReadFullyWrittenEngineFile(file, stage, checksum, token);
    }

    private static async Task<(string Path, long Size, string Name)> ReadLegacyCompletion(
        DownloadFile file, string stage, string marker, string checksum, CancellationToken token)
    {
        if ((File.GetAttributes(stage) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0 || new FileInfo(marker).Length > 8192)
            throw new InvalidDataException("The saved download completion record is invalid.");

        LegacyCompletion completion;
        try { completion = new JavaScriptSerializer().Deserialize<LegacyCompletion>(File.ReadAllText(marker)); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException("The saved download completion record is invalid.", error);
        }
        if (string.IsNullOrEmpty(completion?.Path) || !Path.IsPathRooted(completion.Path) || completion.Size is not >= 0)
            throw new InvalidDataException("The saved download completion record is invalid.");

        string path = Path.GetFullPath(completion.Path);
        string name = Path.GetFileName(path);
        if (!string.Equals(Path.GetDirectoryName(path), stage, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(path, completion.Path, StringComparison.OrdinalIgnoreCase) || !IsLegacyOutputName(name) ||
            !File.Exists(path) || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("The completed file is missing or outside its staging folder.");

        long bytes = completion.Size.Value;
        if (file.Size.HasValue && !file.HasEstimatedSize && file.Size != bytes)
            throw new InvalidDataException("The completed file size differs from the saved download size.");
        await VerifySavedFile(path, bytes, checksum, token);
        return (path, bytes, name);
    }

    private static async Task<(string Path, long Size, string Name)?> ReadFullyWrittenEngineFile(
        DownloadFile file, string stage, string checksum, CancellationToken token)
    {
        if (!CanVerifyChecksum(checksum)) return null;

        var state = ReadLegacyCheckpoint(stage);
        string outputName = state?.Name ?? file.Name;
        long? outputSize = file.HasEstimatedSize ? state?.Size : file.Size ?? state?.Size;
        if (outputSize is >= 0 && IsLegacyOutputName(outputName) &&
            !outputName.EndsWith(".encrypted", StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(stage) && (File.GetAttributes(stage) & FileAttributes.ReparsePoint) == 0)
        {
            string completed = Path.Combine(stage, outputName);
            var candidate = new FileInfo(completed);
            if (candidate.Exists && (candidate.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 &&
                candidate.Length == outputSize)
            {
                try
                {
                    await VerifySavedFile(completed, outputSize.Value, checksum, token);
                    return (completed, outputSize.Value, outputName);
                }
                catch (InvalidDataException) { }
            }
        }
        if (state == null || state.Size <= 0 || state.Bytes != state.Size ||
            file.Size.HasValue && !file.HasEstimatedSize && file.Size != state.Size ||
            state.Chunks == null || state.Chunks.Length < 1 ||
            state.Chunks.Length > AppSettings.MaximumChunksPerDownload || state.Size < state.Chunks.Length ||
            !IsLegacyOutputName(state.Name) ||
            state.Name.EndsWith(".encrypted", StringComparison.OrdinalIgnoreCase))
            return null;

        string path = Path.Combine(stage, state.Name + ".part");
        if (!File.Exists(path) || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            DecodeLegacyRanges(state, new FileInfo(path).Length, checksum, null) == null)
            return null;

        await VerifySavedFile(path, state.Size, checksum, token);
        return (path, state.Size, state.Name);
    }

    private static bool IsLegacyOutputName(string name) => !string.IsNullOrEmpty(name) && FileNames.Safe(name) == name &&
        !name.Equals(".completed.json", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals(".resume.json", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals(".completed.json.tmp", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals(".resume.json.tmp", StringComparison.OrdinalIgnoreCase);

    private static async Task<bool?> PrepareNativeCheckpoint(DownloadFile file, DownloadFile replacement,
        CancellationToken token, Func<long, CancellationToken, Task<string>> readRepresentationDigest)
    {
        string stage = ResumeQueue.EnginePath(file);
        string partial = ResumeQueue.PartialPath(file);
        bool ftp = replacement.Url?.Scheme == Uri.UriSchemeFtp;
        FileAttributes attributes = 0;
        bool hasStage = true;
        try { attributes = File.GetAttributes(stage); }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { hasStage = false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        try
        {
            if (hasStage && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
                hasStage = Directory.EnumerateFileSystemEntries(stage).Any();

            long? ftpStamp = null;
            if (ftp)
            {
                if (hasStage && !CanVerifyChecksum(replacement.Checksum)) return null;
                var (length, stamp) = await FtpIdentity(replacement.Url, replacement.FtpUseTls, token);
                if (!length.HasValue || replacement.Size.HasValue && !replacement.HasEstimatedSize && replacement.Size != length)
                    return null;
                replacement.Size = length;
                replacement.HasEstimatedSize = false;
                ftpStamp = stamp ?? 0;
            }
            if (!hasStage) return false;
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory &&
                Discovery.IsRestartableLegacyHds(file, replacement) && !PathEntryExists(partial) && File.Exists(partial + ".hds-import"))
            {
                ResumeQueue.DeleteCheckpoint(partial + ".hls.json");
                File.Delete(partial + ".hds-import");
            }
            if (Discovery.IsRestartableLegacyAkiH(file, replacement) || Discovery.IsSavedKemonoText(replacement))
            {
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
                    File.Exists(Path.Combine(stage, ".completed.json")) ||
                    File.Exists(partial) || File.Exists(partial + ".hls.json")) return null;
                return false;
            }
            if (Discovery.IsRestartableLegacyHls(file, replacement) || Discovery.IsRestartableLegacyHds(file, replacement) ||
                Discovery.IsRestartableLegacySingleStream(file, replacement))
            {
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
                    PathEntryExists(Path.Combine(stage, ".resume.json")) || PathEntryExists(Path.Combine(stage, ".resume.json.tmp")) ||
                    PathEntryExists(Path.Combine(stage, ".completed.json")) || PathEntryExists(Path.Combine(stage, ".completed.json.tmp")) ||
                    PathEntryExists(partial) || PathEntryExists(partial + ".hls.json") || PathEntryExists(partial + ".json") ||
                    PathEntryExists(partial + ".verified")) return null;
                return false;
            }
            if (replacement.Usenet != null)
            {
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
                    PathEntryExists(Path.Combine(stage, ".completed.json")) ||
                    PathEntryExists(Path.Combine(stage, ".completed.json.tmp"))) return null;
                if (await TryImportUsenetCheckpoint(file, replacement, stage, partial, token)) return true;
                if (Discovery.IsRestartableLegacyUsenet(file, replacement) && !PathEntryExists(partial) &&
                    !PathEntryExists(partial + ".json") && !PathEntryExists(partial + ".verified") &&
                    !PathEntryExists(partial + UsenetCheckpointSuffix) &&
                    !PathEntryExists(partial + UsenetCheckpointSuffix + ".tmp")) return false;
                return null;
            }
            if (replacement.HasSegmentedMedia || replacement.FireFile != null) return null;
            if (replacement.HttpPolicy?.Resume == false) return null;

            string megaTag = replacement.MegaPublicFile ? MegaPublicLink.FromQueuedFile(replacement)?.TransferTag : null;
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
                File.Exists(Path.Combine(stage, ".completed.json")))
                return null;

            var state = ReadLegacyCheckpoint(stage);
            bool uncertainSize = replacement.Size == null || replacement.HasEstimatedSize;
            if (state == null || !IsLegacyOutputName(state.Name) ||
                megaTag != null && !state.Name.EndsWith(".encrypted", StringComparison.OrdinalIgnoreCase) ||
                !uncertainSize && state.Size != replacement.Size ||
                uncertainSize && (megaTag != null || replacement.Url?.Scheme != Uri.UriSchemeHttps ||
                    replacement.HttpPolicy?.UsePost == true ||
                    !file.HasEstimatedSize && file.Size.HasValue && file.Size != state.Size) ||
                state.Bytes <= 0 || state.Bytes >= state.Size ||
                state.Chunks == null || state.Chunks.Length < 1 ||
                state.Chunks.Length > AppSettings.MaximumChunksPerDownload || state.Size < state.Chunks.Length)
                return null;

            string source = Path.Combine(stage, state.Name + ".part");
            if ((File.GetAttributes(source) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return null;
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var map = DecodeLegacyRanges(state, input.Length, replacement.Checksum, megaTag);
            if (map == null) return null;
            if (megaTag == null && !CanVerifyChecksum(map.Checksum))
            {
                if (readRepresentationDigest == null || replacement.Url?.Scheme != Uri.UriSchemeHttps ||
                    replacement.HttpPolicy?.UsePost == true)
                    return null;
                map.Checksum = await readRepresentationDigest(state.Size, token);
                if (!CanVerifyChecksum(map.Checksum)) return null;
            }
            if (ftp && !BindLegacyFtpCheckpoint(map, replacement, ftpStamp)) return null;

            var saved = ReadResumeMap(partial, commitPending: true);
            if (saved != null)
            {
                if (saved.Total != map.Total || saved.Tag != map.Tag || saved.Written.Length != map.Written.Length ||
                    saved.FtpModifiedTicks != map.FtpModifiedTicks || saved.FtpUseTls != map.FtpUseTls ||
                    ftp && saved.Origin != map.Origin ||
                    saved.Written.Zip(map.Written, (current, imported) => current < imported).Any(shortRange => shortRange) ||
                    !string.Equals(saved.Checksum, map.Checksum, StringComparison.OrdinalIgnoreCase)) return null;
            }
            else if (File.Exists(partial + ".json")) return null;
            else if (File.Exists(partial))
            {
                if (!await RecoverInterruptedImport(input, partial, map, token)) return null;
            }
            else await ImportLegacyRanges(input, partial, map, token);
            replacement.Size = map.Total;
            replacement.HasEstimatedSize = false;
            replacement.Checksum = map.Checksum;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
        catch (WebException error) when (ftp && !token.IsCancellationRequested)
        {
            error.Response?.Dispose();
            return null;
        }
    }

    private static bool PathEntryExists(string path) => File.Exists(path) || Directory.Exists(path);

    private static LegacyCheckpoint ReadLegacyCheckpoint(string stage)
    {
        string marker = Path.Combine(stage, ".resume.json");
        if (!File.Exists(marker)) marker += ".tmp";
        if (!File.Exists(marker)) return null;
        try
        {
            if ((File.GetAttributes(stage) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
                (File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0 || new FileInfo(marker).Length > 8192)
                return null;
            return new JavaScriptSerializer().Deserialize<LegacyCheckpoint>(File.ReadAllText(marker));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<(string Digest, DownloadFile Prepared)> ReadNativeRepresentationDigest(
        DownloadFile file, SavedAccount account, long size, CancellationToken token)
    {
        try
        {
            if (file.CloudShareFile is { Provider: Discovery.Dropbox, DropboxPath: not null })
            {
                using var listingTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                listingTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                if (await discovery.ReadDropboxSharedFileDigest(file, account, size, listingTimeout.Token) is { } dropboxDigest)
                    return (dropboxDigest, null);
            }
            var prepared = file.RapidGatorFile?.ListedName == null
                ? file.AllDebridFile?.Address != null
                    ? Discovery.ResolveAllDebridDownload(file, account)
                    : await ResolveCurrentDelivery(file, account, token)
                : null;
            var target = prepared ?? file;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var connection = new Connection(this);
            using var response = await discovery.OpenRepresentationProbe(target, account, timeout.Token);
            var request = response.RequestMessage;
            var uri = request?.RequestUri;
            if (uri?.Scheme != Uri.UriSchemeHttps || !MatchesRange(response, 0, 0, size) ||
                !IsIdentityFileResponse(response, target))
                return (null, null);

            string digest = null;
            if (TryReadRepresentationDigestHeader(response, out var header))
                digest = ReadRepresentationDigest(header);
            else if (request.Method == HttpMethod.Get && string.IsNullOrEmpty(uri.UserInfo) &&
                     request.Headers.All(field => field.Key is "User-Agent" or "Range" or "Accept-Encoding" or "Want-Repr-Digest"))
            {
                var rangeTag = response.Headers.ETag;
                response.Dispose();
                using var head = await discovery.OpenRepresentationHead(uri, timeout.Token);
                var headTag = head.Headers.ETag;
                if (head.StatusCode == HttpStatusCode.OK && head.RequestMessage?.RequestUri == uri &&
                    head.Content?.Headers.ContentLength == size && IsIdentityFileResponse(head, target) &&
                    (rangeTag == null || headTag == null || rangeTag.Equals(headTag)) &&
                    TryReadRepresentationDigestHeader(head, out header))
                    digest = ReadRepresentationDigest(header);
            }
            return digest == null ? (null, null) : (digest, prepared);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException or OperationCanceledException)
        {
            return (null, null);
        }
    }

    private static bool IsIdentityFileResponse(HttpResponseMessage response, DownloadFile file) =>
        response.Content != null && !Discovery.IsUnexpectedHtml(response, file) &&
        response.Content.Headers.ContentEncoding.All(encoding => encoding.Equals("identity", StringComparison.OrdinalIgnoreCase));

    internal static bool TryReadRepresentationDigestHeader(HttpResponseMessage response, out IEnumerable<string> values)
    {
        bool inResponse = response.Headers.TryGetValues("Repr-Digest", out var responseValues);
        bool inContent = response.Content.Headers.TryGetValues("Repr-Digest", out var contentValues);
        values = inResponse && inContent ? responseValues.Concat(contentValues) : responseValues ?? contentValues;
        return inResponse || inContent;
    }

    internal static string ReadRepresentationDigest(IEnumerable<string> values, int? expectedBytes = null)
    {
        string header = string.Join(",", values);
        if (header.Length > 4096) return null;

        foreach (var algorithm in new[] { (Name: "sha-512", Length: 64), (Name: "sha-256", Length: 32) })
        {
            if (expectedBytes.HasValue && expectedBytes != algorithm.Length) continue;
            var records = header.Split(',').Select(item => item.Trim())
                .Where(item => item.StartsWith(algorithm.Name + "=", StringComparison.Ordinal)).Take(2).ToArray();
            if (records.Length == 0) continue;
            if (records.Length != 1) return null;
            var match = Regex.Match(records[0].Substring(algorithm.Name.Length + 1), @"\A:(?<value>[a-zA-Z0-9+/]+={0,2}):\z",
                RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (!match.Success) return null;
            try
            {
                byte[] bytes = Convert.FromBase64String(match.Groups["value"].Value);
                return bytes.Length == algorithm.Length ? Discovery.Hex(bytes) : null;
            }
            catch (FormatException) { return null; }
        }
        return null;
    }

    private static bool BindLegacyFtpCheckpoint(ResumeMap map, DownloadFile replacement, long? stamp)
    {
        if (!stamp.HasValue || map.Written.Length != 1 || !CanVerifyChecksum(map.Checksum)) return false;
        map.Origin = FtpOrigin(replacement.Url);
        map.FtpModifiedTicks = stamp;
        map.FtpUseTls = replacement.FtpUseTls;
        return true;
    }

    private static ResumeMap DecodeLegacyRanges(LegacyCheckpoint state, long sourceLength, string checksum, string tag)
    {
        if (sourceLength < state.Bytes || sourceLength > state.Size) return null;

        var written = new long[state.Chunks.Length];
        long partLength = state.Size / written.Length;
        long counted = 0;
        for (int index = 0; index < written.Length; index++)
        {
            long offset = state.Chunks[index];
            if (offset == 0) continue;
            long start = index * partLength;
            long end = index == written.Length - 1 ? state.Size : start + partLength;
            if (offset < start || offset >= end || offset >= sourceLength) return null;
            written[index] = offset - start + 1;
            counted += written[index];
        }

        if (state.Chunks[0] == 0 && counted == state.Bytes - 1)
        {
            written[0] = 1;
            counted++;
        }
        return counted == state.Bytes
            ? new ResumeMap { Total = state.Size, Written = written, Checksum = checksum, Tag = tag }
            : null;
    }

    private static async Task<bool> RecoverInterruptedImport(Stream input, string partial, ResumeMap map, CancellationToken token)
    {
        string sidecarTemporary = partial + ".json.tmp";
        if ((File.GetAttributes(partial) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
            File.Exists(sidecarTemporary) && (File.GetAttributes(sidecarTemporary) & FileAttributes.ReparsePoint) != 0)
            return false;

        using var existing = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        long expectedLength = map.FtpModifiedTicks.HasValue ? map.Written[0] : map.Total;
        if (existing.Length != expectedLength) return false;

        var originalBytes = new byte[65536];
        var importedBytes = new byte[originalBytes.Length];
        long partLength = map.Total / map.Written.Length;
        for (int index = 0; index < map.Written.Length; index++)
        {
            long remaining = map.Written[index];
            if (remaining == 0) continue;
            input.Position = existing.Position = index * partLength;
            while (remaining > 0)
            {
                int count = await input.ReadAsync(originalBytes, 0, (int)Math.Min(remaining, originalBytes.Length), token);
                if (count == 0) return false;
                for (int offset = 0; offset < count;)
                {
                    int read = await existing.ReadAsync(importedBytes, offset, count - offset, token);
                    if (read == 0) return false;
                    offset += read;
                }
                for (int position = 0; position < count; position++)
                    if (originalBytes[position] != importedBytes[position]) return false;
                remaining -= count;
            }
        }

        token.ThrowIfCancellationRequested();
        SaveResumeMap(partial, map);
        return true;
    }

    private static async Task ImportLegacyRanges(Stream input, string partial, ResumeMap map, CancellationToken token)
    {
        string temporary = partial + "." + Guid.NewGuid().ToString("N") + ".importing";
        bool publishedPartial = false;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536,
                       FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[65536];
                long partLength = map.Total / map.Written.Length;
                for (int index = 0; index < map.Written.Length; index++)
                {
                    long remaining = map.Written[index];
                    if (remaining == 0) continue;
                    input.Position = output.Position = index * partLength;
                    while (remaining > 0)
                    {
                        int count = await input.ReadAsync(buffer, 0, (int)Math.Min(remaining, buffer.Length), token);
                        if (count == 0) throw new EndOfStreamException("The legacy checkpoint is shorter than its saved ranges.");
                        await output.WriteAsync(buffer, 0, count, token);
                        remaining -= count;
                    }
                }
                output.SetLength(map.FtpModifiedTicks.HasValue ? map.Written[0] : map.Total);
                output.Flush(true);
            }

            token.ThrowIfCancellationRequested();
            File.Move(temporary, partial);
            publishedPartial = true;
            SaveResumeMap(partial, map);
        }
        catch
        {
            if (publishedPartial) TryDelete(partial);
            throw;
        }
        finally { TryDelete(temporary); }
    }

    private sealed class LegacyCompletion
    {
        public LegacyCompletion() { }
        public string Path { get; set; }
        public long? Size { get; set; }
    }

    private sealed class LegacyCheckpoint
    {
        public LegacyCheckpoint() { }
        public string Name { get; set; }
        public long Bytes { get; set; }
        public long Size { get; set; }
        public long[] Chunks { get; set; }
    }
}
