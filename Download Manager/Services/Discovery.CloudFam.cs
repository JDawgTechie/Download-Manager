using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string CloudFam = "cloudfam.io";
    private const string CloudFamSavedShare = "#download-manager-cloudfam";
    private static readonly Regex CloudFamShare = new(@"\A/[a-zA-Z0-9]{8,128}/?\z", RegexOptions.CultureInvariant);

    private static bool IsCloudFamDelivery(Uri target) =>
        target is { Scheme: "https" } && IsPostVideoAddress(target, CloudFam);

    private static bool IsCloudFamShare(Uri source) => IsPostVideoAddress(source, CloudFam) &&
        CloudFamShare.IsMatch(source.AbsolutePath) &&
        source.AbsolutePath.Trim('/').ToLowerInvariant() is not ("developers" or "features" or "dashboard" or "register" or "analytics");

    private async Task<Package> DiscoverCloudFam(Uri source, string destination, CancellationToken token)
    {
        if (!IsCloudFamShare(source)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, CloudFam, token);
        if (html == null) return null;
        var package = await DiscoverCloudFamPublished(page, html, destination, token);
        if (package != null)
        {
            package.Files.Single().Url = new UriBuilder(address) { Fragment = CloudFamSavedShare.Substring(1) }.Uri;
            return package;
        }
        if (RequestBrowserLink == null) return null;
        var (download, _) = await RequestBrowserLink(page, token);
        token.ThrowIfCancellationRequested();
        return IsCloudFamDelivery(download) && download != page ? await DiscoverHttpAttachment(page, download, destination, token,
            IsCloudFamDelivery, getOnUnsupportedHead: true, allowInline: true) : null;
    }

    private async Task<Package> DiscoverCloudFamPublished(Uri page, string html, string destination, CancellationToken token)
    {
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string attributes = anchor.Groups["attributes"].Value;
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim();
            if (!label.StartsWith("Download", StringComparison.OrdinalIgnoreCase) &&
                !Regex.IsMatch(attributes, @"\sdownload(?:\s|=|\z)", RegexOptions.IgnoreCase)) continue;
            var published = PublicPostMediaLink(page, ReadHtmlAttribute(attributes, "href"), CloudFam);
            if (published == null || published == page ||
                published.AbsolutePath == "/download_handler.php" &&
                HttpUtility.ParseQueryString(published.Query)["slug"] != page.AbsolutePath.Trim('/')) continue;
            if (await DiscoverHttpAttachment(page, published, destination, token, IsCloudFamDelivery,
                getOnUnsupportedHead: true, allowInline: true) is { } direct) return direct;
        }
        return null;
    }

    private async Task<DownloadFile> ResolveQueuedCloudFam(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        var share = IsCloudFamShare(saved.Url) ? saved.Url :
            IsCloudFamDelivery(saved.Url) && IsCloudFamShare(source) ? source : null;
        if (share == null || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var address = new UriBuilder(share) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, CloudFam, token);
        if (html == null) return null;
        var package = await DiscoverCloudFamPublished(page, html, destination, token);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var replacement = RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
        if (replacement != null) replacement.Url = new UriBuilder(address) { Fragment = CloudFamSavedShare.Substring(1) }.Uri;
        return replacement;
    }

    private async Task<HttpResponseMessage> OpenCloudFam(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var share = new UriBuilder(file.Url) { Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(share, CloudFam, token);
        var package = html == null ? null : await DiscoverCloudFamPublished(page, html, null, token);
        var candidate = package?.Files.SingleOrDefault();
        if (!MatchesQueuedMetadata(file, candidate, null))
            throw new IOException("CloudFam did not publish a download matching the saved file.");
        var response = await GetFollowing(candidate.Url, token, (request, target) =>
        {
            if (!IsCloudFamDelivery(target)) throw new InvalidDataException("The file redirected outside CloudFam.");
            request.Headers.Referrer = page;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("CloudFam returned a page instead of the saved file.");
        }
        return response;
    }
}
