using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Zmags = "zmags.com";
    private static readonly Regex ZmagsPage = Route(@"/publication/[a-z0-9]+");
    private static readonly Regex ZoomRecording = Route(@"/rec/(?:play|share)/[a-z0-9_.-]+");
    private static readonly Regex ZincFile = Route(@"/(?<value>[a-z0-9]{12})(?:/file)?");
    private static readonly Regex ZincName = new(
        """<title>\s*Download File:\s*(?<value>[^<]+?)(?:\s*[—–]\s*ZincDrive)?\s*</title>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ZoomDownloadAddress = new(
        """["'](?:downloadUrl|downloadMp4Url)["']\s*:\s*(?<json>"(?:\\.|[^"\\])+?")""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ZDownloadAttribute = new(
        """(?:^|\s)download(?:\s|=|$)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string ZoomSite(Uri address) => IsPostVideoAddress(address, "zoom.us") ? "zoom.us" :
        IsPostVideoAddress(address, "zoom.com") ? "zoom.com" : null;

    private static string ZincSite(Uri address) => IsPostVideoAddress(address, "zincdrive.com") ? "zincdrive.com" :
        IsPostVideoAddress(address, "zdrive.to") ? "zdrive.to" : null;

    private static string ZPublicationProvider(Uri address) =>
        (IsPostVideoAddress(address, "viewer.zmags.com") && ZmagsPage.IsMatch(address.AbsolutePath)) ? Zmags :
        ZoomSite(address) is { } zoom && ZoomRecording.IsMatch(address.AbsolutePath) ? zoom :
        ZincSite(address) is { } zinc && ZincFile.IsMatch(address.AbsolutePath) ? zinc : null;

    private static bool IsZPublicationAsset(Uri address, string site)
    {
        if (!IsPublishedFileDelivery(address) || address.Scheme != "https" || ZPublicationProvider(address) != null) return false;
        if (site == Zmags)
            return IsPostVideoAddress(address, Zmags) && (FileNames.Extension(address.AbsolutePath).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ||
                address.AbsolutePath.StartsWith("/static/", StringComparison.OrdinalIgnoreCase) && address.AbsolutePath.IndexOf("_pdf_", StringComparison.OrdinalIgnoreCase) >= 0);
        if (site is "zoom.us" or "zoom.com")
            return ZoomSite(address) != null && (address.AbsolutePath.StartsWith("/rec/download/", StringComparison.OrdinalIgnoreCase) ||
                FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp4" or ".m4a" or ".vtt" or ".txt");
        return ZincSite(address) != null;
    }

    private async Task<(Uri Page, Uri Asset, string Name)> ReadZPublication(Uri source, string site, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), site, token);
        if (html == null || ZPublicationProvider(page) == null) return default;
        bool zinc = ZincSite(page) != null;
        string title = zinc ? FilePageValue(ZincName, html) : EGalleryTitle(page, html);
        if (title.Length == 0 && zinc) return default;
        var asset = ReadZPublicationLink(page, html, site);
        if (zinc && asset == null && !page.AbsolutePath.EndsWith("/file", StringComparison.OrdinalIgnoreCase))
        {
            var detail = new Uri(page, "/" + FilePageValue(ZincFile, page.AbsolutePath) + "/file");
            var (stage, body) = await ReadPublicVideoPost(detail, site, token);
            if (body != null)
            {
                asset = ReadZPublicationLink(stage, body, site);
                page = stage;
            }
        }
        string extension = site == Zmags ? ".pdf" : site is "zoom.us" or "zoom.com" ?
            (asset == null || FileNames.Extension(asset.AbsolutePath).Length == 0 ? ".mp4" : FileNames.Extension(asset.AbsolutePath)) : "";
        string name = title.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? title : title + extension;
        return (page, asset, FileNames.Safe(name));
    }

    private static Uri ReadZPublicationLink(Uri page, string html, string site)
    {
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = link.Groups["attributes"].Value;
            var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
            if (!IsZPublicationAsset(address, site)) continue;
            if (site == Zmags || site is ("zoom.us" or "zoom.com") &&
                address.AbsolutePath.StartsWith("/rec/download/", StringComparison.OrdinalIgnoreCase) ||
                ZDownloadAttribute.IsMatch(attrs))
                return address;
        }
        if (site is "zoom.us" or "zoom.com")
        {
            var data = ZoomDownloadAddress.Match(html).Groups["json"].Value;
            if (data.Length == 0) return null;
            try
            {
                var address = ReadMediaLink(page, ParseSProviderBody(data) as string);
                if (IsZPublicationAsset(address, site)) return address;
            }
            catch (InvalidDataException) { }
        }
        return null;
    }

    private async Task<Package> DiscoverZPublication(Uri source, string destination, CancellationToken token)
    {
        string site = ZPublicationProvider(source);
        if (site == null) return null;
        var (page, asset, name) = await ReadZPublication(source, site, token);
        if (page == null || asset == null && ZincSite(source) == null) return null;
        var package = new Package { Source = source, Name = name, Destination = destination };
        AddEGalleryFile(package, JPublicAddress(source), name);
        if (site == Zmags)
            package.Files.Last().HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenZPublication(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowBrowser = true)
    {
        string site = ZPublicationProvider(file.Url);
        var (page, asset, name) = await ReadZPublication(file.Url, site, token);
        if (page == null || name != file.Name) throw new IOException("The provider did not renew the selected file.");
        if (asset == null && ZincSite(file.Url) != null && allowBrowser && RequestBrowserLink != null)
        {
            var (published, _) = await RequestBrowserLink(file.Url, token);
            if (IsZPublicationAsset(published, site)) asset = published;
        }
        if (asset == null) throw new IOException("The provider did not publish a download for this file.");
        return await OpenAdditionalUFile(file, page, asset, target => IsZPublicationAsset(target, site), site == Zmags ? null : range, token);
    }
}
