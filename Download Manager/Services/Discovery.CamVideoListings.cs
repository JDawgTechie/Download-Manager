using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] CamVideoSites =
        { "camhub.cc", "camhub.world", "camhub.one", "camhub.tv", "zzpornozz.xyz", "caminspector.net", CamVideos, CamWhores, "camwhoreshd.com", "cwtvembeds.com" };
    private static readonly Regex CamVideoListing = new(
        @"\A/(?:videos/[0-9]+/[a-zA-Z0-9_-]+|embed/[0-9]+)/?\z", RegexOptions.CultureInvariant);

    private static string CamListingSite(Uri address) => CamVideoSites.FirstOrDefault(site => IsPostVideoAddress(address, site));

    private static bool IsCamInspectorListing(Uri address) =>
        IsPostVideoAddress(address, "caminspector.net") && CamVideoListing.IsMatch(address.AbsolutePath);

    private async Task<Package> DiscoverCamVideoListing(Uri source, string destination, SavedAccount account, CancellationToken token,
        bool includeExternal = true)
    {
        string domain = CamListingSite(source);
        if (domain == null || !CamVideoListing.IsMatch(source.AbsolutePath) || account != null && account.Provider != domain) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        string cookie = MemberMediaCookie(account);
        string html;
        Uri page;
        if (cookie == null)
        {
            (page, html) = await ReadPublicVideoPost(address, domain, token);
        }
        else
        {
            address = new UriBuilder(address) { Host = MemberMediaOrigin(domain).Host }.Uri;
            using var response = await ReadMemberMediaResponse(address, domain, cookie, HttpMethod.Get, token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return null;
            page = response.RequestMessage.RequestUri;
            html = await ReadText(response.Content, token);
        }
        if (html == null) return null;
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        var package = new Package
        {
            Source = page, Name = FileNames.Safe(title.Length == 0 ? page.Segments.Last().Trim('/') : title), Destination = destination
        };
        var seen = new HashSet<Uri>();
        if (cookie == null) await AddListingMedia(page, html, domain);
        foreach (Match tag in PostMediaTags.Matches(html))
        {
            if (!tag.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(tag.Groups["attributes"].Value, "src")), out var frame) ||
                !IsDebridPublicLink(frame)) continue;
            frame = new UriBuilder(frame) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            if (!seen.Add(frame) || frame == page) continue;
            string embedSite = CamListingSite(frame) ??
                (frame.Host == "camwhores.lol" || frame.Host == "www.camwhores.lol" ? "camwhores.lol" : null);
            if (!includeExternal && embedSite != domain) continue;
            if (embedSite != null && frame.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase) && CamVideoListing.IsMatch(frame.AbsolutePath))
            {
                var (embed, markup) = await ReadPublicVideoPost(frame, embedSite, token);
                if (markup != null) await AddListingMedia(embed, markup, embedSite);
            }
            else if (includeExternal)
            {
                var published = await DiscoverByse(frame, destination, token) ??
                    await DiscoverPublicVideoPost(frame, destination, token);
                if (published != null) package.Files.AddRange(published.Files.Where(file => seen.Add(file.Url)));
            }
        }
        return package.Files.Count > 0 ? package : null;

        async Task AddListingMedia(Uri referrer, string markup, string provider)
        {
            int first = package.Files.Count;
            await AddPublicPostMedia(package, referrer, markup, provider, seen, token);
            foreach (var file in package.Files.Skip(first))
            {
                if (file.Hls == null)
                    file.SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = referrer.AbsoluteUri };
                else
                    file.Hls = file.Hls with { Referrer = referrer };
            }
        }
    }

    private async Task<DownloadFile> ResolveQueuedCamListing(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        string domain = CamListingSite(saved.Url);
        if (domain == null || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = CamVideoListing.IsMatch(saved.Url.AbsolutePath) ? saved.Url :
            CamListingSite(source) == domain && CamVideoListing.IsMatch(source.AbsolutePath) ? source : null;
        if (page == null) return null;
        var package = await DiscoverCamVideoListing(page, destination, null, token, includeExternal: false);
        return await MatchQueuedPublishedMedia(saved, package, address => IsPostVideoAddress(address, domain), token);
    }
}
