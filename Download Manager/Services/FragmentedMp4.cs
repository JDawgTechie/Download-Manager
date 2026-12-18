using System.Globalization;
using System.IO;
using System.Net;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal static class FragmentedMp4
{
    internal sealed record IndexedSegment(long Offset, long Length, decimal Start);
    private sealed record Box(string Type, long Start, long Payload, long End);
    private sealed record Track(byte[] Type, byte[] Header, byte[] Definition, byte[] Defaults, uint Id, uint Timescale);

    internal static (byte[] Initialization, uint VideoId, uint AudioId) Combine(byte[] video, byte[] audio, bool subtitles,
        string subtitleLanguage, string subtitleName)
    {
        var picture = ReadTrack(video, "vide");
        var sound = ReadTrack(audio, "soun");
        using var movieHeader = new MemoryStream(picture.Header, writable: true);
        WriteUInt(movieHeader, movieHeader.Length - 4, subtitles ? 4u : 3u);
        RewriteTrack(picture, 1, picture.Timescale);
        RewriteTrack(sound, 2, picture.Timescale);
        byte[] extends = subtitles ? WriteBox("mvex", picture.Defaults, sound.Defaults, WriteBox("trex", UIntFields(0, 3, 1, 0, 0, 0))) :
            WriteBox("mvex", picture.Defaults, sound.Defaults);
        byte[] movie = subtitles ? WriteBox("moov", picture.Header, picture.Definition, sound.Definition,
            SubtitleTrack(3, subtitleLanguage, subtitleName), extends) :
            WriteBox("moov", picture.Header, picture.Definition, sound.Definition, extends);
        return (picture.Type.Concat(movie).ToArray(), picture.Id, sound.Id);
    }

    internal static (byte[] Initialization, uint SubtitleId) AddSubtitleTrack(byte[] initialization, string language, string name)
    {
        using var input = new MemoryStream(initialization, writable: false);
        var top = ReadBoxes(input, 0, input.Length);
        var movie = OnlyBox(top, "moov");
        var boxes = ReadBoxes(input, movie.Payload, movie.End);
        var header = OnlyBox(boxes, "mvhd");
        var extends = OnlyBox(boxes, "mvex");
        var tracks = boxes.Where(box => box.Type == "trak").Select(box =>
        {
            var track = OnlyBox(ReadBoxes(input, box.Payload, box.End), "tkhd");
            return ReadUInt(input, VersionedOffset(input, track), track.End);
        }).ToArray();
        if (tracks.Length == 0 || tracks.Contains(0u) || tracks.Distinct().Count() != tracks.Length ||
            tracks.Max() > uint.MaxValue - 2)
            throw new InvalidDataException("The MP4 stream has invalid track identifiers.");
        uint subtitleId = tracks.Max() + 1;
        byte[] movieHeader = Bytes(input, header);
        using (var mutable = new MemoryStream(movieHeader, writable: true)) WriteUInt(mutable, mutable.Length - 4, subtitleId + 1);
        var defaults = ReadBoxes(input, extends.Payload, extends.End).Select(box => Bytes(input, box))
            .Append(WriteBox("trex", UIntFields(0, subtitleId, 1, 0, 0, 0)));
        var children = boxes.SelectMany(box => box == extends
            ? new[] { SubtitleTrack(subtitleId, language, name), WriteBox("mvex", defaults.ToArray()) }
            : new[] { box == header ? movieHeader : Bytes(input, box) });
        byte[] updated = WriteBox("moov", children.ToArray());
        return (top.SelectMany(box => box == movie ? updated : Bytes(input, box)).ToArray(), subtitleId);
    }

    internal static byte[] SubtitleTrack(uint id, string language, string name,
        (uint Duration, uint Size, long Offset)[] samples = null, uint movieTimescale = 1000)
    {
        long duration = samples?.Sum(sample => (long)sample.Duration) ?? 0;
        ulong movieDuration = (ulong)duration * movieTimescale / 1000;
        byte[] header = new byte[96];
        using (var track = new MemoryStream(header, writable: true))
        {
            WriteUInt(track, 0, 0x01000003);
            WriteUInt(track, 20, id);
            WriteUInt(track, 28, (uint)(movieDuration >> 32));
            WriteUInt(track, 32, (uint)movieDuration);
            WriteUInt(track, 52, 0x10000);
            WriteUInt(track, 68, 0x10000);
            WriteUInt(track, 84, 0x40000000);
        }
        string title = string.IsNullOrWhiteSpace(name) ? "Subtitles" : new string(name.Where(value => !char.IsControl(value)).Take(120).ToArray());
        byte[] titleBytes = Encoding.UTF8.GetBytes(title);
        byte[] handler = new byte[25 + titleBytes.Length];
        Encoding.ASCII.GetBytes("sbtl").CopyTo(handler, 8);
        titleBytes.CopyTo(handler, 24);
        byte[] description = new byte[38];
        description[7] = 1;
        description[12] = 1;
        description[13] = 0xff;
        description[31] = 1;
        description[33] = 18;
        for (int index = 34; index < description.Length; index++) description[index] = 0xff;
        byte[] font = { 0, 1, 0, 1, 5, 65, 114, 105, 97, 108 };
        uint count = (uint)(samples?.Length ?? 0);
        var timing = samples == null ? UIntFields(0, 0) : UIntFields(new[] { 0u, count }
            .Concat(samples.SelectMany(sample => new[] { 1u, sample.Duration })).ToArray());
        var chunks = count == 0 ? UIntFields(0, 0) : UIntFields(0, 1, 1, 1, 1);
        var sizes = UIntFields(new[] { 0u, 0u, count }.Concat(samples?.Select(sample => sample.Size) ?? Enumerable.Empty<uint>()).ToArray());
        var offsets = UIntFields(new[] { 0u, count }.Concat(samples?.SelectMany(sample => new[]
            { (uint)((ulong)sample.Offset >> 32), (uint)sample.Offset }) ?? Enumerable.Empty<uint>()).ToArray());
        var table = WriteBox("stbl", WriteBox("stsd", UIntFields(0, 1), WriteBox("tx3g", description, WriteBox("ftab", font))),
            WriteBox("stts", timing), WriteBox("stsc", chunks), WriteBox("stsz", sizes), WriteBox("co64", offsets));
        var data = WriteBox("dinf", WriteBox("dref", UIntFields(0, 1), WriteBox("url ", UIntFields(1))));
        var media = WriteBox("mdia", WriteBox("mdhd", UIntFields(0, 0, 0, 1000, (uint)duration, Mp4Language(language) << 16)),
            WriteBox("hdlr", handler), WriteBox("minf", WriteBox("nmhd", UIntFields(0)), data, table));
        return WriteBox("trak", WriteBox("tkhd", header), media);
    }

    private static uint Mp4Language(string language)
    {
        string code = language?.Split('-')[0].ToLowerInvariant();
        if (code?.Length == 2)
        {
            try { code = CultureInfo.GetCultureInfo(code).ThreeLetterISOLanguageName.ToLowerInvariant(); }
            catch (CultureNotFoundException) { code = null; }
        }
        if (code is not { Length: 3 } || code.Any(letter => letter is < 'a' or > 'z')) code = "und";
        return (uint)((code[0] - 0x60) << 10 | (code[1] - 0x60) << 5 | code[2] - 0x60);
    }

    internal static byte[] SubtitleFragment(uint sequence, IReadOnlyList<(uint Duration, string[] Cues)> samples, uint trackId = 3)
    {
        using var data = new MemoryStream();
        var fields = new uint[3 + samples.Count * 2];
        fields[0] = 0x301;
        fields[1] = (uint)samples.Count;
        int index = 3;
        foreach (var sample in samples)
        {
            long start = data.Position;
            WriteSubtitleSample(data, sample.Cues);
            if (data.Length > 8 * 1024 * 1024)
                throw new InvalidDataException("The subtitle samples are too large.");
            fields[index++] = sample.Duration;
            fields[index++] = (uint)(data.Position - start);
        }
        byte[] Fragment() => WriteBox("moof", WriteBox("mfhd", UIntFields(0, sequence)),
            WriteBox("traf", WriteBox("tfhd", UIntFields(0x020000, trackId)), WriteBox("tfdt", UIntFields(0, 0)),
                WriteBox("trun", UIntFields(fields))));
        fields[2] = (uint)Fragment().Length + 8;
        return Fragment().Concat(WriteBox("mdat", data.ToArray())).ToArray();
    }

    internal static void WriteSubtitleSample(Stream output, string[] cues)
    {
        var text = new StringBuilder();
        const uint defaultColor = 0xffffffff;
        var styles = new List<(int Start, int End, byte Face, uint Color)>();
        int character = 0;
        foreach (string cue in cues)
        {
            if (text.Length != 0)
            {
                text.Append('\n');
                character++;
            }
            var openTags = new Stack<(string Name, byte Face, uint Color)>();
            byte face = 0;
            uint color = defaultColor;
            int position = 0;
            foreach (Match tag in Regex.Matches(cue, @"<[^<>]*>"))
            {
                Append(cue.Substring(position, tag.Index - position));
                string token = tag.Value.Substring(1, tag.Length - 2);
                if (token.StartsWith("/", StringComparison.Ordinal))
                {
                    if (openTags.Count != 0 && openTags.Peek().Name == token.Substring(1))
                    {
                        var previous = openTags.Pop();
                        face = previous.Face;
                        color = previous.Color;
                    }
                }
                else
                {
                    int annotation = token.IndexOfAny(new[] { ' ', '\t' });
                    string[] components = (annotation < 0 ? token : token.Substring(0, annotation)).Split('.');
                    string name = components[0];
                    if (name is "b" or "i" or "u" or "c" or "v" or "lang" or "ruby" or "rt")
                    {
                        openTags.Push((name, face, color));
                        face |= name switch { "b" => (byte)1, "i" => (byte)2, "u" => (byte)4, _ => (byte)0 };
                        for (int index = 1; index < components.Length; index++)
                        {
                            color = components[index] switch
                            {
                                "white" => defaultColor,
                                "lime" => 0x00ff00ff,
                                "cyan" => 0x00ffffff,
                                "red" => 0xff0000ff,
                                "yellow" => 0xffff00ff,
                                "magenta" => 0xff00ffff,
                                "blue" => 0x0000ffff,
                                "black" => 0x000000ff,
                                _ => color
                            };
                        }
                    }
                }
                position = tag.Index + tag.Length;
            }
            Append(cue.Substring(position));

            void Append(string content)
            {
                if (content.Length == 0) return;
                string decoded = WebUtility.HtmlDecode(content);
                int end = character + decoded.Count(value => !char.IsLowSurrogate(value));
                if ((face != 0 || color != defaultColor) && end > character)
                {
                    if (styles.Count > 0 && styles[styles.Count - 1] is var last &&
                        last.End == character && last.Face == face && last.Color == color)
                        styles[styles.Count - 1] = (last.Start, end, face, color);
                    else styles.Add((character, end, face, color));
                }
                text.Append(decoded);
                character = end;
            }
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(text.ToString());
        if (utf8.Length > ushort.MaxValue || styles.Count > ushort.MaxValue)
            throw new InvalidDataException("The subtitle sample is too large.");
        WriteSubtitleShort(output, utf8.Length);
        output.Write(utf8, 0, utf8.Length);
        if (styles.Count == 0) return;
        using var styleBox = new MemoryStream();
        WriteSubtitleShort(styleBox, styles.Count);
        foreach (var style in styles)
        {
            WriteSubtitleShort(styleBox, style.Start);
            WriteSubtitleShort(styleBox, style.End);
            WriteSubtitleShort(styleBox, 1);
            styleBox.WriteByte(style.Face);
            styleBox.WriteByte(18);
            for (int shift = 24; shift >= 0; shift -= 8) styleBox.WriteByte((byte)(style.Color >> shift));
        }
        byte[] box = WriteBox("styl", styleBox.ToArray());
        output.Write(box, 0, box.Length);
    }

    private static void WriteSubtitleShort(Stream output, int value)
    {
        output.WriteByte((byte)(value >> 8));
        output.WriteByte((byte)value);
    }

    private static byte[] UIntFields(params uint[] values)
    {
        using var buffer = new MemoryStream(new byte[values.Length * 4], writable: true);
        for (int index = 0; index < values.Length; index++) WriteUInt(buffer, index * 4, values[index]);
        return buffer.ToArray();
    }

    internal static List<IndexedSegment> ReadSegmentIndex(byte[] index, long resourceOffset, long? resourceLength)
    {
        using var stream = new MemoryStream(index, writable: false);
        var box = OnlyBox(ReadBoxes(stream, 0, stream.Length), "sidx");
        uint version = ReadUInt(stream, box.Payload, box.End) >> 24;
        uint timescale = ReadUInt(stream, box.Payload + 8, box.End);
        if (version > 1 || timescale == 0) throw new InvalidDataException("The MP4 segment index format is unsupported.");

        int width = version == 0 ? 4 : 8;
        long position = box.Payload + 12;
        ulong earliest = ReadIndexValue(stream, position, box.End, width);
        ulong firstOffset = ReadIndexValue(stream, position + width, box.End, width);
        position += 2 * width;
        uint count = ReadUInt(stream, position, box.End) & 0xffff;
        position += 4;
        if (count == 0 || box.End - position != 12L * count ||
            resourceOffset > long.MaxValue - box.End || firstOffset > (ulong)(long.MaxValue - resourceOffset - box.End))
            throw new InvalidDataException("The MP4 segment index is incomplete or outside the file.");

        long offset = resourceOffset + box.End + (long)firstOffset;
        decimal time = earliest;
        var segments = new List<IndexedSegment>((int)count);
        for (int indexNumber = 0; indexNumber < count; indexNumber++, position += 12)
        {
            uint size = ReadUInt(stream, position, box.End);
            uint duration = ReadUInt(stream, position + 4, box.End);
            if ((size & 0x80000000) != 0 || size == 0 || duration == 0 || offset > long.MaxValue - size ||
                resourceLength.HasValue && offset + size > resourceLength.Value)
                throw new InvalidDataException("The MP4 segment index references an unsupported or invalid media range.");
            segments.Add(new IndexedSegment(offset, size, time / timescale));
            offset += size;
            time += duration;
        }
        return segments;
    }

    private static ulong ReadIndexValue(Stream stream, long position, long end, int width) =>
        width == 4 ? ReadUInt(stream, position, end) :
            ((ulong)ReadUInt(stream, position, end) << 32) | ReadUInt(stream, position + 4, end);

    private static Track ReadTrack(byte[] initialization, string handler)
    {
        using var stream = new MemoryStream(initialization, writable: false);
        var top = ReadBoxes(stream, 0, stream.Length);
        var type = OnlyBox(top, "ftyp");
        var movie = OnlyBox(top, "moov");
        var children = ReadBoxes(stream, movie.Payload, movie.End);
        var header = OnlyBox(children, "mvhd");
        var track = OnlyBox(children, "trak");
        var extends = OnlyBox(children, "mvex");
        var defaults = OnlyBox(ReadBoxes(stream, extends.Payload, extends.End), "trex");
        var trackChildren = ReadBoxes(stream, track.Payload, track.End);
        var trackHeader = OnlyBox(trackChildren, "tkhd");
        var media = OnlyBox(trackChildren, "mdia");
        var mediaChildren = ReadBoxes(stream, media.Payload, media.End);
        var handlerBox = OnlyBox(mediaChildren, "hdlr");
        var mediaInfo = OnlyBox(mediaChildren, "minf");
        var sampleTable = OnlyBox(ReadBoxes(stream, mediaInfo.Payload, mediaInfo.End), "stbl");
        var descriptions = OnlyBox(ReadBoxes(stream, sampleTable.Payload, sampleTable.End), "stsd");
        var formats = ReadBoxes(stream, descriptions.Payload + 8, descriptions.End);
        if (ReadName(stream, handlerBox.Payload + 8, handlerBox.End) != handler ||
            trackChildren.Any(box => box.Type == "tref") || formats.Count == 0 ||
            formats.Any(box => box.Type is "enca" or "encv" or "encs"))
            throw new InvalidDataException("The MP4 track does not have a compatible clear media description.");

        long trackId = VersionedOffset(stream, trackHeader);
        uint id = ReadUInt(stream, trackId, trackHeader.End);
        if (id == 0 || id != ReadUInt(stream, defaults.Payload + 4, defaults.End))
            throw new InvalidDataException("The MP4 track identifiers are inconsistent.");

        uint timescale = ReadUInt(stream, VersionedOffset(stream, header), header.End);
        if (timescale == 0) throw new InvalidDataException("The MP4 movie timescale is invalid.");
        return new Track(Bytes(stream, type), Bytes(stream, header), Bytes(stream, track), Bytes(stream, defaults), id, timescale);
    }

    private static void RewriteTrack(Track track, uint id, uint movieTimescale)
    {
        using var content = new MemoryStream(track.Definition, writable: true);
        var root = OnlyBox(ReadBoxes(content, 0, content.Length), "trak");
        var children = ReadBoxes(content, root.Payload, root.End);
        var header = OnlyBox(children, "tkhd");
        long trackId = VersionedOffset(content, header);
        WriteUInt(content, trackId, id);
        if (track.Timescale != movieTimescale)
        {
            RescaleDuration(content, trackId + 8, header.End, trackId == header.Payload + 12 ? 4 : 8,
                track.Timescale, movieTimescale);
            foreach (var edit in children.Where(box => box.Type == "edts"))
            {
                var list = OnlyBox(ReadBoxes(content, edit.Payload, edit.End), "elst");
                int width = (ReadUInt(content, list.Payload, list.End) >> 24) switch
                {
                    0 => 4, 1 => 8,
                    _ => throw new InvalidDataException("The MP4 edit list version is unsupported.")
                };
                uint count = ReadUInt(content, list.Payload + 4, list.End);
                int entryLength = 2 * width + 4;
                if (count > (list.End - list.Payload - 8) / entryLength)
                    throw new InvalidDataException("The MP4 edit list is incomplete.");
                for (int index = 0; index < count; index++)
                    RescaleDuration(content, list.Payload + 8 + (long)index * entryLength, list.End,
                        width, track.Timescale, movieTimescale);
            }
        }
        using var defaults = new MemoryStream(track.Defaults, writable: true);
        var box = OnlyBox(ReadBoxes(defaults, 0, defaults.Length), "trex");
        WriteUInt(defaults, box.Payload + 4, id);
    }

    private static void RescaleDuration(Stream stream, long position, long end, int width, uint oldTimescale, uint newTimescale)
    {
        var bytes = new byte[width];
        stream.Position = position;
        if (end - position < width || stream.Read(bytes, 0, width) != width)
            throw new InvalidDataException("The MP4 edit duration is incomplete.");
        ulong value = UInt(bytes, width);
        var scaled = (new BigInteger(value) * newTimescale + oldTimescale / 2) / oldTimescale;
        if (scaled > (width == 4 ? uint.MaxValue : ulong.MaxValue))
            throw new InvalidDataException("The MP4 edit duration exceeds the field size.");
        value = (ulong)scaled;
        for (int index = width - 1; index >= 0; index--, value >>= 8) bytes[index] = (byte)value;
        stream.Position = position;
        stream.Write(bytes, 0, bytes.Length);
    }

    internal static uint RewriteFragments(Stream file, long offset, long length, uint previousId, uint id, uint previousSequence) =>
        RewriteMovieFragments(file, offset, length, previousSequence, previousId, id);

    internal static uint RewriteMovieFragments(Stream file, long offset, long length, uint previousSequence, uint? previousId = null, uint id = 0)
    {
        long end = offset + length;
        uint sequence = previousSequence;
        foreach (var box in ReadBoxes(file, offset, end))
        {
            if (box.Type is "sidx" or "ssix" or "mfra" or "prft")
            {
                file.Position = box.Start + 4;
                file.Write(Encoding.ASCII.GetBytes("free"), 0, 4);
            }
            if (box.Type != "moof") continue;
            var children = ReadBoxes(file, box.Payload, box.End);
            var fragments = children.Where(child => child.Type == "traf").ToArray();
            if (fragments.Length == 0 || previousId.HasValue && fragments.Length != 1 || sequence == uint.MaxValue)
                throw new InvalidDataException("The MP4 fragment has unexpected tracks or sequence numbering.");
            foreach (var fragment in fragments)
            {
                var header = OnlyBox(ReadBoxes(file, fragment.Payload, fragment.End), "tfhd");
                uint flags = ReadUInt(file, header.Payload, header.End);
                if ((flags & 0x020001) != 0x020000 || previousId.HasValue && ReadUInt(file, header.Payload + 4, header.End) != previousId)
                    throw new InvalidDataException("The MP4 fragment does not use relocatable track addressing.");
                if (previousId.HasValue) WriteUInt(file, header.Payload + 4, id);
            }
            var sequenceHeader = OnlyBox(children, "mfhd");
            ReadUInt(file, sequenceHeader.Payload + 4, sequenceHeader.End);
            WriteUInt(file, sequenceHeader.Payload + 4, ++sequence);
        }
        file.Position = end;
        return sequence;
    }

    private static Box OnlyBox(List<Box> boxes, string name)
    {
        var matches = boxes.Where(box => box.Type == name).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : throw new InvalidDataException($"The MP4 data requires one {name} box.");
    }

    private static List<Box> ReadBoxes(Stream file, long start, long end)
    {
        if (start > end) throw new InvalidDataException("The MP4 box boundaries are invalid.");
        var boxes = new List<Box>();
        var header = new byte[8];
        while (start < end)
        {
            file.Position = start;
            if (end - start < 8 || file.Read(header, 0, 8) != 8)
                throw new InvalidDataException("The MP4 box header is incomplete.");
            ulong size = UInt(header, 4);
            string type = Encoding.ASCII.GetString(header, 4, 4);
            int headerSize = 8;
            if (size == 1)
            {
                if (end - start < 16 || file.Read(header, 0, 8) != 8)
                    throw new InvalidDataException("The extended MP4 box header is incomplete.");
                size = UInt(header, 8);
                headerSize = 16;
            }
            if (size < (ulong)headerSize || size > (ulong)(end - start))
                throw new InvalidDataException("The MP4 box extends beyond its container.");
            boxes.Add(new Box(type, start, start + headerSize, start + (long)size));
            start += (long)size;
        }
        return boxes;
    }

    private static long VersionedOffset(Stream stream, Box box)
    {
        stream.Position = box.Payload;
        return stream.ReadByte() switch
        {
            0 => box.Payload + 12,
            1 => box.Payload + 20,
            _ => throw new InvalidDataException("The MP4 box version is unsupported.")
        };
    }

    private static byte[] Bytes(Stream stream, Box box)
    {
        var bytes = new byte[checked((int)(box.End - box.Start))];
        stream.Position = box.Start;
        if (stream.Read(bytes, 0, bytes.Length) != bytes.Length)
            throw new InvalidDataException("An MP4 initialization box is incomplete.");
        return bytes;
    }

    private static string ReadName(Stream stream, long position, long end)
    {
        var bytes = new byte[4];
        stream.Position = position;
        if (end - position < 4 || stream.Read(bytes, 0, 4) != 4)
            throw new InvalidDataException("The MP4 track handler is incomplete.");
        return Encoding.ASCII.GetString(bytes);
    }

    private static uint ReadUInt(Stream stream, long position, long end)
    {
        var bytes = new byte[4];
        stream.Position = position;
        if (end - position < 4 || stream.Read(bytes, 0, 4) != 4)
            throw new InvalidDataException("The MP4 data is incomplete.");
        return (uint)UInt(bytes, 4);
    }

    private static ulong UInt(byte[] bytes, int count)
    {
        ulong result = 0;
        for (int i = 0; i < count; i++) result = (result << 8) | bytes[i];
        return result;
    }

    private static void WriteUInt(Stream stream, long position, uint value)
    {
        byte[] bytes = { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
        stream.Position = position;
        stream.Write(bytes, 0, bytes.Length);
    }

    internal static byte[] WriteBox(string type, params byte[][] parts)
    {
        using var box = new MemoryStream();
        WriteUInt(box, 0, (uint)checked(8 + parts.Sum(part => part.Length)));
        box.Write(Encoding.ASCII.GetBytes(type), 0, 4);
        foreach (var part in parts) box.Write(part, 0, part.Length);
        return box.ToArray();
    }
}
