using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace DownloadManager;

internal sealed partial class Transfers
{
    private static readonly Regex ArdCaptionClock = new(@"\A(?<hours>\d{2,4}):(?<minutes>[0-5]\d):(?<seconds>[0-5]\d(?:\.\d{1,9})?)(?::(?<frames>\d{2,4}))?\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex ArdCaptionOffset = new(@"\A(?<count>\d{1,10}(?:\.\d{1,9})?)(?<unit>ms|s|m|h|f|t)\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly XNamespace CaptionParameters = "http://www.w3.org/ns/ttml#parameter";
    private static readonly XNamespace CaptionStyling = "http://www.w3.org/ns/ttml#styling";
    private static readonly XNamespace LegacyCaptionStyling = "http://www.w3.org/2006/10/ttaf1#styling";
    private static readonly Regex ArdCaptionHexColor = new(@"\A#[0-9a-f]{6}(?:[0-9a-f]{2})?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private readonly record struct ArdCaptionStyle(string Color, bool Italic, bool Bold, bool Underline);

    private static long ConvertArdSubtitle(string source, string destination, CancellationToken token, bool useArdClock)
    {
        XDocument document;
        try
        {
            using var reader = XmlReader.Create(source, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024
            });
            document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException error) { throw new InvalidDataException("The provider returned invalid timed-text captions.", error); }

        var root = document.Root;
        if (root == null || root.Name.LocalName != "tt" ||
            root.Name.NamespaceName is not ("http://www.w3.org/ns/ttml" or "http://www.w3.org/2006/10/ttaf1") ||
            (string)root.Attribute(CaptionParameters + "timeBase") is not (null or "media"))
            throw new InvalidDataException("ARD returned an unsupported timed-text format.");
        var ns = root.Name.Namespace;
        var body = root.Element(ns + "body") ?? throw new InvalidDataException("ARD returned timed text without a caption body.");
        var definitions = root.Element(ns + "head")?.Descendants()
            .Where(element => element.Name == ns + "style" || element.Name == ns + "region")
            .Select(element => (Element: element, Id: (string)element.Attribute(XNamespace.Xml + "id") ?? (string)element.Attribute("id")))
            .Where(definition => !string.IsNullOrWhiteSpace(definition.Id))
            .GroupBy(definition => definition.Id, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Element, StringComparer.Ordinal)
            ?? new Dictionary<string, XElement>(StringComparer.Ordinal);
        decimal nominalRate = ArdCaptionRate(root, "frameRate", 30);
        decimal frameRate = nominalRate;
        if ((string)root.Attribute(CaptionParameters + "frameRateMultiplier") is { } multiplier)
        {
            var ratio = multiplier.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (ratio.Length != 2 || !ArdPositiveRate(ratio[0], out var numerator) || !ArdPositiveRate(ratio[1], out var denominator))
                throw new InvalidDataException("ARD returned an invalid caption frame-rate multiplier.");
            frameRate *= numerator / denominator;
        }
        decimal tickRate = ArdCaptionRate(root, "tickRate", 1);
        var paragraphs = body.Descendants(ns + "p").ToArray();
        bool ebuClock = root.Element(ns + "head")?.Descendants()
            .Any(element => element.Name.LocalName == "documentEbuttVersion") == true;
        bool legacyClock = useArdClock && paragraphs.Length > 0 &&
            ((string)paragraphs[0].Attribute("begin"))?.StartsWith("10:", StringComparison.Ordinal) == true &&
            !ebuClock &&
            paragraphs.All(paragraph => Regex.IsMatch((string)paragraph.Attribute(XNamespace.Xml + "id") ??
                (string)paragraph.Attribute("id") ?? "", @"\Asubtitle\d+\z", RegexOptions.CultureInvariant));
        decimal offset = legacyClock ? 36000 : 0;
        var intervals = new Dictionary<XElement, (decimal Begin, decimal End)>();
        decimal ReadIntervals(XElement element, decimal reference, decimal limit, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth >= 128) throw new InvalidDataException("The timed text has too many nested elements.");
            decimal begin = reference + (ArdCaptionTime((string)element.Attribute("begin"), frameRate, nominalRate, tickRate) ?? 0);
            decimal end = limit;
            if (ArdCaptionTime((string)element.Attribute("end"), frameRate, nominalRate, tickRate) is decimal last)
                end = Math.Min(end, reference + last);
            if (ArdCaptionTime((string)element.Attribute("dur"), frameRate, nominalRate, tickRate) is decimal duration)
                end = Math.Min(end, begin + duration);
            if (end <= begin)
            {
                intervals[element] = (begin, begin);
                return begin;
            }
            bool sequential = (string)element.Attribute("timeContainer") == "seq";
            decimal cursor = begin;
            decimal childEnd = begin;
            bool hasChildren = false;
            foreach (var child in element.Elements().Where(child => child.Name.Namespace == ns))
            {
                hasChildren = true;
                if (sequential && cursor == decimal.MaxValue)
                    throw new InvalidDataException("A sequential caption has an unresolved start time.");
                decimal next = ReadIntervals(child, sequential ? cursor : begin, end, depth + 1);
                cursor = next;
                childEnd = Math.Max(childEnd, next);
            }
            bool hasText = element.Nodes().OfType<XText>().Any(node => !string.IsNullOrWhiteSpace(node.Value));
            if (!hasText && hasChildren && element.Name.LocalName is ("body" or "div" or "p" or "span") &&
                element.Attribute("end") == null && element.Attribute("dur") == null)
                end = Math.Min(end, childEnd);
            intervals[element] = (begin, end);
            return end;
        }
        ReadIntervals(body, 0, decimal.MaxValue, 0);
        if (ebuClock && paragraphs.FirstOrDefault() is { } first &&
            first.Attribute("begin") is { Value: var firstTime } && ArdCaptionClock.IsMatch(firstTime) &&
            intervals.TryGetValue(first, out var firstInterval) &&
            firstInterval.Begin == ArdCaptionTime(firstTime, frameRate, nominalRate, tickRate))
        {
            if (firstInterval.Begin >= 32400) offset = 36000;
            else if (firstInterval.Begin >= 3600) offset = firstInterval.Begin;
        }
        var cues = new List<(decimal Begin, decimal End, string Text)>();
        foreach (var paragraph in paragraphs)
        {
            token.ThrowIfCancellationRequested();
            if (!intervals.TryGetValue(paragraph, out var active) || active.End <= active.Begin) continue;
            decimal end = active.End;
            foreach (var ancestor in paragraph.Ancestors())
                if (intervals.TryGetValue(ancestor, out var parent))
                    end = Math.Min(end, parent.End);
            if (end <= active.Begin || ebuClock && end <= offset) continue;
            if (!ebuClock && active.Begin < offset)
                throw new InvalidDataException("ARD returned captions with inconsistent time origins.");
            decimal begin = Math.Max(active.Begin, offset);
            if (end > TimeSpan.MaxValue.Ticks / (decimal)TimeSpan.TicksPerSecond)
                throw new InvalidDataException("The caption has no usable end time.");
            var times = paragraph.Descendants().Where(intervals.ContainsKey).SelectMany(element =>
            {
                var bounds = intervals[element];
                return new[] { bounds.Begin, bounds.End };
            }).Where(time => time > begin && time < end).Distinct().Take(4095).ToArray();
            if (times.Length == 4095) throw new InvalidDataException("The caption has too many inline time changes.");
            var cuts = times.Append(begin).Append(end).OrderBy(time => time).ToArray();
            int firstCue = cues.Count;
            for (int i = 0; i + 1 < cuts.Length; i++)
            {
                decimal start = cuts[i];
                string text = RenderArdCaption(paragraph, ns, definitions, token, element =>
                    intervals.TryGetValue(element, out var bounds) && bounds.Begin <= start && bounds.End > start);
                if (text.Length == 0) continue;
                decimal lengthEnd = cuts[i + 1] - offset;
                if (cues.Count > firstCue && cues[cues.Count - 1] is var previous && previous.Text == text &&
                    previous.End == start - offset)
                    cues[cues.Count - 1] = (previous.Begin, lengthEnd, text);
                else cues.Add((start - offset, lengthEnd, text));
            }
        }
        if (cues.Count == 0) throw new InvalidDataException("ARD returned no timed captions.");
        return WriteSrtCaptions(cues, destination, token);
    }

