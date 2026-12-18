using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static bool IsLegacyTurboVidPage(Uri source) => source is { Scheme: "http" } && AnonymousShareProvider(source) == TurboVid;

    private static bool IsTurboVidPublicMedia(Uri address) => IsDebridPublicLink(address) && IsHost(address, TurboVid) &&
        FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm" or ".flv";

    private static string TurboVidFileId(Uri page) => NShareEmbed.IsMatch(page.AbsolutePath) ?
        FilePageValue(NShareEmbed, page.AbsolutePath) : page.AbsolutePath.Trim('/').Split('/')[0];

    private async Task<(Uri Media, string Title)> ReadLegacyTurboVid(Uri source, CancellationToken token)
    {
        string id = TurboVidFileId(source);
        var (page, html) = await ReadScopedFilePage(source, target => AnonymousShareProvider(target) == TurboVid &&
            string.Equals(id, TurboVidFileId(target), StringComparison.Ordinal), token);
        if (html == null || ShareChallenge.IsMatch(html)) return default;
        var values = SMediaTag.Matches(html).Cast<Match>().Where(tag => tag.Groups["kind"].Value is "video" or "source")
            .Select(tag => ReadHtmlAttribute(tag.Groups["value"].Value, "src"))
            .Concat(SMediaScriptUrl.Matches(html).Cast<Match>().Select(SMediaJsValue));
        var media = values.Select(value => Uri.TryCreate(page, WebUtility.HtmlDecode(value), out var address) ? address : null)
            .Where(address => IsTurboVidPublicMedia(address) && (page.Scheme == "http" || address.Scheme == "https"))
            .OrderByDescending(address => address.Scheme == "https").FirstOrDefault();
        return (media, EGalleryTitle(page, html));
    }

    private async Task<Package> DiscoverLegacyTurboVid(Uri source, string destination, CancellationToken token)
    {
        var (media, title) = await ReadLegacyTurboVid(source, token);
        if (media == null) return null;
        string extension = FileNames.Extension(media.AbsolutePath);
        var package = new Package { Source = source, Name = title, Destination = destination };
        AddEGalleryFile(package, source, title.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? title : title + extension);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, true, 0);
        return package;
    }

    private async Task<HttpResponseMessage> OpenLegacyTurboVid(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var (media, _) = await ReadLegacyTurboVid(file.Url, token);
        if (media == null || !string.Equals(FileNames.Extension(file.Name), FileNames.Extension(media.AbsolutePath), StringComparison.OrdinalIgnoreCase))
            throw new IOException("TurboVid did not publish the selected video on its public player.");
        return await OpenLegacyPublicFile(file, media, target => IsTurboVidPublicMedia(target) &&
            target.Host == media.Host && target.AbsolutePath == media.AbsolutePath, range, token);
    }

    private async Task<DownloadFile> ResolveQueuedLegacyTurboVid(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia) return null;
        var pages = ReadQueuedStreamPages(saved, source, IsLegacyTurboVidPage)
            .Concat(ReadQueuedDescriptorPages(saved, IsLegacyTurboVidPage))
            .GroupBy(TurboVidFileId, StringComparer.Ordinal).Take(2).ToArray();
        if (pages.Length != 1) return null;
        var package = await DiscoverLegacyTurboVid(pages[0].First(), destination, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), OpenLegacyTurboVid, token,
            IsTurboVidPublicMedia(saved.Url) ? saved.Url : null);
    }
}
