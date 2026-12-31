using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Transfers
{
    private sealed class MetalinkPieceState
    {
        public MetalinkPieceState() { }
        public string Identity { get; set; }
        public long Total { get; set; }
        public string Verified { get; set; }
    }

    private static string MetalinkPieceIdentity(DownloadFile file) =>
        MediaDigest(file.Checksum + "\n" + file.MetalinkPieces.Length.ToString(CultureInfo.InvariantCulture) +
            "\n" + string.Join("\n", file.MetalinkPieces.Hashes));

    private static string MediaDigest(string value)
    {
        using var digest = System.Security.Cryptography.SHA256.Create();
        return Discovery.Hex(digest.ComputeHash(Encoding.UTF8.GetBytes(value)));
    }

    private static (long Total, BitArray Verified)? ReadMetalinkPieces(string partial, DownloadFile file, bool commitPending = false)
    {
        if (file.MetalinkPieces == null || !File.Exists(partial)) return null;
        try
        {
            string marker = partial + ".json";
            bool pending = !File.Exists(marker);
            string path = pending ? marker + ".tmp" : marker;
            int count = file.MetalinkPieces.Hashes.Length;
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > (count + 7L) / 4 + 1024 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return null;
            var state = new JavaScriptSerializer().Deserialize<MetalinkPieceState>(File.ReadAllText(path));
            if (state?.Verified == null || state.Total <= 0 || state.Total != new FileInfo(partial).Length ||
                file.Size.HasValue && file.Size != state.Total || state.Identity != MetalinkPieceIdentity(file) ||
                (state.Total - 1) / file.MetalinkPieces.Length + 1 != count)
                return null;
            byte[] bytes = Convert.FromBase64String(state.Verified);
            if (bytes.Length != (count + 7) / 8) return null;
            if (pending && commitPending) File.Move(path, marker);
            return (state.Total, new BitArray(bytes) { Length = count });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static long MetalinkVerifiedBytes(long total, long pieceSize, BitArray verified)
    {
        long bytes = 0;
        for (int index = 0; index < verified.Length; index++)
            if (verified[index]) bytes += Math.Min(pieceSize, total - index * pieceSize);
        return bytes;
    }

    private async Task<long> DownloadMetalinkPieces(DownloadFile file, string partial,
        IProgress<(long, long?, double, bool)> progress, IProgress<AccountTransferStatus> accountStatus,
        Action<string> activity, CancellationToken token, Work work)
    {
        const long window = 16 * 1024 * 1024;
        var pieces = file.MetalinkPieces;
        var previous = ReadMetalinkPieces(partial, file, commitPending: true);
        long total = file.Size ?? previous?.Total ?? await ProbeMetalinkSize(file, accountStatus, activity, token);
        if (total <= 0 || (total - 1) / pieces.Length + 1 != pieces.Hashes.Length)
            throw new InvalidDataException("The Metalink file size does not match its piece table.");
        BitArray verified = previous?.Verified ?? new BitArray(pieces.Hashes.Length);
        string identity = MetalinkPieceIdentity(file);
        using var output = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 65536, true);
        output.SetLength(total);

        void Save()
        {
            output.Flush(true);
            var bits = new byte[(verified.Length + 7) / 8];
            verified.CopyTo(bits, 0);
            var state = new MetalinkPieceState { Total = total, Identity = identity, Verified = Convert.ToBase64String(bits) };
            ResumeQueue.WriteAtomic(partial + ".json", Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(state)));
        }

        if (previous != null)
        {
            var buffer = new byte[65536];
            for (int index = 0; index < verified.Length; index++)
            {
                if (!verified[index]) continue;
                output.Position = index * pieces.Length;
                long length = Math.Min(pieces.Length, total - output.Position);
                using var hash = CreateChecksum(pieces.Hashes[index]);
                while (length > 0)
                {
                    int read = await output.ReadAsync(buffer, 0, (int)Math.Min(length, buffer.Length), token);
                    if (read == 0) throw new EndOfStreamException("The saved Metalink piece was truncated.");
                    hash.TransformBlock(buffer, 0, read, null, 0);
                    length -= read;
                }
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                verified[index] = Discovery.Hex(hash.Hash) == pieces.Hashes[index];
            }
            activity($"Resuming from {Display.Bytes(MetalinkVerifiedBytes(total, pieces.Length, verified))} in verified pieces.");
        }
        Save();
        long savedBytes = MetalinkVerifiedBytes(total, pieces.Length, verified);
        Uri preferred = null;
        for (int first = 0; first < verified.Length;)
        {
            token.ThrowIfCancellationRequested();
            if (verified[first]) { first++; continue; }
            int end = first + 1;
            while (end < verified.Length && !verified[end] && (end - first) < Math.Max(1, window / pieces.Length)) end++;
            int next = first;
            Exception last = null;
            foreach (Uri mirror in file.MetalinkMirrors.OrderByDescending(uri => uri == preferred))
            {
                try
                {
                    using var connection = new Connection(this);
                    if (mirror.Scheme == Uri.UriSchemeFtp)
                    {
                        var request = Discovery.Ftp(mirror, WebRequestMethods.Ftp.DownloadFile);
                        using var abort = token.Register(request.Abort);
                        using var response = (FtpWebResponse)await request.GetResponseAsync();
                        using var input = response.GetResponseStream();
                        using var payload = work.ReadPayload();
                        await CopyWindow(0, consume => CopyBytes(input, Stream.Null, total, consume, token));
                    }
                    else
                    {
                        var current = new DownloadFile { Url = mirror, Name = file.Name, MetalinkMirrors = file.MetalinkMirrors };
                        long start = next * pieces.Length;
                        long finish = end == verified.Length ? total - 1 : end * pieces.Length - 1;
                        using var response = await OpenWindow(start);
                        using var input = await response.Content.ReadAsStreamAsync();
                        using var payload = work.ReadPayload();
                        if (response.StatusCode == HttpStatusCode.OK &&
                            (response.Content.Headers.ContentLength == null || response.Content.Headers.ContentLength == total) &&
                            response.Content.Headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                        {
                            await CopyWindow(0, consume => CopyBytes(input, Stream.Null, total, consume, token));
                        }
                        else
                        {
                            await CopyWindow(next, async consume =>
                            {
                                long offset = await CopyResponse(response, input, start, consume);
                                while (offset <= finish)
                                {
                                    using var remainingResponse = await OpenWindow(offset);
                                    using var remainingInput = await remainingResponse.Content.ReadAsStreamAsync();
                                    offset = await CopyResponse(remainingResponse, remainingInput, offset, consume);
                                }
                            });
                        }

                        async Task<HttpResponseMessage> OpenWindow(long offset)
                        {
                            var result = await discovery.OpenHttp(current, null, accountStatus.Report, token,
                                new RangeHeaderValue(offset, finish), activity: activity);
                            try
                            {
                                result.EnsureSuccessStatusCode();
                                if (Discovery.IsUnexpectedHtml(result, current))
                                    throw new InvalidDataException("A Metalink mirror returned a web page.");
                                return result;
                            }
                            catch
                            {
                                result.Dispose();
                                throw;
                            }
                        }

                        async Task<long> CopyResponse(HttpResponseMessage range, Stream body, long offset,
                            Action<byte[], int, long> consume)
                        {
                            long? lastByte = range.Content.Headers.ContentRange?.To;
                            if (lastByte == null || lastByte < offset || lastByte > finish ||
                                !MatchesRange(range, offset, lastByte.Value, total))
                                throw new InvalidDataException("A Metalink mirror returned the wrong range.");
                            await CopyBytes(body, Stream.Null, lastByte.Value - offset + 1, consume, token);
                            return lastByte.Value + 1;
                        }
                    }
                    preferred = mirror;
                    break;
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                    ex is InvalidDataException or HttpRequestException or WebException or DownloadReadException or TimeoutException)
                {
                    last = ex;
                    preferred = null;
                    activity($"{mirror.Host} did not deliver a verified Metalink piece.");
                    if (next >= end) break;
                }
            }
            if (!verified[first] || next < end)
                throw new IOException("None of the Metalink mirrors could verify the next piece.", last);

            async Task CopyWindow(int from, Func<Action<byte[], int, long>, Task> read)
            {
                next = from;
                long start = from * pieces.Length;
                long remaining = Math.Min(pieces.Length, total - start);
                using var hash = CreateChecksum(pieces.Hashes[from]);
                bool changed = false;
                var rate = Stopwatch.StartNew();
                double lastReport = 0;
                double lastCheckpoint = 0;
                long lastReceived = 0;
                long received = 0;
                try
                {
                    await read((buffer, count, _) =>
                    {
                        received += count;
                        int position = 0;
                        while (position < count)
                        {
                            int used = (int)Math.Min(count - position, remaining);
                            if (!verified[next])
                            {
                                long size = Math.Min(pieces.Length, total - next * pieces.Length);
                                output.Position = next * pieces.Length + size - remaining;
                                output.Write(buffer, position, used);
                                hash.TransformBlock(buffer, position, used, null, 0);
                            }
                            position += used;
                            remaining -= used;
                            if (remaining != 0) continue;

                            if (!verified[next])
                            {
                                VerifyChecksum(hash, pieces.Hashes[next], Math.Min(pieces.Length, total - next * pieces.Length));
                                hash.Initialize();
                                verified[next] = true;
                                changed = true;
                                savedBytes += Math.Min(pieces.Length, total - next * pieces.Length);
                            }
                            next++;
                            remaining = Math.Min(pieces.Length, total - next * pieces.Length);
                        }
                        double elapsed = rate.Elapsed.TotalSeconds;
                        if (elapsed - lastReport >= .20)
                        {
                            progress.Report((savedBytes, total, (received - lastReceived) / (elapsed - lastReport), false));
                            lastReport = elapsed;
                            lastReceived = received;
                        }
                        if (changed && elapsed - lastCheckpoint >= 2)
                        {
                            Save();
                            changed = false;
                            lastCheckpoint = elapsed;
                        }
                    });
                }
                finally { if (changed) Save(); }
            }
        }

        progress.Report((total, total, 0, true));
        if (file.Checksum != null)
        {
            output.Position = 0;
            using var hash = CreateChecksum(file.Checksum);
            var buffer = new byte[65536];
            int read;
            while ((read = await output.ReadAsync(buffer, 0, buffer.Length, token)) != 0)
                hash.TransformBlock(buffer, 0, read, null, 0);
            VerifyChecksum(hash, file.Checksum, total);
        }
        return total;
    }

    private async Task<long> ProbeMetalinkSize(DownloadFile file, IProgress<AccountTransferStatus> accountStatus,
        Action<string> activity, CancellationToken token)
    {
        foreach (Uri mirror in file.MetalinkMirrors.Where(uri => uri.Scheme is "http" or "https"))
        {
            using var connection = new Connection(this);
            var current = new DownloadFile { Url = mirror, Name = file.Name, MetalinkMirrors = file.MetalinkMirrors };
            try
            {
                using var response = await discovery.OpenHttp(current, null, accountStatus.Report, token,
                    new RangeHeaderValue(0, 0), activity: activity);
                if (response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.Length is long total &&
                    MatchesRange(response, 0, 0, total))
                    return total;
                if (response.StatusCode == HttpStatusCode.OK && !Discovery.IsUnexpectedHtml(response, file) &&
                    response.Content.Headers.ContentLength is long length)
                    return length;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or InvalidDataException or TimeoutException) { }
        }
        throw new InvalidDataException("The Metalink manifest and its mirrors did not identify the size needed to verify pieces.");
    }
}
