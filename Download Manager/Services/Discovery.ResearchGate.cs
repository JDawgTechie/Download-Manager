using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string ResearchGate = "researchgate.net";
    private static readonly Regex ResearchGatePage = Route(@"/(?:publication/[0-9]+_[a-z0-9_-]+|figure/[a-z0-9_-]+_[0-9]+)");
    private static readonly Regex ResearchGateFile = new(
        """["']downloadLink["']\s*:\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsResearchGatePage(Uri source) => IsPostVideoAddress(source, ResearchGate) && ResearchGatePage.IsMatch(source.AbsolutePath);

    private async Task<(Uri Page, Uri Media, string Title)> ReadResearchGate(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), ResearchGate, token);
        if (html == null) return default;
        bool figure = page.AbsolutePath.StartsWith("/figure/", StringComparison.OrdinalIgnoreCase);
        Uri target = null;
        foreach (Match tag in PVideoMetaTag.Matches(html))
        {
            string attrs = tag.Groups["attrs"].Value;
            if (figure ? ReadHtmlAttribute(attrs, "property") != "og:image" : ReadHtmlAttribute(attrs, "name") != "citation_pdf_url")
                continue;
            target = ReadMediaLink(page, ReadHtmlAttribute(attrs, "content"));
            if (IsPublishedFileDelivery(target)) break;
        }
        if (!figure && !IsPublishedFileDelivery(target))
            target = ReadMediaLink(page, FilePageValue(ResearchGateFile, html).Replace(@"\/", "/"));
        return IsPublishedFileDelivery(target) ? (page, target, EGalleryTitle(page, html)) : default;
    }

    private async Task<Package> DiscoverResearchGate(Uri source, string destination, CancellationToken token)
    {
        var (page, media, title) = await ReadResearchGate(source, token);
        if (media == null) return null;
        var package = new Package { Source = page, Name = title, Destination = destination };
        string extension = FileNames.Extension(media.AbsolutePath);
        if (extension.Length == 0) extension = page.AbsolutePath.StartsWith("/figure/", StringComparison.OrdinalIgnoreCase) ? ".jpg" : ".pdf";
        AddEGalleryFile(package, page, title.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? title : title + extension);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenResearchGate(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _) = await ReadResearchGate(file.Url, token);
        if (media == null) throw new IOException("ResearchGate did not publish a downloadable file.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedResearchGate(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null || saved.Hls != null) return null;
        var page = IsResearchGatePage(saved.Url) ? saved.Url : IsResearchGatePage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverResearchGate(page, destination, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), OpenResearchGate, token,
            !IsResearchGatePage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}
