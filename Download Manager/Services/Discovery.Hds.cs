using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private sealed record HdsRun(uint First, uint Count);
    private sealed record HdsFragment(uint First, ulong Time, uint Duration, byte Discontinuity);
    private sealed record HdsBootstrap(Uri Address, byte[] Data, string Quality, decimal Duration);
    private sealed record HdsTrack(Uri Manifest, string Key, Uri Prefix, string Label, HdsBootstrap Bootstrap,
        int Width, int Height, int Bitrate);

    internal static bool TryParseHdsInput(string value, out Uri address)
    {
        address = null;
        string prefix = value.StartsWith("f4ms://", StringComparison.OrdinalIgnoreCase) ? "f4ms://" :
            value.StartsWith("f4m://", StringComparison.OrdinalIgnoreCase) ? "f4m://" : null;
        if (prefix == null) return false;
        string target = (prefix == "f4ms://" ? "https://" : "http://") + value.Substring(prefix.Length);
        return Uri.TryCreate(target, UriKind.Absolute, out var manifest) && IsDebridPublicLink(manifest) &&
            Uri.TryCreate("nativehds:" + target, UriKind.Absolute, out address);
    }

    internal static bool IsHdsInput(Uri address) => address is { Scheme: "nativehds" };

    private async Task<Package> DiscoverHds(Uri source, string destination, CancellationToken token, Uri savedReferrer = null,
        string savedPrefix = null, string savedStream = null)
    {
        bool wrapped = IsHdsInput(source);
        if (!wrapped && (!IsDebridPublicLink(source) || !source.AbsolutePath.EndsWith(".f4m", StringComparison.OrdinalIgnoreCase))) return null;
        if (wrapped && !Uri.TryCreate(source.OriginalString.Substring("nativehds:".Length), UriKind.Absolute, out source)) return null;
        var (manifest, referrer) = HlsInput(source);
        if (!IsDebridPublicLink(manifest)) return null;
        referrer = savedReferrer ?? referrer;
        var tracks = await ReadHdsTracks(manifest, referrer, token);
        string title = FileNames.Safe(Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(manifest.Segments.Last())));
        var package = new Package { Source = manifest, Destination = destination, Name = title };
        foreach (var track in tracks)
        {
            if (!string.IsNullOrEmpty(savedPrefix) && HdsAddress(track.Manifest, savedPrefix) != track.Prefix ||
                !string.IsNullOrEmpty(savedStream) && track.Bootstrap.Quality != savedStream) continue;
            string label = track.Label;
            string name = title + (label.Length == 0 ? "" : " - " + label) + ".flv";
            if (package.Files.Any(file => file.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                name = title + " - " + (package.Files.Count + 1).ToString(CultureInfo.InvariantCulture) + ".flv";
            AddEGalleryFile(package, manifest, name);
            package.Files.Last().Hds = new HdsFile(track.Manifest, track.Key, referrer)
            {
                SourceManifest = manifest,
                FragmentPrefix = track.Prefix,
                StreamId = track.Bootstrap.Quality, Width = track.Width, Height = track.Height, Bitrate = track.Bitrate
            };
        }
        return package.Files.Count == 0 ? null : package;
    }

    internal async Task<MediaSequence> ResolveHdsSequence(DownloadFile file, CancellationToken token)
    {
        var saved = file.Hds;
        var tracks = await ReadHdsTracks(saved.Manifest, saved.Referrer, token);
        var track = tracks.SingleOrDefault(item => item.Key == saved.Track);
        if (track == null) throw new InvalidDataException("The selected HDS stream is unavailable.");
        byte[] data = track.Bootstrap.Data;
        if (data == null)
        {
            using var response = await OpenHdsResource(track.Bootstrap.Address, saved.Referrer, token);
            using var content = await response.Content.ReadAsStreamAsync();
            data = await ReadContainerBytes(content, 8 * 1024 * 1024, token);
        }
        return ReadHdsBootstrap(data, track, saved.Referrer);
    }

    private async Task<HttpResponseMessage> OpenHdsResource(Uri start, Uri referrer, CancellationToken token)
    {
        if (!IsDebridPublicLink(start)) throw new InvalidDataException("The HDS media address is invalid.");
        var response = await GetFollowing(start, token, (request, address) =>
        {
            if (!IsDebridPublicLink(address) || start.Scheme == "https" && address.Scheme != "https")
                throw new InvalidDataException("The HDS resource redirected to an invalid address.");
            if (address.Host == start.Host && IsDebridPublicLink(referrer)) request.Headers.Referrer = referrer;
        });
        if (!response.IsSuccessStatusCode)
        {
            using (response) response.EnsureSuccessStatusCode();
        }
        return response;
    }

    private static Uri HdsAddress(Uri context, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(context, value.Trim(), out var address) ||
            !IsDebridPublicLink(address) || context.Scheme == "https" && address.Scheme != "https") return null;
        return new UriBuilder(address) { Fragment = "" }.Uri;
    }

    private async Task<List<HdsTrack>> ReadHdsTracks(Uri manifest, Uri referrer, CancellationToken token)
    {
        var tracks = new List<HdsTrack>();
        var manifests = new Queue<Uri>();
        var seen = new HashSet<Uri>();
        manifests.Enqueue(manifest);
        while (manifests.Count > 0 && seen.Count < 30)
        {
            var next = manifests.Dequeue();
            if (!seen.Add(next)) continue;
            using var response = await OpenHdsResource(next, referrer, token);
            var address = response.RequestMessage.RequestUri;
            using var input = new StringReader(await ReadText(response.Content, token));
            using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 });
            XElement root;
            try { root = XDocument.Load(reader).Root; }
            catch (XmlException error) { throw new InvalidDataException("The HDS manifest is invalid.", error); }
            if (root?.Name.LocalName != "manifest" || !root.Name.NamespaceName.StartsWith("http://ns.adobe.com/f4m/", StringComparison.Ordinal))
                throw new InvalidDataException("The server did not return an HDS manifest.");
            var ns = root.Name.Namespace;
            if (root.Elements(ns + "drmAdditionalHeader").Any() || root.Elements(ns + "drmAdditionalHeaderSet").Any())
                continue;
            if (string.Equals((string)root.Element(ns + "streamType"), "live", StringComparison.OrdinalIgnoreCase)) continue;
            Uri basis = HdsAddress(address, (string)root.Element(ns + "baseURL")) ?? address;
            decimal.TryParse((string)root.Element(ns + "duration"), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal duration);
            var bootstraps = root.Elements(ns + "bootstrapInfo").ToArray();
            int index = 0;
            foreach (var media in root.Elements(ns + "media"))
            {
                index++;
                if (media.Attribute("drmAdditionalHeaderId") != null) continue;
                string href = (string)media.Attribute("href");
                if (HdsAddress(basis, href) is { } child)
                {
                    manifests.Enqueue(child);
                    continue;
                }
                var prefix = HdsAddress(basis, (string)media.Attribute("url"));
                if (prefix == null) continue;
                string bootstrapId = (string)media.Attribute("bootstrapInfoId");
                var bootstrap = bootstrapId != null ? bootstraps.FirstOrDefault(item => (string)item.Attribute("id") == bootstrapId) :
                    bootstraps.Length == 1 ? bootstraps[0] : null;
                if (bootstrap == null) continue;
                Uri external = HdsAddress(basis, (string)bootstrap.Attribute("url"));
                byte[] data = null;
                if (external == null)
                {
                    try { data = Convert.FromBase64String(bootstrap.Value); }
                    catch (FormatException) { continue; }
                    if (data.Length == 0) continue;
                }
                string quality = (string)media.Attribute("streamId") ?? "";
                string key = index.ToString(CultureInfo.InvariantCulture) + ":" + quality;
                int.TryParse((string)media.Attribute("width"), out int width);
                int.TryParse((string)media.Attribute("height"), out int height);
                int.TryParse((string)media.Attribute("bitrate"), out int bitrate);
                string label = height > 0 ?
                    height.ToString(CultureInfo.InvariantCulture) + "p" :
                    bitrate > 0 ? bitrate.ToString(CultureInfo.InvariantCulture) + " kbps" : "";
                tracks.Add(new HdsTrack(address, key, prefix, label, new HdsBootstrap(external, data, quality, duration), width, height, bitrate));
            }
        }
        return tracks.GroupBy(track => (track.Manifest, track.Key)).Select(group => group.First()).ToList();
    }

    private static MediaSequence ReadHdsBootstrap(byte[] data, HdsTrack track, Uri referrer)
    {
        using var input = new MemoryStream(data, false);
        using var reader = new BinaryReader(input);
        long end = HdsBox(reader, input.Length, out string type);
        if (type != "abst") throw new InvalidDataException("The HDS bootstrap is missing its index.");
        HdsUInt(reader);
        HdsUInt(reader);
        byte flags = reader.ReadByte();
        uint scale = HdsUInt(reader);
        ulong latest = HdsULong(reader);
        HdsULong(reader);
        HdsString(reader);
        ReadHdsStrings(reader);
        string[] qualities = ReadHdsStrings(reader);
        if ((flags & 0xf0) != 0 || HdsString(reader).Length != 0 || scale == 0)
            throw new InvalidDataException("The HDS stream uses live updates, encryption, or a different access profile.");
        HdsString(reader);
        string quality = track.Bootstrap.Quality;
        if (!qualities.Contains(quality, StringComparer.Ordinal))
            quality = qualities.Length == 1 ? qualities[0] : qualities.FirstOrDefault(value => track.Prefix.AbsolutePath.EndsWith(value, StringComparison.Ordinal)) ?? "";
        var segmentRuns = ReadHdsTables(reader, end, "asrt", quality, table => new HdsRun(HdsUInt(table), HdsUInt(table))).Entries;
        var timeline = ReadHdsTables(reader, end, "afrt", quality, table =>
        {
            uint first = HdsUInt(table);
            ulong time = HdsULong(table);
            uint duration = HdsUInt(table);
            return new HdsFragment(first, time, duration, duration == 0 ? table.ReadByte() : (byte)0);
        });
        if (segmentRuns.Length == 0 || timeline.Entries.Length == 0 || timeline.Scale == 0)
            throw new InvalidDataException("The HDS stream did not publish a complete fragment index.");

        decimal lastTime = track.Bootstrap.Duration > 0 ? track.Bootstrap.Duration * timeline.Scale : (decimal)latest * timeline.Scale / scale;
        var result = new List<MediaPart>();
        long segment = segmentRuns[0].First;
        int segmentRun = 0;
        long remainingInSegment = segmentRuns[0].Count;
        for (int i = 0; i < timeline.Entries.Length; i++)
        {
            var run = timeline.Entries[i];
            if (run.Duration == 0)
            {
                if (run.Discontinuity == 0) break;
                continue;
            }
            long count = i + 1 < timeline.Entries.Length && timeline.Entries[i + 1].First > run.First ?
                (long)timeline.Entries[i + 1].First - run.First :
                (long)Math.Ceiling(Math.Max(0m, lastTime - run.Time) / run.Duration);
            if (count > 250000 - result.Count) throw new InvalidDataException("The HDS fragment index is too large.");
            for (long offset = 0; offset < count; offset++)
            {
                if (remainingInSegment == 0)
                {
                    segment++;
                    if (segmentRun + 1 < segmentRuns.Length && segment >= segmentRuns[segmentRun + 1].First) segmentRun++;
                    remainingInSegment = segmentRuns[segmentRun].Count;
                }
                if (remainingInSegment == 0) throw new InvalidDataException("An HDS segment was missing from the index.");
                remainingInSegment--;
                var address = new UriBuilder(track.Prefix)
                {
                    Path = track.Prefix.AbsolutePath + FormattableString.Invariant($"Seg{segment}-Frag{run.First + offset}")
                }.Uri;
                result.Add(new MediaPart(address, Start: ((decimal)run.Time + (decimal)offset * run.Duration) / timeline.Scale,
                    Referrer: referrer));
            }
        }
        if (result.Count == 0) throw new InvalidDataException("The HDS stream did not publish any fragments.");
        string identity = MediaIdentity(track.Manifest.GetLeftPart(UriPartial.Path) + "\n" + track.Key + "\n" +
            string.Join("\n", result.Select(part => part.Address.GetLeftPart(UriPartial.Path))));
        return new MediaSequence(result.ToArray(), identity, true);
    }

    private static (T[] Entries, uint Scale) ReadHdsTables<T>(BinaryReader reader, long end, string type, string quality, Func<BinaryReader, T> item)
    {
        int tables = reader.ReadByte();
        T[] selected = Array.Empty<T>();
        uint selectedScale = 0;
        for (int i = 0; i < tables; i++)
        {
            long stop = HdsBox(reader, end, out string actual);
            if (actual != type) throw new InvalidDataException("The HDS bootstrap table type is invalid.");
            uint flags = HdsUInt(reader);
            uint scale = type == "afrt" ? HdsUInt(reader) : 0;
            string[] codes = ReadHdsStrings(reader);
            uint count = HdsUInt(reader);
            if (count > 250000) throw new InvalidDataException("The HDS bootstrap table is too large.");
            if ((flags & 1) == 0 && (codes.Length == 0 || codes.Contains(quality, StringComparer.Ordinal) || tables == 1))
            {
                selected = new T[count];
                selectedScale = scale;
                for (int entry = 0; entry < selected.Length; entry++) selected[entry] = item(reader);
                if (reader.BaseStream.Position > stop) throw new InvalidDataException("The HDS index extends past its table.");
            }
            reader.BaseStream.Position = stop;
        }
        return (selected, selectedScale);
    }

    internal static long HdsBox(BinaryReader reader, long end, out string type)
    {
        long start = reader.BaseStream.Position;
        ulong size = HdsUInt(reader);
        type = Encoding.ASCII.GetString(reader.ReadBytes(4));
        if (type.Length != 4) throw new EndOfStreamException();
        if (size == 1) size = HdsULong(reader);
        if (size == 0) size = (ulong)(end - start);
        if (size < (ulong)(reader.BaseStream.Position - start) || size > (ulong)(end - start))
            throw new InvalidDataException("The HDS file contains an invalid box length.");
        return start + (long)size;
    }

    internal static uint HdsUInt(BinaryReader reader) => (uint)(reader.ReadByte() << 24 | reader.ReadByte() << 16 | reader.ReadByte() << 8 | reader.ReadByte());
    private static ulong HdsULong(BinaryReader reader) => ((ulong)HdsUInt(reader) << 32) | HdsUInt(reader);

    private static string HdsString(BinaryReader reader)
    {
        var data = new List<byte>();
        for (int i = 0; i < 8192; i++)
        {
            byte value = reader.ReadByte();
            if (value == 0) return Encoding.UTF8.GetString(data.ToArray());
            data.Add(value);
        }
        throw new InvalidDataException("The HDS bootstrap contains an invalid string.");
    }

    private static string[] ReadHdsStrings(BinaryReader reader)
    {
        var values = new string[reader.ReadByte()];
        for (int i = 0; i < values.Length; i++) values[i] = HdsString(reader);
        return values;
    }
}
