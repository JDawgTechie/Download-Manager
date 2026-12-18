using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Exposure = "exposure.co";
    private static readonly Regex ExposureStory = new(@"\A/[-a-zA-Z0-9_]{1,128}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex ExposurePhoto = new(@"""asset_url""\s*:\s*""(?<url>https?://[^""\s]+)""", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private async Task<Package> DiscoverExposure(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Exposure) || source.Host is Exposure or "www.exposure.co" || !ExposureStory.IsMatch(source.AbsolutePath)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, Exposure, token);
        if (html == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match entry in ExposurePhoto.Matches(html.Replace(@"\/", "/").Replace(@"\u0026", "&")))
            AddImage(entry.Groups["url"].Value);
        foreach (Match meta in EasyuploadMeta.Matches(html))
        {
            string attributes = meta.Groups["attrs"].Value;
            if (ReadHtmlAttribute(attributes, "property") == "og:image") AddImage(ReadHtmlAttribute(attributes, "content"));
        }
        return package.Files.Count == 0 ? null : package;

        void AddImage(string raw)
        {
            if (raw.Length == 0 || !Uri.TryCreate(page, WebUtility.HtmlDecode(raw), out var address) || address.Scheme != "https" ||
                !IsDebridPublicLink(address) || !known.Add(address.GetLeftPart(UriPartial.Path))) return;
            string extension = FileNames.Category(address.AbsolutePath) == FileCategory.Images ? FileNames.Extension(address.AbsolutePath) : ".jpg";
            AddEGalleryFile(package, address, $"image_{package.Files.Count + 1:D3}" + extension);
        }
    }
}
