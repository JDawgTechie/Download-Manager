using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string XImageSharing = "ximagesharing.com";
    private static readonly Regex XImagePage = Route(@"/(?:[a-z0-9]{12}(?:/[^/]+)?|(?:img-|i/)[a-z0-9]{12}(?:\.html)?)");
    private static readonly Regex XImageElement = new("""<img\b(?<attrs>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static bool IsXImageSharing(Uri source) => IsPostVideoAddress(source, XImageSharing) && XImagePage.IsMatch(source.AbsolutePath);
    private static bool IsXImageDelivery(Uri address) => IsPublishedFileDelivery(address) && IsPostVideoAddress(address, XImageSharing) &&
        !IsXImageSharing(address) && FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp";

    private async Task<(Uri Page, Uri Image)> ReadXImageSharing(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), XImageSharing, token);
        if (html == null) return default;
        foreach (Match match in XImageElement.Matches(html))
        {
            string attrs = match.Groups["attrs"].Value;
            if (ReadHtmlAttribute(attrs, "id") is not ("image" or "img" or "main-image") &&
                !ReadHtmlAttribute(attrs, "class").Split(' ').Contains("img-responsive")) continue;
            var image = ReadMediaLink(page, ReadHtmlAttribute(attrs, "src"));
            if (IsXImageDelivery(image)) return (page, image);
        }
        var published = SMediaCandidates(page, html, true, false).Select(item => item.Address).FirstOrDefault(IsXImageDelivery);
        return (page, published);
    }

    private async Task<Package> DiscoverXImageSharing(Uri source, string destination, CancellationToken token)
    {
        if (!IsXImageSharing(source)) return null;
        var (page, image) = await ReadXImageSharing(source, token);
        if (image == null) return null;
        string name = FileNames.Safe(Uri.UnescapeDataString(image.Segments.Last()));
        var package = new Package { Source = source, Destination = destination, Name = name };
        AddEGalleryFile(package, page, name);
        package.Files.Last().HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenXImageSharing(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, image) = await ReadXImageSharing(file.Url, token);
        if (image == null || FileNames.Safe(Uri.UnescapeDataString(image.Segments.Last())) != file.Name)
            throw new IOException("XImageSharing did not renew the selected image.");
        return await OpenAdditionalUFile(file, page, image, IsXImageDelivery, range, token);
    }
}
