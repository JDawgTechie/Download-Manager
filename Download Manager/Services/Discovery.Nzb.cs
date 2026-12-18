using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly XNamespace NzbNamespace = "http://www.newzbin.com/DTD/2003/nzb";
    private static readonly Regex NzbSubjectName = new(
        """["'](?<name>[^"'\r\n]+\.[a-z0-9]{1,8})["']""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NzbMessageId = new(@"\A[!-~]{3,240}\z", RegexOptions.CultureInvariant);
    private static readonly Regex NzbGroupName = new(@"\A[a-z0-9_+-]+(?:\.[a-z0-9_+-]+)+\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsNzbLocation(Uri uri) => uri is { IsAbsoluteUri: true, UserInfo.Length: 0 } &&
        (IsDirectNzb(uri) || IsNzbSearch(uri) || IsNzbKingDetails(uri));

    private static bool IsDirectNzb(Uri uri) => uri is { IsAbsoluteUri: true, UserInfo.Length: 0 } &&
        (uri.IsFile || IsDebridPublicLink(uri)) &&
        Path.GetExtension(uri.AbsolutePath).Equals(".nzb", StringComparison.OrdinalIgnoreCase);

    internal static bool IsLegacyUsenetJob(DownloadFile file) =>
        file.EngineLink != null && file.EngineHost is ("usenet" or GenericUsenet or Eweka or Giganews or HitNews or ILoadUsenet or FreeDiscussions or FreeDiscussionsLegacy or
            NewsDemon or NewsGroupDirect or NewsHosting or
            "hitnewscom" or "iloadusenet" or "newsdemoncom" or "newsgroupdirectcom" or "newshostingcom");

    internal static string LegacyUsenetProvider(DownloadFile file) => file.EngineHost switch
    {
        "usenet" => LegacyNewsAccountProvider(file.FileAccount?.Provider),
        "hitnewscom" => HitNews,
        "iloadusenet" => ILoadUsenet,
        "newsdemoncom" => NewsDemon,
        "newsgroupdirectcom" => NewsGroupDirect,
        "newshostingcom" => NewsHosting,
        FreeDiscussionsLegacy => FreeDiscussions,
        _ => file.EngineHost
    };

    private static string LegacyNewsAccountProvider(string provider) => provider switch
    {
        "hitnewscom" => HitNews,
        "iloadusenet" => ILoadUsenet,
        FreeDiscussionsLegacy => FreeDiscussions,
        _ => provider
    };

    internal static bool MatchesLegacyUsenetAccount(DownloadFile file, SavedAccount account)
    {
        if (!IsNativeUsenetAccount(account)) return false;
        string provider = LegacyUsenetProvider(file);
        return (provider == null || account.Provider == provider) &&
            (file.FileAccount == null || account.Provider == LegacyNewsAccountProvider(file.FileAccount.Provider) &&
                string.Equals(file.FileAccount.Name, account.Name, StringComparison.OrdinalIgnoreCase));
    }

    internal async Task<IReadOnlyList<Package>> DiscoverNzb(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsNzbLocation(source)) throw new InvalidDataException("Choose an NZB manifest.");
        if (!IsNativeUsenetAccount(account)) throw new IOException("Select an enabled Usenet account for this NZB.");
        try
        {
            if (IsNzbSearch(source)) return await DiscoverNzbSearch(source, destination, account, token);
            if (IsNzbKingDetails(source)) return new[] { await DiscoverNzbKing(source, destination, account, token) };
            if (IsPostVideoAddress(source, NzbIndex) && NzbCollection.Match(source.AbsolutePath) is { Success: true } collection)
                source = new Uri(NzbIndexOrigin, "download/" + collection.Groups["path"].Value);
            return new[] { await OpenNzbManifest(source, destination, account, token) };
        }
        catch (XmlException error)
        {
            throw new InvalidDataException("The NZB manifest is invalid or exceeds the supported size.", error);
        }
    }

    private async Task<DownloadFile> ResolveQueuedUsenet(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (!MatchesLegacyUsenetAccount(file, account)) return null;
        var restored = ReadSavedUsenetArticles(file, account, token);
        if (restored != null) return restored;
        if (file.Usenet is { Articles: { Length: > 0 and <= 350000 } articles } existing &&
            string.Equals(existing.AccountName, account.Name, StringComparison.OrdinalIgnoreCase) &&
            (existing.Provider == account.Provider || existing.Provider == null && account.Provider == Astraweb ||
                LegacyNewsAccountProvider(existing.Provider) == account.Provider) &&
            articles.All(IsNzbMessageId) && articles.Distinct(StringComparer.Ordinal).Count() == articles.Length)
        {
            return new DownloadFile
            {
                Url = SavedUsenetArticleAddress(articles), Name = file.Name, Size = file.Size, Category = file.Category,
                HasEstimatedSize = file.HasEstimatedSize, RelativeFolder = file.RelativeFolder, RequiresAccount = true,
                Checksum = ReadQueuedChecksum(file), Usenet = existing with { Provider = account.Provider == Astraweb ? null : account.Provider },
                LegacyUsenetParts = file.LegacyUsenetParts?.Length == articles.Length ? file.LegacyUsenetParts : null
            };
        }
        var manifest = SavedNzbManifest(file, source);
        if (manifest == null || string.IsNullOrWhiteSpace(file.Name)) return null;
        try
        {
            var package = await OpenNzbManifest(manifest, destination, account, token, file.Name);
            var match = package.Files.Single();
            match.Size = file.Size;
            match.HasEstimatedSize = file.HasEstimatedSize;
            match.Checksum = ReadQueuedChecksum(file);
            match.RelativeFolder = file.RelativeFolder;
            return match;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or XmlException or UnauthorizedAccessException or TimeoutException)
        {
            return null;
        }
    }

    internal static Uri ReadSavedUsenetJobAddress(DownloadFile file, Uri source)
    {
        if (file.Usenet?.Articles is { Length: > 0 } articles && articles.All(IsNzbMessageId))
            return file.Url ?? SavedUsenetArticleAddress(articles);
        if (!IsLegacyUsenetJob(file)) return null;
        return ReadSavedUsenetArticles(file, null, CancellationToken.None)?.Url ?? SavedNzbManifest(file, source);
    }

    private static Uri SavedNzbManifest(DownloadFile file, Uri source)
    {
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        var retained = new[] { "URL", "url", "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER" }
            .SelectMany(key => new[] { Get(descriptor, key), Get(properties, key) })
            .Select(value => Uri.TryCreate(value, UriKind.Absolute, out var address) ? address : null)
            .Prepend(file.Url).Prepend(source)
            .Select(address => IsPostVideoAddress(address, NzbIndex) &&
                NzbCollection.Match(address.AbsolutePath) is { Success: true } collection
                ? new Uri(NzbIndexOrigin, "download/" + collection.Groups["path"].Value)
                : IsDirectNzb(address) ? address : null)
            .Where(address => address != null).Distinct().Take(2).ToArray();
        return retained.Length == 1 ? retained[0] : null;
    }

    internal static bool IsRestartableLegacyUsenet(DownloadFile saved, DownloadFile replacement)
    {
        if (replacement.Usenet?.Articles is not { Length: > 0 } articles || replacement.Url == null) return false;
        if (replacement.Url.Scheme == "usenet" && replacement.Url == SavedUsenetArticleAddress(articles))
            return ReadSavedUsenetJobAddress(saved, null) == replacement.Url ||
                saved.Usenet?.Articles?.SequenceEqual(articles, StringComparer.Ordinal) == true;
        return SavedNzbManifest(saved, replacement.Url) == replacement.Url;
    }

    private static Uri SavedUsenetArticleAddress(string[] ids)
    {
        using var digest = System.Security.Cryptography.SHA256.Create();
        return new Uri("usenet://articles/" + Hex(digest.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", ids)))));
    }

    private static DownloadFile ReadSavedUsenetArticles(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var properties = ReadQueuedProperties(file);
        try
        {
            var data = ReadSavedUsenetArticleList(properties, token) ??
                ReadSavedUsenetArticleList(ReadProviderJsonObject(file.EngineLink), token);
            if (data == null || !data.TryGetValue("segments", out var value) || value is not System.Collections.IList segments ||
                segments.Count is 0 or > 350000 || Number(data, "numSegments") is long count && count > 0 && count != segments.Count)
                return null;
            long? wholeSize = Number(data, "size");
            if (wholeSize is <= 0) wholeSize = null;
            if (wholeSize.HasValue && file.Size.HasValue && !file.HasEstimatedSize && file.Size != wholeSize)
                return null;

            var ids = new string[segments.Count];
            var parts = new (long Begin, long End, uint Crc)?[segments.Count];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            long serializedLength = 0;
            foreach (var item in segments)
            {
                token.ThrowIfCancellationRequested();
                if (item is not Dictionary<string, object> segment ||
                    Number(segment, "index") is not long index || index < 1 || index > ids.Length || ids[index - 1] != null)
                    return null;
                string id = Get(segment, "messageID")?.Trim().Trim('<', '>');
                if (!IsNzbMessageId(id) || !seen.Add(id)) return null;
                serializedLength += id.Length + 5;
                if (serializedLength > 3 * 1024 * 1024) return null;
                ids[index - 1] = id;
                if (Number(segment, "partBegin") is long begin && Number(segment, "partEnd") is long end &&
                    begin > 0 && end >= begin && ReadUsenetCrc(segment) is { } partCrc &&
                    uint.TryParse(partCrc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint crcValue))
                    parts[index - 1] = (begin, end, crcValue);
            }
            if (!wholeSize.HasValue)
            {
                long verifiedEnd = 0;
                foreach (var item in parts)
                {
                    if (item is not { } part || part.Begin - 1 != verifiedEnd)
                    {
                        verifiedEnd = 0;
                        break;
                    }
                    verifiedEnd = part.End;
                }
                if (verifiedEnd > 0)
                {
                    if (file.Size.HasValue && !file.HasEstimatedSize && file.Size != verifiedEnd) return null;
                    wholeSize = verifiedEnd;
                }
            }
            var address = file.Url;
            if (address == null || address.Scheme.Equals("usenet", StringComparison.OrdinalIgnoreCase))
                address = SavedUsenetArticleAddress(ids);
            return new DownloadFile
            {
                Name = file.Name,
                Url = address,
                Category = file.Category,
                Size = wholeSize ?? file.Size,
                HasEstimatedSize = !wholeSize.HasValue && file.HasEstimatedSize,
                RelativeFolder = file.RelativeFolder,
                Checksum = ReadQueuedChecksum(file),
                RequiresAccount = true,
                Usenet = account == null ? null : new UsenetFile(account.Name, ids, Array.Empty<string>(),
                    account.Provider == Astraweb ? null : account.Provider, ReadUsenetCrc(data)),
                LegacyUsenetParts = parts
            };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static Dictionary<string, object> ReadSavedUsenetArticleList(Dictionary<string, object> properties, CancellationToken token)
    {
        if (Map(properties, "useNetFile") is { } articleMap) return articleMap;
        string encoded = Get(properties, "useNetFile.gz") ?? Get(properties, "useNetFile");
        if (encoded is not { Length: > 0 and <= 4194304 }) return null;
        if (encoded.TrimStart().StartsWith("{", StringComparison.Ordinal)) return Parse(encoded);

        using var input = new MemoryStream(Convert.FromBase64String(encoded), writable: false);
        using var compressed = new GZipStream(input, CompressionMode.Decompress);
        using var json = new MemoryStream();
        var buffer = new byte[32768];
        int length;
        while ((length = compressed.Read(buffer, 0, buffer.Length)) != 0)
        {
            token.ThrowIfCancellationRequested();
            if (json.Length + length > 8 * 1024 * 1024) return null;
            json.Write(buffer, 0, length);
        }
        return Parse(Encoding.UTF8.GetString(json.GetBuffer(), 0, (int)json.Length));
    }

    private static string ReadUsenetCrc(Dictionary<string, object> entry)
    {
        var hash = Get(entry, "hash")?.Split('|');
        return hash?.Length == 4 && hash[0] == "CRC32" ? QueuedHexDigest(hash[3], 8) : null;
    }

    private static bool IsNzbMessageId(string id) =>
        id != null && NzbMessageId.IsMatch(id) && id.IndexOf('@') > 0 && !id.Contains('<') && !id.Contains('>');

    private async Task<Package> OpenNzbManifest(Uri source, string destination, SavedAccount account, CancellationToken token,
        string savedName = null)
    {
        if (source.IsFile)
        {
            using var input = File.OpenRead(source.LocalPath);
            using var reader = XmlReader.Create(input, NzbXmlSettings());
            return ReadNzb(XDocument.Load(reader), source, destination, account, token, savedName: savedName);
        }

        using var response = await GetFollowing(source, token, (_, address) =>
        {
            if (!IsDebridPublicLink(address) || source.Scheme == "https" && address.Scheme != "https")
                throw new InvalidDataException("The NZB manifest redirected to an insecure address.");
        });
        return await ReadNzbResponse(response, source, destination, account, token, savedName: savedName);
    }

    private static async Task<Package> ReadNzbResponse(System.Net.Http.HttpResponseMessage response, Uri source, string destination,
        SavedAccount account, CancellationToken token, string title = null, string savedName = null)
    {
        response.EnsureSuccessStatusCode();
        using var text = new StringReader(await ReadText(response.Content, token));
        using var reader = XmlReader.Create(text, NzbXmlSettings());
        return ReadNzb(XDocument.Load(reader), source, destination, account, token, title, savedName);
    }

    private static XmlReaderSettings NzbXmlSettings() => new()
    {
        DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 16 * 1024 * 1024
    };

    private static Package ReadNzb(XDocument document, Uri source, string destination, SavedAccount account, CancellationToken token,
        string title = null, string savedName = null)
    {
        var root = document.Root;
        XNamespace ns = root?.Name.Namespace ?? XNamespace.None;
        if (root?.Name.LocalName != "nzb" || ns != NzbNamespace && ns != XNamespace.None)
            throw new InvalidDataException("The selected document is not an NZB manifest.");

        string manifest = FileNames.Safe(string.IsNullOrWhiteSpace(title)
            ? Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(source.AbsolutePath)) : title);
        var package = new Package { Name = manifest, Source = source, Destination = destination };
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in root.Elements(ns + "file"))
        {
            token.ThrowIfCancellationRequested();
            string original = NzbSubjectName.Match((string)entry.Attribute("subject") ?? "").Groups["name"].Value;
            if (savedName != null)
            {
                if (original.Length == 0 || !savedName.Equals(FileNames.Safe(original), StringComparison.OrdinalIgnoreCase))
                    continue;
                if (package.Files.Count != 0)
                    throw new InvalidDataException("The NZB contains more than one file with the saved name.");
            }
            var segments = new SortedDictionary<int, string>();
            foreach (var segment in entry.Element(ns + "segments")?.Elements(ns + "segment") ?? Enumerable.Empty<XElement>())
            {
                token.ThrowIfCancellationRequested();
                string id = segment.Value.Trim().Trim('<', '>');
                if (!int.TryParse((string)segment.Attribute("number"), NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                    number <= 0 || segments.ContainsKey(number) || !IsNzbMessageId(id))
                    throw new InvalidDataException("The NZB contains an invalid article reference.");
                segments.Add(number, id);
            }
            if (segments.Count == 0 || segments.Keys.First() != 1 || segments.Keys.Last() != segments.Count ||
                segments.Values.Distinct(StringComparer.Ordinal).Count() != segments.Count)
                throw new InvalidDataException("The NZB contains a file with missing or duplicate articles.");
            if (segments.Values.Sum(id => (long)id.Length + 5) > 3 * 1024 * 1024)
                throw new InvalidDataException("An NZB file entry is too large to save in the resume queue.");

            if (original.Length == 0) original = $"{manifest} ({package.Files.Count + 1}).bin";
            original = FileNames.Safe(original);
            string name = original;
            string extension = FileNames.Extension(original);
            for (int suffix = 2; !usedNames.Add(name); suffix++)
                name = original.Substring(0, original.Length - extension.Length) + $" ({suffix})" + extension;
            string[] groups = entry.Element(ns + "groups")?.Elements(ns + "group").Select(group => group.Value.Trim())
                .Where(group => group.Length <= 200 && NzbGroupName.IsMatch(group)).Distinct().ToArray() ?? Array.Empty<string>();
            long.TryParse((string)entry.Attribute("date"), NumberStyles.None, CultureInfo.InvariantCulture, out long postedAt);
            package.Files.Add(new DownloadFile
            {
                Url = source, Name = name, Category = FileNames.Category(name), RequiresAccount = true,
                Usenet = new UsenetFile(account.Name, segments.Values.ToArray(), groups, account.Provider == Astraweb ? null : account.Provider)
                {
                    PostedAt = postedAt
                }
            });
        }
        if (package.Files.Count == 0) throw new InvalidDataException("The NZB contains no downloadable files.");
        return package;
    }
}
