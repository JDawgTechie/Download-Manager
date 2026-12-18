using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex AhMeGalleryPath = new(
        @"\A/pics/gallery/(?<id>[0-9]{1,18})/[0-9]{1,18}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex AhMeImagePath = new(
        @"\A/work/[^/]+/(?<file>[^/]+\.jpg)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AhMeImages = new(
        @"<img\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AhMeHeading = new(
        @"<h2>\s*(?<title>[^<>]+)</h2>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsAhMeGallery(Uri address) => address != null && IsWeb(address) && address.IsDefaultPort &&
        address.UserInfo.Length == 0 && address.Host is ("ah-me.com" or "www.ah-me.com") &&
        AhMeGalleryPath.IsMatch(address.AbsolutePath);

    private static bool IsAhMeImageHost(Uri address) => address != null && IsWeb(address) && address.IsDefaultPort &&
        address.UserInfo.Length == 0 && IsHost(address, "ah-me.com");

    private static bool IsAhMeOriginal(Uri address) => IsAhMeImageHost(address) && address.Scheme == "https" &&
        address.AbsolutePath.StartsWith("/work/orig/", StringComparison.OrdinalIgnoreCase) &&
        AhMeImagePath.IsMatch(address.AbsolutePath);

    private async Task<Package> DiscoverAhMe(Uri source, string destination, CancellationToken token)
    {
        if (!IsAhMeGallery(source)) return null;
        string id = AhMeGalleryPath.Match(source.AbsolutePath).Groups["id"].Value;
        var secure = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var response = await GetFollowing(secure, token, (_, address) =>
        {
            if (address.Scheme != "https" || !IsAhMeGallery(address) ||
                AhMeGalleryPath.Match(address.AbsolutePath).Groups["id"].Value != id)
                throw new IOException("The site redirected outside the Ah-Me gallery.");
        });
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return null;
        var page = response.RequestMessage?.RequestUri ?? secure;
        string html = await ReadText(response.Content, token);
        string title = WebUtility.HtmlDecode(AhMeHeading.Match(html).Groups["title"].Value).Trim();
        var package = new Package { Source = page, Destination = destination, Name = title.Length == 0 ? "Ah-Me gallery " + id : title };
        var seen = new HashSet<Uri>();
        foreach (Match match in AhMeImages.Matches(html))
        {
            string attributes = match.Groups["attributes"].Value;
            string classes = ReadHtmlAttribute(attributes, "class");
            if (classes == null || !classes.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Contains("thumb", StringComparer.Ordinal))
                continue;
            var original = ReadAhMeOriginal(page, ReadHtmlAttribute(attributes, "src")) ??
                ReadAhMeOriginal(page, ReadHtmlAttribute(attributes, "data-src"));
            if (original != null && seen.Add(original))
            {
                string name = Uri.UnescapeDataString(original.Segments.Last());
                package.Files.Add(new DownloadFile { Url = original, Name = name, Category = FileCategory.Images });
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static Uri ReadAhMeOriginal(Uri page, string source)
    {
        if (string.IsNullOrWhiteSpace(source) || !Uri.TryCreate(page, WebUtility.HtmlDecode(source), out var thumbnail) ||
            !IsAhMeImageHost(thumbnail)) return null;
        var image = AhMeImagePath.Match(thumbnail.AbsolutePath);
        if (!image.Success) return null;
        string filename = image.Groups["file"].Value;
        if (Uri.UnescapeDataString(filename).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        return new UriBuilder(thumbnail) { Scheme = "https", Port = -1, Fragment = "", Path = "/work/orig/" + filename }.Uri;
    }
}
