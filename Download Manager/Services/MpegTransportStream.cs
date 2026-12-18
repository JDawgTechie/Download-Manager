using System.IO;

namespace DownloadManager;

internal static class MpegTransportStream
{
    internal sealed record Packet(int StreamType, int StreamId, long PresentationTime, long DecodeTime, byte[] Data);

    private const int PacketSize = 188;
    private const int NullStream = 0x1fff;
    private const int MaximumPesSize = 32 * 1024 * 1024;

    internal static bool IsVideo(int type) => type is 0x1b or 0x24;

    internal static async Task<bool> IsSupported(Stream input, CancellationToken token)
    {
        using var reader = new Demultiplexer(_ => { });
        var packet = new byte[PacketSize];
        for (int index = 0; index < 512; index++)
        {
            int count = 0;
            while (count < packet.Length)
            {
                int read = await input.ReadAsync(packet, count, packet.Length - count, token);
                if (read == 0) return false;
                count += read;
            }
            reader.ReadPacket(packet);
            if (reader.HasProgram) return reader.SupportedProgram;
        }
        return false;
    }

    internal static void Read(Stream input, Action<Packet> receive, CancellationToken token)
    {
        using var reader = new Demultiplexer(receive);
        var packet = new byte[PacketSize];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = input.Read(packet, 0, packet.Length);
            if (count == 0) break;
            while (count < packet.Length)
            {
                int read = input.Read(packet, count, packet.Length - count);
                if (read == 0) throw new InvalidDataException("The MPEG transport stream ends within a packet.");
                count += read;
            }
            reader.ReadPacket(packet);
        }
        reader.Finish();
    }

    private sealed class Demultiplexer : IDisposable
    {
        private readonly Action<Packet> receive;
        private readonly Section association = new();
        private readonly Section map = new();
        private readonly Dictionary<int, ElementaryStream> streams = new();
        private Dictionary<int, int> programStreams;
        private int program;
        private int mapId = NullStream;

        internal Demultiplexer(Action<Packet> receive) => this.receive = receive;
        internal bool HasProgram => programStreams != null;
        internal bool SupportedProgram => programStreams.Values.Count(IsVideo) == 1 &&
            programStreams.Values.Count(type => type == 0x0f) <= 1 &&
            programStreams.Values.All(type => IsVideo(type) || type is 0x0f or 0x15 or 0x86);

        internal void ReadPacket(byte[] packet)
        {
            if (packet[0] != 0x47 || (packet[3] & 0x30) == 0)
                throw new InvalidDataException("The MPEG transport packet header is invalid.");
            int id = (packet[1] & 31) << 8 | packet[2];
            bool control = id == 0 || id == mapId && id != NullStream;
            streams.TryGetValue(id, out var stream);
            if (!control && stream == null) return;

            if ((packet[1] & 0x80) != 0 || (packet[3] & 0xc0) != 0)
                throw new InvalidDataException("The MPEG transport stream has a damaged or scrambled packet.");
            bool hasPayload = (packet[3] & 0x10) != 0;
            bool start = (packet[1] & 0x40) != 0;
            int offset = 4;
            bool discontinuity = false;
            if ((packet[3] & 0x20) != 0)
            {
                offset += 1 + packet[4];
                if (offset > PacketSize || hasPayload == (offset == PacketSize))
                    throw new InvalidDataException("The MPEG transport packet adaptation field is invalid.");
                discontinuity = packet[4] != 0 && (packet[5] & 0x80) != 0;
            }
            if (control)
            {
                var section = id == 0 ? association : map;
                if (!section.Accept(packet, hasPayload, discontinuity)) return;
                if (id == 0) section.Read(packet, offset, start, ReadAssociation);
                else section.Read(packet, offset, start, ReadMap);
            }
            else
            {
                if (!stream.Accept(packet, hasPayload, discontinuity)) return;
                stream.Read(packet, offset, start, receive);
            }
        }

        private void ReadAssociation(byte[] data, int size)
        {
            if (data[0] != 0 || size < 12 || (size - 12) % 4 != 0 || data[6] != 0 || data[7] != 0)
                throw new InvalidDataException("The MPEG transport stream has an unsupported program association table.");
            if ((data[5] & 1) == 0) return;

            int selectedProgram = 0;
            int selectedMap = NullStream;
            for (int index = 8; index < size - 4; index += 4)
            {
                int number = data[index] << 8 | data[index + 1];
                if (number == 0) continue;
                if (selectedProgram != 0)
                    throw new InvalidDataException("The MPEG transport stream has multiple programs.");
                selectedProgram = number;
                selectedMap = (data[index + 2] & 31) << 8 | data[index + 3];
            }

            if (selectedProgram == 0 || selectedMap == NullStream || selectedMap < 0x10 ||
                program != 0 && (program != selectedProgram || mapId != selectedMap))
                throw new InvalidDataException("The MPEG transport stream program changed or is missing.");
            program = selectedProgram;
            mapId = selectedMap;
        }

        private void ReadMap(byte[] data, int size)
        {
            if (data[0] != 2 || size < 16 || data[6] != 0 || data[7] != 0 ||
                (data[3] << 8 | data[4]) != program)
                throw new InvalidDataException("The MPEG transport stream has an invalid program map.");
            if ((data[5] & 1) == 0) return;

            var discovered = new Dictionary<int, int>();
            int end = size - 4;
            int index = 12 + ((data[10] & 15) << 8 | data[11]);
            if (index > end) throw new InvalidDataException("The MPEG transport stream program descriptors are truncated.");
            while (index < end)
            {
                if (end - index < 5) throw new InvalidDataException("The MPEG transport stream has a truncated stream descriptor.");
                int type = data[index];
                int id = (data[index + 1] & 31) << 8 | data[index + 2];
                int length = (data[index + 3] & 15) << 8 | data[index + 4];
                index += 5 + length;
                if (index > end || id == mapId || id == NullStream || id < 0x10 || discovered.ContainsKey(id))
                    throw new InvalidDataException("The MPEG transport stream contains an invalid elementary stream.");
                discovered.Add(id, type);
            }
            if (programStreams != null)
            {
                if (programStreams.Count != discovered.Count ||
                    discovered.Any(item => !programStreams.TryGetValue(item.Key, out int type) || type != item.Value))
                    throw new InvalidDataException("The MPEG transport stream changed its elementary streams.");
                return;
            }
            programStreams = discovered;
            foreach (var item in discovered)
            {
                if (IsVideo(item.Value) || item.Value == 0x0f)
                    streams.Add(item.Key, new ElementaryStream(item.Key, item.Value));
            }
        }

        internal void Finish()
        {
            if (programStreams == null) throw new InvalidDataException("The MPEG transport stream has no program map.");
            if (!SupportedProgram) throw new InvalidDataException("The MPEG transport stream uses an unsupported program.");
            foreach (var stream in streams.Values) stream.Finish(receive);
            if (streams.Values.Any(stream => !stream.HasData))
                throw new InvalidDataException("The MPEG transport stream is missing a declared media track.");
        }

        public void Dispose()
        {
            foreach (var stream in streams.Values) stream.Dispose();
        }
    }

    private abstract class PacketSequence
    {
        private readonly byte[] previous = new byte[PacketSize];
        private int counter = -1;

        internal bool Accept(byte[] packet, bool hasPayload, bool discontinuity)
        {
            if (discontinuity && counter >= 0)
                throw new InvalidDataException("The MPEG transport stream has a discontinuity.");
            if (!hasPayload) return false;
            int next = packet[3] & 15;
            if (counter >= 0 && next != (counter + 1) % 16)
            {
                if (counter == next && packet.SequenceEqual(previous)) return false;
                throw new InvalidDataException("The MPEG transport stream is missing packets.");
            }
            counter = next;
            Buffer.BlockCopy(packet, 0, previous, 0, packet.Length);
            return true;
        }

    }

    private sealed class Section : PacketSequence
    {
        private readonly byte[] data = new byte[1024];
        private int count;
        private int length;

        internal void Read(byte[] packet, int offset, bool start, Action<byte[], int> receive)
        {
            if (!start)
            {
                if (count != 0) Append(packet, offset, packet.Length, receive);
                return;
            }
            int pointer = packet[offset++];
            int first = offset + pointer;
            if (first >= packet.Length)
                throw new InvalidDataException("The MPEG transport table pointer is invalid.");
            if (count != 0)
            {
                Append(packet, offset, first, receive);
                if (count != 0) throw new InvalidDataException("The MPEG transport table was interrupted.");
            }
            while (first < packet.Length && packet[first] != 0xff)
                first = Append(packet, first, packet.Length, receive);
        }

        private int Append(byte[] packet, int offset, int end, Action<byte[], int> receive)
        {
            while (offset < end)
            {
                int needed = count < 3 ? 3 : length;
                int copy = Math.Min(needed - count, end - offset);
                Buffer.BlockCopy(packet, offset, data, count, copy);
                offset += copy;
                count += copy;
                if (count == 3 && length == 0)
                {
                    length = 3 + ((data[1] & 15) << 8 | data[2]);
                    if ((data[1] & 0xf0) != 0xb0 || length < 8 || length > data.Length)
                        throw new InvalidDataException("The MPEG transport table has an invalid section header.");
                }
                if (count == length)
                {
                    if (!HasValidCrc(data, length)) throw new InvalidDataException("The MPEG transport table checksum is invalid.");
                    receive(data, length);
                    Reset();
                    break;
                }
            }
            return offset;
        }

        private void Reset() => count = length = 0;

        private static bool HasValidCrc(byte[] bytes, int length)
        {
            uint crc = uint.MaxValue;
            for (int index = 0; index < length; index++)
            {
                crc ^= (uint)bytes[index] << 24;
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc << 1) ^ ((crc & 0x80000000) == 0 ? 0u : 0x04c11db7u);
            }
            return crc == 0;
        }
    }

    private sealed class ElementaryStream : PacketSequence, IDisposable
    {
        private readonly int id;
        private readonly MemoryStream pending = new();
        private int length;

        internal ElementaryStream(int id, int type)
        {
            this.id = id;
            Type = type;
        }

        internal int Type { get; }
        internal bool HasData { get; private set; }

        internal void Read(byte[] packet, int offset, bool start, Action<Packet> receive)
        {
            if (start) Finish(receive);
            else if (pending.Length == 0) return;
            int count = packet.Length - offset;
            if (pending.Length + count > MaximumPesSize)
                throw new InvalidDataException("An MPEG elementary stream packet exceeds the supported size.");
            pending.Write(packet, offset, count);
            if (pending.Length < 6) return;

            var bytes = pending.GetBuffer();
            if (length == 0)
            {
                if (bytes[0] != 0 || bytes[1] != 0 || bytes[2] != 1)
                    throw new InvalidDataException("The MPEG elementary stream packet header is invalid.");
                int declared = bytes[4] << 8 | bytes[5];
                if (declared != 0) length = 6 + declared;
            }
            if (length != 0 && pending.Length >= length) Finish(receive);
        }

        internal void Finish(Action<Packet> receive)
        {
            if (pending.Length == 0) return;
            if (pending.Length < 9 || length != 0 && pending.Length != length)
                throw new InvalidDataException("The MPEG elementary stream packet is truncated or longer than declared.");
            var bytes = pending.GetBuffer();
            int flags = bytes[7] >> 6;
            int offset = 9 + bytes[8];
            if ((bytes[6] & 0xc0) != 0x80 || flags == 1 || flags == 2 && bytes[8] < 5 ||
                flags == 3 && bytes[8] < 10 || offset >= pending.Length)
                throw new InvalidDataException("The MPEG elementary stream packet has invalid timestamp or payload fields.");
            long pts = flags == 0 ? -1 : Timestamp(bytes, 9, flags);
            long dts = flags == 3 ? Timestamp(bytes, 14, 1) : pts;
            var payload = new byte[pending.Length - offset];
            Buffer.BlockCopy(bytes, offset, payload, 0, payload.Length);
            receive(new Packet(Type, id, pts, dts, payload));
            HasData = true;
            Reset();
        }

        private void Reset()
        {
            pending.SetLength(0);
            length = 0;
        }

        public void Dispose() => pending.Dispose();

        private static long Timestamp(byte[] bytes, int start, int marker)
        {
            if (bytes[start] >> 4 != marker || (bytes[start] & bytes[start + 2] & bytes[start + 4] & 1) == 0)
                throw new InvalidDataException("The MPEG elementary stream timestamp is invalid.");
            return (long)(bytes[start] & 14) << 29 | (long)bytes[start + 1] << 22 |
                (long)(bytes[start + 2] & 254) << 14 | (long)bytes[start + 3] << 7 | (long)bytes[start + 4] >> 1;
        }
    }
}
