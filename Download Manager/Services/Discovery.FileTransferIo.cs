using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string FileTransferIo = "filetransfer.io";
    private static readonly Regex FileTransferIoPath = new(
        @"\A/data-package/(?<id>[A-Za-z0-9]{1,100})(?:/download)?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex FileTransferIoLegacyId = new(
        @"\Afiletransfer\.io://(?<id>[A-Za-z0-9]{1,100})\z", RegexOptions.CultureInvariant);
    private static readonly Regex FileTransferIoTitle = new(
        @"<title>\s*(?<name>[^<]+?)\s+(?:-|\u2013|\u2014)\s+FileTransfer\.io\s*</title>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex FileTransferIoBytes = new(
        """\bdata-bytes\s*=\s*["'](?<size>[0-9]{1,18})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static Uri FileTransferIoPackage(Uri source)
    {
        if (source == null || !IsWeb(source) || !source.IsDefaultPort || source.UserInfo.Length != 0 ||
            source.Host is not (FileTransferIo or "www.filetransfer.io"))
            return null;
        var match = FileTransferIoPath.Match(source.AbsolutePath);
        return match.Success ? new Uri("https://filetransfer.io/data-package/" + match.Groups["id"].Value + source.Query) : null;
    }

    private static bool IsFileTransferIoDownload(Uri source) => source != null && source.Scheme == Uri.UriSchemeHttps &&
        source.AbsolutePath.EndsWith("/download", StringComparison.Ordinal) && FileTransferIoPackage(source) != null;

    private async Task<Package> DiscoverFileTransferIo(Uri source, string destination, CancellationToken token)
    {
        var page = FileTransferIoPackage(source);
        if (page == null) return null;
        using var response = await GetFollowing(page, token, (_, uri) =>
        {
            if (FileTransferIoPackage(uri)?.AbsolutePath != page.AbsolutePath || uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("FileTransfer.io redirected outside the selected package.");
        });
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new FileNotFoundException("This FileTransfer.io package is unavailable.");
        if (!response.IsSuccessStatusCode) return null;
        if (response.Content.Headers.ContentType?.MediaType != "text/html") return null;

        string html = await ReadText(response.Content, token);
        if (html.IndexOf("data package cannot be downloaded anymore", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new FileNotFoundException("This FileTransfer.io package is unavailable.");
        string name = WebUtility.HtmlDecode(FileTransferIoTitle.Match(html).Groups["name"].Value).Trim();
        if (name.Equals("Data package deleted", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("This FileTransfer.io package is unavailable.");
        if (string.IsNullOrWhiteSpace(name) ||
            Regex.IsMatch(html, @"<input\b[^>]*\btype\s*=\s*[""']password[""']", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            return null;
        if (FileNames.Extension(name).Length == 0)
            name = name.TrimEnd('.') + ".zip";
        var package = new Package { Source = page, Destination = destination };
        long? size = long.TryParse(FileTransferIoBytes.Match(html).Groups["size"].Value, out long bytes) && bytes > 0 ? bytes : null;
        AddDirect(package, new UriBuilder(page) { Path = page.AbsolutePath + "/download" }.Uri, name, size);
        package.Files[0].HasEstimatedSize = size.HasValue;
        package.Files[0].HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false);
        return package;
    }

    private static Uri SavedFileTransferIoPackage(DownloadFile file, Uri source)
    {
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        var references = new[] { "URL", "url", "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER" }
            .SelectMany(key => new[] { Get(descriptor, key), Get(properties, key) })
            .Select(DirectHttpAddress).Prepend(file.Url).Prepend(source).Select(FileTransferIoPackage);
        var identities = new[] { Get(properties, "LINKDUPEID"), Get(descriptor, "LINKDUPEID"), Get(descriptor, "linkID") }
            .Select(value => FileTransferIoLegacyId.Match(value ?? "")).Where(match => match.Success)
            .Select(match => new Uri("https://filetransfer.io/data-package/" + match.Groups["id"].Value));
        var packages = references.Concat(identities).Where(page => page != null)
            .GroupBy(page => page.AbsolutePath, StringComparer.Ordinal).Take(2).ToArray();
        return packages.Length == 1 ? packages[0].First() : null;
    }

    internal static Uri ReadSavedFileTransferIoJobAddress(DownloadFile file, Uri source)
    {
        if (file.EngineHost is not (FileTransferIo or "filetransferio") || file.RequiresAccount ||
            file.FileAccount != null || file.Offline || file.DisabledByCrawler) return null;
        var page = SavedFileTransferIoPackage(file, source);
        return page == null ? null : new UriBuilder(page) { Path = page.AbsolutePath + "/download" }.Uri;
    }

    private async Task<DownloadFile> ResolveQueuedFileTransferIo(DownloadFile file, string destination, Uri source, CancellationToken token)
    {
        try
        {
            if (file.RequiresAccount || string.IsNullOrWhiteSpace(file.Name)) return null;
            var page = SavedFileTransferIoPackage(file, source);
            if (page == null) return null;
            var package = await DiscoverFileTransferIo(page, destination, token);
            var candidate = package?.Files.SingleOrDefault();
            if (candidate == null) return null;
            string checksum = ReadQueuedChecksum(file);
            bool exactSize = file.Size is > 0 && !file.HasEstimatedSize;
            if (!exactSize && checksum == null && !string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase))
                return null;
            candidate.Name = file.Name;
            candidate.Category = file.Category;
            candidate.Size = file.Size ?? candidate.Size;
            candidate.RelativeFolder = file.RelativeFolder;
            candidate.Checksum = checksum;
            candidate.HasEstimatedSize = !exactSize && candidate.Size.HasValue;
            using var probe = await OpenFileTransferIo(candidate.Url, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token);
            if (!probe.IsSuccessStatusCode) return null;
            bool identity = probe.Content.Headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase));
            long? size = probe.StatusCode switch
            {
                HttpStatusCode.PartialContent when identity &&
                    probe.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
                HttpStatusCode.OK when identity && probe.Content.Headers.ContentRange == null => probe.Content.Headers.ContentLength,
                _ => null
            };
            if (exactSize && size != file.Size) return null;
            if (size is > 0)
            {
                candidate.Size = size;
                candidate.HasEstimatedSize = false;
            }
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> OpenFileTransferIo(Uri address, Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, uri) =>
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                !IsHost(uri, FileTransferIo) && !IsHost(uri, "limewire.com"))
                throw new InvalidDataException("FileTransfer.io redirected outside its download service.");
            setRange(request, uri);
        });
        if ((int)response.StatusCode == 429)
        {
            using (response) throw new InvalidDataException("FileTransfer.io reports that the download limit has been reached.");
        }
        if (response.IsSuccessStatusCode &&
            response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json") &&
            !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new InvalidDataException("FileTransfer.io returned a page instead of the package.");
        }
        return response;
    }
}
