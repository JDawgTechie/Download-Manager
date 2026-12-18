using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private HttpResponseMessage OpenMegaRaidContent(Uri[] servers, long first, long last, long length, bool ranged)
    {
        var response = new HttpResponseMessage(ranged ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        {
            Content = new StreamContent(new MegaRaidStream(this, servers, first, last + 1, length))
        };
        response.Content.Headers.ContentLength = last - first + 1;
        if (ranged) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(first, last, length);
        return response;
    }

    private async Task<byte[]> ReadMegaRaidPart(Uri server, long start, int length, CancellationToken token)
    {
        if (length == 0) return Array.Empty<byte>();
        string range = start.ToString(CultureInfo.InvariantCulture) + "-" +
            (start + length - 1).ToString(CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(server.AbsoluteUri.TrimEnd('/') + "/" + range));
        request.Headers.AcceptEncoding.ParseAdd("identity");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        HttpResponseMessage response;
        try { response = await SendForHeaders(request, timeout.Token).ConfigureAwait(false); }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or TimeoutException or OperationCanceledException)
        {
            return null;
        }

        using (response)
        {
            int status = (int)response.StatusCode;
            if (status is 401 or 403 or 429 or 509)
                throw new HttpRequestException($"MEGA refused the transfer (HTTP {status}).");
            if (!response.IsSuccessStatusCode ||
                response.Content.Headers.ContentLength is long contentLength && contentLength != length ||
                response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml" ||
                response.Content.Headers.ContentEncoding.Any(coding => !coding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return null;

            try
            {
                using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var abort = timeout.Token.Register(stream.Dispose);
                var data = new byte[length];
                for (int read = 0; read < length;)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(18));
                    int received = await stream.ReadAsync(data, read, length - read, timeout.Token).ConfigureAwait(false);
                    if (received == 0) return null;
                    read += received;
                }
                return data;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is IOException or HttpRequestException or ObjectDisposedException or OperationCanceledException)
            {
                return null;
            }
        }
    }

    private sealed class MegaRaidStream : Stream
    {
        private const int Sector = 16;
        private const int DataParts = 5;
        private const int Stripe = DataParts * Sector;
        private const int Window = 640 * 1024;

        private readonly Discovery discovery;
        private readonly Uri[] servers;
        private readonly long end;
        private readonly long fileLength;
        private long cursor;
        private byte[] window = Array.Empty<byte>();
        private int windowOffset;

        internal MegaRaidStream(Discovery discovery, Uri[] servers, long start, long end, long fileLength)
        {
            this.discovery = discovery;
            this.servers = servers;
            this.end = end;
            this.fileLength = fileLength;
            cursor = start;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (count == 0 || cursor == end) return 0;
            if (windowOffset == window.Length) await FillWindow(token).ConfigureAwait(false);
            int read = Math.Min(count, window.Length - windowOffset);
            Buffer.BlockCopy(window, windowOffset, buffer, offset, read);
            cursor += read;
            windowOffset += read;
            return read;
        }

        private int WindowPartLength(int part, long start, long stop)
        {
            long complete = fileLength / Stripe * Sector;
            int tail = (int)(fileLength % Stripe) - Math.Max(0, part - 1) * Sector;
            long length = complete + Math.Min(Sector, Math.Max(0, tail));
            return (int)Math.Max(0, Math.Min(length, stop) - start);
        }

        private async Task FillWindow(CancellationToken token)
        {
            long baseOffset = cursor / Stripe * Stripe;
            int windowLength = (int)Math.Min(Window, end - baseOffset);
            long firstPartOffset = baseOffset / Stripe * Sector;
            long stopPartOffset = firstPartOffset + (windowLength + Stripe - 1) / Stripe * Sector;
            var requests = new Task<byte[]>[DataParts];
            for (int index = 0; index < DataParts; index++)
                requests[index] = discovery.ReadMegaRaidPart(servers[index + 1], firstPartOffset,
                    WindowPartLength(index + 1, firstPartOffset, stopPartOffset), token);
            var data = await Task.WhenAll(requests).ConfigureAwait(false);
            int missing = Array.IndexOf(data, null);
            if (missing >= 0)
            {
                if (Array.IndexOf(data, null, missing + 1) >= 0)
                    throw new IOException("Two MEGA download servers did not return their data.");
                var parity = await discovery.ReadMegaRaidPart(servers[0], firstPartOffset,
                    WindowPartLength(0, firstPartOffset, stopPartOffset), token).ConfigureAwait(false);
                if (parity == null) throw new IOException("MEGA could not recover the missing download data.");

                foreach (var part in data)
                {
                    if (part == null) continue;
                    for (int index = 0; index < part.Length; index++) parity[index] ^= part[index];
                }
                data[missing] = parity;
            }

            window = new byte[windowLength];
            for (int start = 0; start < windowLength; start += Sector)
            {
                int index = start / Sector % DataParts;
                int source = start / Stripe * Sector;
                Buffer.BlockCopy(data[index], source, window, start, Math.Min(Sector, windowLength - start));
            }
            windowOffset = (int)(cursor - baseOffset);
        }
    }
}
