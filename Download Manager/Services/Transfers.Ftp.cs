using System.Diagnostics;
using System.IO;
using System.Net;

namespace DownloadManager;

internal sealed partial class Transfers
{
    private async Task<long> DownloadFtp(DownloadFile file, string partial,
        IProgress<(long, long?, double, bool)> progress, Action<string> activity, CancellationToken token, Work work)
    {
        var (length, stamp) = await FtpIdentity(file.Url, file.FtpUseTls, token);
        long? expected = file.HasEstimatedSize ? null : file.Size;
        if (length.HasValue && expected.HasValue && expected != length)
            throw new InvalidDataException("The FTP file size changed. Find the file again before downloading.");

        string origin = FtpOrigin(file.Url);
        var saved = ReadResumeMap(partial, commitPending: true);
        if (FtpCheckpointMatches(saved, origin, length, stamp, file.Checksum, file.FtpUseTls))
        {
            long offset = saved.Written[0];
            activity($"Resuming FTP from {Display.Bytes(offset)} saved.");
            try
            {
                await ReceiveFtp(file.Url, partial, saved, progress, token, work);
                await VerifyFtp(file, partial, saved, progress, token);
                return saved.Total;
            }
            catch (WebException error) when (!token.IsCancellationRequested &&
                error.Response is FtpWebResponse response && (int)response.StatusCode is 500 or 501 or 502 or 504 or 550)
            {
                error.Response.Dispose();
                activity("The FTP server rejected the restart offset. Requesting the full file.");
            }
            catch (InvalidDataException) when (!token.IsCancellationRequested)
            {
                activity("The resumed FTP file failed verification. Requesting the full file.");
            }

            work.ObservedConnections.Clear();
            (length, stamp) = await FtpIdentity(file.Url, file.FtpUseTls, token);
            if (length.HasValue && expected.HasValue && expected != length)
                throw new InvalidDataException("The FTP file size changed. Find the file again before downloading.");
        }

        ResetPartial(partial);
        activity("Requesting the file over FTP.");
        if (length is long total && total > 0 && (stamp != null || CanVerifyChecksum(file.Checksum)))
        {
            var current = new ResumeMap
            {
                Total = total, FtpModifiedTicks = stamp ?? 0, FtpUseTls = file.FtpUseTls, Checksum = file.Checksum,
                Origin = origin, Written = new long[1]
            };
            await ReceiveFtp(file.Url, partial, current, progress, token, work);
            await VerifyFtp(file, partial, current, progress, token);
            return total;
        }

        var request = Discovery.Ftp(file.Url, WebRequestMethods.Ftp.DownloadFile, file.FtpUseTls);
        using var connection = new Connection(this);
        using var cancel = token.Register(request.Abort);
        using var whole = (FtpWebResponse)await request.GetResponseAsync();
        using var input = whole.GetResponseStream();
        return await CopyVerified(input, partial, expected ?? length, file.Checksum, progress, token, work: work);
    }

    private async Task ReceiveFtp(Uri uri, string partial, ResumeMap map,
        IProgress<(long, long?, double, bool)> progress, CancellationToken token, Work work)
    {
        var request = Discovery.Ftp(uri, WebRequestMethods.Ftp.DownloadFile, map.FtpUseTls);
        long offset = map.Written[0];
        int overlap = (int)Math.Min(offset, 65536);
        request.ContentOffset = offset - overlap;
        using var connection = new Connection(this);
        using var cancel = token.Register(request.Abort);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var abortOpen = timeout.Token.Register(request.Abort);
        using var response = (FtpWebResponse)await request.GetResponseAsync();
        using var input = response.GetResponseStream();
        using var payload = work.ReadPayload();
        if (overlap > 0)
        {
            using (var saved = File.OpenRead(partial))
            {
                saved.Position = request.ContentOffset;
                await VerifyFtpOverlap(saved, input, overlap, timeout.Token);
            }
            Interlocked.Add(ref payloadBytesReceived, overlap);
        }
        abortOpen.Dispose();
        await WriteFtpRange(input, partial, map, progress, token);
    }

