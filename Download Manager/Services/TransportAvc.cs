using System.IO;

namespace DownloadManager;

internal sealed class TransportAvc
{
    internal sealed record Format(int Width, int Height, int Chroma, int LumaDepth, int ChromaDepth);

    internal byte[] Sequence { get; private set; }
    internal byte[] Picture { get; private set; }
    internal Format VideoFormat { get; private set; }

    internal (byte[] Data, bool Sync) Sample(byte[] annexB)
    {
        using var output = new MemoryStream(annexB.Length);
        int start = FindStart(annexB, 0, out int prefix);
        if (start < 0 || annexB.Take(start).Any(value => value != 0))
            throw new InvalidDataException("The H.264 stream has no Annex B start code.");
        bool slice = false;
        bool sync = false;
        while (start >= 0)
        {
            int payload = start + prefix;
            int next = FindStart(annexB, payload, out prefix);
            int end = next < 0 ? annexB.Length : next;
            while (end > payload && annexB[end - 1] == 0) end--;
            if (end <= payload || (annexB[payload] & 0x80) != 0)
                throw new InvalidDataException("The H.264 stream contains an invalid NAL unit.");

            int type = annexB[payload] & 31;
            int length = end - payload;
            switch (type)
            {
                case 7:
                    Sequence = StableParameterSet(Sequence, annexB, payload, length);
                    VideoFormat ??= ReadFormat(Sequence);
                    break;
                case 8:
                    Picture = StableParameterSet(Picture, annexB, payload, length);
                    break;
                case 9:
                    if (slice) throw new InvalidDataException("Multiple H.264 access units share one transport timestamp.");
                    break;
                default:
                    if (type is 1 or 5)
                    {
                        if (length < 2 || slice && (annexB[payload + 1] & 0x80) != 0)
                            throw new InvalidDataException("Multiple H.264 pictures share one transport timestamp.");
                        slice = true;
                        sync |= type == 5;
                    }
                    else if (type is not (6 or 10 or 11 or 12))
                        throw new InvalidDataException("The H.264 stream uses an unsupported NAL unit type.");
                    output.WriteByte((byte)(length >> 24));
                    output.WriteByte((byte)(length >> 16));
                    output.WriteByte((byte)(length >> 8));
                    output.WriteByte((byte)length);
                    output.Write(annexB, payload, length);
                    break;
            }
            start = next;
        }
        if (!slice) return (null, false);
        if (Sequence == null || Picture == null)
            throw new InvalidDataException("The H.264 stream lacks the parameters needed to write an MP4.");
        return (output.ToArray(), sync);
    }

    internal static byte[] StableParameterSet(byte[] existing, byte[] source, int start, int length)
    {
        if (length > ushort.MaxValue) throw new InvalidDataException("A video parameter set is too large.");
        if (existing == null)
        {
            var value = new byte[length];
            Buffer.BlockCopy(source, start, value, 0, length);
            return value;
        }
        if (existing.Length != length) throw new InvalidDataException("The video format changed during the download.");
        for (int index = 0; index < length; index++)
        {
            if (existing[index] != source[start + index])
                throw new InvalidDataException("The video format changed during the download.");
        }
        return existing;
    }

    internal static int FindStart(byte[] bytes, int offset, out int size)
    {
        for (int index = offset; index + 2 < bytes.Length; index++)
        {
            if (bytes[index] != 0 || bytes[index + 1] != 0) continue;
            if (bytes[index + 2] == 1)
            {
                size = 3;
                return index;
            }
            if (bytes[index + 2] == 0 && index + 3 < bytes.Length && bytes[index + 3] == 1)
            {
                size = 4;
                return index;
            }
        }
        size = 0;
        return -1;
    }

    internal static bool HasExtendedParameters(byte profile) =>
        profile is 44 or 83 or 86 or 100 or 110 or 118 or 122 or 128 or 134 or 135 or 138 or 139 or 144 or 244;

