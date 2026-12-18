using System.IO;

namespace DownloadManager;

internal sealed class TransportHevc
{
    private readonly byte[][] parameters = new byte[3][];
    private byte[] configurationHeader;

    internal int Width { get; private set; }
    internal int Height { get; private set; }

    internal (byte[] Data, bool Sync) Sample(byte[] annexB)
    {
        using var output = new MemoryStream(annexB.Length);
        int start = TransportAvc.FindStart(annexB, 0, out int prefix);
        if (start < 0 || annexB.Take(start).Any(value => value != 0))
            throw new InvalidDataException("The H.265 stream has no Annex B start code.");
        bool picture = false;
        bool sync = false;
        while (start >= 0)
        {
            int payload = start + prefix;
            int next = TransportAvc.FindStart(annexB, payload, out prefix);
            int end = next < 0 ? annexB.Length : next;
            while (end > payload && annexB[end - 1] == 0) end--;
            int length = end - payload;
            if (length < 2 || (annexB[payload] & 0x81) != 0 ||
                (annexB[payload + 1] & 0xf8) != 0 || (annexB[payload + 1] & 7) == 0)
                throw new InvalidDataException("The H.265 stream contains an invalid or layered NAL unit.");

            int type = annexB[payload] >> 1 & 63;
            if (type is >= 32 and <= 34)
            {
                int index = type - 32;
                parameters[index] = TransportAvc.StableParameterSet(parameters[index], annexB, payload, length);
                if (type == 33 && configurationHeader == null) ReadSequence(parameters[index]);
            }
            else if (type == 35)
            {
                if (picture) throw new InvalidDataException("Multiple H.265 access units share one transport timestamp.");
            }
            else if (type <= 31 || type is >= 36 and <= 40)
            {
                if (type <= 31)
                {
                    if (length < 3 || ((annexB[payload + 2] & 0x80) != 0) == picture)
                        throw new InvalidDataException("The H.265 picture boundaries do not match the transport timestamps.");
                    picture = true;
                    sync |= type is >= 16 and <= 21;
                }
                output.WriteByte((byte)(length >> 24));
                output.WriteByte((byte)(length >> 16));
                output.WriteByte((byte)(length >> 8));
                output.WriteByte((byte)length);
                output.Write(annexB, payload, length);
            }
            start = next;
        }
        if (!picture) return (null, false);
        if (parameters.Any(value => value == null))
            throw new InvalidDataException("The H.265 stream lacks the parameters needed to write an MP4.");
        return (output.ToArray(), sync);
    }

    private void ReadSequence(byte[] sequence)
    {
        byte[] data = TransportAvc.Unescape(sequence, 2);
        if (data.Length < 14) throw new InvalidDataException("The H.265 sequence parameters are incomplete.");
        int additionalLayers = data[0] >> 1 & 7;
        if (additionalLayers > 6) throw new InvalidDataException("The H.265 temporal layer count is invalid.");
        var bits = new TransportAvc.Bits(data.Skip(13).ToArray());
        int[] profiles = new int[additionalLayers];
        for (int index = 0; index < profiles.Length; index++)
            profiles[index] = bits.Next() * 2 + bits.Next();
        if (additionalLayers > 0)
            for (int index = 0; index < (8 - additionalLayers) * 2; index++) bits.Next();
        foreach (int flags in profiles)
        {
            int length = ((flags & 2) != 0 ? 88 : 0) + ((flags & 1) != 0 ? 8 : 0);
            for (int index = 0; index < length; index++) bits.Next();
        }
        bits.Unsigned(15);
        int chroma = bits.Unsigned(3);
        bool separateColor = chroma == 3 && bits.Next() != 0;
        int width = bits.Unsigned(ushort.MaxValue);
        int height = bits.Unsigned(ushort.MaxValue);
        if (bits.Next() != 0)
        {
            int cropWidth = (chroma is 1 or 2 && !separateColor) ? 2 : 1;
            int cropHeight = chroma == 1 ? 2 : 1;
            width -= cropWidth * (bits.Unsigned(width) + bits.Unsigned(width));
            height -= cropHeight * (bits.Unsigned(height) + bits.Unsigned(height));
        }
        if (width <= 0 || height <= 0) throw new InvalidDataException("The H.265 frame dimensions are invalid.");
        int lumaDepth = bits.Unsigned(7);
        int chromaDepth = bits.Unsigned(7);
        Width = width;
        Height = height;

        configurationHeader = new byte[]
        {
            1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0xf0, 0, 0xfc, (byte)(0xfc | chroma), (byte)(0xf8 | lumaDepth), (byte)(0xf8 | chromaDepth),
            0, 0, (byte)(((additionalLayers + 1) << 3) | ((data[0] & 1) << 2) | 3), 3
        };
        Buffer.BlockCopy(data, 1, configurationHeader, 1, 12);
    }

    internal byte[] Configuration()
    {
        using var output = new MemoryStream();
        output.Write(configurationHeader, 0, configurationHeader.Length);
        for (int index = 0; index < parameters.Length; index++)
        {
            var parameter = parameters[index];
            output.WriteByte((byte)(0xa0 + index));
            output.WriteByte(0);
            output.WriteByte(1);
            output.WriteByte((byte)(parameter.Length >> 8));
            output.WriteByte((byte)parameter.Length);
            output.Write(parameter, 0, parameter.Length);
        }
        return output.ToArray();
    }
}