    private static async Task VerifyFtpOverlap(Stream saved, Stream source, int count, CancellationToken token)
    {
        var expected = new byte[count];
        var actual = new byte[count];
        int received = 0;
        while (received < count)
        {
            int read = await source.ReadAsync(actual, received, count - received, token);
            if (read == 0) throw new EndOfStreamException("The FTP stream ended before the restart offset was verified.");
            received += read;
        }
        for (int offset = 0; offset < count;)
        {
            int read = await saved.ReadAsync(expected, offset, count - offset, token);
            if (read == 0) throw new InvalidDataException("The saved FTP file ended before its checkpoint.");
            offset += read;
        }
        if (!expected.SequenceEqual(actual))
            throw new InvalidDataException("The FTP server did not return the saved bytes at the restart offset.");
    }

    private async Task WriteFtpRange(Stream input, string partial, ResumeMap map,
        IProgress<(long, long?, double, bool)> progress, CancellationToken token)
    {
        long offset = map.Written[0];
        long received = offset;
        using var output = new FileStream(partial, offset == 0 ? FileMode.CreateNew : FileMode.Open,
            FileAccess.Write, FileShare.None, 65536, true);
        output.SetLength(offset);
        output.Position = offset;
        var clock = Stopwatch.StartNew();
        long lastReported = offset;
        double lastUpdate = 0;
        progress?.Report((offset, map.Total, 0, false));

        void Checkpoint()
        {
            if (received == map.Written[0] || received >= map.Total) return;
            output.Flush(true);
            map.Written[0] = received;
            SaveResumeMap(partial, map);
        }

        try
        {
            await CopyBytes(input, output, map.Total - offset, (_, _, written) =>
            {
                received = offset + written;
                if (received - map.Written[0] >= ResumeCheckpointBytes) Checkpoint();
                double elapsed = clock.Elapsed.TotalSeconds;
                if (elapsed - lastUpdate < .20) return;
                progress?.Report((received, map.Total, (received - lastReported) / (elapsed - lastUpdate), false));
                lastReported = received;
                lastUpdate = elapsed;
            }, token);
            await FlushOutput(output, token);
        }
        finally { Checkpoint(); }
    }

    private static string FtpOrigin(Uri address) => new UriBuilder(address) { Password = "", Fragment = "" }.Uri.AbsoluteUri;

    private static bool FtpCheckpointMatches(ResumeMap map, string origin, long? length, long? stamp, string checksum, bool useTls) =>
        map?.FtpModifiedTicks != null && FtpTimestampMatches(map, stamp) && map.Total == length && map.Origin == origin &&
        map.FtpUseTls == useTls && map.Written[0] > 0 && map.Written[0] < map.Total &&
        string.Equals(map.Checksum, checksum, StringComparison.OrdinalIgnoreCase);

    private static bool FtpTimestampMatches(ResumeMap map, long? stamp) => map.FtpModifiedTicks == (stamp ?? 0) &&
        (stamp != null || CanVerifyChecksum(map.Checksum));

    private static async Task VerifyFtp(DownloadFile file, string partial, ResumeMap map,
        IProgress<(long, long?, double, bool)> progress, CancellationToken token)
    {
        var (length, stamp) = await FtpIdentity(file.Url, file.FtpUseTls, token);
        if (length != map.Total || !FtpTimestampMatches(map, stamp))
            throw new InvalidDataException("The FTP file changed during the download.");
        progress?.Report((map.Total, map.Total, 0, true));
        await VerifySavedFile(partial, map.Total, file.Checksum, token);
    }

    private static async Task<(long? Length, long? Timestamp)> FtpIdentity(Uri uri, bool useTls, CancellationToken token)
    {
        async Task<long?> Query(string method, Func<FtpWebResponse, long?> read)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var request = Discovery.Ftp(uri, method, useTls);
            using var cancel = timeout.Token.Register(request.Abort);
            try
            {
                using var response = (FtpWebResponse)await request.GetResponseAsync();
                return read(response);
            }
            catch (NotSupportedException) { return null; }
            catch (WebException error)
            {
                token.ThrowIfCancellationRequested();
                using var response = error.Response as FtpWebResponse;
                if (response != null && (int)response.StatusCode is 500 or 501 or 502 or 504 or 550) return null;
                throw;
            }
        }

        long? length = await Query(WebRequestMethods.Ftp.GetFileSize, response => Discovery.Length(response.ContentLength));
        if (length is not > 0) return (length, null);
        long? stamp = await Query(WebRequestMethods.Ftp.GetDateTimestamp,
            response => response.LastModified == DateTime.MinValue ? null : response.LastModified.Ticks);
        return (length, stamp);
    }
}
