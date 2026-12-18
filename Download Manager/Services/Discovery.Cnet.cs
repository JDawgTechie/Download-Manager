using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string CnetDownload = "download.cnet.com";
    private static readonly Regex CnetProduct = new(
        @"\A/[a-zA-Z0-9_-]+/[a-zA-Z0-9_-]+-[0-9]+\.html\z", RegexOptions.CultureInvariant);
    private static readonly Regex CnetDownloadPage = new(
        @"\A/download/[^/]+/[a-zA-Z0-9_-]+\.html\z", RegexOptions.CultureInvariant);
    private static readonly Regex CnetPublishedLink = new(
        """["'](?<path>(?:https://download\.cnet\.com)?/(?:download/|[^"']*internalDownload|[^"']*download-launch)[^"']*)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex CnetProductId = new(
        @"-(?<id>[0-9]+)\.html\z", RegexOptions.CultureInvariant);

    private static bool IsCnetProduct(Uri source) =>
        IsPostVideoAddress(source, CnetDownload) && (CnetProduct.IsMatch(source.AbsolutePath) || CnetDownloadPage.IsMatch(source.AbsolutePath));

    private static bool IsCnetDelivery(Uri source) => source is { Scheme: "https" } && IsPostVideoAddress(source, "cnet.com");

    private static bool IsCnetLink(Uri source) =>
        source.AbsolutePath.IndexOf("internalDownload", StringComparison.OrdinalIgnoreCase) >= 0 ||
        source.AbsolutePath.IndexOf("download-launch", StringComparison.OrdinalIgnoreCase) >= 0;

    private async Task<Uri> ResolveCnetDownload(Uri source, CancellationToken token)
    {
        var visited = new HashSet<Uri>();
        string productId = CnetProductId.Match(source.AbsolutePath).Groups["id"].Value;
        for (var address = source; address != null && visited.Count < 4 && visited.Add(address);)
        {
            var (page, html) = await ReadPublicVideoPost(address, CnetDownload, token);
            if (html == null) return null;
            address = null;
            string publishedLinks = html.Replace(@"\/", "/").Replace(@"\u002f", "/").Replace(@"\u002F", "/")
                .Replace(@"\u0026", "&");
            foreach (Match link in CnetPublishedLink.Matches(publishedLinks))
            {
                var next = PublicPostMediaLink(page, WebUtility.HtmlDecode(link.Groups["path"].Value), CnetDownload);
                if (next == null || visited.Contains(next)) continue;
                string nextProductId = CnetProductId.Match(next.AbsolutePath).Groups["id"].Value;
                if (productId.Length != 0 && nextProductId.Length != 0 && nextProductId != productId) continue;
                if (IsCnetLink(next) && next.Query.IndexOf("token=", StringComparison.OrdinalIgnoreCase) >= 0) return next;
                if (address == null && (IsCnetLink(next) || CnetDownloadPage.IsMatch(next.AbsolutePath))) address = next;
            }
        }
        return null;
    }

    private async Task<Package> DiscoverCnet(Uri source, string destination, CancellationToken token, bool allowBrowser = true)
    {
        if (!IsCnetProduct(source)) return null;
        var canonical = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var address = await ResolveCnetDownload(canonical, token);
        if (address != null && await DiscoverHttpAttachment(canonical, address, destination, token,
            IsCnetDelivery, getOnUnsupportedHead: true, allowInline: true) is { } package)
        {
            var file = package.Files[0];
            file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
            file.Url = canonical;
            return package;
        }
        if (!allowBrowser || RequestBrowserLink == null) return null;
        var (selected, _) = await RequestBrowserLink(canonical, token);
        token.ThrowIfCancellationRequested();
        return IsDebridPublicLink(selected) && selected.Scheme == "https" ? await DiscoverHttpAttachment(canonical, selected,
            destination, token, target => IsDebridPublicLink(target) && target.Scheme == "https",
            getOnUnsupportedHead: true, allowInline: true) : null;
    }

    private async Task<HttpResponseMessage> OpenCnet(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var cached) &&
            IsCnetDelivery(cached) && !IsCnetProduct(cached))
        {
            try
            {
                var previous = await OpenCnetDelivery(file, cached, range, token);
                if (previous.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone))
                    return previous;
                previous.Dispose();
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or InvalidDataException or HttpRequestException or TimeoutException) { }
        }
        var address = await ResolveCnetDownload(file.Url, token);
        if (address == null) throw new IOException("CNET did not publish a download link for the saved file.");
        var response = await OpenCnetDelivery(file, address, range, token);
        if (response.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
        return response;
    }

    private async Task<HttpResponseMessage> OpenCnetDelivery(DownloadFile file, Uri address, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsCnetDelivery(target)) throw new InvalidDataException("The file redirected outside CNET.");
            if (IsPostVideoAddress(target, CnetDownload)) request.Headers.Referrer = file.Url;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            file.Size is long expected && (response.Content.Headers.ContentRange?.Length ??
                response.Content.Headers.ContentLength) is long size && size != expected))
        {
            using (response) throw new IOException("CNET did not return the saved file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedCnet(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var properties = ReadQueuedProperties(saved);
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var page = IsCnetProduct(saved.Url) ? saved.Url : IsCnetProduct(source) ? source :
            (ReadQueuedStreamPages(saved, source, IsCnetProduct).Concat(ReadQueuedDescriptorPages(saved, IsCnetProduct))
                .Distinct().Take(2).ToArray() is { Length: 1 } originals ? originals[0] : null);
        Package package = null;
        try { package = await DiscoverCnet(page, destination, token, allowBrowser: false); }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException) { }
        var candidate = package?.Files.SingleOrDefault();
        string checksum = ReadQueuedChecksum(saved);
        if (candidate?.Size == saved.Size && string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase))
        {
            candidate.RelativeFolder = saved.RelativeFolder;
            return RestoreIdentifiedQueuedFile(saved, candidate, checksum);
        }
        var deliveries = new[] { SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery),
            Get(properties, "directurl"), Get(descriptor, "directurl"), saved.Url?.OriginalString }
            .Select(DirectHttpAddress).Where(address => IsCnetDelivery(address) && !IsCnetProduct(address)).Distinct();
        foreach (var direct in deliveries)
        {
            Package attachment;
            try
            {
                attachment = await DiscoverHttpAttachment(page ?? direct, direct, destination, token,
                    IsCnetDelivery, getOnUnsupportedHead: true, allowInline: true);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or InvalidDataException or HttpRequestException or TimeoutException) { continue; }
            var cached = attachment?.Files.SingleOrDefault();
            if (cached?.Size != saved.Size || !string.Equals(cached.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) continue;
            cached.RelativeFolder = saved.RelativeFolder;
            if (page != null)
            {
                cached.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(direct.AbsoluteUri);
                cached.Url = new UriBuilder(page) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            }
            if (RestoreIdentifiedQueuedFile(saved, cached, checksum) is { } restored) return restored;
        }
        return null;
    }
}
