using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Filemail = "filemail.com";
    private static readonly Uri FilemailReceiverApi = new("https://www.filemail.com/api/transfer/get");
    private static readonly Regex FilemailTransferPath = new(@"\A/d/(?<id>[A-Za-z0-9]{1,100})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex FilemailShortPath = new(@"\A/[A-Za-z0-9]{1,100}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex FilemailTransferId = new(@"\A[A-Za-z0-9]{1,100}\z", RegexOptions.CultureInvariant);

    private static bool IsFilemailWeb(Uri uri) =>
        uri != null && IsWeb(uri) && uri.IsDefaultPort && uri.UserInfo.Length == 0;

    private static bool IsFilemailShare(Uri uri) => IsFilemailWeb(uri) &&
        uri.Host is (Filemail or "www.filemail.com" or "app.filemail.com") && FilemailTransferPath.IsMatch(uri.AbsolutePath);

    private static bool IsFilemailShortLink(Uri uri) => IsFilemailWeb(uri) &&
        uri.Host is ("fil.email" or "www.fil.email") && FilemailShortPath.IsMatch(uri.AbsolutePath);

    private static bool IsFilemailStorage(Uri uri) =>
        IsFilemailWeb(uri) && uri.Scheme == "https" && IsHost(uri, Filemail);

    private async Task<Uri> ReadFilemailShare(Uri source, CancellationToken token)
    {
        if (IsFilemailShare(source)) return NormalizeFilemailShare(source);
        if (!IsFilemailShortLink(source)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        for (int redirects = 0; redirects < 6; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using var response = await SendForHeaders(request, token);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                throw new FileNotFoundException("This Filemail transfer is unavailable.");
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location == null)
                return null;
            address = new Uri(address, response.Headers.Location);
            if (address.Scheme != "https") return null;
            if (IsFilemailShare(address)) return NormalizeFilemailShare(address);
            if (!IsFilemailShortLink(address)) return null;
        }
        return null;
    }

    private static Uri NormalizeFilemailShare(Uri source) => new UriBuilder(source)
    {
        Scheme = "https", Port = -1, Fragment = "", Path = source.AbsolutePath.TrimEnd('/')
    }.Uri;

    private sealed record FilemailItem(string Name, long? Size, string Checksum, Uri Address, bool Archive);

    private async Task<FilemailItem> ReadFilemailItem(Uri share, CancellationToken token)
    {
        string id = FilemailTransferPath.Match(share.AbsolutePath).Groups["id"].Value;
        var endpoint = new UriBuilder(FilemailReceiverApi) { Query = "filesLimit=2&skipreg=false&transferid=" + id }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = share;
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new FileNotFoundException("This Filemail transfer is unavailable.");
        if ((int)response.StatusCode == 429) throw new IOException("Filemail asked Download Manager to wait before trying again.");
        if (!response.IsSuccessStatusCode) return null;
        Dictionary<string, object> transfer;
        try { transfer = Map(Parse(await ReadText(response.Content, token)), "transfer"); }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        if (transfer == null) return null;
        if (Get(transfer, "isexpired")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true)
            throw new FileNotFoundException("This Filemail transfer has expired.");
        if (Get(transfer, "passwordprotected")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true ||
            Get(transfer, "status") is ("STATUS_CANCELLED" or "STATUS_DELETED" or "STATUS_STARTED") ||
            Get(transfer, "blockdownloads")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true ||
            Get(transfer, "infected")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true ||
            Get(transfer, "e2ee")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true)
            return null;

        if (!transfer.TryGetValue("files", out var value) || value is not IList files || files.Count == 0) return null;
        long? count = Number(transfer, "numberoffiles");
        bool hasMore = Number(transfer, "containsmorefiles") > 0 ||
            Get(transfer, "containsmorefiles")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true;
        if (files.Count == 1 && !hasMore && (count == null || count == 1))
        {
            if (files[0] is not Dictionary<string, object> file ||
                !Uri.TryCreate(Get(file, "downloadurl"), UriKind.Absolute, out var address) || !IsFilemailStorage(address))
                return null;
            string name = Get(file, "filename")?.Replace('\\', '/').Split('/').Last();
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || Number(file, "filesize") is not long size)
                return null;
            string checksum = Get(file, "md5");
            return new FilemailItem(name, size, checksum?.Length == 32 && checksum.All(Uri.IsHexDigit) ? checksum : null,
                address, Archive: false);
        }
        if (!Uri.TryCreate(Get(transfer, "compressedfileurl"), UriKind.Absolute, out var zip) || !IsFilemailStorage(zip))
            return null;
        string title = Get(transfer, "message")?.Trim();
        string nameStem = string.IsNullOrWhiteSpace(title) ? id : id + "_" + title;
        return new FilemailItem(FileNames.Safe(nameStem) + ".zip", Number(transfer, "size"), null, zip, Archive: true);
    }

    private static DownloadFile CreateFilemailFile(Uri share, FilemailItem item) => new()
    {
        Name = item.Name, Url = share, Size = item.Size, Category = FileNames.Category(item.Name), Checksum = item.Checksum,
        FilemailArchive = item.Archive, HasEstimatedSize = item.Archive,
        HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
    };

    private async Task<Package> DiscoverFilemail(Uri source, string destination, CancellationToken token)
    {
        var share = await ReadFilemailShare(source, token);
        if (share == null || await ReadFilemailItem(share, token) is not { } item) return null;
        var package = new Package { Source = share, Destination = destination, Name = item.Name };
        package.Files.Add(CreateFilemailFile(share, item));
        return package;
    }

    private async Task<HttpResponseMessage> OpenFilemail(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        if (!IsFilemailShare(file.Url)) throw new InvalidDataException("The saved Filemail link is invalid.");
        var item = await ReadFilemailItem(file.Url, token);
        if (item == null || item.Archive != file.FilemailArchive ||
            !item.Archive && (file.Size.HasValue && item.Size != file.Size ||
                file.Checksum?.Length == 32 && item.Checksum != null &&
                !string.Equals(file.Checksum, item.Checksum, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Filemail no longer lists the selected download for this transfer.");
        var response = await GetFollowing(item.Address, token, (request, uri) =>
        {
            if (!IsFilemailStorage(uri)) throw new IOException("Filemail redirected outside its download service.");
            setRange(request, uri);
        });
        if (response.IsSuccessStatusCode &&
            response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json") &&
            !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new IOException("Filemail returned a page instead of the requested file.");
        }
        return RequireSavedDeliverySize(response, file, "Filemail");
    }

    private static Uri[] SavedFilemailReferences(DownloadFile file, Uri source, Dictionary<string, object> descriptor,
        Dictionary<string, object> properties)
    {
        var addresses = new[] { "URL", "url", "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER" }
            .SelectMany(key => new[] { Get(descriptor, key), Get(properties, key) })
            .Select(DirectHttpAddress).Prepend(file.Url).Prepend(source)
            .Where(address => IsFilemailShare(address) || IsFilemailShortLink(address));
        var linkIds = new[] { Get(properties, "LINKDUPEID"), Get(descriptor, "LINKDUPEID") }
            .Where(id => id != null && FilemailTransferId.IsMatch(id))
            .Select(id => new Uri(FilemailReceiverApi, "/d/" + id));
        return addresses.Concat(linkIds).Distinct().ToArray();
    }

    private static bool ConflictingSavedFilemailShares(IEnumerable<Uri> references) => references.Where(IsFilemailShare)
        .Select(address => FilemailTransferPath.Match(address.AbsolutePath).Groups["id"].Value)
        .Distinct(StringComparer.Ordinal).Skip(1).Any();

    internal static Uri ReadSavedFilemailJobAddress(DownloadFile file, Uri source)
    {
        if (file.EngineHost is not (Filemail or "filemailcom" or "fil.email") || file.RequiresAccount ||
            file.FileAccount != null || file.Offline || file.DisabledByCrawler) return null;
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var references = SavedFilemailReferences(file, source, descriptor, Map(descriptor, "properties"));
        if (ConflictingSavedFilemailShares(references)) return null;
        var share = references.FirstOrDefault(IsFilemailShare);
        return share == null ? null : NormalizeFilemailShare(share);
    }

    private async Task<DownloadFile> ResolveQueuedFilemail(DownloadFile file, Uri source, CancellationToken token)
    {
        if (file.RequiresAccount) return null;
        try
        {
            var descriptor = ReadProviderJsonObject(file.EngineLink);
            var properties = Map(descriptor, "properties");
            var retained = SavedFilemailReferences(file, source, descriptor, properties);
            if (ConflictingSavedFilemailShares(retained)) return null;
            Uri share = null;
            foreach (var original in retained)
            {
                Uri resolved;
                try { resolved = await ReadFilemailShare(original, token); }
                catch (Exception error) when (!token.IsCancellationRequested && IsFilemailShortLink(original) &&
                    retained.Any(IsFilemailShare) && error is IOException or HttpRequestException or TimeoutException) { continue; }
                if (resolved == null) continue;
                if (share != null && share.AbsolutePath != resolved.AbsolutePath) return null;
                share ??= resolved;
            }
            if (share == null || await ReadFilemailItem(share, token) is not { } item) return null;
            if (item.Archive && !string.Equals(FileNames.Safe(item.Name), file.Name, StringComparison.OrdinalIgnoreCase) ||
                !item.Archive && file.Size.HasValue && !file.HasEstimatedSize && file.Size != item.Size)
                return null;
            var saved = QueuedChecksum(file, properties);
            if (!item.Archive && (file.Size == null || file.HasEstimatedSize) && saved == null &&
                !string.Equals(FileNames.Safe(item.Name), file.Name, StringComparison.OrdinalIgnoreCase)) return null;
            if (saved?.Length == 32 && item.Checksum != null && !string.Equals(saved, item.Checksum, StringComparison.OrdinalIgnoreCase))
                return null;
            var replacement = CreateFilemailFile(share, item);
            replacement.Name = file.Name;
            replacement.Category = file.Category;
            replacement.RelativeFolder = file.RelativeFolder;
            replacement.Checksum = saved ?? item.Checksum;
            return replacement;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or ArgumentException or TimeoutException)
        {
            return null;
        }
    }
}