    private static long ConvertYoutubeSubtitle(string source, string destination, CancellationToken token)
    {
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024
        });
        XDocument document;
        try { document = XDocument.Load(reader, LoadOptions.PreserveWhitespace); }
        catch (XmlException error) { throw new InvalidDataException("YouTube returned invalid timed-text captions.", error); }
        var root = document.Root;
        if (root?.Name.LocalName == "tt") return ConvertArdSubtitle(source, destination, token, useArdClock: false);
        bool transcript = root?.Name == "transcript";
        var items = transcript ? root.Elements("text") : root?.Name == "timedtext" ? root.Element("body")?.Elements("p") : null;
        if (items == null) throw new InvalidDataException("YouTube returned an unsupported caption format.");
        var cues = new List<(decimal Begin, decimal End, string Text)>();
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            if (!decimal.TryParse((string)item.Attribute(transcript ? "start" : "t"), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out decimal begin) ||
                !decimal.TryParse((string)item.Attribute(transcript ? "dur" : "d"), NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out decimal duration) || duration <= 0) continue;
            decimal scale = transcript ? 1 : 1000;
            begin /= scale;
            duration /= scale;
            decimal maximum = TimeSpan.MaxValue.Ticks / (decimal)TimeSpan.TicksPerSecond;
            if (begin > maximum || duration > maximum - begin) continue;
            string text = System.Net.WebUtility.HtmlDecode(string.Concat(item.DescendantNodes().Select(node =>
                node is XText part ? part.Value : node is XElement child && child.Name == "br" ? "\n" : "")));
            text = text.Trim().Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
            if (text.Length > 0) cues.Add((begin, begin + duration, text));
        }
        if (cues.Count == 0) throw new InvalidDataException("YouTube returned no timed captions.");
        return WriteSrtCaptions(cues, destination, token);
    }

    private static long WriteSrtCaptions(IEnumerable<(decimal Begin, decimal End, string Text)> cues,
        string destination, CancellationToken token)
    {
        TryDelete(destination);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(output, new UTF8Encoding(false));
        int index = 0;
        foreach (var cue in cues.OrderBy(cue => cue.Begin))
        {
            token.ThrowIfCancellationRequested();
            writer.Write((++index).ToString(CultureInfo.InvariantCulture) + "\r\n");
            writer.Write(ArdSrtTime(cue.Begin) + " --> " + ArdSrtTime(cue.End) + "\r\n");
            writer.Write(cue.Text + "\r\n\r\n");
        }
        writer.Flush();
        output.Flush(true);
        return output.Length;
    }

    private static string RenderArdCaption(XElement paragraph, XNamespace ns, Dictionary<string, XElement> definitions,
        CancellationToken token, Predicate<XElement> visible)
    {
        var active = new HashSet<string>(StringComparer.Ordinal);
        ArdCaptionStyle Apply(XElement element, ArdCaptionStyle style, int depth = 0)
        {
            string[] references = ((string)element.Attribute("style") ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            foreach (string id in references)
                if (depth < 16 && definitions.TryGetValue(id, out var definition) && active.Add(id))
                {
                    style = Apply(definition, style, depth + 1);
                    active.Remove(id);
                }
            string Read(string field) => (string)element.Attribute(CaptionStyling + field) ??
                (string)element.Attribute(LegacyCaptionStyling + field);
            string color = ArdSrtColor(Read("color"));
            return style with
            {
                Color = color ?? style.Color,
                Italic = Read("fontStyle") switch { "italic" or "oblique" => true, "normal" => false, _ => style.Italic },
                Bold = Read("fontWeight") switch { "bold" => true, "normal" => false, _ => style.Bold },
                Underline = Read("textDecoration") switch { "underline" => true, "noUnderline" or "none" => false, _ => style.Underline }
            };
        }

        var style = default(ArdCaptionStyle);
        string region = paragraph.AncestorsAndSelf().Select(element => (string)element.Attribute("region"))
            .FirstOrDefault(value => !string.IsNullOrEmpty(value));
        if (region != null && definitions.TryGetValue(region, out var regionStyle)) style = Apply(regionStyle, style);
        foreach (var parent in paragraph.Ancestors().Reverse()) style = Apply(parent, style);
        var runs = new List<(ArdCaptionStyle Style, string Text)>();
        void ReadNodes(XElement element, ArdCaptionStyle inherited, int depth)
        {
            if (depth >= 128) throw new InvalidDataException("ARD returned captions with too many nested elements.");
            var current = Apply(element, inherited);
            foreach (var node in element.Nodes())
            {
                token.ThrowIfCancellationRequested();
                if (node is XText text) runs.Add((current, Regex.Replace(text.Value, @"[ \t\r\n]+", " ")));
                else if (node is XElement child && child.Name.Namespace == ns && visible(child))
                {
                    if (child.Name == ns + "br") runs.Add((default, "\n"));
                    else ReadNodes(child, current, depth + 1);
                }
            }
        }
        ReadNodes(paragraph, style, 0);

        var output = new StringBuilder();
        var line = new StringBuilder();
        bool spacePending = false;
        foreach (var run in runs)
        {
            if (run.Text == "\n")
            {
                if (line.Length > 0)
                {
                    if (output.Length > 0) output.Append("\r\n");
                    output.Append(line);
                    line.Clear();
                }
                spacePending = false;
                continue;
            }
            string text = run.Text.Trim();
            if (line.Length > 0 && text.Length > 0 && (spacePending || run.Text.StartsWith(" ", StringComparison.Ordinal)))
                line.Append(' ');
            if (text.Length > 0)
            {
                if (run.Style.Color != null) line.Append("<font color=\"").Append(run.Style.Color).Append("\">");
                if (run.Style.Bold) line.Append("<b>");
                if (run.Style.Italic) line.Append("<i>");
                if (run.Style.Underline) line.Append("<u>");
                line.Append(text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;"));
                if (run.Style.Underline) line.Append("</u>");
                if (run.Style.Italic) line.Append("</i>");
                if (run.Style.Bold) line.Append("</b>");
                if (run.Style.Color != null) line.Append("</font>");
            }
            spacePending = run.Text.EndsWith(" ", StringComparison.Ordinal) || text.Length == 0 && spacePending;
        }
        if (line.Length > 0)
        {
            if (output.Length > 0) output.Append("\r\n");
            output.Append(line);
        }
        return output.ToString();
    }

    private static string ArdSrtColor(string value)
    {
        if (value == null) return null;
        if (ArdCaptionHexColor.IsMatch(value)) return value.Substring(0, 7).ToUpperInvariant();
        return value.ToLowerInvariant() switch
        {
            "black" => "#000000", "silver" => "#C0C0C0", "gray" => "#808080", "white" => "#FFFFFF",
            "maroon" => "#800000", "red" => "#FF0000", "purple" => "#800080", "fuchsia" or "magenta" => "#FF00FF",
            "green" => "#008000", "lime" => "#00FF00", "olive" => "#808000", "yellow" => "#FFFF00",
            "navy" => "#000080", "blue" => "#0000FF", "teal" => "#008080", "aqua" or "cyan" => "#00FFFF",
            _ => null
        };
    }

    private static decimal ArdCaptionRate(XElement root, string field, decimal fallback)
    {
        string value = (string)root.Attribute(CaptionParameters + field);
        if (value == null) return fallback;
        if (ArdPositiveRate(value, out decimal rate)) return rate;
        throw new InvalidDataException("ARD returned an invalid caption time scale.");
    }

    private static bool ArdPositiveRate(string value, out decimal rate) =>
        decimal.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out rate) && rate is > 0 and <= 1000000;

    private static decimal? ArdCaptionTime(string value, decimal frameRate, decimal nominalRate, decimal tickRate)
    {
        if (value == null) return null;
        var clock = ArdCaptionClock.Match(value);
        if (clock.Success)
        {
            decimal seconds = ArdCaptionNumber(clock.Groups["hours"].Value) * 3600 +
                ArdCaptionNumber(clock.Groups["minutes"].Value) * 60 + ArdCaptionNumber(clock.Groups["seconds"].Value);
            if (!clock.Groups["frames"].Success) return seconds;
            decimal frames = ArdCaptionNumber(clock.Groups["frames"].Value);
            if (frames < nominalRate && !clock.Groups["seconds"].Value.Contains('.')) return seconds + frames / frameRate;
        }
        var offset = ArdCaptionOffset.Match(value);
        if (!offset.Success) throw new InvalidDataException("ARD returned an unsupported caption timestamp.");
        decimal count = ArdCaptionNumber(offset.Groups["count"].Value);
        return offset.Groups["unit"].Value switch
        {
            "ms" => count / 1000, "m" => count * 60, "h" => count * 3600,
            "f" => count / frameRate, "t" => count / tickRate, _ => count
        };
    }

    private static decimal ArdCaptionNumber(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);

    private static string ArdSrtTime(decimal seconds)
    {
        var time = TimeSpan.FromTicks((long)decimal.Truncate(seconds * 1000) * TimeSpan.TicksPerMillisecond);
        return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00},{3:000}",
            (long)time.TotalHours, time.Minutes, time.Seconds, time.Milliseconds);
    }
}
