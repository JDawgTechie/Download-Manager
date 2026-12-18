using System.IO;
using System.Text;
using static DownloadManager.FragmentedMp4;

namespace DownloadManager;

internal sealed class TransportMp4
{
    private const int Clock = 90000;
    private const int AacSamples = 1024;
    private static readonly int[] AacRates = { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350 };
    private readonly Stream output;
    private readonly TransportAvc avc = new();
    private TransportHevc hevc;
    private readonly Track video = new() { Timescale = Clock };
    private readonly Track audio = new();
    private long? reference;
    private int soundChannels;
    private int soundRateIndex;

    private sealed record Sample(long Offset, int Size, long Presentation, long Decode, bool Sync);

    private sealed class Track
    {
        internal int? Pid;
        internal int Timescale;
        internal long FirstClock;
        internal long LastClock;
        internal readonly List<Sample> Samples = new();
    }

    private TransportMp4(Stream output) => this.output = output;

    internal static long Remux(Stream source, Stream target, CancellationToken token) => RemuxWithSubtitles(source, target, token, null, null, null);

    internal static long RemuxWithSubtitles(Stream source, Stream target, CancellationToken token,
        Func<long, List<(uint Duration, string[] Cues)>> subtitles, string subtitleLanguage, string subtitleName)
    {
        if (target.Position != 0) throw new ArgumentException("The MP4 output must start at byte zero.", nameof(target));
        var mux = new TransportMp4(target);
        mux.Write(WriteBox("ftyp", Encoding.ASCII.GetBytes("isom\0\0\0\x02isomiso2mp41")));
        long dataStart = target.Position;
        using (var header = new Fields())
        {
            header.U32(1);
            header.Text("mdat");
            header.U64(0);
            mux.Write(header.ToArray());
        }
        MpegTransportStream.Read(source, mux.AddPacket, token);
        token.ThrowIfCancellationRequested();
        var captionSamples = subtitles == null ? null : mux.WriteSubtitles(subtitles(mux.PresentationOrigin()), token);
        long dataEnd = target.Position;
        target.Position = dataStart + 8;
        using (var size = new Fields())
        {
            size.U64((ulong)(dataEnd - dataStart));
            mux.Write(size.ToArray());
        }
        target.Position = dataEnd;
        mux.Write(mux.Movie(captionSamples, subtitleLanguage, subtitleName));
        return target.Position;
    }

    private void AddPacket(MpegTransportStream.Packet packet)
    {
        bool isVideo = MpegTransportStream.IsVideo(packet.StreamType);
        var track = isVideo ? video : audio;
        if (track.Pid.HasValue && track.Pid.Value != packet.StreamId)
            throw new InvalidDataException("The MPEG stream has multiple tracks of the same kind.");
        track.Pid = packet.StreamId;
        if (isVideo)
        {
            var sample = packet.StreamType == 0x24
                ? (hevc ??= new TransportHevc()).Sample(packet.Data) : avc.Sample(packet.Data);
            if (sample.Data == null) return;
            long decode = DecodeClock(track, packet.DecodeTime);
            long presentation = Near(packet.PresentationTime, decode);
            if (track.Samples.Count == 0 && !sample.Sync)
                throw new InvalidDataException("The MPEG video starts before its first keyframe.");
            AddSample(track, sample.Data, 0, sample.Data.Length, presentation, decode, sample.Sync);
        }
        else
        {
            long clock = DecodeClock(track, packet.DecodeTime);
            if (packet.DecodeTime != packet.PresentationTime)
                throw new InvalidDataException("The MPEG audio has different presentation and decode timestamps.");
            AddAudioFrames(packet.Data, clock);
        }
    }

    private void AddAudioFrames(byte[] data, long clock)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            if (data.Length - offset < 7 || data[offset] != 0xff || (data[offset + 1] & 0xf6) != 0xf0)
                throw new InvalidDataException("The MPEG stream contains an invalid AAC frame header.");
            int rateIndex = data[offset + 2] >> 2 & 15;
            int configuration = (data[offset + 2] & 1) << 2 | data[offset + 3] >> 6;
            int length = (data[offset + 3] & 3) << 11 | data[offset + 4] << 3 | data[offset + 5] >> 5;
            int header = (data[offset + 1] & 1) != 0 ? 7 : 9;
            if (data[offset + 2] >> 6 != 1 || rateIndex >= AacRates.Length || configuration == 0 ||
                (data[offset + 6] & 3) != 0 || length <= header || length > data.Length - offset)
                throw new InvalidDataException("The AAC profile, frame layout, or channel configuration is unsupported.");
            if (audio.Timescale == 0)
            {
                audio.Timescale = AacRates[rateIndex];
                soundRateIndex = rateIndex;
                soundChannels = configuration;
            }
            if (rateIndex != soundRateIndex || configuration != soundChannels)
                throw new InvalidDataException("The MPEG audio format changed during the download.");

