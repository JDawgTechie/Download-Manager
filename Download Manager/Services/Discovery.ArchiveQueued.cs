using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex ArchiveStorageHost = new(
        @"\Aia[0-9]+\.(?:us\.)?archive\.org\z", RegexOptions.CultureInvariant);

    private static Uri ArchiveStorageLink(Uri source)
    {
        if (source == null || !IsWeb(source) || source.UserInfo.Length != 0 || !source.IsDefaultPort ||
            !ArchiveStorageHost.IsMatch(source.Host) || source.Query.Length != 0)
            return null;

        string[] parts = source.AbsolutePath.Trim('/').Split('/');
        int items = parts.Length >= 2 && parts[0] == "items" ? 0 :
            parts.Length >= 3 && parts[1] == "items" && parts[0].All(character => character is >= '0' and <= '9') ? 1 : -1;
        if (items < 0) return null;
        var relative = parts.Skip(items + 1).Select(Uri.UnescapeDataString).ToArray();
        if (!IsArchiveItemIdentifier(relative[0]) || relative.Skip(1).Any(segment => !IsArchiveFileSegment(segment)))
            return null;

        return new Uri(ArchiveOrigin, "download/" + string.Join("/", relative.Select(Uri.EscapeDataString)) +
            (source.AbsolutePath.EndsWith("/", StringComparison.Ordinal) ? "/" : ""));
    }

    private static bool IsArchiveItemIdentifier(string identifier) =>
        !identifier.StartsWith("@", StringComparison.Ordinal) && identifier is not ("." or "..") && ArchiveIdentifier.IsMatch(identifier);

    private static bool IsArchiveFileSegment(string segment) =>
        !string.IsNullOrEmpty(segment) && segment is not ("." or "..") &&
        !segment.Contains('/') && !segment.Contains('\\') && !segment.Any(char.IsControl);

    private static bool ArchiveMetadataMatchesItem(Dictionary<string, object> metadata, string identifier) =>
        metadata != null && (Get(Map(metadata, "metadata"), "identifier") is not { Length: > 0 } reported ||
            string.Equals(reported, identifier, StringComparison.Ordinal));

    internal static Uri ReadSavedArchiveJobAddress(DownloadFile file, Uri source)
    {
        if (file.EngineHost is not (Archive or "archiveorg" or "subdomain.archive.org") || file.Offline ||
            file.DisabledByCrawler || file.BookPage != null) return null;
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        if (properties?.Keys.Any(key => key is "book_id" or "book_page" or "book_page_internal_index" or "book_sub_prefix" or
            "is_lending_required" or "is_free_downloadable_book_preview_page") == true) return null;

        var retained = new[] { "URL", "url", "URL_CONTENT", "URL_ORIGIN", "URL_CONTAINER" }
            .SelectMany(key => new[] { Get(properties, key), Get(descriptor, key) })
            .Select(DirectHttpAddress).Prepend(file.Url).Prepend(source)
            .Select(address =>
            {
                if (address == null || address.UserInfo.Length != 0 || !address.IsDefaultPort) return null;
                if (address.AbsolutePath.EndsWith("/view_archive.php", StringComparison.OrdinalIgnoreCase))
                    return ArchiveViewerMember(address);
                return ArchiveStorageLink(address) ?? address;
            }).Where(address => address != null && address.Host is (Archive or "www.archive.org") && address.Query.Length == 0)
            .Select(address => address.AbsolutePath.TrimStart('/').Split('/').Select(Uri.UnescapeDataString).ToArray())
            .Where(parts => parts.Length >= 3 && parts[0] == "download" && IsArchiveItemIdentifier(parts[1]) &&
                parts.Skip(2).All(IsArchiveFileSegment))
            .Select(parts => new Uri(ArchiveOrigin, string.Join("/", parts.Select(Uri.EscapeDataString))))
            .Distinct().Take(2).ToArray();
        return retained.Length == 1 ? retained[0] : null;
    }

    private async Task<DownloadFile> ResolveQueuedArchiveFile(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        Uri original = file.Url;
        if (original == null || !IsWeb(original) || original.UserInfo.Length != 0 || !original.IsDefaultPort ||
            file.BookPage != null || account != null && account.Provider != Archive)
            return null;
        var properties = ReadQueuedProperties(file);
        if (properties?.Keys.Any(key => key is "book_id" or "book_page" or "book_page_internal_index" or "book_sub_prefix" or "is_lending_required" or
            "is_free_downloadable_book_preview_page") == true)
            return await ResolveQueuedArchivePreview(file, properties, token);
        if (original.AbsolutePath.EndsWith("/view_archive.php", StringComparison.OrdinalIgnoreCase))
        {
            original = ArchiveViewerMember(original);
            if (original == null) return null;
        }
        string clipQuery = null;
        if (original.Query.Length != 0)
        {
            var query = ArchiveQuery(original);
            var times = query["t"].Take(2).ToArray();
            var suffixes = query["ignore"].Take(2).ToArray();
            if (query.Count != 2 || times.Length != 1 || suffixes.Length != 1 || suffixes[0] != "x.mp4" ||
                !Regex.IsMatch(times[0], @"\A[0-9]{1,10}/[0-9]{1,10}\z", RegexOptions.CultureInvariant))
                return null;
            string[] limits = times[0].Split('/');
            if (!long.TryParse(limits[0], out long start) || !long.TryParse(limits[1], out long end) || end <= start)
                return null;
            clipQuery = "t=" + times[0] + "&ignore=x.mp4";
        }

        var address = ArchiveStorageLink(original) ?? original;
        if (address.Host is not (Archive or "www.archive.org")) return null;
        var parts = address.AbsolutePath.TrimStart('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        bool itemOnly = parts.Length == 2 || parts.Length == 3 && parts[2].Length == 0;
        if (parts.Length < 2 || (parts[0] != "download" && !(itemOnly && parts[0] == "details")) ||
            !IsArchiveItemIdentifier(parts[1]) ||
            (!itemOnly && parts.Skip(2).Any(segment => !IsArchiveFileSegment(segment))))
            return null;
        string previous = QueuedChecksum(file, properties);
        if (clipQuery != null && (itemOnly || !parts.Last().EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)))
            return null;
        if (itemOnly && (file.HasEstimatedSize || file.Size is not >= 0 ||
            previous?.Length is not (32 or 40 or 64) || !previous.All(Uri.IsHexDigit)))
            return null;

        string identifier = parts[1];
        var metadataAddress = new Uri(ArchiveOrigin, "metadata/" + Uri.EscapeDataString(identifier));
        Dictionary<string, object> metadata = null;
        bool requiresAccount = file.RequiresAccount || IsArchiveFlagSet(Get(properties, "is_account_required"));
        if (!requiresAccount)
        {
            try
            {
                metadata = await GetJson(metadataAddress, token);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is HttpRequestException or IOException or ArgumentException or InvalidOperationException
                    or OperationCanceledException or TimeoutException)
            {
            }
            requiresAccount = IsArchiveFlagSet(Get(Map(metadata, "metadata"), "access-restricted-item")) ||
                (metadata == null && CanUseArchiveAccount(file, account));
        }

        if (requiresAccount)
        {
            if (!CanUseArchiveAccount(file, account)) return null;
            using var response = await GetArchiveSignedIn(metadataAddress, account, token, (_, uri) =>
            {
                if (uri.Scheme != Uri.UriSchemeHttps || uri.Host != Archive || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                    uri.PathAndQuery != metadataAddress.PathAndQuery)
                    throw new InvalidDataException("Archive.org redirected outside its metadata service.");
            });
            if (!response.IsSuccessStatusCode) return null;
            metadata = await ReadArchiveLoginResult(response, token);
        }
        if (!ArchiveMetadataMatchesItem(metadata, identifier)) return null;
        string path = string.Join("/", parts.Skip(2));
        var rows = ArchiveMetadataFiles(metadata).Where(row => itemOnly
            ? Number(row, "size") == file.Size && string.Equals(previous, ArchiveFileDigest(row, previous.Length), StringComparison.OrdinalIgnoreCase)
            : string.Equals(Get(row, "name"), path, StringComparison.Ordinal)).Take(2).ToArray();
        if (rows.Length == 0 && !itemOnly && clipQuery == null && ArchiveMemberContainer(metadata, path) is { } container)
            return await ResolveQueuedArchiveMember(file, account, requiresAccount, identifier, path, container, previous, token);
        if (rows.Length != 1 || Number(rows[0], "size") is not long size)
            return null;
        string[] downloadPath = Get(rows[0], "name")?.Split('/');
        if (downloadPath == null || downloadPath.Any(segment => !IsArchiveFileSegment(segment)))
            return null;

        requiresAccount |= IsArchiveFlagSet(Get(rows[0], "private"));
        if (requiresAccount && !CanUseArchiveAccount(file, account)) return null;

        string sha1 = ArchiveFileDigest(rows[0], 40);
        string md5 = ArchiveFileDigest(rows[0], 32);
        string sha256 = ArchiveFileDigest(rows[0], 64);
        var candidate = new DownloadFile
        {
            Name = file.Name, Category = file.Category, Size = size, RelativeFolder = file.RelativeFolder,
            Checksum = PreferredQueuedDigest(previous, sha256, sha1, md5),
            RequiresAccount = requiresAccount, ArchiveAccountName = requiresAccount ? account.Name : null,
            Url = new Uri(ArchiveOrigin,
                "download/" + Uri.EscapeDataString(identifier) + "/" + string.Join("/", downloadPath.Select(Uri.EscapeDataString)))
        };
        if (requiresAccount) BindFileToAccount(candidate, account);
        if (clipQuery != null)
        {
            candidate.Url = new UriBuilder(candidate.Url) { Query = clipQuery }.Uri;
            candidate.Checksum = previous;
            using var clip = await OpenRepresentationProbe(candidate, requiresAccount ? account : null, token);
            var range = clip.Content?.Headers.ContentRange;
            long? clipSize = clip.StatusCode == HttpStatusCode.PartialContent ? range?.Length : clip.Content?.Headers.ContentLength;
            if (clipSize is not > 0 || !ArchiveProbeMatches(clip, clipSize.Value) ||
                clip.Content.Headers.ContentType?.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) != true)
                return null;
            candidate.Size = clipSize;
            return RestoreIdentifiedQueuedFile(file, candidate, previous);
        }
        candidate = RestoreIdentifiedQueuedFile(file, candidate, previous);
        if (candidate == null || !requiresAccount) return candidate;
        using var probe = await OpenRepresentationProbe(candidate, account, token);
        return ArchiveProbeMatches(probe, size) ? candidate : null;
    }

    private async Task<DownloadFile> ResolveQueuedArchiveMember(DownloadFile file, SavedAccount account, bool requiresAccount,
        string identifier, string path, Dictionary<string, object> container, string checksum, CancellationToken token)
    {
        requiresAccount |= IsArchiveFlagSet(Get(container, "private"));
        if (requiresAccount && !CanUseArchiveAccount(file, account)) return null;
        string archive = Get(container, "name");
        var listing = ArchiveMemberListing(identifier, archive);
        var package = await ReadArchiveContents(listing, file.ResumeFolder, requiresAccount ? account : null,
            path.Substring(archive.Length + 1), token);
        var candidate = package.Files.SingleOrDefault();
        if (candidate == null) return null;
        candidate.RequiresAccount = requiresAccount;
        candidate.ArchiveAccountName = requiresAccount ? account.Name : null;
        if (requiresAccount) BindFileToAccount(candidate, account);
        using var response = await OpenRepresentationProbe(candidate, requiresAccount ? account : null, token);
        long? size = response.StatusCode == HttpStatusCode.PartialContent ? response.Content?.Headers.ContentRange?.Length :
            response.Content?.Headers.ContentLength;
        if (!size.HasValue || candidate.Size.HasValue && candidate.Size != size || !ArchiveProbeMatches(response, size.Value)) return null;
        candidate.Size = size;
        candidate.Name = file.Name;
        candidate.RelativeFolder = file.RelativeFolder;
        return RestoreIdentifiedQueuedFile(file, candidate, checksum);
    }

    private static string ArchiveFileDigest(Dictionary<string, object> row, int length) => length switch
    {
        32 => ReadHexDigest(row, "md5", 32),
        40 => ReadHexDigest(row, "sha1", 40),
        64 => ReadHexDigest(row, "sha256", 64),
        _ => null
    };

    private static bool CanUseArchiveAccount(DownloadFile file, SavedAccount account) =>
        account?.Provider == Archive && account.Enabled &&
        file.FileAccount?.Matches(account) != false &&
        (file.ArchiveAccountName == null || string.Equals(file.ArchiveAccountName, account.Name, StringComparison.OrdinalIgnoreCase));

    private static bool ArchiveProbeMatches(HttpResponseMessage response, long size)
    {
        var address = response.RequestMessage?.RequestUri;
        if (address?.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort || address.UserInfo.Length != 0 ||
            !IsHost(address, Archive) || response.Content == null ||
            response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml")
            return false;
        var range = response.Content.Headers.ContentRange;
        return response.StatusCode switch
        {
            HttpStatusCode.OK => response.Content.Headers.ContentLength == size,
            HttpStatusCode.PartialContent => range is { Unit: "bytes", From: 0, To: 0 } && range.Length == size,
            _ => false
        };
    }

    private async Task<DownloadFile> ResolveQueuedArchivePreview(DownloadFile file, Dictionary<string, object> properties,
        CancellationToken token)
    {
        string identifier = Get(properties, "book_id");
        string volume = Get(properties, "book_sub_prefix");
        long? leaf = Number(properties, "book_page");
        long? index = Number(properties, "book_page_internal_index");
        bool lending = IsArchiveFlagSet(Get(properties, "is_lending_required"));
        bool preview = IsArchiveFlagSet(Get(properties, "is_free_downloadable_book_preview_page"));
        if (file.RequiresAccount || lending && !preview || !IsHost(file.Url, Archive) ||
            string.IsNullOrEmpty(identifier) || !IsArchiveItemIdentifier(identifier) ||
            !string.IsNullOrEmpty(volume) && !IsArchiveFileSegment(volume) || leaf is not >= 0 || index is < 0 ||
            properties.ContainsKey("book_page_internal_index") && !index.HasValue)
            return null;

        var source = new Uri(ArchiveOrigin, "details/" + Uri.EscapeDataString(identifier));
        var metadata = await GetJson(new Uri(ArchiveOrigin, "metadata/" + Uri.EscapeDataString(identifier)), token);
        if (!ArchiveMetadataMatchesItem(metadata, identifier)) return null;
        bool restricted = IsArchiveFlagSet(Get(Map(metadata, "metadata"), "access-restricted-item"));
        if (restricted && !preview) return null;

        var options = new ArchiveOrgSettings { BookMode = ArchiveBookMode.PagesOnly };
        var scales = ArchiveQuery(file.Url)["scale"].Take(2).ToArray();
        if (scales.Length == 1 && int.TryParse(scales[0], out int scale) && scale is >= 0 and <= 10)
            options.BookImageQuality = scale;
        var package = new Package { Source = source, Name = identifier };
        var books = await ReadArchiveBook(package, metadata, identifier, volume ?? "", options, token,
            (leaf.Value, index, lending || restricted || preview));
        var matches = books.SelectMany(book => book.Files).Where(candidate => candidate.BookPage != null).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var current = matches[0];
        current.Name = file.Name;
        current.RelativeFolder = file.RelativeFolder;
        if (file.Size.HasValue && !file.HasEstimatedSize)
        {
            using var response = await OpenRepresentationProbe(current, null, token);
            var address = response.RequestMessage?.RequestUri;
            if (address?.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort || !IsHost(address, Archive) ||
                response.Content?.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true)
                return null;
            var range = response.Content.Headers.ContentRange;
            current.Size = response.StatusCode switch
            {
                HttpStatusCode.OK => response.Content.Headers.ContentLength,
                HttpStatusCode.PartialContent when range is { Unit: "bytes", From: 0, To: 0 } => range.Length,
                _ => null
            };
        }
        return RestoreIdentifiedQueuedFile(file, current, QueuedChecksum(file, properties));
    }

    private static string ReadHexDigest(Dictionary<string, object> row, string key, int length)
    {
        string digest = Get(row, key);
        return digest?.Length == length && digest.All(Uri.IsHexDigit) ? digest : null;
    }
}
