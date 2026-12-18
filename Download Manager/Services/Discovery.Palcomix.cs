using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Palcomix = "palcomix.com";
    private static readonly Regex PalcomixPage = new(@"\A/(?<gallery>[^/]+)/imagepages/image(?<number>[0-9]{1,10})\.html\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PalcomixImageTags = new(@"<img\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase,
        TimeSpan.FromSeconds(1));

    private static Match PalcomixSelection(Uri address) =>
        IsPostVideoAddress(address, Palcomix) ? PalcomixPage.Match(address.AbsolutePath) : null;

    private static bool IsPalcomixImage(Uri address, string gallery) =>
        IsPostVideoAddress(address, Palcomix) &&
        address.AbsolutePath.StartsWith("/" + gallery + "/images/page", StringComparison.OrdinalIgnoreCase) &&
        FileNames.Category(address.AbsolutePath) == FileCategory.Images;

    private async Task<(Uri Page, Uri Image)> ReadPalcomixImage(Uri address, CancellationToken token)
    {
        var selection = PalcomixSelection(address);
        using var response = await GetFollowing(address, token, (_, target) =>
        {
            if (PalcomixSelection(target)?.Success != true ||
                !string.Equals(address.AbsolutePath, target.AbsolutePath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Palcomix redirected outside the selected image page.");
        });
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new FileNotFoundException("Palcomix no longer has this image page.");
        if (!response.IsSuccessStatusCode) throw new IOException($"Palcomix returned HTTP {(int)response.StatusCode}.");

        Uri page = response.RequestMessage.RequestUri;
        string gallery = selection.Groups["gallery"].Value;
        string html = await ReadText(response.Content, token);
        var published = PalcomixImageTags.Matches(html).Cast<Match>()
            .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attributes"].Value, "src")))
            .FirstOrDefault(image => IsPalcomixImage(image, gallery));
        string number = selection.Groups["number"].Value.TrimStart('0').PadLeft(2, '0');
        return (page, published ?? new Uri(page, "../images/page" + number + ".jpg"));
    }

    private async Task<Package> DiscoverPalcomix(Uri source, string destination, CancellationToken token)
    {
        var selection = PalcomixSelection(source);
        if (selection?.Success != true) return null;
        var (page, image) = await ReadPalcomixImage(source, token);
        string gallery = Uri.UnescapeDataString(selection.Groups["gallery"].Value);
        string number = selection.Groups["number"].Value;
        string name = FileNames.Safe(gallery + " - image" + number + FileNames.Extension(image.AbsolutePath));
        var package = new Package { Source = page, Name = FileNames.Safe(gallery), Destination = destination };
        AddEGalleryFile(package, page, name, null);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumChunks: 1, ProbeRanges: false);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedPalcomix(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool IsPage(Uri address) => PalcomixSelection(address)?.Success == true;
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverPalcomix(page, destination, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenPalcomixImage(file, cancellation, range), token,
            !IsPage(saved.Url) && IsPalcomixImage(saved.Url, PalcomixSelection(page).Groups["gallery"].Value) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenPalcomixImage(DownloadFile file, CancellationToken token,
        Action<HttpRequestMessage, Uri> range = null)
    {
        var (page, image) = await ReadPalcomixImage(file.Url, token);
        string gallery = PalcomixSelection(page).Groups["gallery"].Value;
        var response = await GetFollowing(image, token, (request, target) =>
        {
            if (!IsPalcomixImage(target, gallery))
                throw new InvalidDataException("Palcomix redirected outside the selected gallery.");
            request.Headers.Referrer = page;
            range?.Invoke(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Palcomix returned a page instead of the requested image.");
        }
        return response;
    }
}