            long ticks = (long)audio.Samples.Count * AacSamples;
            if (offset == 0 && Math.Abs(clock - audio.FirstClock - ToMovie(ticks, audio.Timescale)) > 2)
                throw new InvalidDataException("The MPEG audio has a gap or an inconsistent sample clock.");
            AddSample(audio, data, offset + header, length - header, ticks, ticks, true);
            offset += length;
        }
    }

    private long DecodeClock(Track track, long time)
    {
        long clock = Near(time, track.Samples.Count == 0 ? reference ?? time : track.LastClock);
        if (track.Samples.Count == 0)
        {
            track.FirstClock = clock;
            reference ??= clock;
        }
        else if (clock <= track.LastClock)
            throw new InvalidDataException("The MPEG track decode timestamps are out of sequence.");
        track.LastClock = clock;
        return clock;
    }

    private static long Near(long time, long anchor)
    {
        const long cycle = 1L << 33;
        if (time < 0) throw new InvalidDataException("An MPEG media packet has no timestamp.");
        long distance = (time - anchor) % cycle;
        if (distance > cycle / 2) distance -= cycle;
        if (distance < -cycle / 2) distance += cycle;
        return anchor + distance;
    }

    private void AddSample(Track track, byte[] data, int offset, int length, long presentation, long decode, bool sync)
    {
        track.Samples.Add(new Sample(output.Position, length, presentation, decode, sync));
        output.Write(data, offset, length);
    }

    private (uint Duration, uint Size, long Offset)[] WriteSubtitles(List<(uint Duration, string[] Cues)> captions, CancellationToken token)
    {
        var samples = new (uint Duration, uint Size, long Offset)[captions.Count];
        long start = output.Position;
        for (int index = 0; index < samples.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            long offset = output.Position;
            WriteSubtitleSample(output, captions[index].Cues);
            if (output.Position - start > 8 * 1024 * 1024) throw new InvalidDataException("The subtitle track is too large.");
            samples[index] = (captions[index].Duration, (uint)(output.Position - offset), offset);
        }
        return samples;
    }

    private long PresentationOrigin() => Math.Min(video.Samples.Count > 0 ? video.Samples.Min(sample => sample.Presentation) : long.MaxValue,
        audio.Samples.Count > 0 ? audio.FirstClock : long.MaxValue);

    private byte[] Movie((uint Duration, uint Size, long Offset)[] captions, string subtitleLanguage, string subtitleName)
    {
        if (video.Samples.Count == 0 && audio.Samples.Count == 0 ||
            video.Pid.HasValue && video.Samples.Count == 0 || audio.Pid.HasValue && audio.Samples.Count == 0)
            throw new InvalidDataException("The MPEG stream is missing media samples.");
        if (video.Samples.Count == 1)
            throw new InvalidDataException("The MPEG video provides too few frames to establish their duration.");

        long firstVideo = video.Samples.Count > 0 ? video.Samples.Min(sample => sample.Presentation) : long.MaxValue;
        long firstAudio = audio.Samples.Count > 0 ? audio.FirstClock : long.MaxValue;
        long start = Math.Min(firstVideo, firstAudio);
        long movieDuration = 0;
        var tracks = new List<byte[]>();
        if (video.Samples.Count > 0)
        {
            long bias = Math.Max(0, video.Samples.Max(sample => sample.Decode - sample.Presentation));
            long mediaStart = firstVideo - video.FirstClock + bias;
            tracks.Add(TrackBox(video, true, 1, firstVideo - start, mediaStart, bias, ref movieDuration));
        }
        if (audio.Samples.Count > 0)
            tracks.Add(TrackBox(audio, false, 2, firstAudio - start, 0, 0, ref movieDuration));
        if (captions != null)
        {
            tracks.Add(SubtitleTrack(3, subtitleLanguage, subtitleName, captions, Clock));
            movieDuration = Math.Max(movieDuration, captions.Sum(sample => (long)sample.Duration) * (Clock / 1000));
        }

        using var header = new Fields();
        header.U32(0x01000000);
        header.Zeros(16);
        header.U32(Clock);
        header.U64((ulong)movieDuration);
        header.U32(0x10000);
        header.U16(0x100);
        header.Zeros(10);
        header.Matrix();
        header.Zeros(24);
        header.U32(captions == null ? 3u : 4u);
        tracks.Insert(0, WriteBox("mvhd", header.ToArray()));
        return WriteBox("moov", tracks.ToArray());
    }

    private byte[] TrackBox(Track track, bool isVideo, uint id, long delay, long mediaStart, long bias, ref long movieDuration)
    {
        var durations = new uint[track.Samples.Count];
        var composition = isVideo ? new uint[track.Samples.Count] : null;
        long mediaDuration = 0;
        long presentationEnd = 0;
        for (int index = 0; index < durations.Length; index++)
        {
            var sample = track.Samples[index];
            long length = isVideo
                ? index + 1 < durations.Length ? track.Samples[index + 1].Decode - sample.Decode : durations[index - 1]
                : AacSamples;
            long shift = sample.Presentation - sample.Decode + bias;
            if (length <= 0 || length > uint.MaxValue || shift < 0 || shift > uint.MaxValue)
                throw new InvalidDataException("The MPEG track timestamps cannot be represented in the MP4.");
            durations[index] = (uint)length;
            if (isVideo) composition[index] = (uint)shift;
            presentationEnd = Math.Max(presentationEnd, mediaDuration + shift + length);
            mediaDuration += length;
        }
        long displayDuration = ToMovie(presentationEnd - mediaStart, track.Timescale);
        long end = displayDuration + delay;
        movieDuration = Math.Max(movieDuration, end);
        using var header = new Fields();
        header.U32(0x01000007);
        header.Zeros(16);
        header.U32(id);
        header.U32(0);
        header.U64((ulong)end);
        header.Zeros(12);
        header.U16(isVideo ? 0 : 0x100);
        header.U16(0);
        header.Matrix();
        header.U32(isVideo ? (uint)(hevc?.Width ?? avc.VideoFormat.Width) << 16 : 0);
        header.U32(isVideo ? (uint)(hevc?.Height ?? avc.VideoFormat.Height) << 16 : 0);

        using var edit = new Fields();
        edit.U32(0x01000000);
        edit.U32(delay > 0 ? 2u : 1u);
        if (delay > 0)
        {
            edit.U64((ulong)delay);
            edit.U64(ulong.MaxValue);
            edit.U32(0x10000);
        }
        edit.U64((ulong)displayDuration);
        edit.U64((ulong)mediaStart);
        edit.U32(0x10000);

        using var media = new Fields();
        media.U32(0x01000000);
        media.Zeros(16);
        media.U32((uint)track.Timescale);
        media.U64((ulong)Math.Max(mediaDuration, presentationEnd));
        media.U16(0x55c4);
        media.U16(0);

        using var handler = new Fields();
        handler.Zeros(8);
        handler.Text(isVideo ? "vide" : "soun");
        handler.Zeros(13);

        byte[] mediaHeader = isVideo ? WriteBox("vmhd", Integers(1, 0, 0)) : WriteBox("smhd", Integers(0, 0));
        var information = WriteBox("minf", mediaHeader,
            WriteBox("dinf", WriteBox("dref", Integers(0, 1), WriteBox("url ", Integers(1)))),
            SampleTable(track, isVideo, durations, composition));
        return WriteBox("trak", WriteBox("tkhd", header.ToArray()), WriteBox("edts", WriteBox("elst", edit.ToArray())),
            WriteBox("mdia", WriteBox("mdhd", media.ToArray()), WriteBox("hdlr", handler.ToArray()), information));
    }

    private byte[] SampleTable(Track track, bool isVideo, uint[] durations, uint[] composition)
    {
        using var sizes = new Fields();
        sizes.U32(0);
        sizes.U32(0);
        sizes.U32((uint)track.Samples.Count);
        using var offsets = new Fields();
        offsets.U32(0);
        offsets.U32((uint)track.Samples.Count);
        var sync = new List<uint>();
        for (int index = 0; index < track.Samples.Count; index++)
        {
            Sample sample = track.Samples[index];
            sizes.U32((uint)sample.Size);
            offsets.U64((ulong)sample.Offset);
            if (isVideo && sample.Sync) sync.Add((uint)index + 1);
        }
        var boxes = new List<byte[]>
        {
            WriteBox("stsd", Integers(0, 1), isVideo ? VideoEntry() : AudioEntry()),
            TimeTable("stts", durations),
            WriteBox("stsc", Integers(0, 1, 1, 1, 1)),
            WriteBox("stsz", sizes.ToArray()),
            WriteBox("co64", offsets.ToArray())
        };
        if (isVideo)
        {
            if (composition.Any(shift => shift != 0)) boxes.Add(TimeTable("ctts", composition));
            using var keyframes = new Fields();
            keyframes.U32(0);
            keyframes.U32((uint)sync.Count);
            foreach (uint index in sync) keyframes.U32(index);
            boxes.Add(WriteBox("stss", keyframes.ToArray()));
        }
        return WriteBox("stbl", boxes.ToArray());
    }

    private static byte[] TimeTable(string name, uint[] values)
    {
        using var runs = new Fields();
        uint count = 0;
        for (int start = 0; start < values.Length;)
        {
            int end = start + 1;
            while (end < values.Length && values[end] == values[start]) end++;
            runs.U32((uint)(end - start));
            runs.U32(values[start]);
            count++;
            start = end;
        }
        return WriteBox(name, Integers(0, count), runs.ToArray());
    }

    private byte[] VideoEntry()
    {
        var format = avc.VideoFormat;
        using var entry = new Fields();
        entry.Zeros(6);
        entry.U16(1);
        entry.Zeros(16);
        entry.U16(hevc?.Width ?? format.Width);
        entry.U16(hevc?.Height ?? format.Height);
        entry.U32(0x480000);
        entry.U32(0x480000);
        entry.U32(0);
        entry.U16(1);
        entry.Zeros(32);
        entry.U16(24);
        entry.U16(0xffff);
        if (hevc != null) return WriteBox("hvc1", entry.ToArray(), WriteBox("hvcC", hevc.Configuration()));

        using var configuration = new Fields();
        configuration.Bytes(new byte[] { 1, avc.Sequence[1], avc.Sequence[2], avc.Sequence[3], 0xff, 0xe1 });
        configuration.U16(avc.Sequence.Length);
        configuration.Bytes(avc.Sequence);
        configuration.WriteByte(1);
        configuration.U16(avc.Picture.Length);
        configuration.Bytes(avc.Picture);
        if (TransportAvc.HasExtendedParameters(avc.Sequence[1]))
            configuration.Bytes(new[] { (byte)(0xfc | format.Chroma), (byte)(0xf8 | format.LumaDepth),
                (byte)(0xf8 | format.ChromaDepth), (byte)0 });
        return WriteBox("avc1", entry.ToArray(), WriteBox("avcC", configuration.ToArray()));
    }

    private byte[] AudioEntry()
    {
        using var entry = new Fields();
        entry.Zeros(6);
        entry.U16(1);
        entry.Zeros(8);
        entry.U16(soundChannels == 7 ? 8 : soundChannels);
        entry.U16(16);
        entry.Zeros(4);
        entry.U32(audio.Timescale <= ushort.MaxValue ? (uint)audio.Timescale << 16 : 0);

        var config = new[] { (byte)(2 << 3 | soundRateIndex >> 1), (byte)((soundRateIndex & 1) << 7 | soundChannels << 3) };
        byte[] decoder = Descriptor(4, new[] { (byte)0x40, (byte)0x15 }, new byte[11], Descriptor(5, config));
        byte[] elementary = Descriptor(3, new byte[] { 0, 2, 0 }, decoder, Descriptor(6, new byte[] { 2 }));
        return WriteBox("mp4a", entry.ToArray(), WriteBox("esds", Integers(0), elementary));
    }

    private static byte[] Descriptor(byte type, params byte[][] fields)
    {
        int length = fields.Sum(field => field.Length);
        if (length >= 128) throw new InvalidDataException("The AAC decoder descriptor is too large.");
        using var result = new Fields();
        result.WriteByte(type);
        result.WriteByte((byte)length);
        foreach (var field in fields) result.Bytes(field);
        return result.ToArray();
    }

    private static long ToMovie(long time, int scale) => (time * Clock + scale / 2) / scale;

    private void Write(byte[] data) => output.Write(data, 0, data.Length);

    private static byte[] Integers(params uint[] values)
    {
        using var buffer = new Fields();
        foreach (uint value in values) buffer.U32(value);
        return buffer.ToArray();
    }

    private sealed class Fields : MemoryStream
    {
        internal void U16(int value)
        {
            WriteByte((byte)(value >> 8));
            WriteByte((byte)value);
        }

        internal void U32(uint value)
        {
            U16((int)(value >> 16));
            U16((int)(value & 0xffff));
        }

        internal void U64(ulong value)
        {
            U32((uint)(value >> 32));
            U32((uint)value);
        }

        internal void Matrix() => Bytes(Integers(0x10000, 0, 0, 0, 0x10000, 0, 0, 0, 0x40000000));
        internal void Zeros(int count) => Bytes(new byte[count]);
        internal void Text(string value) => Bytes(Encoding.ASCII.GetBytes(value));
        internal void Bytes(byte[] value) => Write(value, 0, value.Length);
    }
}
