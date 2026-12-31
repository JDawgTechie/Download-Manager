using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Transfers
{
    private sealed class SegmentCheckpoint
    {
        public SegmentCheckpoint() { }
        public string Identity { get; set; }
        public int Parts { get; set; }
        public long Bytes { get; set; }
        public uint VideoId { get; set; }
        public uint AudioId { get; set; }
        public uint SubtitleId { get; set; }
        public uint Fragment { get; set; }
        public long Total { get; set; }
        public uint Crc { get; set; }
    }

    private static SegmentCheckpoint ReadSegmentCheckpoint(string partial, string suffix = ".hls.json", bool commitPending = false)
    {
        string marker = partial + suffix;
        if (!File.Exists(partial)) return null;
        try
        {
            bool pending = !File.Exists(marker);
            string path = pending ? marker + ".tmp" : marker;
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 8192 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            var saved = new JavaScriptSerializer().Deserialize<SegmentCheckpoint>(File.ReadAllText(path));
            if (saved is not { Parts: > 0, Bytes: > 0 } || saved.Bytes > new FileInfo(partial).Length ||
                saved.Identity?.Length != 64 || !saved.Identity.All(Uri.IsHexDigit)) return null;
            if (pending && commitPending) File.Move(path, marker);
            return saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<long> DownloadSegmentedMedia(MediaSequence sequence, string partial,
        IProgress<(long, long?, double, bool)> progress, Action<string> activity, CancellationToken token, Work work)
    {
        string marker = partial + ".hls.json";
        var saved = sequence.Resumable ? ReadSegmentCheckpoint(partial, commitPending: true) : null;
        bool separate = sequence.AudioInitialization != null;
        bool subtitles = sequence.SubtitleParts != null && !sequence.TransportStream;
        if (saved?.Identity != sequence.Identity || saved.Parts > sequence.Parts.Length ||
            separate && (saved.VideoId == 0 || saved.AudioId == 0) || subtitles && !separate && saved.SubtitleId == 0)
        {
            ResumeQueue.DeleteCheckpoint(marker);
            File.Delete(partial);
            saved = new SegmentCheckpoint { Identity = sequence.Identity };
        }
        else
            activity($"Resuming after {saved.Parts} completed streaming parts.");

        using var output = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 65536, true);
        output.SetLength(saved.Bytes);
        output.Position = saved.Bytes;
        var rate = Stopwatch.StartNew();
        double lastUpdate = 0;
        long lastBytes = saved.Bytes;
        var keys = new Dictionary<HlsKey, byte[]>();
        try
        {
            for (int index = saved.Parts; index < sequence.Parts.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var part = sequence.Parts[index];
                long offset = saved.Bytes;
                long bytes;
                if (separate && index == 0)
                {
                    activity("Combining the video and audio track headers.");
                    var combined = FragmentedMp4.Combine(await ReadMediaInitialization(part, keys, token, work),
                        await ReadMediaInitialization(sequence.AudioInitialization, keys, token, work), subtitles,
                        sequence.SubtitleLanguage, sequence.SubtitleName);
                    await output.WriteAsync(combined.Initialization, 0, combined.Initialization.Length, token);
                    bytes = combined.Initialization.Length;
                    saved.VideoId = combined.VideoId;
                    saved.AudioId = combined.AudioId;
                }
                else if (subtitles && index == 0)
                {
                    var combined = FragmentedMp4.AddSubtitleTrack(await ReadMediaInitialization(part, keys, token, work),
                        sequence.SubtitleLanguage, sequence.SubtitleName);
                    await output.WriteAsync(combined.Initialization, 0, combined.Initialization.Length, token);
                    bytes = combined.Initialization.Length;
                    saved.SubtitleId = combined.SubtitleId;
                }
                else
                {
                    bytes = await CopyMediaPart(part, output, keys, null,
                        (_, _, received) =>
                        {
                            double elapsed = rate.Elapsed.TotalSeconds;
                            if (elapsed - lastUpdate < .20) return;
                            long current = offset + received;
                            progress.Report((current, null, (current - lastBytes) / (elapsed - lastUpdate), false));
                            lastUpdate = elapsed;
                            lastBytes = current;
                        }, token, work);
                    if (sequence.TransportStream)
                        CheckTransportSegment(output, offset, bytes);
                    else if (!sequence.ByteChunks)
                        CheckHlsBoxes(output, offset, bytes, index == 0);
                    if (separate)
                        saved.Fragment = FragmentedMp4.RewriteFragments(output, offset, bytes,
                            part.Audio ? saved.AudioId : saved.VideoId, part.Audio ? 2u : 1u, saved.Fragment);
                    else if (subtitles)
                        saved.Fragment = FragmentedMp4.RewriteMovieFragments(output, offset, bytes, saved.Fragment);
                }
                if (sequence.Resumable)
                {
                    output.Flush(true);
                    var checkpoint = new SegmentCheckpoint
                    {
                        Identity = sequence.Identity, Parts = index + 1, Bytes = offset + bytes,
                        VideoId = saved.VideoId, AudioId = saved.AudioId, SubtitleId = saved.SubtitleId, Fragment = saved.Fragment
                    };
                    ResumeQueue.WriteAtomic(marker, Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(checkpoint)));
                }
                saved.Parts = index + 1;
                saved.Bytes = offset + bytes;
            }
            if (subtitles)
            {
                activity("Adding the selected subtitle track.");
                var cues = await ReadSubtitlePlaylist(sequence.SubtitleParts, sequence.SubtitleHasHeaderPart, keys, token, work);
                var samples = BuildSubtitleSamples(cues, 0);
                byte[] subtitle = FragmentedMp4.SubtitleFragment(checked(saved.Fragment + 1), samples, separate ? 3u : saved.SubtitleId);
                output.Position = saved.Bytes;
                await output.WriteAsync(subtitle, 0, subtitle.Length, token);
                saved.Bytes += subtitle.Length;
            }
        }
        finally
        {
            foreach (byte[] key in keys.Values) Array.Clear(key, 0, key.Length);
            output.SetLength(saved.Bytes);
        }
        progress.Report((saved.Bytes, saved.Bytes, 0, true));
        await FlushOutput(output, token);
        return saved.Bytes;
    }

    private static void CheckTransportSegment(FileStream file, long offset, long bytes)
    {
        const int packetSize = 188;
        if (bytes < packetSize || bytes % packetSize != 0)
            throw new InvalidDataException("The HLS transport segment is incomplete.");
        file.Position = offset;
        if (file.ReadByte() != 0x47) throw new InvalidDataException("The HLS segment is not an MPEG transport stream.");
        file.Position = offset + bytes - packetSize;
        if (file.ReadByte() != 0x47) throw new InvalidDataException("The HLS transport segment is malformed.");
        file.Position = offset + bytes;
    }

    private async Task<long> WriteTransportMp4(string partial, string publishing, MediaSequence sequence, CancellationToken token, Work work)
    {
        HashSet<SubtitleCue> cues = null;
        if (sequence.SubtitleParts != null)
        {
            var keys = new Dictionary<HlsKey, byte[]>();
            try { cues = await ReadSubtitlePlaylist(sequence.SubtitleParts, sequence.SubtitleHasHeaderPart, keys, token, work); }
            finally { foreach (byte[] key in keys.Values) Array.Clear(key, 0, key.Length); }
        }
        return await Task.Run(() =>
        {
            using var source = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.None, 65536);
            using var target = new FileStream(publishing, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            long bytes = cues == null ? TransportMp4.Remux(source, target, token) :
                TransportMp4.RemuxWithSubtitles(source, target, token, origin => BuildSubtitleSamples(cues, origin),
                    sequence.SubtitleLanguage, sequence.SubtitleName);
            target.Flush(true);
            return bytes;
        }, token);
    }

    private async Task<byte[]> ReadMediaInitialization(MediaPart part, Dictionary<HlsKey, byte[]> keys,
        CancellationToken token, Work work)
    {
        using var output = new MemoryStream();
        await CopyMediaPart(part, output, keys, 8 * 1024 * 1024, null, token, work);
        return output.ToArray();
    }

    private async Task<long> CopyMediaPart(MediaPart part, Stream output, Dictionary<HlsKey, byte[]> keys,
        int? maximum, Action<byte[], int, long> report, CancellationToken token, Work work)
    {
        using var connection = new Connection(this);
        using var cipher = part.Key == null ? null : await CreateHlsDecryptor(part, keys, token);
        using var response = await discovery.OpenMediaPart(part, token);
        response.EnsureSuccessStatusCode();
        long? length = part.ExactLength ?? part.Length ?? response.Content.Headers.ContentLength;
        if (maximum.HasValue && length > maximum.Value + (cipher == null ? 0 : 16))
            throw new InvalidDataException("The MP4 initialization data is too large.");
        using var input = await response.Content.ReadAsStreamAsync();
        long start = output.Position;
        var decrypting = cipher == null ? null : new CryptoStream(output, cipher, CryptoStreamMode.Write, true);
        try
        {
            using (work.ReadPayload())
                await CopyBytes(input, decrypting ?? output, length, (buffer, size, received) =>
                {
                    if (received > maximum + (cipher == null ? 0 : 16))
                        throw new InvalidDataException("The MP4 initialization data is too large.");
                    report?.Invoke(buffer, size, output.Position - start);
                }, token);
            decrypting?.FlushFinalBlock();
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException("The encrypted HLS segment could not be decrypted.", ex);
        }
        finally
        {
            try { decrypting?.Dispose(); }
            catch (Exception ex) when (ex is CryptographicException or IOException or NotSupportedException) { }
        }
        long bytes = output.Position - start;
        if (bytes > maximum) throw new InvalidDataException("The MP4 initialization data is too large.");
        return bytes;
    }

    private async Task<ICryptoTransform> CreateHlsDecryptor(MediaPart part, Dictionary<HlsKey, byte[]> keys,
        CancellationToken token)
    {
        if (!keys.TryGetValue(part.Key, out byte[] key))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(ReadTimeoutSeconds));
            try
            {
                key = await discovery.ReadHlsKey(part.Key, timeout.Token);
                keys.Add(part.Key, key);
            }
            catch (Exception ex) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
            {
                throw new TimeoutException("The HLS key download timed out.", ex);
            }
        }
        return part.Key.CreateDecryptor(key, part.Sequence);
    }

    private static void CheckHlsBoxes(FileStream file, long start, long length, bool initialization)
    {
        long end = start + length;
        file.Position = start;
        var header = new byte[8];
        bool fileType = false;
        bool movie = false;
        bool fragmentPending = false;
        bool media = false;
        while (file.Position < end)
        {
            long boxStart = file.Position;
            if (end - boxStart < 8 || file.Read(header, 0, header.Length) != header.Length)
                throw new InvalidDataException("The streaming segment contains an incomplete MP4 box.");
            ulong size = HlsBoxLength(header, 4);
            string kind = Encoding.ASCII.GetString(header, 4, 4);
            int headerLength = 8;
            if (size == 1)
            {
                if (end - file.Position < 8 || file.Read(header, 0, header.Length) != header.Length)
                    throw new InvalidDataException("The streaming segment contains an incomplete MP4 box length.");
                size = HlsBoxLength(header, 8);
                headerLength = 16;
            }
            if (size < (ulong)headerLength || size > (ulong)(end - boxStart))
                throw new InvalidDataException("The streaming segment contains an invalid MP4 box length.");

            switch (kind)
            {
                case "ftyp" when initialization && !movie: fileType = true; break;
                case "moov" when initialization && fileType: movie = true; break;
                case "moof" when !initialization && !fragmentPending: fragmentPending = true; break;
                case "mdat" when !initialization && fragmentPending: media = true; fragmentPending = false; break;
                case "ftyp" or "moov" or "moof" or "mdat":
                    throw new InvalidDataException("The streaming segment has an unexpected MP4 box order.");
            }
            file.Position = boxStart + (long)size;
        }
        if (initialization ? !movie : !media || fragmentPending)
            throw new InvalidDataException("The streaming segment is missing the required MP4 boxes.");
    }

    private static ulong HlsBoxLength(byte[] header, int count)
    {
        ulong size = 0;
        for (int index = 0; index < count; index++) size = (size << 8) | header[index];
        return size;
    }
}
