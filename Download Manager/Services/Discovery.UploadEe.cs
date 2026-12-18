using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string UploadEe = "upload.ee";
    private static readonly Regex UploadEePath = new(
        @"\A/files/(?<id>[0-9]{1,20})/(?<name>[^/]+)\.html/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex UploadEeDownloadPath = new(
        @"\A/download/(?<id>[0-9]{1,20})/[A-Za-z0-9_-]+/[^/]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex UploadEeLinks = new(@"<a\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UploadEeName = new(
        @"(?:File|Fail|Файл):\s*<b\b[^>]*>(?<name>[^<]+)</b>|<title>\s*UPLOAD\.EE\s*-\s*(?:Download\s+)?(?<name>[^<]+?)\s*-\s*(?:Download|Закачать|Lae alla)\s*</title>",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UploadEeSize = new(
        @"(?:Size|Suurus|Размер):\s*(?<size>[\d.,]+\s*(?:Bytes|[KMGT]?i?B))",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UploadEeDigest = new(
        @"\b(?:MD5|SHA-?1|SHA-?256)\s*:\s*(?:<[^>]+>\s*)*(?<hash>[a-f0-9]{64}|[a-f0-9]{40}|[a-f0-9]{32})\b",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static Uri UploadEePage(Uri source)
    {
        if (source == null || !IsWeb(source) || !source.IsDefaultPort || source.UserInfo.Length != 0 ||
            source.Host is not (UploadEe or "www.upload.ee") || !UploadEePath.IsMatch(source.AbsolutePath))
            return null;
        return new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "", Path = source.AbsolutePath.TrimEnd('/') }.Uri;
    }

    private static bool IsUploadEeDelivery(Uri uri, string id) => uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && IsHost(uri, UploadEe) && UploadEeDownloadPath.Match(uri.AbsolutePath).Groups["id"].Value == id;

    private async Task<(DownloadFile File, Uri Address)> ReadUploadEe(Uri page, CancellationToken token)
    {
        string id = UploadEePath.Match(page.AbsolutePath).Groups["id"].Value;
        Uri current = page;
        using var response = await GetFollowing(page, token, (request, uri) =>
        {
            if (uri.Scheme != "https" || UploadEePage(uri) == null ||
                UploadEePath.Match(uri.AbsolutePath).Groups["id"].Value != id)
                throw new IOException("Upload.ee redirected outside the selected file page.");
            current = uri;
            request.Headers.TryAddWithoutValidation("Cookie", "lng=eng");
        });
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new FileNotFoundException("This Upload.ee file is unavailable.");
        if (!response.IsSuccessStatusCode) return default;
        string html = await ReadText(response.Content, token);
        if (Regex.IsMatch(html, @"(?i)There is no such file\.|<title>UPLOAD\.EE\s*-\s*File does not exist|File was deleted|does not exist on disk",
            RegexOptions.None, TimeSpan.FromSeconds(1)))
            throw new FileNotFoundException("This Upload.ee file is unavailable.");

        Uri address = null;
        foreach (Match link in UploadEeLinks.Matches(html))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
            if (!Uri.TryCreate(current, href, out var target) || !IsWeb(target)) continue;
            if (target.Scheme == "http" && target.IsDefaultPort && IsHost(target, UploadEe))
                target = new UriBuilder(target) { Scheme = "https", Port = -1 }.Uri;
            if (!IsUploadEeDelivery(target, id)) continue;
            address = target;
            break;
        }
        if (address == null) return default;
        string name = WebUtility.HtmlDecode(UploadEeName.Match(html).Groups["name"].Value).Trim();
        if (string.IsNullOrEmpty(name))
            name = Uri.UnescapeDataString(UploadEePath.Match(current.AbsolutePath).Groups["name"].Value);
        string sizeLabel = UploadEeSize.Match(html).Groups["size"].Value.Replace(",", "");
        long? size = ReadPublishedSize(sizeLabel);
        string checksum = UploadEeDigest.Match(html).Groups["hash"].Value;
        return (new DownloadFile
        {
            Name = name, Url = page, Size = size, HasEstimatedSize = true, Category = FileNames.Category(name),
            Checksum = checksum.Length == 0 ? null : checksum,
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
        }, address);
    }

    private async Task<Package> DiscoverUploadEe(Uri source, string destination, CancellationToken token)
    {
        var page = UploadEePage(source);
        if (page == null) return null;
        var result = await ReadUploadEe(page, token);
        if (result.File == null) return null;
        var package = new Package { Source = page, Destination = destination, Name = result.File.Name };
        package.Files.Add(result.File);
        return package;
    }

    private async Task<HttpResponseMessage> OpenUploadEe(DownloadFile file, Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var result = await ReadUploadEe(file.Url, token);
        if (result.Address == null) throw new IOException("Upload.ee did not provide a download link.");
        if (file.Checksum?.Length == result.File.Checksum?.Length && file.Checksum != null &&
            !string.Equals(file.Checksum, result.File.Checksum, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Upload.ee reports that the saved file checksum changed.");
        string id = UploadEePath.Match(file.Url.AbsolutePath).Groups["id"].Value;
        var response = await GetFollowing(result.Address, token, (request, uri) =>
        {
            if (!IsUploadEeDelivery(uri, id)) throw new IOException("Upload.ee redirected outside the selected download.");
            request.Headers.Referrer = file.Url;
            setRange(request, uri);
        });
        if (response.IsSuccessStatusCode &&
            response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json") &&
            !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new IOException("Upload.ee returned a page instead of the requested file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedUploadEe(DownloadFile file, CancellationToken token)
    {
        var page = UploadEePage(file.Url);
        if (page == null || file.RequiresAccount) return null;
        try
        {
            var result = await ReadUploadEe(page, token);
            if (result.File == null || !MatchesQueuedMetadata(file, result.File, null)) return null;
            string saved = QueuedChecksum(file, ReadQueuedProperties(file));
            string published = result.File.Checksum;
            if (saved?.Length == published?.Length && saved != null && !string.Equals(saved, published, StringComparison.OrdinalIgnoreCase))
                return null;
            result.File.Checksum = saved ?? published;
            if (file.Size.HasValue && !file.HasEstimatedSize) result.File.Size = file.Size;
            return result.File;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or
            TimeoutException or ArgumentException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