    private static Format ReadFormat(byte[] sequence)
    {
        if (sequence.Length < 5) throw new InvalidDataException("The H.264 sequence parameters are incomplete.");
        var bits = new Bits(Unescape(sequence, 4));
        bits.Unsigned(31);
        int chroma = 1;
        int lumaDepth = 0;
        int chromaDepth = 0;
        bool separateColor = false;
        if (HasExtendedParameters(sequence[1]))
        {
            chroma = bits.Unsigned(3);
            separateColor = chroma == 3 && bits.Next() != 0;
            lumaDepth = bits.Unsigned(6);
            chromaDepth = bits.Unsigned(6);
            bits.Next();
            if (bits.Next() != 0)
            {
                for (int index = 0; index < (chroma == 3 ? 12 : 8); index++)
                {
                    if (bits.Next() == 0) continue;
                    int previous = 8;
                    int next = 8;
                    for (int item = 0; item < (index < 6 ? 16 : 64); item++)
                    {
                        if (next != 0) next = (previous + bits.Signed() + 256) & 255;
                        if (next != 0) previous = next;
                    }
                }
            }
        }
        bits.Unsigned(12);
        int order = bits.Unsigned(2);
        if (order == 0) bits.Unsigned(12);
        if (order == 1)
        {
            bits.Next();
            bits.Signed();
            bits.Signed();
            int count = bits.Unsigned(255);
            for (int index = 0; index < count; index++) bits.Signed();
        }
        bits.Unsigned(65535);
        bits.Next();
        int width = (bits.Unsigned(4094) + 1) * 16;
        int height = (bits.Unsigned(4094) + 1) * 16;
        int fields = 2 - bits.Next();
        height *= fields;
        if (fields == 2) bits.Next();
        bits.Next();
        if (bits.Next() != 0)
        {
            int subsampling = separateColor ? 0 : chroma;
            int horizontal = subsampling is 1 or 2 ? 2 : 1;
            int vertical = (subsampling == 1 ? 2 : 1) * fields;
            width -= horizontal * (bits.Unsigned(65535) + bits.Unsigned(65535));
            height -= vertical * (bits.Unsigned(65535) + bits.Unsigned(65535));
        }
        if (width <= 0 || width > ushort.MaxValue || height <= 0 || height > ushort.MaxValue)
            throw new InvalidDataException("The H.264 frame dimensions are invalid.");
        return new Format(width, height, chroma, lumaDepth, chromaDepth);
    }

    internal static byte[] Unescape(byte[] sequence, int offset)
    {
        using var unescaped = new MemoryStream();
        int zeros = 0;
        for (int index = offset; index < sequence.Length; index++)
        {
            byte value = sequence[index];
            if (zeros == 2 && value == 3)
            {
                zeros = 0;
                continue;
            }
            unescaped.WriteByte(value);
            zeros = value == 0 ? zeros + 1 : 0;
        }
        return unescaped.ToArray();
    }

    internal sealed class Bits
    {
        private readonly byte[] bytes;
        private int position;

        internal Bits(byte[] bytes) => this.bytes = bytes;

        internal int Next()
        {
            if (position / 8 >= bytes.Length) throw new InvalidDataException("The video sequence parameters are truncated.");
            int value = bytes[position / 8] >> (7 - position % 8) & 1;
            position++;
            return value;
        }

        internal int Unsigned(int limit)
        {
            int zeros = 0;
            while (Next() == 0)
            {
                if (++zeros > 23) throw new InvalidDataException("A video sequence parameter is out of range.");
            }
            int value = 1;
            for (int index = 0; index < zeros; index++) value = value * 2 + Next();
            if (value - 1 > limit) throw new InvalidDataException("A video sequence parameter is out of range.");
            return value - 1;
        }

        internal int Signed()
        {
            int value = Unsigned(0x7fffff);
            return (value & 1) == 0 ? -(value / 2) : (value + 1) / 2;
        }
    }
}
