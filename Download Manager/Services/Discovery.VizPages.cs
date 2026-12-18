using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex VizReader = Route(@"/(?:read/)?[^/]+/[^/]+/(?:chapter|issue|product|manga/product(?:/digital)?|promo)/(?<value>[0-9]+)");
    private static readonly Regex VizPageCount = new(@"\b(?:var|const|let)\s+pages\s*=\s*(?<value>[0-9]+)\s*;",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VizPageUrl = new("""(?<value>https://[a-zA-Z0-9.:/-]+[^<>"'\s]*\.(?:jpe?g|png|webp)(?:\?[^<>"'\s]+)?)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VizLegacyPage = Route(@"/(?<id>[0-9]{1,18})_(?<page>[0-9]{1,4})_(?<request>[0-9]{1,4})");

    internal static bool IsVizReader(Uri address) => IsPostVideoAddress(address, Viz) && VizReader.IsMatch(address.AbsolutePath);

    private sealed record VizChapter(Uri Reader, string Id, string Title, int Pages, CookieContainer Session);

    private async Task<VizChapter> ReadVizChapter(Uri source, SavedAccount account, CancellationToken token)
    {
        if (!IsVizReader(source) || account != null && account is not { Enabled: true, Provider: Viz }) return null;
        var uri = new Uri(VizWeb, source.PathAndQuery);
        var jar = account == null ? new CookieContainer() : SCookies(account, VizWeb, Viz);
        if (account != null && jar.Count == 0) throw new IOException("Use the saved VIZ browser session to open this chapter.");
        var (page, html) = await ReadScopedMemberPage(VizWeb, uri, jar, token, siteName: Viz);
        if (!IsVizReader(page) || FilePageValue(VizReader, source.AbsolutePath) != FilePageValue(VizReader, page.AbsolutePath) ||
            ShareChallenge.IsMatch(html) ||
            html.IndexOf("not available in your country", StringComparison.OrdinalIgnoreCase) >= 0 ||
            html.IndexOf("available on our partner website", StringComparison.OrdinalIgnoreCase) >= 0 ||
            !int.TryParse(FilePageValue(VizPageCount, html), out int count) || count is < 1 or > 2000) return null;
        return new VizChapter(page, FilePageValue(VizReader, page.AbsolutePath), EGalleryTitle(page, html), count, jar);
    }

    private async Task<Uri> ReadVizPageAsset(VizChapter chapter, int page, CancellationToken token)
    {
        if (page < 0 || page >= chapter.Pages) return null;
        var address = new Uri(VizWeb, "manga/get_manga_url?manga_id=" + chapter.Id +
            "&page=" + page.ToString(CultureInfo.InvariantCulture) + "&device_id=3&loadermax=1");
        var (_, markup) = await ReadScopedMemberPage(VizWeb, address, chapter.Session, token, siteName: Viz,
            headers: request => request.Headers.Referrer = chapter.Reader);
        var data = ReadProviderJsonObject(markup);
        if (ArdFlag(data, "encrypted") || ArdFlag(data, "requires_subscription") ||
            string.Equals(Get(data, "data"), "no_auth", StringComparison.OrdinalIgnoreCase)) return null;
        string index = page.ToString(CultureInfo.InvariantCulture);
        if (Number(data, "page") is long reported && reported != page ||
            Number(data, "manga_id") is long chapterId && chapterId.ToString(CultureInfo.InvariantCulture) != chapter.Id) return null;
        var declared = new[] { Get(data, "image_url"), Get(data, "page_url"), Get(Map(data, "data"), "image_url") }
            .Select(value => ReadMediaLink(chapter.Reader, value)).Where(asset => IsSMediaDelivery(asset, true, false) &&
                FileNames.Category(asset.AbsolutePath) == FileCategory.Images).Distinct().ToArray();
        if (declared.Length > 0)
        {
            var exact = declared.Where(item => Path.GetFileNameWithoutExtension(item.AbsolutePath) == index).Take(2).ToArray();
            return exact.Length == 1 ? exact[0] : declared.Length == 1 ? declared[0] : null;
        }
        var candidates = VizPageUrl.Matches(WebUtility.HtmlDecode(markup.Replace("\\/", "/"))).Cast<Match>()
            .Select(match => ReadMediaLink(chapter.Reader, match.Groups["value"].Value)).Where(IsPublishedFileDelivery)
            .GroupBy(item => item.AbsoluteUri, StringComparer.Ordinal).Select(group => group.First()).ToArray();
        var matching = candidates.Where(item => Path.GetFileNameWithoutExtension(item.AbsolutePath) == index).Take(2).ToArray();
        return matching.Length == 1 ? matching[0] : candidates.Length == 1 ? candidates[0] : null;
    }

    private async Task<Package> DiscoverVizChapter(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var chapter = await ReadVizChapter(source, account, token);
        if (chapter == null || await ReadVizPageAsset(chapter, 0, token) == null) return null;
        var package = new Package { Source = chapter.Reader, Destination = destination, Name = chapter.Title, Account = account };
        for (int page = 0; page < chapter.Pages; page++)
        {
            var item = new UriBuilder(chapter.Reader) { Fragment = "viz-page=" + page.ToString(CultureInfo.InvariantCulture) }.Uri;
            AddEGalleryFile(package, item, chapter.Title + $" {page + 1:000}.jpg");
            BindFileToAccount(package.Files.Last(), account);
        }
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedVSocial(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account is not { Enabled: true } ||
            file.Dash != null || file.Hds != null) return null;
        try
        {
            if (file.EngineHost is (Viz or "vizcom") && file.Url?.Host == "vizdecrypted")
                return await ResolveLegacyVizPage(file, source, account, token);
            if (file.EngineHost == "vkontakterushorturls" && account == null && IsPostVideoAddress(source, VkShort))
            {
                var redirected = await DiscoverVkShort(source, destination, token);
                return await MatchQueuedSCollection(file, source, redirected, probeDirect: false, token);
            }
            bool IsPage(Uri address) => IsVizReader(address) || VkCanonical(address) != null || VscoCanonical(address) != null;
            var page = IsPage(file.Url) ? file.Url : IsPage(source) ? source : file.Url;
            if (file.EngineHost is Vk or "vkontakteru")
            {
                bool IsVkItem(Uri address) => VkItemIdentity(address) != null;
                var retained = ReadQueuedStreamPages(file, source, IsVkItem)
                    .Concat(ReadQueuedDescriptorPages(file, IsVkItem))
                    .GroupBy(VkItemIdentity, StringComparer.Ordinal).Take(2).ToArray();
                if (retained.Length > 1) return null;
                if (retained.Length == 1) page = retained[0].First();
                else if (!IsVkAsset(page)) return null;
            }
            Package package;
            if (IsVizReader(page)) package = await DiscoverVizChapter(page, destination, account, token);
            else if (VkCanonical(page) != null) package = await DiscoverVkMedia(page, destination, account, token);
            else if (VscoCanonical(page) != null) package = await DiscoverVscoItem(page, destination, account, token);
            else package = account == null && (IsVkAsset(page) || IsVscoAsset(page)) ?
                await DiscoverVSocialAsset(page, destination, token) : null;
            if (package == null) return null;
            if (file.Hls != null || file.Size is not > 0 && package.Files.Any(item => item.Hls != null))
                return MatchQueuedHlsVariant(file, package);
            var matches = package.Files.Where(item => !item.HasSegmentedMedia &&
                string.Equals(item.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
                (page != file.Url || file.Url.Fragment.Length == 0 || item.Url.Fragment == file.Url.Fragment)).Take(2).ToArray();
            if (matches.Length != 1) return null;
            var current = matches[0];
            current.RelativeFolder = file.RelativeFolder;
            if (page == file.Url &&
                RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file)) is { } restored) return restored;
            return await ProbeQueuedFile(file, current, (item, range, cancel) =>
                IsVizReader(page) ? OpenVizPage(item, account, range, cancel) :
                VkCanonical(page) != null || IsVkAsset(page) ? OpenVkMedia(item, account, range, cancel) :
                OpenVscoItem(item, account, range, cancel), token,
                page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or ArgumentException)
        {
            return null;
        }
    }

    private async Task<DownloadFile> ResolveLegacyVizPage(DownloadFile saved, Uri source, SavedAccount account, CancellationToken token)
    {
        var legacy = VizLegacyPage.Match(saved.Url.AbsolutePath);
        if (!legacy.Success || !int.TryParse(legacy.Groups["page"].Value, out int page) ||
            !string.Equals(FileNames.Extension(saved.Name), ".jpg", StringComparison.OrdinalIgnoreCase)) return null;
        var chapters = ReadQueuedStreamPages(saved, source, IsVizReader)
            .Concat(ReadQueuedDescriptorPages(saved, IsVizReader))
            .GroupBy(address => FilePageValue(VizReader, address.AbsolutePath), StringComparer.Ordinal).Take(2).ToArray();
        if (chapters.Length != 1 || chapters[0].Key != legacy.Groups["id"].Value) return null;
        var chapter = await ReadVizChapter(chapters[0].First(), account, token);
        if (chapter == null || chapter.Id != legacy.Groups["id"].Value || await ReadVizPageAsset(chapter, page, token) == null) return null;
        var current = new DownloadFile
        {
            Url = new UriBuilder(chapter.Reader) { Fragment = "viz-page=" + page.ToString(CultureInfo.InvariantCulture) }.Uri,
            Name = saved.Name, Category = FileCategory.Images, RelativeFolder = saved.RelativeFolder
        };
        BindFileToAccount(current, account);
        if (saved.Size is > 0 && !saved.HasEstimatedSize)
            return await ProbeQueuedFile(saved, current, (file, range, cancel) => OpenVizPage(file, account, range, cancel), token);
        current.Checksum = ReadQueuedChecksum(saved);
        return current;
    }

    private async Task<HttpResponseMessage> OpenVizPage(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account is not { Enabled: true, Provider: Viz })
            throw new IOException("Select the saved VIZ account for this chapter.");
        var chapter = await ReadVizChapter(file.Url, file.RequiresAccount ? account : null, token);
        string page = HttpUtility.ParseQueryString(file.Url.Fragment.TrimStart('#'))["viz-page"];
        if (chapter == null || !int.TryParse(page, out int index)) throw new IOException("The saved page is no longer available.");
        var asset = await ReadVizPageAsset(chapter, index, token);
        if (asset == null) throw new IOException("VIZ did not publish the selected image.");
        var response = await OpenAdditionalUFile(file, chapter.Reader, asset, address =>
            IsPublishedFileDelivery(address) && (IsHost(address, asset.Host) || IsHost(address, Viz)) &&
            IsSMediaDelivery(address, true, false), range, token);
        return RequireSavedDeliverySize(response, file, "VIZ");
    }
}
