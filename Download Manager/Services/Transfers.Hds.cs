using System.Diagnostics;
using System.IO;
using System.Text;

namespace DownloadManager;

internal sealed partial class Transfers
{
    private static readonly byte[] HdsFlvHeader = { (byte)'F', (byte)'L', (byte)'V', 1, 5, 0, 0, 0, 9, 0, 0, 0, 0 };

    private static string LegacyHdsPartialPath(DownloadFile file)
    {
        string name = FileNames.Safe(file.Name);
        return name.EndsWith(".flv", StringComparison.OrdinalIgnoreCase) ? Path.Combine(ResumeQueue.EnginePath(file), name + ".part") : null;
    }

    private async Task<bool> TryImportLegacyHdsCheckpoint(DownloadFile file, MediaSequence sequence,
        (int Fragment, long Offset)? position, CancellationToken token)
    {
        string source = LegacyHdsPartialPath(file);
        if (!File.Exists(source) || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(ResumeQueue.EnginePath(file)) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            return false;
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        if (input.Length < HdsFlvHeader.Length || !HdsFlvHeader.SequenceEqual(reader.ReadBytes(HdsFlvHeader.Length))) return false;

        string partial = ResumeQueue.PartialPath(file);
        if (PathEntryExists(partial))
        {
            var checkpoint = ReadSegmentCheckpoint(partial);
            if (checkpoint?.Identity != sequence.Identity || checkpoint.Bytes <= HdsFlvHeader.Length ||
                checkpoint.Bytes > input.Length || !IsLegacyHdsFragment(sequence, checkpoint.Parts) ||
                (File.GetAttributes(partial) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
            using var existing = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            input.Position = 0;
            return await LegacyHdsPrefixMatches(input, existing, checkpoint.Bytes, token);
        }

        if (position is { } saved)
        {
            if (!IsLegacyHdsFragment(sequence, saved.Fragment) || saved.Offset > input.Length ||
                !MatchesHdsSuffix(reader, saved.Offset, await ReadHdsMigrationFragment(sequence.Parts[saved.Fragment - 1], token))) return false;
        }
        else position = await FindLegacyHdsBoundary(sequence, reader, token);
        if (position is not { } verified) return false;

        string marker = partial + ".hls.json";
        string staging = partial + ".hds-import";
        if (PathEntryExists(partial) || PathEntryExists(marker) || PathEntryExists(staging)) return false;
        try
        {
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                input.Position = 0;
                var buffer = new byte[65536];
                for (long remaining = verified.Offset; remaining > 0;)
                {
                    int read = await input.ReadAsync(buffer, 0, (int)Math.Min(remaining, buffer.Length), token);
                    if (read == 0) throw new EndOfStreamException();
                    await output.WriteAsync(buffer, 0, read, token);
                    remaining -= read;
                }
                output.Flush(true);
            }
            var state = new SegmentCheckpoint { Identity = sequence.Identity, Parts = verified.Fragment, Bytes = verified.Offset };
            ResumeQueue.WriteAtomic(marker, Encoding.UTF8.GetBytes(new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(state)));
            try { File.Move(staging, partial); }
            catch { ResumeQueue.DeleteCheckpoint(marker); throw; }
            return true;
        }
        finally { File.Delete(staging); }
    }

    private static async Task<bool> LegacyHdsPrefixMatches(Stream source, Stream imported, long bytes, CancellationToken token)
    {
        var original = new byte[65536];
        var copy = new byte[original.Length];
        while (bytes > 0)
        {
            int requested = (int)Math.Min(original.Length, bytes);
            int count = await source.ReadAsync(original, 0, requested, token);
            if (count == 0) return false;
            for (int offset = 0; offset < count;)
            {
                int read = await imported.ReadAsync(copy, offset, count - offset, token);
                if (read == 0) return false;
                offset += read;
            }
            for (int index = 0; index < count; index++)
                if (original[index] != copy[index]) return false;
            bytes -= count;
        }
        return true;
    }

    private static bool IsLegacyHdsFragment(MediaSequence sequence, int fragment) => fragment > 0 && fragment <= sequence.Parts.Length &&
        sequence.Parts.Take(fragment).Where((part, index) => !part.Address.AbsolutePath.EndsWith(
            "Seg1-Frag" + (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)).Any() == false;

    private static bool MatchesHdsSuffix(BinaryReader reader, long offset, byte[] suffix)
    {
        if (suffix.Length == 0 || offset - HdsFlvHeader.Length < suffix.Length) return false;
        var input = reader.BaseStream;
        int tail = Math.Min(32, suffix.Length);
        input.Position = offset - tail;
        if (!suffix.Skip(suffix.Length - tail).SequenceEqual(reader.ReadBytes(tail))) return false;
        input.Position = offset - suffix.Length;
        return suffix.SequenceEqual(reader.ReadBytes(suffix.Length));
    }

    private async Task<(int Fragment, long Offset)?> FindLegacyHdsBoundary(MediaSequence sequence, BinaryReader reader, CancellationToken token)
    {
        var input = reader.BaseStream;
        var boundaries = new Queue<(long Offset, decimal Time)>();
        byte[] header = new byte[11];
        long length = input.Length;
        while (length - input.Position >= 15)
        {
            token.ThrowIfCancellationRequested();
            if (input.Read(header, 0, header.Length) != header.Length || header[0] is not (8 or 9 or 18)) break;
            int size = header[1] << 16 | header[2] << 8 | header[3];
            if (length - input.Position < size + 4) break;
            uint timestamp = (uint)(header[7] << 24 | header[4] << 16 | header[5] << 8 | header[6]);
            input.Position += size;
            if (Discovery.HdsUInt(reader) != size + 11) break;
            if (header[0] == 18) continue;
            boundaries.Enqueue((input.Position, timestamp / 1000m));
            if (boundaries.Count > 4096) boundaries.Dequeue();
        }
        if (boundaries.Count == 0 || sequence.Parts.Length > 1 && sequence.Parts.Last().Start <= sequence.Parts[0].Start) return null;
        decimal time = boundaries.Last().Time;
        var nearby = sequence.Parts.Select((part, index) => (Part: part, Fragment: index + 1))
            .Where(item => item.Part.Start <= time + .001m).Reverse().Take(3);
        foreach (var item in nearby)
        {
            if (!IsLegacyHdsFragment(sequence, item.Fragment)) continue;
            byte[] suffix = await ReadHdsMigrationFragment(item.Part, token);
            if (suffix.Length == 0) continue;
            var matches = boundaries.Reverse().Where(boundary => MatchesHdsSuffix(reader, boundary.Offset, suffix)).Take(2).ToArray();
            if (matches.Length == 1) return (item.Fragment, matches[0].Offset);
        }
        return null;
    }

    private async Task<byte[]> ReadHdsMigrationFragment(MediaPart part, CancellationToken token)
    {
        using var connection = new Connection(this);
        using var response = await discovery.OpenMediaPart(part, token);
        response.EnsureSuccessStatusCode();
        using var content = await response.Content.ReadAsStreamAsync();
        return ReadLegacyHdsFragmentSuffix(await ReadLimitedHdsFragment(content, token));
    }

    private static async Task<byte[]> ReadLimitedHdsFragment(Stream content, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        for (int read; (read = await content.ReadAsync(buffer, 0, buffer.Length, token)) != 0;)
        {
            if (output.Length + read > 16 * 1024 * 1024) return Array.Empty<byte>();
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static byte[] ReadLegacyHdsFragmentSuffix(byte[] data)
    {
        using var reader = new BinaryReader(new MemoryStream(data, writable: false));
        using var result = new MemoryStream();
        var stream = reader.BaseStream;
        while (stream.Position < stream.Length)
        {
            long end = Discovery.HdsBox(reader, stream.Length, out string type);
            if (type == "mdat")
            {
                while (stream.Position < end)
                {
                    long start = stream.Position;
                    if (end - start < 15) return Array.Empty<byte>();
                    byte[] tag = reader.ReadBytes(11);
                    int size = tag[1] << 16 | tag[2] << 8 | tag[3];
                    if (size > end - stream.Position - 4 || tag[0] is not (8 or 9 or 18)) return Array.Empty<byte>();
                    var payload = reader.ReadBytes(size);
                    var previous = reader.ReadBytes(4);
                    if ((previous[0] << 24 | previous[1] << 16 | previous[2] << 8 | previous[3]) != size + 11)
                        return Array.Empty<byte>();
                    if (tag[0] == 18) continue;
                    if (size < 2 || (tag[0] == 8 ? payload[0] >> 4 != 10 : (payload[0] & 15) != 7)) return Array.Empty<byte>();
                    if (tag[0] == 9 && payload[0] >> 4 == 5) continue;
                    if (payload[1] == 0) { result.SetLength(0); continue; }
                    result.Write(data, (int)start, size + 15);
                }
            }
            stream.Position = end;
        }
        return result.ToArray();
    }

    private async Task<long> DownloadHds(MediaSequence sequence, string partial,
        IProgress<(long, long?, double, bool)> progress, Action<string> activity, CancellationToken token, Work work)
    {
        string marker = partial + ".hls.json";
        var state = ReadSegmentCheckpoint(partial, commitPending: true);
        if (state?.Identity != sequence.Identity || state.Parts > sequence.Parts.Length || state.Bytes < HdsFlvHeader.Length)
        {
            ResumeQueue.DeleteCheckpoint(marker);
            state = new SegmentCheckpoint { Identity = sequence.Identity };
        }
        else activity($"Resuming after {state.Parts} completed HDS fragments.");

        using var output = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 65536, true);
        output.SetLength(state.Bytes);
        output.Position = state.Bytes;
        string staging = Path.Combine(Path.GetTempPath(), "download-manager-hds-" + Guid.NewGuid().ToString("N"));
        using var fragment = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        using var reader = new BinaryReader(fragment, Encoding.UTF8, true);
        var copy = new byte[65536];
        var rate = Stopwatch.StartNew();
        long initial = state.Bytes;
        try
        {
            if (state.Parts == 0) await output.WriteAsync(HdsFlvHeader, 0, HdsFlvHeader.Length, token);
            for (int index = state.Parts; index < sequence.Parts.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                fragment.SetLength(0);
                fragment.Position = 0;
                using (new Connection(this))
                using (var response = await discovery.OpenMediaPart(sequence.Parts[index], token))
                {
                    response.EnsureSuccessStatusCode();
                    using var input = await response.Content.ReadAsStreamAsync();
                    using var payload = work.ReadPayload();
                    await CopyBytes(input, fragment, response.Content.Headers.ContentLength, (_, _, _) => { }, token);
                }
                fragment.Position = 0;
                bool written = false;
                while (fragment.Position < fragment.Length)
                {
                    long end = Discovery.HdsBox(reader, fragment.Length, out string type);
                    if (type == "mdat")
                    {
                        await CopyHdsTags(reader, output, end, copy, token);
                        written = true;
                    }
                    fragment.Position = end;
                }
                if (!written) throw new InvalidDataException("The HDS fragment does not contain FLV media.");
                output.Flush(true);
                var checkpoint = new SegmentCheckpoint { Identity = sequence.Identity, Parts = index + 1, Bytes = output.Position };
                ResumeQueue.WriteAtomic(marker, Encoding.UTF8.GetBytes(new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(checkpoint)));
                state = checkpoint;
                progress.Report((state.Bytes, null, (state.Bytes - initial) / Math.Max(rate.Elapsed.TotalSeconds, .001), false));
            }
        }
        finally { output.SetLength(state.Bytes); }
        progress.Report((state.Bytes, state.Bytes, 0, true));
        return state.Bytes;
    }

    private static async Task CopyHdsTags(BinaryReader reader, Stream destination, long end, byte[] buffer, CancellationToken token)
    {
        var source = reader.BaseStream;
        if (source.Position == end) throw new InvalidDataException("The HDS media box is empty.");
        while (source.Position < end)
        {
            token.ThrowIfCancellationRequested();
            if (end - source.Position < 15) throw new InvalidDataException("The HDS media box contains an incomplete FLV tag.");
            var header = reader.ReadBytes(11);
            if (header[0] is not (8 or 9 or 18)) throw new InvalidDataException("The HDS stream contains an unsupported or encrypted FLV tag.");
            int size = (header[1] << 16) | (header[2] << 8) | header[3];
            if (size > end - source.Position - 4) throw new InvalidDataException("The HDS FLV tag extends past its fragment.");
            await destination.WriteAsync(header, 0, header.Length, token);
            for (int pending = size; pending > 0;)
            {
                int read = await source.ReadAsync(buffer, 0, Math.Min(pending, buffer.Length), token);
                if (read == 0) throw new EndOfStreamException();
                await destination.WriteAsync(buffer, 0, read, token);
                pending -= read;
            }
            var length = reader.ReadBytes(4);
            int previous = length[0] << 24 | length[1] << 16 | length[2] << 8 | length[3];
            if (previous != size + 11) throw new InvalidDataException("The HDS stream contains an invalid FLV tag size.");
            await destination.WriteAsync(length, 0, length.Length, token);
        }
    }
}
