using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex FrameShortShare = new(
        @"\A/[a-z0-9][a-z0-9_-]{2,63}/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FrameModernShare = new(
        @"\A/share/[a-z0-9][a-z0-9_-]{2,127}(?:/[a-z0-9][a-z0-9_-]{2,127})?/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FrameDownloadAttribute = new(
        @"\sdownload(?=\s|=|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex FrameDownloadButton = new(
        """<button\b(?<attributes>[^>]*\bdata-download-url\s*=[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsFrameReviewLink(Uri address) =>
        IsDebridPublicLink(address) &&
        (address.Host == "app.frame.io" && BrowserFrameReview.IsMatch(address.AbsolutePath) ||
            address.Host == "next.frame.io" && FrameModernShare.IsMatch(address.AbsolutePath) ||
            address.Host == "f.io" && FrameShortShare.IsMatch(address.AbsolutePath));

    private static bool IsFrameAttachmentAddress(Uri address) =>
        IsDebridPublicLink(address) && address.Scheme == "https" && !IsFrameReviewLink(address);

    private static bool IsPublishedFrameAttachment(Uri address) =>
        IsFrameAttachmentAddress(address) && (IsHost(address, "frame.io") || IsHost(address, "frameusercontent.com") ||
            address.Host is "frameio-assets.s3.amazonaws.com" or "frameio-application-production.s3-accelerate.amazonaws.com" or
                "frameio-assets-production.s3-accelerate.amazonaws.com" or "frameio-assets-production-euc1.s3-accelerate.amazonaws.com" or
                "frameio-ephemeral-exports-production.s3-accelerate.amazonaws.com" or
                "frameio-ephemeral-exports-production-euc1.s3-accelerate.amazonaws.com");

    private async Task<Package> ReadPublishedFrameReview(Uri source, string destination, CancellationToken token)
    {
        var review = new UriBuilder(source) { Scheme = "https", Port = -1 }.Uri;
        try
        {
            using var response = await GetFollowing(review, token, (_, next) =>
            {
                if (next.Scheme != "https" || !IsFrameReviewLink(next) ||
                    review.Host != "f.io" && (next.Host != review.Host ||
                        next.AbsolutePath.TrimEnd('/') != review.AbsolutePath.TrimEnd('/')))
                    throw new InvalidDataException("Frame.io redirected outside the selected review.");
            });
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return null;
            var page = response.RequestMessage.RequestUri;
            string html = await ReadText(response.Content, token);
            var downloads = AlphaEpisodeAnchors.Matches(html).Cast<Match>()
                .Select(match => match.Groups["attributes"].Value)
                .Where(attributes => FrameDownloadAttribute.IsMatch(attributes))
                .Select(attributes => ReadHtmlAttribute(attributes, "href"))
                .Concat(FrameDownloadButton.Matches(html).Cast<Match>().Select(match => match.Groups["attributes"].Value)
                    .Where(attributes => !string.Equals(ReadHtmlAttribute(attributes, "aria-disabled"), "true", StringComparison.OrdinalIgnoreCase) &&
                        !Regex.IsMatch(attributes, @"\sdisabled(?=\s|=|\z)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
                    .Select(attributes => ReadHtmlAttribute(attributes, "data-download-url")))
                .Select(raw => ReadMediaLink(page, WebUtility.HtmlDecode(raw)))
                .Where(IsPublishedFrameAttachment).Distinct().Take(51).ToArray();
            if (downloads.Length == 0 || downloads.Length > 50) return null;
            var package = new Package { Source = review, Destination = destination, Name = "Frame.io Review" };
            foreach (var address in downloads)
            {
                var attachment = await DiscoverHttpAttachment(review, address, destination, token, IsPublishedFrameAttachment,
                    getOnUnsupportedHead: true);
                if (attachment?.Files.SingleOrDefault() is { } file)
                {
                    SetFrameReview(file, review);
                    package.Files.Add(file);
                }
            }
            if (package.Files.Count == 1) package.Name = package.Files[0].Name;
            return package.Files.Count == 0 ? null : package;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
        {
            return null;
        }
    }

    private static void SetFrameReview(DownloadFile file, Uri source)
    {
        file.FrameReviewFile = new FrameReviewDownload(source, file.Name);
        file.HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false);
    }

    private async Task<Package> DiscoverFrameReview(Uri source, string destination, CancellationToken token)
    {
        if (!IsFrameReviewLink(source)) return null;
        return await ReadPublishedFrameReview(source, destination, token) ??
            await ReadBrowserFrameReview(source, destination, token);
    }

    private async Task<Package> ReadBrowserFrameReview(Uri source, string destination, CancellationToken token)
    {
        if (!IsFrameReviewLink(source) || RequestBrowserLink == null) return null;
        var (selected, _) = await RequestBrowserLink(source, token);
        token.ThrowIfCancellationRequested();
        if (!IsFrameAttachmentAddress(selected))
            throw new IOException("Select a file download enabled by the Frame.io share owner.");
        var package = await DiscoverHttpAttachment(source, selected, destination, token, IsFrameAttachmentAddress,
            getOnUnsupportedHead: true, allowInline: true);
        if (package == null)
            throw new IOException("Frame.io did not return an attachment for the chosen link.");
        SetFrameReview(package.Files[0], source);
        return package;
    }

    private async Task<HttpResponseMessage> OpenFrameReview(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        Task<HttpResponseMessage> Open(Uri address) => GetFollowing(address, token, (request, target) =>
        {
            if (!IsFrameAttachmentAddress(target))
                throw new InvalidDataException("The signed file link redirected to a review page or an unsupported address.");
            setRange(request, target);
        });

        var response = await Open(file.Url);
        bool expired = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or
            HttpStatusCode.NotFound or HttpStatusCode.Gone || response.IsSuccessStatusCode && IsUnexpectedHtml(response, file);
        if (!expired) return RequireSavedDeliverySize(response, file, "Frame.io");
        response.Dispose();
        var saved = file.FrameReviewFile;
        var renewed = await ResolveFrameReviewAttachment(file, saved.Review, saved.OriginalName, "", token, saved.RenditionPath);
        if (renewed == null)
            throw new IOException("Frame.io did not return the same file for this saved download.");
        response = await Open(renewed.Url);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The renewed Frame.io link returned a page instead of the file.");
        }
        response = RequireSavedDeliverySize(response, file, "Frame.io");
        if (response.IsSuccessStatusCode) file.Url = renewed.Url;
        return response;
    }

    private async Task<DownloadFile> ResolveFrameReviewAttachment(DownloadFile file, Uri source, string originalName,
        string destination, CancellationToken token, string renditionPath = null)
    {
        if (!IsFrameReviewLink(source) || file.Size == null || file.HasEstimatedSize) return null;
        var package = await ReadPublishedFrameReview(source, destination, token);
        bool Matches(DownloadFile item) => item?.Size == file.Size &&
            string.Equals(item.Name, originalName, StringComparison.OrdinalIgnoreCase) &&
            (renditionPath == null || item.Url.AbsolutePath == renditionPath);
        var matches = package?.Files.Where(Matches).Take(2).ToArray();
        var candidate = matches?.Length == 1 ? matches[0] :
            (await ReadBrowserFrameReview(source, destination, token))?.Files.SingleOrDefault();
        if (!Matches(candidate)) return null;
        candidate.Name = file.Name;
        candidate.RelativeFolder = file.RelativeFolder;
        candidate.Checksum = ReadQueuedChecksum(file);
        candidate.FrameReviewFile = candidate.FrameReviewFile with { RenditionPath = renditionPath };
        return candidate;
    }

    private async Task<DownloadFile> ResolveQueuedFrameReview(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        try
        {
            if (file.RequiresAccount) return null;
            var savedReview = file.FrameReviewFile?.Review;
            var reviews = ReadQueuedStreamPages(file, source, IsFrameReviewLink).Concat(ReadQueuedDescriptorPages(file, IsFrameReviewLink))
                .Concat(IsFrameReviewLink(savedReview) ? new[] { savedReview } : Array.Empty<Uri>())
                .GroupBy(address => JPublicAddress(address).AbsoluteUri, StringComparer.Ordinal).Take(2).ToArray();
            if (reviews.Length != 1) return null;
            var review = savedReview ?? reviews[0].First();
            var properties = ReadQueuedProperties(file);
            var descriptor = ReadProviderJsonObject(file.EngineLink);
            string name = file.FrameReviewFile?.OriginalName ?? Get(properties, "selected_name") ?? Get(descriptor, "selected_name") ?? file.Name;
            var existing = DirectHttpAddress(Get(properties, "selected_url") ?? Get(descriptor, "selected_url")) ?? file.Url;
            string quality = Get(properties, "selected_quality") ?? Get(descriptor, "selected_quality");
            string renditionPath = file.FrameReviewFile?.RenditionPath;
            if (quality != null && quality != "original")
            {
                if (!IsPublishedFrameAttachment(existing)) return null;
                renditionPath = existing.AbsolutePath;
            }
            if (file.Size.HasValue && !file.HasEstimatedSize && IsPublishedFrameAttachment(existing))
            {
                var package = await DiscoverHttpAttachment(review, existing, destination, token,
                    IsPublishedFrameAttachment, getOnUnsupportedHead: true, allowInline: true);
                if (package?.Files.SingleOrDefault() is { } saved && saved.Size == file.Size &&
                    (string.Equals(saved.Name, name, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(saved.Name, file.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    SetFrameReview(saved, review);
                    saved.FrameReviewFile = saved.FrameReviewFile with { RenditionPath = renditionPath };
                    saved.Name = file.Name;
                    saved.RelativeFolder = file.RelativeFolder;
                    saved.Checksum = ReadQueuedChecksum(file);
                    return saved;
                }
            }
            return await ResolveFrameReviewAttachment(file, review, name, destination, token, renditionPath);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException)
        {
            return null;
        }
    }
}
