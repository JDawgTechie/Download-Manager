using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string ADrive = "adrive.com";
    private static readonly Regex ADriveSharePath = new(
        @"\A/public/(?<id>[A-Za-z0-9]{1,100})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex ADriveTags = new(
        @"<(?<tag>a|iframe)\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ADriveRows = new(
        @"<tr\b[^>]*>(?<row>.*?)</tr\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex ADriveSize = new(
        """<td\b[^>]*\bclass\s*=\s*["']size["'][^>]*>\s*(?<size>[\d.,]+\s*[A-Za-z]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ADriveAnchorLabel = new(
        @"<a\b[^>]*>(?<label>.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static bool IsADriveWeb(Uri uri) => uri != null && IsWeb(uri) && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && IsHost(uri, ADrive);

    private static Uri ADriveHttps(Uri uri) => new UriBuilder(uri) { Scheme = "https", Port = -1, Fragment = "" }.Uri;

    private static (Uri Page, string Id, string Folder) ADrivePage(Uri source)
    {
        if (!IsADriveWeb(source)) return default;
        var match = ADriveSharePath.Match(source.AbsolutePath);
        if (!match.Success) return default;
        string id = match.Groups["id"].Value;
        string folder = HttpUtility.ParseQueryString(source.Query)["path"]?.Trim('/') ?? "";
        if (folder.Length > 4096 || folder.Any(char.IsControl) ||
            folder.Length != 0 && folder.Split('/').Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".." || part.Contains('\\')))
            return default;
        var page = new UriBuilder("https://www.adrive.com/public/" + id)
        {
            Query = folder.Length == 0 ? "" : "path=" + Uri.EscapeDataString(folder)
        }.Uri;
        return (page, id, folder);
    }

    private static bool IsADriveDelivery(Uri target) => IsADriveWeb(target) && target.Scheme == "https" &&
        (target.Host.StartsWith("download", StringComparison.Ordinal) ||
         target.AbsolutePath.StartsWith("/public/view/", StringComparison.Ordinal));

    private sealed record ADriveListingFile(string Name, long? Size, bool Estimated, Uri Address);
    private sealed record ADriveListing(List<ADriveListingFile> Files, List<Uri> Folders);

    private async Task<ADriveListing> ReadADriveListing(Uri share, CancellationToken token)
    {
        var (_, id, folder) = ADrivePage(share);
        var root = new Uri("https://www.adrive.com/public/" + id);
        Uri current = folder.Length == 0 ? share : root;
        bool selected = folder.Length == 0;
        var visited = new HashSet<Uri>();
        for (int step = 0; step < 6 && visited.Add(current); step++)
        {
            if (selected && current.AbsolutePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            {
                Uri resolved = current;
                using var metadata = await GetFollowing(current, token, (_, uri) =>
                {
                    if (!IsADriveWeb(uri) || uri.Scheme != "https" ||
                        !uri.AbsolutePath.StartsWith("/public/", StringComparison.Ordinal) && !IsADriveDelivery(uri))
                        throw new IOException("ADrive redirected outside its public file service.");
                    resolved = uri;
                }, HttpMethod.Head);
                if (metadata.IsSuccessStatusCode && IsADriveDelivery(resolved) && TryADriveAttachment(metadata, resolved) is { } ready)
                    return new ADriveListing(new List<ADriveListingFile> { ready }, new List<Uri>());
            }
            Uri actual = current;
            using var response = await GetFollowing(current, token, (_, uri) =>
            {
                if (!IsADriveWeb(uri) || uri.Scheme != "https" ||
                    !uri.AbsolutePath.StartsWith("/public/", StringComparison.Ordinal) && !IsADriveDelivery(uri))
                    throw new IOException("ADrive redirected outside its public file service.");
                actual = uri;
            });
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                throw new FileNotFoundException("This ADrive share is unavailable.");
            if (!response.IsSuccessStatusCode) return null;
            if (selected && IsADriveDelivery(actual) && TryADriveAttachment(response, actual) is { } attachment)
                return new ADriveListing(new List<ADriveListingFile> { attachment }, new List<Uri>());
            if (response.Content.Headers.ContentType?.MediaType != "text/html") return null;
            string html = await ReadText(response.Content, token);
            if (html.IndexOf("no longer available publicly", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new FileNotFoundException("This ADrive share is unavailable.");

            Uri frame = null;
            foreach (Match tag in ADriveTags.Matches(html))
            {
                if (!tag.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase)) continue;
                string src = WebUtility.HtmlDecode(ReadHtmlAttribute(tag.Groups["attributes"].Value, "src"));
                if (src.Length > 0 && Uri.TryCreate(actual, src, out var target) && IsADriveWeb(target) &&
                    target.AbsolutePath.StartsWith("/public/", StringComparison.Ordinal) &&
                    target.AbsolutePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                {
                    frame = ADriveHttps(target);
                    break;
                }
            }
            if (!selected)
            {
                string host = frame?.Host ?? actual.Host;
                current = new UriBuilder(share) { Host = host }.Uri;
                selected = true;
                continue;
            }

            var listing = ParseADriveListing(html, actual, id, folder);
            if (listing.Files.Count > 0 || listing.Folders.Count > 0) return listing;
            if (frame != null)
            {
                current = frame;
                continue;
            }

            foreach (Match tag in ADriveTags.Matches(html))
            {
                string attributes = tag.Groups["attributes"].Value;
                if (ReadHtmlAttribute(attributes, "id") != "startdownload") continue;
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
                if (href.Length == 0 || !Uri.TryCreate(actual, href, out var target) || !IsADriveWeb(target)) continue;
                var address = ADriveHttps(target);
                if (!IsADriveDelivery(address)) continue;
                using var head = await GetFollowing(address, token, (_, uri) =>
                {
                    if (!IsADriveDelivery(uri)) throw new IOException("ADrive redirected outside its download service.");
                }, HttpMethod.Head);
                if (head.IsSuccessStatusCode && TryADriveAttachment(head, address) is { } file)
                    return new ADriveListing(new List<ADriveListingFile> { file }, new List<Uri>());
            }
            return null;
        }
        return null;
    }

    private static ADriveListingFile TryADriveAttachment(HttpResponseMessage response, Uri address)
    {
        var headers = response.Content.Headers;
        var disposition = headers.ContentDisposition;
        string name = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"');
        if (string.IsNullOrWhiteSpace(name) ||
            headers.ContentType?.MediaType is ("text/html" or "application/xhtml+xml" or "application/json") &&
            !string.Equals(disposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
            return null;
        return new ADriveListingFile(name, headers.ContentLength, false, address);
    }

    private static ADriveListing ParseADriveListing(string html, Uri current, string id, string folder)
    {
        var listing = new ADriveListing(new List<ADriveListingFile>(), new List<Uri>());
        foreach (Match row in ADriveRows.Matches(html))
        {
            string markup = row.Groups["row"].Value;
            foreach (Match tag in ADriveTags.Matches(markup))
            {
                if (!tag.Groups["tag"].Value.Equals("a", StringComparison.OrdinalIgnoreCase)) continue;
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(tag.Groups["attributes"].Value, "href"));
                if (href.Length == 0 || !Uri.TryCreate(current, href, out var address) || !IsADriveWeb(address)) continue;
                var child = ADrivePage(address);
                if (child.Id == id && child.Folder.Length > folder.Length &&
                    (folder.Length == 0 || child.Folder.StartsWith(folder + "/", StringComparison.Ordinal)))
                {
                    listing.Folders.Add(child.Page);
                    break;
                }
                address = ADriveHttps(address);
                if (!IsADriveDelivery(address) || !address.Host.StartsWith("download", StringComparison.Ordinal)) continue;
                var labelMatch = ADriveAnchorLabel.Match(markup, tag.Index);
                string name = labelMatch.Index == tag.Index
                    ? WebUtility.HtmlDecode(Regex.Replace(labelMatch.Groups["label"].Value, "<[^>]+>", "")).Trim()
                    : "";
                string label = ADriveSize.Match(markup).Groups["size"].Value.Replace(",", "");
                if (name.Length > 0)
                    listing.Files.Add(new ADriveListingFile(name, ReadPublishedSize(label), true, address));
                break;
            }
        }
        return listing;
    }

    private static DownloadFile CreateADriveFile(Uri folder, ADriveListingFile item, string relative = null) => new()
    {
        Name = item.Name, Url = new UriBuilder(folder) { Fragment = "file=" + Uri.EscapeDataString(item.Name) }.Uri,
        Size = item.Size, HasEstimatedSize = item.Estimated, Category = FileNames.Category(item.Name), RelativeFolder = relative,
        ADriveFile = item.Name,
        HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0,
            MaximumActiveFiles: 10, ProbeRanges: false)
    };

    private async Task<Package> DiscoverADrive(Uri source, string destination, CancellationToken token, bool allowBrowser = true)
    {
        var (root, id, rootPath) = ADrivePage(source);
        if (root == null) return null;
        var package = new Package { Source = root, Destination = destination, Name = rootPath.Length == 0 ? id : rootPath.Split('/').Last() };
        var pending = new Queue<Uri>();
        pending.Enqueue(root);
        var seen = new HashSet<Uri> { root };
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var folder = pending.Dequeue();
            var listing = await ReadADriveListing(folder, token);
            if (listing == null)
            {
                if (folder != root || !allowBrowser || RequestBrowserLink == null) return null;
                var (address, _) = await RequestBrowserLink(root, token);
                token.ThrowIfCancellationRequested();
                if (IsADriveWeb(address)) address = ADriveHttps(address);
                if (!IsADriveDelivery(address)) throw new IOException("The browser did not provide an ADrive download link.");
                return await DiscoverHttpAttachment(root, address, destination, token, IsADriveDelivery,
                    getOnUnsupportedHead: true) ?? throw new IOException("ADrive did not return a downloadable file for that link.");
            }
            string path = ADrivePage(folder).Folder;
            string relative = path.Length == 0 ? null : Path.Combine(path.Split('/').Select(FileNames.Safe).ToArray());
            foreach (var item in listing.Files)
                package.Files.Add(CreateADriveFile(folder, item, relative));
            foreach (var child in listing.Folders)
            {
                if (!seen.Add(child)) continue;
                if (seen.Count > 1000) return null;
                pending.Enqueue(child);
            }
        }
        if (package.Files.Count == 1 && rootPath.Length == 0) package.Name = package.Files[0].Name;
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenADrive(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        var (page, _, _) = ADrivePage(file.Url);
        if (page == null) throw new InvalidDataException("The saved ADrive share URL is invalid.");
        var listing = await ReadADriveListing(page, token);
        var matches = listing?.Files.Where(item => item.Name == file.ADriveFile &&
            (item.Estimated || file.HasEstimatedSize || file.Size == null || item.Size == file.Size)).Take(2).ToArray();
        if (matches?.Length != 1) throw new IOException("ADrive no longer lists the selected file in this folder.");
        var response = await GetFollowing(matches[0].Address, token, (request, uri) =>
        {
            if (!IsADriveDelivery(uri)) throw new IOException("ADrive redirected outside its public download service.");
            request.Headers.Referrer = page;
            setRange(request, uri);
        });
        if (response.IsSuccessStatusCode &&
            response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json") &&
            !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new IOException("ADrive returned a page instead of the selected file. Check the share in your browser.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedADrive(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        try
        {
            var properties = ReadQueuedProperties(file);
            if (file.RequiresAccount) return null;
            Uri share = ADrivePage(DirectHttpAddress(Get(properties, "mainlink"))).Page ??
                ADrivePage(source).Page ?? ADrivePage(file.Url).Page;
            if (share == null) return null;
            var package = await DiscoverADrive(share, destination, token, allowBrowser: false);
            var matches = package?.Files.Where(item => item.Name == file.Name &&
                (item.HasEstimatedSize || MatchesQueuedMetadata(file, item, null)))
                .Take(2).ToArray();
            if (matches?.Length != 1) return null;
            var candidate = matches[0];
            if (candidate.HasEstimatedSize && file.Size.HasValue && !file.HasEstimatedSize)
            {
                using var probe = await OpenRepresentationProbe(candidate, null, token);
                var range = probe.Content?.Headers.ContentRange;
                candidate.Size = probe.StatusCode switch
                {
                    HttpStatusCode.OK => probe.Content?.Headers.ContentLength,
                    HttpStatusCode.PartialContent when range is { Unit: "bytes", From: 0, To: 0 } => range.Length,
                    _ => null
                };
                candidate.HasEstimatedSize = false;
            }
            return RestoreIdentifiedQueuedFile(file, candidate, QueuedChecksum(file, properties));
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or
            InvalidDataException or TimeoutException or ArgumentException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
