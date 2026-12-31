using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Transfers
{
    internal const string UsenetCheckpointSuffix = ".nzb.json";
    private const long UnknownUuencodedLength = -1;
    private static readonly Regex YencFields = new(@"(?:^| )(?<name>[a-z0-9]+)=(?<value>[^ ]+)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex UuencodedHeader = new(@"Abegin [0-7]{3,4} .+z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly uint[] UsenetCrcTable = MakeUsenetCrcTable();

    private static uint[] MakeUsenetCrcTable()
    {
        var values = new uint[256];
        for (uint index = 0; index < values.Length; index++)
        {
            uint crc = index;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xedb88320u);
            values[index] = crc;
        }
        return values;
    }

    private static string UsenetIdentity(UsenetFile file)
    {
        using var hash = SHA256.Create();
        string identity = (file.Provider == null ? "" : file.Provider + "\n") + file.AccountName + "\n" + string.Join("\n", file.Articles);
        if (file.Crc32 != null) identity += "\nCRC32:" + file.Crc32;
        return Discovery.Hex(hash.ComputeHash(Encoding.UTF8.GetBytes(identity)));
    }

    private static SegmentCheckpoint ReadUsenetCheckpoint(string partial, UsenetFile file, bool commitPending = false)
    {
        if (file?.Articles == null) return null;
        var state = ReadSegmentCheckpoint(partial, UsenetCheckpointSuffix, commitPending);
        return state != null && state.Parts <= file.Articles.Length &&
            (state.Parts == file.Articles.Length
                ? state.Total == state.Bytes : state.Total > state.Bytes || state.Total == UnknownUuencodedLength) &&
            state.Identity == UsenetIdentity(file) ? state : null;
    }

    private static async Task<bool> TryImportUsenetCheckpoint(DownloadFile file, DownloadFile replacement, string stage,
        string partial, CancellationToken token)
    {
        var manifest = replacement.Usenet;
        string marker = partial + UsenetCheckpointSuffix;
        if (ReadUsenetCheckpoint(partial, manifest) != null) return true;
        var parts = replacement.LegacyUsenetParts;
        if (parts == null || replacement.Size is not > 0 || replacement.HasEstimatedSize ||
            string.IsNullOrEmpty(file.Name) || FileNames.Safe(file.Name) != file.Name ||
            File.Exists(marker) || File.Exists(partial + ".json")) return false;
        long total = replacement.Size.Value;
        string source = Path.Combine(stage, file.Name + ".part");
        if (!File.Exists(source) ||
            (File.GetAttributes(source) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
        bool exists = File.Exists(partial);
        if (exists && (File.GetAttributes(partial) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
        string temporary = partial + "." + Guid.NewGuid().ToString("N") + ".importing";
        bool moved = false;
        try
        {
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            var state = new SegmentCheckpoint { Identity = UsenetIdentity(manifest), Total = total, Crc = uint.MaxValue };
            var buffer = new byte[65536];
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                foreach (var candidate in parts)
                {
                    if (candidate is not { } part || part.Begin - 1 != state.Bytes || part.End > input.Length || part.End > total ||
                        (state.Parts == parts.Length - 1) != (part.End == total)) break;
                    long remaining = part.End - state.Bytes;
                    uint segmentCrc = uint.MaxValue;
                    uint crc = state.Crc;
                    while (remaining > 0)
                    {
                        int read = await input.ReadAsync(buffer, 0, (int)Math.Min(remaining, buffer.Length), token);
                        if (read == 0) throw new EndOfStreamException("The saved Usenet article is incomplete.");
                        for (int index = 0; index < read; index++)
                        {
                            byte value = buffer[index];
                            segmentCrc = UsenetCrcTable[(segmentCrc ^ value) & 0xff] ^ (segmentCrc >> 8);
                            crc = UsenetCrcTable[(crc ^ value) & 0xff] ^ (crc >> 8);
                        }
                        await output.WriteAsync(buffer, 0, read, token);
                        remaining -= read;
                    }
                    if (~segmentCrc != part.Crc) break;
                    state.Bytes = part.End;
                    state.Parts++;
                    state.Crc = crc;
                }
                if (state.Parts == 0 || state.Parts == parts.Length && manifest.Crc32 != null &&
                    !string.Equals(manifest.Crc32, (~state.Crc).ToString("x8", CultureInfo.InvariantCulture),
                        StringComparison.OrdinalIgnoreCase)) return false;
                output.SetLength(state.Bytes);
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            if (exists)
            {
                string expected = await HashUsenetPrefix(temporary, state.Bytes, token);
                if (!string.Equals(await HashUsenetPrefix(partial, state.Bytes, token), expected, StringComparison.Ordinal))
                    return false;
            }
            else
            {
                File.Move(temporary, partial);
                moved = true;
            }
            ResumeQueue.WriteAtomic(marker, Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(state)));
            return true;
        }
        catch
        {
            if (moved) TryDelete(partial);
            throw;
        }
        finally { TryDelete(temporary); }
    }

    private static async Task<string> HashUsenetPrefix(string path, long length, CancellationToken token)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        if (input.Length != length) return null;
        using var hash = SHA256.Create();
        var buffer = new byte[65536];
        int count;
        while ((count = await input.ReadAsync(buffer, 0, buffer.Length, token)) > 0)
            hash.TransformBlock(buffer, 0, count, null, 0);
        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Discovery.Hex(hash.Hash);
    }

    private async Task<long> DownloadUsenet(DownloadFile file, string partial, SavedAccount account, SavedAccount[] available,
        IProgress<(long, long?, double, bool)> progress, IProgress<AccountTransferStatus> accountStatus,
        Action<string> activity, CancellationToken token, Work work)
    {
        var manifest = file.Usenet;
        string provider = manifest.Provider ?? Discovery.Astraweb;
        if (account != null && (account.Provider != provider ||
            !string.Equals(manifest.AccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException($"Enable the {Discovery.NewsProviderName(provider)} account selected when this NZB was added.");
        if (manifest.Articles == null || manifest.Articles.Length == 0)
            throw new InvalidDataException("The saved NZB contains no articles.");

        long? expected = file.HasEstimatedSize ? null : file.Size;
        string marker = partial + UsenetCheckpointSuffix;
        var state = ReadUsenetCheckpoint(partial, manifest, commitPending: true);
        if (state == null)
        {
            ResumeQueue.DeleteCheckpoint(marker);
            state = new SegmentCheckpoint { Identity = UsenetIdentity(manifest), Crc = uint.MaxValue };
        }
        else
        {
            if (expected.HasValue && (state.Total == UnknownUuencodedLength ? state.Bytes >= expected.Value : state.Total != expected.Value))
                throw new InvalidDataException($"Size check failed. {DescribeReceivedBytes(state.Bytes, expected)}");
            activity($"Resuming after {state.Parts} complete Usenet articles.");
            if (state.Parts == manifest.Articles.Length && state.Bytes == state.Total) return state.Bytes;
        }

        using var output = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 65536, true);
        output.SetLength(state.Bytes);
        output.Position = state.Bytes;
        var rate = Stopwatch.StartNew();
        long initialBytes = state.Bytes;

        async Task Commit(int index, NewsArticleReader reader)
        {
            token.ThrowIfCancellationRequested();
            bool final = index + 1 == manifest.Articles.Length;
            var part = await CopyUsenetArticle(reader, output, state, expected, index + 1, final,
                manifest.Articles.Length > 1, token);
            if (expected.HasValue && part.Total != UnknownUuencodedLength && part.Total != expected.Value)
                throw new InvalidDataException($"Size check failed. {DescribeReceivedBytes(part.Total, expected)}");
            if (final && manifest.Crc32 != null && !string.Equals(manifest.Crc32,
                (~part.Crc).ToString("x8", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase))
                throw new IOException("The Usenet file failed its saved CRC32 check.");
            var next = new SegmentCheckpoint
            {
                Identity = state.Identity, Parts = index + 1, Bytes = state.Bytes + part.Length,
                Total = part.Total, Crc = part.Crc
            };
            output.Flush(true);
            ResumeQueue.WriteAtomic(marker, Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(next)));
            state = next;
            double seconds = Math.Max(rate.Elapsed.TotalSeconds, .001);
            progress.Report((state.Bytes, state.Total == UnknownUuencodedLength ? expected : state.Total,
                (state.Bytes - initialBytes) / seconds, final));
        }

        try
        {
            var servers = (available ?? new[] { account }).Where(Discovery.IsNativeUsenetAccount)
                .OrderBy(candidate => candidate != account)
                .ThenBy(candidate => candidate.NewsSettings?.Priority ?? 0).ToArray();
            if (servers.Length == 0) throw new IOException("Enable a Usenet account to download this NZB.");
            var eligible = servers.Where(candidate => WithinNewsRetention(candidate, manifest.PostedAt)).ToArray();
            if (eligible.Length == 0) throw new IOException("The article date is outside the retention of the enabled Usenet servers.");

            var unavailable = new HashSet<SavedAccount>();
            while (state.Parts < manifest.Articles.Length)
            {
                int startingPart = state.Parts;
                IOException lastError = null;
                bool missingArticle = false;
                foreach (var server in eligible)
                {
                    token.ThrowIfCancellationRequested();
                    var key = Discovery.NewsAccountKey(server);
                    if (unavailable.Contains(server) ||
                        optionalNewsBackoff.TryGetValue(key, out var retryAt) && retryAt > DateTime.UtcNow) continue;
                    string label = Discovery.NewsServerDescription(server);
                    string protocol = Discovery.UsesPlaintextNews(server) ? "NNTP" : "TLS";
                    activity($"Connecting to {label} over {protocol}.");
                    string expiry = Discovery.NewsExpirationNotice(server);
                    if (expiry != null) activity($"{label}: {expiry}");
                    int end = missingArticle ? state.Parts + 1 : manifest.Articles.Length;
                    try
                    {
                        try
                        {
                            await ReceiveNewsArticles(server, manifest, partial, state.Parts, end, Commit, accountStatus, token, work);
                        }
                        catch (Discovery.NewsServerUnavailable) when (server.NewsSettings?.Required == true && !token.IsCancellationRequested)
                        {
                            activity($"Waiting five minutes to retry required server {label}.");
                            output.SetLength(state.Bytes);
                            output.Position = state.Bytes;
                            await Task.Delay(TimeSpan.FromMinutes(5), token);
                            await ReceiveNewsArticles(server, manifest, partial, state.Parts, end, Commit, accountStatus, token, work);
                        }
                        break;
                    }
                    catch (Exception error) when (error is NewsArticleUnavailable or Discovery.NewsServerUnavailable)
                    {
                        lastError = (IOException)error;
                        output.SetLength(state.Bytes);
                        output.Position = state.Bytes;
                        activity($"{label}: {error.Message}");
                        if (error is NewsArticleUnavailable)
                        {
                            missingArticle = true;
                            continue;
                        }
                        if (server.NewsSettings?.Required == true) throw;
                        if (server.NewsSettings?.Optional == true)
                            optionalNewsBackoff[key] = DateTime.UtcNow.AddMinutes(10);
                        unavailable.Add(server);
                    }
                }
                if (state.Parts == startingPart)
                    throw lastError ?? new IOException("No enabled Usenet server is available for this article.");
            }
            return state.Bytes;
        }
        finally
        {
            output.SetLength(state.Bytes);
        }
    }

    private readonly ConcurrentDictionary<(string Provider, string Name), DateTime> optionalNewsBackoff = new();

    private sealed class NewsArticleReader
    {
        private readonly Stream stream;
        private readonly CancellationTokenSource timeout;
        private readonly TimeSpan readTimeout;
        private readonly Action<int> recordIncoming;
        private readonly byte[] buffer = new byte[32768];
        private readonly byte[] line = new byte[65536];
        private int index;
        private int length;
        private bool groupSelected;

        public NewsArticleReader(Stream stream, CancellationTokenSource timeout, TimeSpan readTimeout, Action<int> recordIncoming = null)
        {
            this.stream = stream;
            this.timeout = timeout;
            this.readTimeout = readTimeout;
            this.recordIncoming = recordIncoming;
        }

        public async Task BeginBody(string id, string[] groups)
        {
            string command = BodyCommand(id);
            int status = await Command(command);
            if (status == 412 && !groupSelected)
            {
                foreach (string group in groups ?? Array.Empty<string>())
                {
                    if (string.IsNullOrEmpty(group) || group.Length > 200 ||
                        group.Any(character => !char.IsLetterOrDigit(character) && character is not ('.' or '-' or '_' or '+'))) continue;
                    if (await Command("GROUP " + group) != 211) continue;
                    groupSelected = true;
                    status = await Command(command);
                    if (status == 222) break;
                }
            }
            CheckBodyStatus(status);
        }

        private async Task<int> Command(string command)
        {
            await WriteCommands(command + "\r\n");
            return await ReadStatus();
        }

        private static string BodyCommand(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 240 ||
                id.Any(character => character is < '!' or > '~' or '<' or '>'))
                throw new InvalidDataException("The saved NZB contains an invalid article reference.");
            return "BODY <" + id + ">";
        }

        public Task RequestBodies(IEnumerable<string> ids) =>
            WriteCommands(string.Join("\r\n", ids.Select(BodyCommand)) + "\r\n");

        public async Task BeginRequestedBody() => CheckBodyStatus(await ReadStatus());

        private static void CheckBodyStatus(int status)
        {
            if (status != 222) throw new NewsArticleUnavailable(status);
        }

        private async Task WriteCommands(string command)
        {
            timeout.CancelAfter(readTimeout);
            byte[] bytes = Encoding.ASCII.GetBytes(command);
            await stream.WriteAsync(bytes, 0, bytes.Length, timeout.Token).ConfigureAwait(false);
        }

        private async Task<int> ReadStatus()
        {
            var reply = await ReadLine();
            if (reply.Count < 3 || !int.TryParse(Encoding.ASCII.GetString(reply.Array, 0, 3), NumberStyles.None,
                CultureInfo.InvariantCulture, out int status))
                throw new IOException("The news server returned an invalid status.");
            return status;
        }

        private async Task<ArraySegment<byte>> ReadLine()
        {
            int position = 0;
            do
            {
                if (index == length)
                {
                    timeout.CancelAfter(readTimeout);
                    length = await stream.ReadAsync(buffer, 0, buffer.Length, timeout.Token).ConfigureAwait(false);
                    if (length > 0) recordIncoming?.Invoke(length);
                    index = 0;
                    if (length == 0)
                        throw new Discovery.NewsServerUnavailable("The news server ended the connection inside an article.", null);
                }
                int end = Array.IndexOf(buffer, (byte)'\n', index, length - index);
                int count = (end < 0 ? length : end) - index;
                if (count > line.Length - position) throw new IOException("The Usenet article contains an oversized line.");
                Buffer.BlockCopy(buffer, index, line, position, count);
                position += count;
                index = end < 0 ? length : end + 1;
                if (end >= 0)
                    return new ArraySegment<byte>(line, 0, position > 0 && line[position - 1] == '\r' ? position - 1 : position);
            } while (true);
        }

        public async Task CopyRawBody(Stream output)
        {
            var endOfLine = new byte[] { 13, 10 };
            long written = 0;
            while (true)
            {
                var value = await ReadLine();
                written += value.Count + endOfLine.Length;
                if (written > 128L * 1024 * 1024)
                    throw new InvalidDataException("The staged Usenet article exceeds 128 MiB.");
                await output.WriteAsync(value.Array, value.Offset, value.Count, timeout.Token);
                await output.WriteAsync(endOfLine, 0, endOfLine.Length, timeout.Token);
                if (value.Count == 1 && line[0] == '.') return;
            }
        }

        public async Task<ArraySegment<byte>?> ReadBodyLine()
        {
            var value = await ReadLine();
            if (value.Count > 0 && line[0] == '.')
            {
                if (value.Count == 1) return null;
                if (line[1] == '.') return new ArraySegment<byte>(line, 1, value.Count - 1);
            }
            return value;
        }
    }

    private static bool StartsYenc(ArraySegment<byte> line, string tag)
    {
        if (line.Count < tag.Length) return false;
        for (int index = 0; index < tag.Length; index++)
            if (line.Array[line.Offset + index] != tag[index]) return false;
        return true;
    }

    private static Dictionary<string, string> ReadYencFields(ArraySegment<byte> line)
    {
        string text = Encoding.ASCII.GetString(line.Array, line.Offset, line.Count);
        int nameStart = text.IndexOf(" name=", StringComparison.Ordinal);
        if (nameStart >= 0) text = text.Substring(0, nameStart);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match field in YencFields.Matches(text))
            fields[field.Groups["name"].Value] = field.Groups["value"].Value;
        return fields;
    }

    private static long YencNumber(Dictionary<string, string> fields, string name) =>
        fields.TryGetValue(name, out var value) &&
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long number) ? number : -1;

    private static bool YencCrcMatches(Dictionary<string, string> fields, string name, uint crc) =>
        !fields.TryGetValue(name, out string hash) || hash.Length == 8 &&
        uint.TryParse(hash, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) && expected == ~crc;

    private static async Task<(long Length, long Total, uint Crc)> CopyUsenetArticle(NewsArticleReader reader, Stream output,
        SegmentCheckpoint state, long? expected, int number, bool final, bool multipart, CancellationToken token)
    {
        for (int preamble = 0; preamble < 32 && await reader.ReadBodyLine() is { } line; preamble++)
        {
            if (StartsYenc(line, "=ybegin ") && state.Total != UnknownUuencodedLength)
                return await CopyYencArticle(reader, output, ReadYencFields(line), state.Bytes, state.Total, state.Crc,
                    number, final, multipart, token);
            if (state.Total <= 0 && StartsYenc(line, "begin ") &&
                UuencodedHeader.IsMatch(Encoding.ASCII.GetString(line.Array, line.Offset, line.Count)))
                return await CopyUuencodedArticle(reader, output, state, expected, final, token);
        }
        throw new IOException("The NZB article does not contain a matching yEnc or uuencoded attachment.");
    }

    private static async Task<(long Length, long Total, uint Crc)> CopyYencArticle(NewsArticleReader reader, Stream output,
        Dictionary<string, string> begin, long offset, long expectedTotal, uint cumulative, int number, bool final,
        bool multipart, CancellationToken token)
    {
        long total = YencNumber(begin, "size");
        if (total <= offset || expectedTotal > 0 && total != expectedTotal ||
            begin.ContainsKey("part") && YencNumber(begin, "part") != number)
            throw new IOException("The yEnc header does not match this NZB article.");
        long end = total;
        if (multipart)
        {
            if (await reader.ReadBodyLine() is not { } part || !StartsYenc(part, "=ypart "))
                throw new IOException("The yEnc article is missing its part boundaries.");
            var boundaries = ReadYencFields(part);
            end = YencNumber(boundaries, "end");
            if (YencNumber(boundaries, "begin") != offset + 1 || end <= offset || end > total || final != (end == total))
                throw new IOException("The yEnc article overlaps or does not follow the previous part.");
        }

        long written = 0;
        uint partCrc = uint.MaxValue;
        while (await reader.ReadBodyLine() is { } line)
        {
            if (StartsYenc(line, "=yend "))
            {
                var footer = ReadYencFields(line);
                if (YencNumber(footer, "size") != written || written != end - offset ||
                    footer.ContainsKey("part") && YencNumber(footer, "part") != number ||
                    !YencCrcMatches(footer, "pcrc32", partCrc) ||
                    final && !YencCrcMatches(footer, "crc32", cumulative))
                    throw new IOException("The Usenet article failed its yEnc integrity check.");
                for (int trailer = 0; trailer < 32; trailer++)
                    if (await reader.ReadBodyLine() == null) return (written, total, cumulative);
                throw new IOException("The news server did not terminate the yEnc article.");
            }

            byte[] data = line.Array;
            int count = 0;
            for (int index = 0; index < line.Count; index++)
            {
                int encoded = data[line.Offset + index];
                if (encoded == '=')
                {
                    if (++index == line.Count) throw new IOException("The yEnc article ends with an incomplete escape.");
                    encoded = data[line.Offset + index] - 64;
                }
                byte value = unchecked((byte)(encoded - 42));
                data[count++] = value;
                partCrc = UsenetCrcTable[(partCrc ^ value) & 0xff] ^ (partCrc >> 8);
                cumulative = UsenetCrcTable[(cumulative ^ value) & 0xff] ^ (cumulative >> 8);
            }
            if (count > end - offset - written) throw new IOException("The yEnc article exceeds its declared size.");
            await output.WriteAsync(data, 0, count, token).ConfigureAwait(false);
            written += count;
        }
        throw new IOException("The Usenet article ended before its yEnc footer.");
    }

    private static async Task<(long Length, long Total, uint Crc)> CopyUuencodedArticle(NewsArticleReader reader, Stream output,
        SegmentCheckpoint state, long? expected, bool final, CancellationToken token)
    {
        long written = 0;
        uint crc = state.Crc;
        long capacity = (expected ?? long.MaxValue) - state.Bytes;
        var decoded = new byte[45];
        while (await reader.ReadBodyLine() is { } line)
        {
            int count = DecodeUuencodedLine(line, decoded);
            if (count == 0)
            {
                if (await reader.ReadBodyLine() is not { } end || end.Count != 3 || !StartsYenc(end, "end") ||
                    written == 0 || !final && written == capacity)
                    throw new IOException("The uuencoded article does not have a complete attachment.");
                for (int trailer = 0; trailer < 32; trailer++)
                    if (await reader.ReadBodyLine() == null)
                        return (written, final ? state.Bytes + written : UnknownUuencodedLength, crc);
                throw new IOException("The news server did not terminate the uuencoded article.");
            }
            if (count > capacity - written) throw new IOException("The uuencoded article exceeds the saved file size.");
            for (int index = 0; index < count; index++)
                crc = UsenetCrcTable[(crc ^ decoded[index]) & 0xff] ^ (crc >> 8);
            await output.WriteAsync(decoded, 0, count, token).ConfigureAwait(false);
            written += count;
        }
        throw new IOException("The Usenet article ended before its uuencoded footer.");
    }

    private static int DecodeUuencodedLine(ArraySegment<byte> line, byte[] output)
    {
        if (line.Count == 0) throw new IOException("The uuencoded article contains an empty data line.");
        int count = ReadUuencodedValue(line.Array[line.Offset]);
        if (count > output.Length || line.Count != 1 + (count + 2) / 3 * 4)
            throw new IOException("The uuencoded data line does not match its declared length.");
        int written = 0;
        for (int index = line.Offset + 1; written < count; index += 4)
        {
            int packed = ReadUuencodedValue(line.Array[index]) << 18 | ReadUuencodedValue(line.Array[index + 1]) << 12 |
                ReadUuencodedValue(line.Array[index + 2]) << 6 | ReadUuencodedValue(line.Array[index + 3]);
            output[written++] = (byte)(packed >> 16);
            if (written < count) output[written++] = (byte)(packed >> 8);
            if (written < count) output[written++] = (byte)packed;
        }
        return count;
    }

    private static int ReadUuencodedValue(byte value) =>
        value is >= 32 and <= 96 ? (value - 32) & 63 :
            throw new IOException("The uuencoded data line contains an invalid character.");
}
