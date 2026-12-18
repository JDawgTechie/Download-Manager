using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly XNamespace Metalink4 = "urn:ietf:params:xml:ns:metalink";
    private static readonly XNamespace Metalink3 = "http://www.metalinker.org/";

    private async Task<DownloadFile> ResolveQueuedMetalink(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool savedManifest = IsMetalinkLocation(saved.Url);
        var manifest = IsMetalinkLocation(source) ? source : savedManifest ? saved.Url : null;
        if (manifest == null) return null;
        var package = await DiscoverMetalink(manifest, destination, token);
        var matches = package?.Files.Where(file => file.Size == saved.Size &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (saved.RelativeFolder == null || string.Equals(file.RelativeFolder, saved.RelativeFolder, StringComparison.OrdinalIgnoreCase)) &&
            (savedManifest || file.MetalinkMirrors.Contains(saved.Url))).Take(2).ToArray();
        return matches?.Length == 1 ? RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved)) : null;
    }

    private async Task<Package> DiscoverMetalink(Uri source, string destination, CancellationToken token)
    {
        if (!IsMetalinkLocation(source)) return null;
        if (source.IsFile)
        {
            using var input = File.OpenRead(source.LocalPath);
            using var xml = XmlReader.Create(input, MetalinkReaderSettings());
            return ReadMetalink(XDocument.Load(xml), source, source, destination, token);
        }
        using var response = await GetFollowing(source, token, (request, uri) =>
        {
            if (uri.UserInfo.Length != 0 || source.Scheme == Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("The Metalink manifest redirected to an insecure address.");
            request.Headers.Accept.ParseAdd("application/metalink4+xml, application/metalink+xml, application/xml");
        });
        response.EnsureSuccessStatusCode();
        using var text = new StringReader(await ReadText(response.Content, token));
        using var reader = XmlReader.Create(text, MetalinkReaderSettings());
        return ReadMetalink(XDocument.Load(reader), source, response.RequestMessage.RequestUri, destination, token);
    }

    internal static bool IsMetalinkLocation(Uri uri) =>
        uri is { IsAbsoluteUri: true } && (uri.IsFile || IsWeb(uri) && uri.UserInfo.Length == 0) &&
        Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is ".meta4" or ".metalink";

    private static XmlReaderSettings MetalinkReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024
    };

    private static Package ReadMetalink(XDocument document, Uri source, Uri address, string destination, CancellationToken token)
    {
        XElement root = document.Root;
        XNamespace ns = root?.Name.Namespace ?? XNamespace.None;
        if (root == null || root.Name.LocalName != "metalink" ||
            ns != Metalink4 && ns != Metalink3 && ns != XNamespace.None)
            throw new InvalidDataException("The selected file is not a supported Metalink manifest.");
        bool modern = ns == Metalink4;
        var files = modern ? root.Elements(ns + "file") : root.Element(ns + "files")?.Elements(ns + "file");
        if (files == null) throw new InvalidDataException("The Metalink manifest has no file entries.");
        var package = new Package
        {
            Source = source, Destination = destination, Name = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(source.AbsolutePath))
        };
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in files)
        {
            token.ThrowIfCancellationRequested();
            string[] parts = ((string)entry.Attribute("name"))?.Split('/');
            if (parts == null || parts.Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".." ||
                part.Contains('\\') || part.Any(char.IsControl)))
                throw new InvalidDataException("The Metalink manifest contains an invalid file path.");
            if (!paths.Add(Path.Combine(parts.Select(FileNames.Safe).ToArray())))
                throw new InvalidDataException("Two Metalink entries would use the same Windows file path.");

            long? size = null;
            if (entry.Element(ns + "size") is { } length)
            {
                if (!long.TryParse(length.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long bytes))
                    throw new InvalidDataException("The Metalink manifest contains an invalid file size.");
                size = bytes;
            }
            var hashes = modern ? entry.Elements(ns + "hash") : entry.Element(ns + "verification")?.Elements(ns + "hash");
            string checksum = MetalinkChecksum(hashes);
            var pieceLists = modern ? entry.Elements(ns + "pieces") : entry.Element(ns + "verification")?.Elements(ns + "pieces");
            var pieces = ReadMetalinkPieces(pieceLists, ns, size);
            string transportHash = checksum?.Length >= 64 ? checksum : pieces?.Hashes.FirstOrDefault();
            var locations = modern ? entry.Elements(ns + "url") : entry.Element(ns + "resources")?.Elements(ns + "url");
            var mirrors = (locations ?? Enumerable.Empty<XElement>())
                .Select(element => (Url: MetalinkMirror(element, address, transportHash), Order: MetalinkPriority(element, modern)))
                .Where(item => item.Url != null).OrderBy(item => item.Order).Select(item => item.Url).Distinct().ToArray();
            if (mirrors.Length == 0)
                throw new InvalidDataException("The Metalink manifest does not provide a supported mirror for every file.");
            string name = parts.Last();
            package.Files.Add(new DownloadFile
            {
                Name = name, Url = mirrors[0], Category = FileNames.Category(name), Size = size, Checksum = checksum,
                MetalinkMirrors = mirrors, MetalinkPieces = pieces,
                RelativeFolder = parts.Length > 1 ? Path.Combine(parts.Take(parts.Length - 1).Select(FileNames.Safe).ToArray()) : null
            });
        }
        if (package.Files.Count == 0) throw new InvalidDataException("The Metalink manifest is empty.");
        return package;
    }

    private static int MetalinkPriority(XElement element, bool modern)
    {
        if (!int.TryParse((string)element.Attribute(modern ? "priority" : "preference"),
            NumberStyles.None, CultureInfo.InvariantCulture, out int value)) return 999999;
        if (modern) return value is >= 1 and <= 999999 ? value : 999999;
        return value is >= 0 and <= 100 ? 100 - value : 999999;
    }

    private static Uri MetalinkMirror(XElement element, Uri address, string checksum)
    {
        bool secureManifest = address.Scheme == Uri.UriSchemeHttps;
        foreach (var parent in element.AncestorsAndSelf().Reverse())
        {
            if ((string)parent.Attribute(XNamespace.Xml + "base") is { } baseUri &&
                !Uri.TryCreate(address, baseUri, out address)) return null;
        }
        if (!Uri.TryCreate(address, element.Value.Trim(), out var target) || target.UserInfo.Length != 0 ||
            target.Scheme is not ("https" or "http" or "ftp") || string.IsNullOrWhiteSpace(target.Host))
            return null;
        if (target.Scheme != Uri.UriSchemeHttps && checksum?.Length is not (64 or 96 or 128) &&
            secureManifest)
            return null;
        return new UriBuilder(target) { Fragment = "" }.Uri;
    }

    private static string MetalinkChecksum(IEnumerable<XElement> elements)
    {
        var known = new Dictionary<int, string>();
        foreach (var hash in elements ?? Enumerable.Empty<XElement>())
        {
            int length = MetalinkHashLength((string)hash.Attribute("type"));
            if (length == 0) continue;
            string digest = hash.Value.Trim().ToLowerInvariant();
            if (digest.Length != length || !digest.All(Uri.IsHexDigit) ||
                known.TryGetValue(length, out string previous) && previous != digest)
                throw new InvalidDataException("The Metalink manifest contains an invalid or conflicting file hash.");
            known[length] = digest;
        }
        return known.Count == 0 ? null : known[known.Keys.Max()];
    }

    private static int MetalinkHashLength(string type) => type?.ToLowerInvariant().Replace("-", "") switch
    {
        "md5" => 32, "sha1" => 40, "sha256" => 64, "sha384" => 96, "sha512" => 128, _ => 0
    };

    private static MetalinkPieces ReadMetalinkPieces(IEnumerable<XElement> lists, XNamespace ns, long? size)
    {
        var known = new Dictionary<int, MetalinkPieces>();
        foreach (var list in lists ?? Enumerable.Empty<XElement>())
        {
            int hashLength = MetalinkHashLength((string)list.Attribute("type"));
            if (hashLength == 0) continue;
            if (!long.TryParse((string)list.Attribute("length"), NumberStyles.None, CultureInfo.InvariantCulture, out long length) ||
                length <= 0 || known.ContainsKey(hashLength))
                throw new InvalidDataException("The Metalink manifest contains an invalid piece table.");
            var elements = list.Elements(ns + "hash").ToArray();
            int count = elements.Length;
            if (count == 0 || size.HasValue && (size.Value == 0 || 1 + (size.Value - 1) / length != count))
                throw new InvalidDataException("The Metalink piece count does not match the file size.");
            var hashes = new string[count];
            for (int index = 0; index < count; index++)
            {
                var element = elements[index];
                int position = index;
                if (element.Attribute("piece") is { } number &&
                    !int.TryParse(number.Value, NumberStyles.None, CultureInfo.InvariantCulture, out position))
                    throw new InvalidDataException("The Metalink manifest contains an invalid piece number.");
                string digest = element.Value.Trim().ToLowerInvariant();
                if (position < 0 || position >= count || hashes[position] != null ||
                    digest.Length != hashLength || !digest.All(Uri.IsHexDigit))
                    throw new InvalidDataException("The Metalink manifest contains an invalid or duplicate piece hash.");
                hashes[position] = digest;
            }
            known.Add(hashLength, new MetalinkPieces(length, hashes));
        }
        return known.Count == 0 ? null : known[known.Keys.Max()];
    }
}
