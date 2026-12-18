using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex AlfafileAnchors = new(
        @"<a\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AlfafileHeading = new(
        @"<title\b[^>]*>\s*(?<title>[^<]+)</title>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AlfafileLinkLabel = new(
        @"\G<a\b[^>]*>(?<label>[^<]+)</a\s*>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsAlfafilePublicDelivery(Uri address) =>
        address is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsHost(address, Alfafile) &&
        (address.AbsolutePath.StartsWith("/dl/", StringComparison.Ordinal) ||
         address.Host != Alfafile && address.Host != "www.alfafile.net" &&
         address.AbsolutePath.StartsWith("/download/", StringComparison.Ordinal));

    private static IEnumerable<(Uri Address, string Label)> AlfafilePageLinks(Uri page, string html)
    {
        foreach (Match anchor in AlfafileAnchors.Matches(html))
        {
            string attributes = anchor.Groups["attributes"].Value;
            if (ReadHtmlAttribute(attributes, "rel").Split(' ').Contains("up", StringComparer.OrdinalIgnoreCase)) continue;
            string value = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
            if (!string.IsNullOrWhiteSpace(value) && Uri.TryCreate(page, value, out var address) &&
                IsWeb(address) && address.IsDefaultPort && address.UserInfo.Length == 0 && IsHost(address, Alfafile))
            {
                var label = AlfafileLinkLabel.Match(html, anchor.Index);
                yield return (new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri,
                    WebUtility.HtmlDecode(label.Groups["label"].Value).Trim());
            }
        }
    }

    private async Task<(Uri Page, string Html, DownloadFile File)> ReadPublicAlfafile(Uri page, CancellationToken token)
    {
        var selection = AlfafileSelection(page);
        using var response = await GetFollowing(page, token, (_, target) =>
        {
            if (target.Scheme != "https" || AlfafileSelection(target) != selection && !IsAlfafilePublicDelivery(target))
                throw new InvalidDataException("Alfafile redirected outside the requested share.");
        });
        if (!response.IsSuccessStatusCode) return default;
        var location = response.RequestMessage.RequestUri;
        var headers = response.Content.Headers;
        var disposition = headers.ContentDisposition;
        if (selection.Kind == "file" && string.Equals(disposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            string name = disposition.FileNameStar ?? disposition.FileName?.Trim('"');
            if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(location.Segments.Last().Trim('/'));
            name = FileNames.Safe(name);
            return (location, null, new DownloadFile { Url = location, Name = name, Size = headers.ContentLength, Category = FileNames.Category(name) });
        }
        return headers.ContentType?.MediaType == "text/html" ? (location, await ReadText(response.Content, token), null) : default;
    }

    private async Task<Package> DiscoverPublicAlfafile(Uri source, string destination, CancellationToken token)
    {
        if (source is { IsAbsoluteUri: true, Scheme: "http" } && source.IsDefaultPort && source.UserInfo.Length == 0 && IsHost(source, Alfafile))
            source = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (IsAlfafilePublicDelivery(source))
            return await DiscoverHttpAttachment(source, source, destination, token, IsAlfafilePublicDelivery, getOnUnsupportedHead: true);
        var (kind, id) = AlfafileSelection(source);
        if (id == null) return null;
        var (page, html, attachment) = await ReadPublicAlfafile(source, token);
        if (attachment != null)
        {
            var direct = new Package { Source = source, Destination = destination, Name = attachment.Name };
            attachment.Url = source;
            direct.Files.Add(attachment);
            return direct;
        }
        if (html == null) return null;
        if (kind == "folder")
        {
            string name = WebUtility.HtmlDecode(AlfafileHeading.Match(html).Groups["title"].Value).Trim();
            var folder = new Package { Source = source, Destination = destination, Name = name.Length == 0 ? "Alfafile" : name, UseSubfolder = true };
            var pending = new Queue<(Uri Page, string Html, string Relative)>();
            pending.Enqueue((page, html, ""));
            var seenFolders = new HashSet<string>(StringComparer.Ordinal) { id };
            while (pending.Count > 0)
            {
                var current = pending.Dequeue();
                var seenFiles = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in AlfafilePageLinks(current.Page, current.Html))
                {
                    token.ThrowIfCancellationRequested();
                    var (entryKind, entryId) = AlfafileSelection(entry.Address);
                    if (entryKind == "folder" && seenFolders.Add(entryId))
                    {
                        if (seenFolders.Count > 1000) throw new InvalidDataException("The Alfafile share contains too many linked folders.");
                        var (folderPage, folderHtml, _) = await ReadPublicAlfafile(entry.Address, token);
                        if (folderHtml == null) continue;
                        string label = entry.Label.Length > 0 ? entry.Label : entryId;
                        pending.Enqueue((folderPage, folderHtml, Path.Combine(current.Relative, FileNames.Safe(label))));
                    }
                    else if (entryKind == "file" && seenFiles.Add(entryId))
                    {
                        var (filePage, fileHtml, file) = await ReadPublicAlfafile(entry.Address, token);
                        file ??= fileHtml == null ? null : (await FindPublicAlfafileAttachment(filePage, fileHtml, destination, token))?.Files.SingleOrDefault();
                        if (file == null && fileHtml != null && RequestBrowserLink != null && entry.Label.Length > 0)
                        {
                            string label = FileNames.Safe(entry.Label);
                            file = new DownloadFile { Name = label, Category = FileNames.Category(label), AlfafileBrowserName = label };
                        }
                        if (file == null) continue;
                        file.Url = entry.Address;
                        file.RelativeFolder = current.Relative;
                        folder.Files.Add(file);
                    }
                }
            }
            return folder.Files.Count > 0 ? folder : null;
        }
        var published = await FindPublicAlfafileAttachment(page, html, destination, token);
        if (published?.Files.SingleOrDefault() is { } downloadable) downloadable.Url = source;
        return published;
    }

    private async Task<Package> FindPublicAlfafileAttachment(Uri page, string html, string destination, CancellationToken token)
    {
        foreach (var address in AlfafilePageLinks(page, html).Select(link => link.Address).Where(IsAlfafilePublicDelivery).Distinct())
            if (await DiscoverHttpAttachment(page, address, destination, token, IsAlfafilePublicDelivery, getOnUnsupportedHead: true) is { } attachment)
                return attachment;
        return null;
    }

    private async Task<Package> RequestPublicAlfafileDownload(Uri source, string destination, CancellationToken token)
    {
        var package = await ReadBrowserAlfafileAttachment(source, destination, token);
        if (package?.Files.SingleOrDefault() is { } file)
        {
            file.AlfafileBrowserName = file.Name;
            file.AlfafileBrowserDelivery = file.Url;
            file.Url = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        }
        return package;
    }

    private async Task<Package> ReadBrowserAlfafileAttachment(Uri source, string destination, CancellationToken token)
    {
        if (RequestBrowserLink == null || AlfafileSelection(source).Kind != "file") return null;
        var (address, _) = await RequestBrowserLink(source, token);
        token.ThrowIfCancellationRequested();
        if (address is { IsAbsoluteUri: true, Scheme: "http" } && address.IsDefaultPort && address.UserInfo.Length == 0 && IsHost(address, Alfafile))
            address = new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (!IsAlfafilePublicDelivery(address)) throw new IOException("The browser did not provide an Alfafile download link.");
        return await DiscoverHttpAttachment(source, address, destination, token, IsAlfafilePublicDelivery, getOnUnsupportedHead: true) ??
            throw new IOException("Alfafile did not return a downloadable file for that link.");
    }

    internal static bool IsAlfafileBrowserJob(DownloadFile file, Uri source) => !file.RequiresAccount &&
        (file.AlfafileBrowserName != null && AlfafileSelection(file.Url).Kind == "file" ||
         IsAlfafilePublicDelivery(file.Url) && AlfafileSelection(source).Kind == "file");

    internal async Task<DownloadFile> PrepareAlfafileBrowserJob(DownloadFile file, Uri source, string destination,
        CancellationToken token)
    {
        bool savedShare = file.AlfafileBrowserName != null;
        Uri share = savedShare ? file.Url : source;
        Uri previous = savedShare ? file.AlfafileBrowserDelivery : file.Url;
        Package package = null;
        if (IsAlfafilePublicDelivery(previous))
            package = await DiscoverHttpAttachment(share, previous, destination, token, IsAlfafilePublicDelivery,
                getOnUnsupportedHead: true);
        package ??= await ReadBrowserAlfafileAttachment(share, destination, token);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(candidate.Name, file.AlfafileBrowserName ?? file.Name, StringComparison.OrdinalIgnoreCase) ||
            RestoreIdentifiedQueuedFile(file, candidate, file.Checksum) == null)
            throw new IOException("Alfafile did not identify the saved browser download.");
        file.AlfafileBrowserDelivery = candidate.Url;
        candidate.Name = file.Name;
        candidate.RelativeFolder = file.RelativeFolder;
        candidate.HttpPolicy = file.HttpPolicy;
        return candidate;
    }

    private async Task<HttpResponseMessage> OpenPublicAlfafile(DownloadFile file,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        if (IsAlfafilePublicDelivery(file.AlfafileBrowserDelivery))
            return await OpenPublicAlfafileDelivery(file.AlfafileBrowserDelivery, setRange, token);
        var selection = AlfafileSelection(file.Url);
        var response = await GetFollowing(file.Url, token, (request, target) =>
        {
            if (target.Scheme != "https" || (AlfafileSelection(target) != selection && !IsAlfafilePublicDelivery(target)))
                throw new IOException("Alfafile redirected outside the requested share.");
            if (IsAlfafilePublicDelivery(target)) setRange(request, target);
        });
        if (response.IsSuccessStatusCode &&
            string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            var address = response.RequestMessage.RequestUri;
            if (IsAlfafilePublicDelivery(address)) return response;
            response.Dispose();
            return await OpenPublicAlfafileDelivery(address, setRange, token,
                target => target.Scheme == "https" && AlfafileSelection(target) == selection);
        }

        Package published;
        using (response)
        {
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html")
                throw new IOException("Alfafile no longer publishes this file for direct download.");
            var page = response.RequestMessage.RequestUri;
            string html = await ReadText(response.Content, token);
            published = await FindPublicAlfafileAttachment(page, html, null, token);
        }
        var delivery = published?.Files.SingleOrDefault();
        if (delivery == null || !MatchesQueuedMetadata(file, delivery, null))
            throw new IOException("Alfafile did not return the saved file.");
        return await OpenPublicAlfafileDelivery(delivery.Url, setRange, token);
    }

    private async Task<HttpResponseMessage> OpenPublicAlfafileDelivery(Uri address,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token, Predicate<Uri> allowShare = null)
    {
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsAlfafilePublicDelivery(target) && allowShare?.Invoke(target) != true)
                throw new IOException("Alfafile redirected outside its public file service.");
            setRange(request, target);
        });
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json") &&
            !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new IOException("Alfafile returned a page instead of the selected file.");
        }
        return response;
    }

    private static Uri ReadQueuedAlfafileShare(DownloadFile file, Uri source)
    {
        var own = AlfafileSelection(file.Url);
        if (own.Kind == "file") return new Uri("https://alfafile.net/file/" + own.Id);
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        var ids = new[] { "URL_CONTENT", "URL_CONTAINER", "URL_ORIGIN", "URL_REFERRER", "URL", "url" }
            .SelectMany(key => new[] { Get(properties, key), Get(descriptor, key) })
            .Select(value => AlfafileSelection(DirectHttpAddress(value)))
            .Append(AlfafileSelection(source)).Where(selection => selection.Kind == "file").Select(selection => selection.Id).ToList();
        const string prefix = "alfafile.net://";
        foreach (string linkId in new[] { Get(properties, "LINKDUPEID"), Get(descriptor, "LINKDUPEID"), Get(descriptor, "linkID") })
            if (linkId?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true && AlfafileId.IsMatch(linkId.Substring(prefix.Length)))
                ids.Add(linkId.Substring(prefix.Length));
        var unique = ids.Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return unique.Length == 1 ? new Uri("https://alfafile.net/file/" + unique[0]) : null;
    }

    private async Task<DownloadFile> ResolveQueuedPublicAlfafile(DownloadFile file, Uri source, string destination,
        CancellationToken token)
    {
        if (file.RequiresAccount) return null;
        string checksum = ReadQueuedChecksum(file);
        var share = ReadQueuedAlfafileShare(file, source);
        if (share != null)
        {
            try
            {
                var publicFile = (await DiscoverPublicAlfafile(share, destination, token))?.Files.SingleOrDefault();
                if (publicFile != null && string.Equals(file.Name, publicFile.Name, StringComparison.OrdinalIgnoreCase))
                    return RestoreIdentifiedQueuedFile(file, publicFile, checksum);
                if (RequestBrowserLink != null && (file.Size.HasValue && !file.HasEstimatedSize || checksum != null))
                {
                    var browserFile = (await RequestPublicAlfafileDownload(share, destination, token))?.Files.SingleOrDefault();
                    if (browserFile != null && string.Equals(file.Name, browserFile.Name, StringComparison.OrdinalIgnoreCase))
                        return RestoreIdentifiedQueuedFile(file, browserFile, checksum);
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException or ArgumentException)
            {
            }
        }
        if (!IsAlfafilePublicDelivery(file.Url)) return null;
        var candidate = (await DiscoverPublicAlfafile(file.Url, destination, token))?.Files.SingleOrDefault();
        return candidate != null && string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)
            ? RestoreIdentifiedQueuedFile(file, candidate, checksum) : null;
    }
}
