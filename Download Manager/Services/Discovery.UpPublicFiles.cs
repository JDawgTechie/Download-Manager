using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Up2Share = "up2sha.re";
    private const string UpClouds = "upclouds.to";
    private const string UpFiles = "upfiles.com";
    private const string UploadsRu = "uploads.ru";
    private static readonly Uri UpCloudsOrigin = new("https://upclouds.to/");
    private static readonly Uri UpFilesOrigin = new("https://upfiles.com/");
    private static readonly string[] UpFilesHosts =
        { UpFiles, "upfiles.app", "upfiles.io", "upfiles.download", "upfilesurls.com", "nexnoo.com", "upfion.com", "upfilesgo.com" };
    private static readonly Regex Up2ShareId = new(@"\A[a-zA-Z0-9]{1,128}\z");
    private static readonly Regex Up2Continue = Route(@"/files/[a-zA-Z0-9]+/download");
    private static readonly Regex Up2Delivery = Route(@"/files/[a-zA-Z0-9]+/download/send");
    private static readonly Regex Up2Size = new("""
        \bSize\s*</td>\s*<td\b[^>]*>\s*(?:<span\b[^>]*>\s*)?(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Up2Extension = new("""
        \bExtension\s*</td>\s*<td\b[^>]*>\s*(?<value>[a-z0-9]{1,12})\s*</td>
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UpCloudsPath = Route(@"/s/(?<value>[a-z0-9-]+-[a-f0-9]{6,})");
    private static readonly Regex UpFilesPath = Route(@"/(?<value>[a-zA-Z0-9]{2,128})");
    private static readonly Regex UpFilesFolderPath = Route(@"/f/[a-zA-Z0-9]{1,128}");
    private static readonly Regex UpFilesTitle = new("""
        \bclass\s*=\s*["'][^"']*\bfile-title\b[^"']*["'][^>]*>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UpFilesSize = new("""
        <h[1-6]\b[^>]*>\s*Download[^<]*\((?<value>[0-9.]+\s+[a-z]{1,5})\)\s*</h[1-6]>
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsUp2Share(Uri source) => IsPostVideoAddress(source, Up2Share) && source.AbsolutePath == "/file" &&
        Up2ShareId.IsMatch(HttpUtility.ParseQueryString(source.Query)["f"] ?? "");

    private static bool IsUpClouds(Uri source) => IsPostVideoAddress(source, UpClouds) && UpCloudsPath.IsMatch(source.AbsolutePath);

    private static string UpFilesSite(Uri source) => UpFilesHosts.FirstOrDefault(host => IsPostVideoAddress(source, host));

    private static bool IsUpFilesFile(Uri source) => UpFilesSite(source) != null && UpFilesPath.IsMatch(source.AbsolutePath) &&
        source.AbsolutePath.Any(char.IsUpper);

    private static readonly Regex UploadsRuFile = Route(@"/[a-zA-Z0-9]+\.[a-zA-Z]{3,4}");
    private static readonly Regex UploadsRuViewing = new(@"\bid\s*=\s*[""']viewing[""']",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex UploadsRuStorageHost = new(@"\As[0-9]+\.uploads\.ru\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex UploadsRuAsset = new("""["'](?<value>(?:https?://[^"'<>]+|/i/[^"'<>]+))["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsUploadsRu(Uri source) => IsPostVideoAddress(source, UploadsRu) &&
        (source.Host is UploadsRu or "www.uploads.ru") &&
        (UploadsRuFile.IsMatch(source.AbsolutePath) || source.AbsolutePath == "/" &&
            UploadsRuFile.IsMatch("/" + HttpUtility.ParseQueryString(source.Query)["v"]));

    private static bool IsUploadsRuDelivery(Uri address) => IsPostVideoAddress(address, UploadsRu) &&
        (UploadsRuStorageHost.IsMatch(address.Host) ||
            (address.Host is UploadsRu or "www.uploads.ru") && address.AbsolutePath.StartsWith("/i/", StringComparison.Ordinal));

    private static bool IsUpPublicFile(Uri source) =>
        IsUp2Share(source) || IsUpClouds(source) || IsUpFilesFile(source) || IsUploadsRu(source) ||
        IsUploadg(source) || IsUplodash(source) || IsUupload(source) || IsUpskirt(source);

    private async Task<Uri> ReadUploadsRuDelivery(Uri source, CancellationToken token)
    {
        using var response = await GetFollowing(source, token, (_, address) =>
        {
            if (!IsUploadsRu(address)) throw new InvalidDataException("The share redirected outside Uploads.ru.");
        });
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return null;
        var page = response.RequestMessage.RequestUri;
        string html = await ReadText(response.Content, token);
        if (!UploadsRuViewing.IsMatch(html)) return null;
        foreach (Match match in UploadsRuAsset.Matches(html))
        {
            string value = WebUtility.HtmlDecode(match.Groups["value"].Value);
            if (Uri.TryCreate(page, value, out var asset) && IsUploadsRuDelivery(asset)) return asset;
        }
        return null;
    }

    private Task<HttpResponseMessage> GetUploadsRuFile(Uri asset, HttpMethod method,
        Action<HttpRequestMessage, Uri> range, CancellationToken token) =>
        GetFollowing(asset, token, (request, address) =>
        {
            if (!IsUploadsRuDelivery(address)) throw new InvalidDataException("The file redirected outside Uploads.ru.");
            range?.Invoke(request, address);
        }, method);

    private static Uri CanonicalUpFiles(Uri source)
    {
        string domain = UpFilesSite(source);
        return domain is "upfiles.io" or "upfiles.app" or "upfilesurls.com"
            ? new Uri(UpFilesOrigin, source.PathAndQuery) : JPublicAddress(source);
    }

    private async Task<Dictionary<string, object>> ReadUpClouds(Uri source, bool download, CancellationToken token)
    {
        string key = FilePageValue(UpCloudsPath, source.AbsolutePath);
        var address = new Uri(UpCloudsOrigin, "backend/public/api/v1/s/" + key + (download ? "/download" : ""));
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = new Uri(UpCloudsOrigin, "s/" + key);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
        return Map(data, "error") == null ? Map(data, "data") : null;
    }

    private static Uri Up2Target(Uri page, string html) => SPageLinks(page, html).FirstOrDefault(link =>
        IsTakefileOrigin(page, link) && Up2Delivery.IsMatch(link.AbsolutePath));

    private async Task<(Uri Page, Uri Asset, string Title, long? Size)> ReadUp2Share(Uri source, bool open, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Up2Share, token);
        if (html == null || !IsUp2Share(page) || ShareChallenge.IsMatch(html)) return default;
        string title = SMediaTag.Matches(html).Cast<Match>()
            .Select(tag => tag.Groups["value"].Value)
            .Where(attrs => ReadHtmlAttribute(attrs, "name").Equals("twitter:title", StringComparison.OrdinalIgnoreCase))
            .Select(attrs => WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "content"))).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            ?? EGalleryTitle(page, html);
        string extension = FilePageValue(Up2Extension, html);
        if (extension.Length > 0 && FileNames.Extension(title).Length == 0) title += "." + extension;
        var media = Up2Target(page, html);
        if (media == null && open)
        {
            var next = SPageLinks(page, html).FirstOrDefault(link => IsTakefileOrigin(page, link) &&
                Up2Continue.IsMatch(link.AbsolutePath) && Up2ShareId.IsMatch(HttpUtility.ParseQueryString(link.Query)["token"] ?? ""));
            if (next != null)
            {
                var (step, markup) = await ReadPublicVideoPost(next, Up2Share, token);
                if (markup != null && !ShareChallenge.IsMatch(markup)) media = Up2Target(step, markup);
            }
        }
        return (page, media, title, ReadPublishedSize(FilePageValue(Up2Size, html)));
    }

    private static Uri UpFilesDownload(Uri page, string html)
    {
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = anchor.Groups["attributes"].Value;
            string raw = ReadHtmlAttribute(attrs, "href");
            var address = ReadMediaLink(page, raw);
            if (!IsPublishedFileDelivery(address) || address == page) continue;
            if (ReadHtmlAttribute(attrs, "download").Length > 0 ||
                ReadHtmlAttribute(attrs, "class").Split(' ').Any(name => name is "download-file" or "download-link"))
                return address;
        }
        return null;
    }

    private async Task<(Uri Page, Uri Asset, string Title, long? Size)> ReadUpFiles(Uri source, CancellationToken token)
    {
        var canonical = CanonicalUpFiles(source);
        using var response = await GetFollowing(canonical, token, (_, target) =>
        {
            if (!IsPublishedFileDelivery(target) || UpFilesSite(target) == null)
                throw new InvalidDataException("The file page redirected outside Upfiles.");
        });
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return default;
        string html = await ReadText(response.Content, token);
        var page = response.RequestMessage.RequestUri;
        if ((!IsUpFilesFile(page) && !UpFilesFolderPath.IsMatch(page.AbsolutePath))) return default;
        string name = FilePageValue(UpFilesTitle, html);
        return (page, UpFilesDownload(page, html), name.Length == 0 ? EGalleryTitle(page, html) : name,
            ReadPublishedSize(FilePageValue(UpFilesSize, html)));
    }

    private async Task<Package> DiscoverUpPublicFile(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (IsUploadg(source)) return await DiscoverUploadg(source, destination, expand, token);
        if (IsUpskirt(source)) return await DiscoverUpskirt(source, destination, token);
        if (IsUplodash(source) || IsUupload(source)) return await DiscoverAdditionalUShare(source, destination, token);
        if (IsUploadsRu(source))
        {
            var delivery = await ReadUploadsRuDelivery(source, token);
            if (delivery == null) return null;
            using var response = await GetUploadsRuFile(delivery, HttpMethod.Head, null, token);
            var headers = response.Content.Headers;
            string media = headers.ContentType?.MediaType;
            if (!response.IsSuccessStatusCode || media is null or "text/html" or "application/xhtml+xml" ||
                !HasAnonymousAttachment(response) && !media.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                !media.StartsWith("video/", StringComparison.OrdinalIgnoreCase) &&
                !media.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) return null;
            string name = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"') ??
                HttpUtility.ParseQueryString(source.Query)["v"] ?? Uri.UnescapeDataString(source.Segments.Last());
            var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
            AddEGalleryFile(package, source, name, headers.ContentLength);
            package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
            return package;
        }

        if (IsUpClouds(source))
        {
            var metadata = await ReadUpClouds(source, false, token);
            string title = Get(metadata, "original_name");
            if (string.IsNullOrWhiteSpace(title)) return null;
            var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title) };
            AddEGalleryFile(package, JPublicAddress(source), title, Number(metadata, "size_bytes"));
            return package;
        }

        if (IsUp2Share(source))
        {
            var (page, _, name, size) = await ReadUp2Share(source, false, token);
            if (page == null) return null;
            var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
            AddEGalleryFile(package, page, name, size);
            package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
            return package;
        }

        if (UpFilesSite(source) == null) return null;
        if (IsUpFilesFile(source))
        {
            var (page, asset, name, size) = await ReadUpFiles(source, token);
            if (page == null || asset == null && RequestBrowserLink == null && size == null) return null;
            var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
            AddEGalleryFile(package, page, name, size);
            return package;
        }

        if (!expand || !UpFilesFolderPath.IsMatch(source.AbsolutePath)) return null;
        var folder = CanonicalUpFiles(source);
        var (publication, html) = await ReadPublicVideoPost(folder, UpFilesSite(folder), token);
        if (html == null) return null;
        var result = new Package { Source = source, Destination = destination, Name = EGalleryTitle(publication, html) };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in SPageLinks(publication, html).Where(IsUpFilesFile))
        {
            string id = FilePageValue(UpFilesPath, link.AbsolutePath);
            if (!seen.Add(id)) continue;
            var file = await DiscoverUpPublicFile(link, destination, expand: false, token);
            if (file != null) result.Files.AddRange(file.Files);
        }
        return result.Files.Count > 0 ? result : null;
    }

    private async Task<HttpResponseMessage> OpenUpPublicFile(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (IsUploadg(file.Url)) return await OpenUploadg(file, range, token);
        if (IsUpskirt(file.Url)) return await OpenUpskirt(file, range, token);
        if (IsUplodash(file.Url) || IsUupload(file.Url)) return await OpenAdditionalUShare(file, range, token);
        if (IsUploadsRu(file.Url))
        {
            var asset = await ReadUploadsRuDelivery(file.Url, token);
            if (asset == null) throw new IOException("Uploads.ru did not publish a download address.");
            var response = await GetUploadsRuFile(asset, HttpMethod.Get, range, token);
            if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
            {
                using (response) throw new IOException("Uploads.ru returned a page instead of the file.");
            }
            return response;
        }

        Uri page = file.Url;
        Uri delivery;
        if (IsUpClouds(file.Url))
        {
            var data = await ReadUpClouds(file.Url, true, token);
            delivery = ReadMediaLink(page, Get(data, "download_url"));
        }
        else if (IsUp2Share(file.Url))
            (page, delivery, _, _) = await ReadUp2Share(file.Url, true, token);
        else
        {
            (page, delivery, _, _) = await ReadUpFiles(file.Url, token);
            if (delivery == null && page != null && RequestBrowserLink != null)
            {
                var (selected, _) = await RequestBrowserLink(page, token);
                if (selected != page && !IsUpFilesFile(selected) && UpFilesSite(selected) != null) delivery = selected;
            }
        }
        if (!IsPublishedFileDelivery(delivery)) throw new IOException("The file service did not provide a download address.");
        return await OpenKFileDelivery(file, delivery, range, token, page ?? file.Url);
    }

    private async Task<DownloadFile> ResolveQueuedUpPublicFile(DownloadFile file, string destination, CancellationToken token, Uri source)
    {
        if (file.RequiresAccount || file.HasSegmentedMedia) return null;
        var page = IsUpPublicFile(file.Url) ? file.Url : file.EngineHost switch
        {
            "up2share" or Up2Share when IsUp2Share(source) => source,
            "upcloudsto" or UpClouds when IsUpClouds(source) => source,
            "upfilesio" or "upfilesiofolder" or UpFiles when IsUpFilesFile(source) => source,
            "uploadgcom" or "uploadgcomfolder" or Uploadg when IsUploadg(source) => source,
            "uploadsru" or UploadsRu when IsUploadsRu(source) => source,
            "uplodashcom" or Uplodash when IsUplodash(source) => source,
            "upskirttv" or Upskirt when IsUpskirt(source) => source,
            "uuploadir" or Uupload when IsUupload(source) => source,
            _ => null
        };
        if (page == null || page != file.Url && (file.Size is not > 0 || file.HasEstimatedSize)) return null;
        try
        {
            var package = await DiscoverUpPublicFile(page, destination, expand: IsUploadg(page), token);
            var matches = package?.Files.Where(candidate => string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) &&
                MatchesQueuedMetadata(file, candidate, null)).Take(2).ToArray();
            if (matches?.Length != 1) return null;
            var candidate = matches[0];
            candidate.RelativeFolder = file.RelativeFolder ?? candidate.RelativeFolder;
            return RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file));
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }
}
