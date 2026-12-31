using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Transfers
{
    private const decimal SubtitleClockWrap = 8589934592m / 90m;
    private sealed record SubtitleCue(decimal Start, decimal End, string Text, bool Mapped);
    private static readonly Regex SubtitleTimestamp = new(@"\A(?:(?<h>[0-9]{2,}):)?(?<m>[0-5][0-9]):(?<s>[0-5][0-9])\.(?<ms>[0-9]{3})\z",
        RegexOptions.CultureInvariant);

    private async Task<HashSet<SubtitleCue>> ReadSubtitlePlaylist(MediaPart[] parts, bool hasHeaderPart, Dictionary<HlsKey, byte[]> keys,
        CancellationToken token, Work work)
    {
        var cues = new HashSet<SubtitleCue>();
        string header = null;
        int total = 0;
        foreach (var part in parts)
        {
            using var output = new MemoryStream();
            await CopyMediaPart(part, output, keys, 256 * 1024, null, token, work);
            total += (int)output.Length;
            if (total > 8 * 1024 * 1024) throw new InvalidDataException("The subtitle playlist is too large.");
            string text = new UTF8Encoding(false, true).GetString(output.GetBuffer(), 0, (int)output.Length);
            if (hasHeaderPart && ReferenceEquals(part, parts[0]))
            {
                if (!text.TrimStart('\uFEFF').StartsWith("WEBVTT", StringComparison.Ordinal))
                    throw new InvalidDataException("The selected subtitles are missing a WebVTT header.");
                header = text;
                continue;
            }
            foreach (var cue in ReadSubtitleCues(text, header, part.Start)) cues.Add(cue);
        }
        return cues;
    }

    private static List<(uint Duration, string[] Cues)> BuildSubtitleSamples(IEnumerable<SubtitleCue> cues, long mediaOrigin)
    {
        decimal origin = mediaOrigin / 90m;
        var normalized = cues.Select(cue =>
        {
            decimal offset = cue.Mapped ? origin + decimal.Round((cue.Start - origin) / SubtitleClockWrap) * SubtitleClockWrap : 0;
            return cue with { Start = Math.Max(0, decimal.Round(cue.Start - offset)), End = decimal.Round(cue.End - offset), Mapped = false };
        }).Where(cue => cue.End > cue.Start && cue.End <= 86400000).Distinct();
        var events = normalized.SelectMany(cue => new[] { (Time: (uint)cue.Start, Cue: cue, Start: true),
                (Time: (uint)cue.End, Cue: cue, Start: false) })
            .OrderBy(item => item.Time).ThenBy(item => item.Start).ThenBy(item => item.Cue.Text, StringComparer.Ordinal);
        var active = new List<SubtitleCue>();
        var samples = new List<(uint Duration, string[] Cues)>();
        uint previous = 0;
        foreach (var item in events)
        {
            if (item.Time > previous) samples.Add((item.Time - previous, active.Select(cue => cue.Text).ToArray()));
            if (item.Start) active.Add(item.Cue);
            else active.Remove(item.Cue);
            if (active.Count > 32) throw new InvalidDataException("The subtitle cues overlap excessively.");
            previous = item.Time;
        }
        if (samples.Count == 0) samples.Add((1, Array.Empty<string>()));
        return samples;
    }

    private static IEnumerable<SubtitleCue> ReadSubtitleCues(string text, string header, decimal segmentStart)
    {
        text = text.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        if (!text.StartsWith("WEBVTT", StringComparison.Ordinal))
        {
            if (header == null) throw new InvalidDataException("The selected subtitles are missing a WebVTT header.");
            text = header.Trim().Replace("\r\n", "\n") + "\n\n" + text;
        }
        string[] blocks = Regex.Split(text, @"\n[ \t]*\n");
        decimal offset = 0;
        bool mapped = false;
        foreach (string line in blocks[0].Split('\n').Where(line => line.StartsWith("X-TIMESTAMP-MAP=", StringComparison.Ordinal)))
        {
            var map = Regex.Match(line, @"(?:=|,)LOCAL:(?<time>[0-9:.]+)(?:,|$)");
            var clock = Regex.Match(line, @"(?:=|,)MPEGTS:(?<tick>[0-9]+)(?:,|$)");
            if (!TrySubtitleTimestamp(map.Groups["time"].Value, out uint local) ||
                !ulong.TryParse(clock.Groups["tick"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong ticks) ||
                ticks >= 8589934592UL) throw new InvalidDataException("The WebVTT timestamp map is invalid.");
            offset = ticks / 90m - local;
            if (offset - segmentStart * 1000m > SubtitleClockWrap / 2) offset -= SubtitleClockWrap;
            else if (segmentStart * 1000m - offset > SubtitleClockWrap / 2) offset += SubtitleClockWrap;
            mapped = true;
        }

        foreach (string block in blocks.Skip(1))
        {
            var lines = block.Trim().Split('\n');
            if (lines.Length < 2 || lines[0].StartsWith("NOTE", StringComparison.Ordinal)) continue;
            int timing = lines[0].Contains("-->") ? 0 : 1;
            string[] times = lines[timing].Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (times.Length < 3 || times[1] != "-->" || !TrySubtitleTimestamp(times[0], out uint from) ||
                !TrySubtitleTimestamp(times[2], out uint to) || to <= from) continue;
            string body = string.Join("\n", lines.Skip(timing + 1)).Trim();
            if (body.Length > 0) yield return new SubtitleCue(from + offset, to + offset, body, mapped);
        }
    }

    private static bool TrySubtitleTimestamp(string value, out uint milliseconds)
    {
        milliseconds = 0;
        var match = SubtitleTimestamp.Match(value);
        if (!match.Success) return false;
        var hour = match.Groups["h"];
        uint hours = 0;
        if (hour.Success && (!uint.TryParse(hour.Value, out hours) || hours > 24)) return false;
        milliseconds = hours * 3600000 + uint.Parse(match.Groups["m"].Value) * 60000 +
            uint.Parse(match.Groups["s"].Value) * 1000 + uint.Parse(match.Groups["ms"].Value);
        return true;
    }
}
