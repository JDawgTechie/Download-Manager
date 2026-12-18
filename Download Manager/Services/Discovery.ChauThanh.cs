using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string ChauThanh = "chauthanh.info";
    private static readonly Regex ChauListingPath = new(
        @"\A/(?:animeDownload/anime/[^/]+|[a-zA-Z]+/view/[^/]+)\.html\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ChauFilePath = new(
        @"\A/(?:animeDownload/(?:download|new)/[0-9]+/[^/]+/[^/]+|animeOST/download/[a-zA-Z0-9_-]+/[^/]+|[a-zA-Z]+/download/[^/]+\.html)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsChauFilePage(Uri address) => IsPostVideoAddress(address, ChauThanh) && ChauFilePath.IsMatch(address.AbsolutePath);
    private static bool IsChauDelivery(Uri address) => address is { Scheme: "https" } && IsPostVideoAddress(address, ChauThanh);

    private async Task<Package> DiscoverChauThanh(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, ChauThanh)) return null;
        bool listing = ChauListingPath.IsMatch(source.AbsolutePath);
        if (!listing && !IsChauFilePage(source)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, ChauThanh, token);
        if (html == null) return null;
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(title.Length > 0 ? title : page.Segments.Last()) };
        if (!listing)
        {
            var file = await DiscoverChauFile(page, html, destination, token);
            return file;
        }
        var seen = new HashSet<Uri>();
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            var link = PublicPostMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"), ChauThanh);
            if (link == null || !IsChauFilePage(link) || !seen.Add(link)) continue;
            var (child, markup) = await ReadPublicVideoPost(link, ChauThanh, token);
            if (markup != null && await DiscoverChauFile(child, markup, destination, token) is { } row)
                package.Files.AddRange(row.Files);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static Uri FindChauDownload(Uri page, string html)
    {
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = anchor.Groups["attributes"].Value;
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim();
            var link = PublicPostMediaLink(page, ReadHtmlAttribute(attrs, "href"), ChauThanh);
            if (link == null || link == page || ChauListingPath.IsMatch(link.AbsolutePath)) continue;
            string name = link.Segments.Last();
            if (label.StartsWith("Download", StringComparison.OrdinalIgnoreCase) ||
                FileNames.Category(name) is FileCategory.Video or FileCategory.Audio or FileCategory.Archives) return link;
        }
        return null;
    }

    private async Task<Package> DiscoverChauFile(Uri page, string html, string destination, CancellationToken token)
    {
        var address = FindChauDownload(page, html);
        if (address == null) return null;
        var package = await DiscoverHttpAttachment(page, address, destination, token, IsChauDelivery,
            getOnUnsupportedHead: true, allowInline: true);
        if (package != null) package.Files[0].Url = page;
        return package;
    }

    private async Task<HttpResponseMessage> OpenChauFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(file.Url, ChauThanh, token);
        var address = html == null ? null : FindChauDownload(page, html);
        if (address == null) throw new IOException("ChauThanh did not publish a matching file.");
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsChauDelivery(target)) throw new InvalidDataException("The file redirected outside ChauThanh.");
            request.Headers.Referrer = page;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            file.Size is long expected && (response.Content.Headers.ContentRange?.Length ??
                response.Content.Headers.ContentLength) is long size && size != expected))
        {
            using (response) throw new IOException("ChauThanh did not return the saved file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedChauThanh(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || !IsChauDelivery(saved.Url)) return null;
        var page = IsChauFilePage(saved.Url) ? saved.Url : source;
        var package = await DiscoverChauThanh(page, destination, token);
        var matches = package?.Files.Where(candidate => candidate.Size == saved.Size &&
            string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches?.Length == 1 ? RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved)) : null;
    }
}
