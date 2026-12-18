using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] BunkrDomains =
    {
        "bunkr.si", "bunkrr.su", "bunkr.su", "bunkr.ru", "bunkr.is", "bunkr.la", "bunkrr.ru", "bunkr.sk", "bunkr.black",
        "bunkr.cat", "bunkr.media", "bunkr.ac", "bunkr.ws", "bunkr.red", "bunkr.site", "bunkrrr.org", "bunkr.fi", "bunkr.ci",
        "bunkr.ax", "bunkr.se", "bunkr.es", "bunkr.ps", "bunkr.pk", "bunkr.ph", "bunkr.cr", "bunkr.cx"
    };
    private static readonly Regex BunkrAlbumPath = new(@"\A/a/[a-zA-Z0-9]+/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex BunkrFilePath = new(@"\A/(?:d|f|v|i)/[^/]+/?\z", RegexOptions.CultureInvariant);

    private static bool IsBunkr(Uri source) => BunkrDomains.Any(domain => IsPostVideoAddress(source, domain));
    private static bool IsBunkrDelivery(Uri source) => source is { Scheme: "https" } && IsBunkr(source);
    private static bool IsBunkrFile(Uri source) => IsBunkr(source) && BunkrFilePath.IsMatch(source.AbsolutePath);

    private async Task<(Uri Page, string Html)> ReadBunkrPage(Uri source, CancellationToken token)
    {
        using var response = await GetFollowing(source, token, (_, target) =>
        {
            if (!IsBunkrDelivery(target)) throw new InvalidDataException("The page redirected outside Bunkr.");
        });
        return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"
            ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
    }

    private static Uri BunkrDownloadLink(Uri page, string html)
    {
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string attributes = anchor.Groups["attributes"].Value;
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim();
            if (!label.StartsWith("Download", StringComparison.OrdinalIgnoreCase) &&
                !Regex.IsMatch(attributes, @"\sdownload(?:\s|=|\z)", RegexOptions.IgnoreCase)) continue;
            if (Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href")), out var link) &&
                IsBunkrDelivery(link) && link != page && !BunkrAlbumPath.IsMatch(link.AbsolutePath)) return link;
        }
        return null;
    }

    private async Task<Package> DiscoverBunkr(Uri source, string destination, CancellationToken token)
    {
        if (!IsBunkr(source)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (BunkrAlbumPath.IsMatch(address.AbsolutePath))
        {
            var album = new Package { Source = address, Destination = destination };
            var pages = new HashSet<Uri>();
            var items = new HashSet<Uri>();
            for (var next = address; next != null && pages.Add(next);)
            {
                var (page, html) = await ReadBunkrPage(next, token);
                if (html == null) break;
                string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
                album.Name ??= FileNames.Safe(title.Length == 0 ? address.AbsolutePath.Trim('/') : title);
                next = null;
                foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
                {
                    string attributes = anchor.Groups["attributes"].Value;
                    if (!Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href")), out var link) ||
                        !IsBunkrDelivery(link)) continue;
                    if (address.AbsolutePath.TrimEnd('/') == link.AbsolutePath.TrimEnd('/') &&
                        ReadHtmlAttribute(attributes, "rel").Equals("next", StringComparison.OrdinalIgnoreCase)) next = link;
                    if (!IsBunkrFile(link)) continue;
                    link = new UriBuilder(link) { Fragment = "", Path = link.AbsolutePath.TrimEnd('/') }.Uri;
                    if (!items.Add(link)) continue;
                    var file = await DiscoverBunkrFile(link, destination, token, allowBrowser: false);
                    if (file != null) album.Files.AddRange(file.Files);
                }
            }
            return album.Files.Count > 0 ? album : null;
        }
        return IsBunkrFile(address) ? await DiscoverBunkrFile(address, destination, token, allowBrowser: true) :
            await DiscoverHttpAttachment(address, address, destination, token, IsBunkrDelivery, allowInline: true);
    }

    private async Task<Package> DiscoverBunkrFile(Uri source, string destination, CancellationToken token, bool allowBrowser)
    {
        var (page, html) = await ReadBunkrPage(source, token);
        var link = html == null ? null : BunkrDownloadLink(page, html);
        if (link != null && await DiscoverHttpAttachment(source, link, destination, token, IsBunkrDelivery,
            getOnUnsupportedHead: true, allowInline: true) is { } attachment)
        {
            attachment.Files[0].Url = source;
            return attachment;
        }
        if (!allowBrowser || RequestBrowserLink == null) return null;
        var (download, _) = await RequestBrowserLink(source, token);
        token.ThrowIfCancellationRequested();
        var selected = IsBunkrDelivery(download) ? await DiscoverHttpAttachment(source, download, destination, token, IsBunkrDelivery,
            getOnUnsupportedHead: true, allowInline: true) : null;
        if (selected?.Files.SingleOrDefault() is { } file)
        {
            file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(file.Url.AbsoluteUri);
            file.Url = source;
        }
        return selected;
    }

    private async Task<HttpResponseMessage> OpenBunkr(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var cached) &&
            IsBunkrDelivery(cached))
        {
            var response = await OpenBunkrDelivery(file, cached, file.Url, range, token);
            if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.Gone or HttpStatusCode.NotFound))
                return response;
            response.Dispose();
        }
        var (page, html) = await ReadBunkrPage(file.Url, token);
        var link = html == null ? null : BunkrDownloadLink(page, html);
        if (link == null && RequestBrowserLink != null)
        {
            var (delivery, _) = await RequestBrowserLink(file.Url, token);
            if (IsBunkrDelivery(delivery) && file.Size is >= 0 &&
                await DiscoverHttpAttachment(file.Url, delivery, "", token, IsBunkrDelivery, getOnUnsupportedHead: true, allowInline: true) is { } package &&
                package.Files.SingleOrDefault() is { } attachment && attachment.Size == file.Size &&
                string.Equals(attachment.Name, file.Name, StringComparison.OrdinalIgnoreCase))
            {
                link = delivery;
                file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
            }
        }
        if (link == null) throw new IOException("Bunkr did not provide a download link for the saved file.");
        return await OpenBunkrDelivery(file, link, page ?? file.Url, range, token);
    }

    private async Task<HttpResponseMessage> OpenBunkrDelivery(DownloadFile file, Uri link, Uri page,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await GetFollowing(link, token, (request, target) =>
        {
            if (!IsBunkrDelivery(target)) throw new InvalidDataException("The file redirected outside Bunkr.");
            request.Headers.Referrer = page;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            file.Size is long length && (response.Content.Headers.ContentRange?.Length ??
                response.Content.Headers.ContentLength) is long size && size != length))
        {
            using (response) throw new IOException("Bunkr returned a different file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedBunkr(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.Size is not > 0 || file.HasEstimatedSize) return null;
        var properties = ReadQueuedProperties(file);
        var original = DirectHttpAddress(Get(properties, "last_used_single_file_url"));
        var page = IsBunkrFile(file.Url) ? file.Url : IsBunkrFile(original) ? original :
            (ReadQueuedStreamPages(file, source, IsBunkrFile) is { Length: 1 } originals ? originals[0] : null);
        page ??= IsBunkrFile(source) || IsBunkr(source) && BunkrAlbumPath.IsMatch(source.AbsolutePath) ? source : null;
        if (page != null)
        {
            page = new UriBuilder(page) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            var package = IsBunkrFile(page) ? await DiscoverBunkrFile(page, destination, token, allowBrowser: false) :
                await DiscoverBunkr(page, destination, token);
            var candidates = package?.Files.Where(candidate => candidate.Size == file.Size &&
                candidate.Name.Equals(file.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (candidates?.Length == 1)
            {
                candidates[0].RelativeFolder = file.RelativeFolder;
                return RestoreIdentifiedQueuedFile(file, candidates[0], ReadQueuedChecksum(file));
            }
        }
        var cachedLinks = new[] { "last_grabbed_directurl", "last_grabbed_video_stream_directurl", "last_grabbed_image_fullsize_view_directurl" }
            .Select(key => Uri.TryCreate(Get(properties, key), UriKind.Absolute, out var address) ? address : null)
            .Prepend(DirectHttpAddress(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery)))
            .Append(DirectHttpAddress(file.Url?.OriginalString)).Where(IsBunkrDelivery).Distinct();
        foreach (var cached in cachedLinks)
        {
            var package = await DiscoverHttpAttachment(page ?? cached, cached, destination, token, IsBunkrDelivery,
                getOnUnsupportedHead: true, allowInline: true);
            if (package?.Files.SingleOrDefault() is not { } candidate || candidate.Size != file.Size ||
                !string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase)) continue;
            if (IsBunkrFile(page))
            {
                candidate.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(cached.AbsoluteUri);
                candidate.Url = page;
            }
            candidate.RelativeFolder = file.RelativeFolder;
            return RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file));
        }
        return null;
    }
}
