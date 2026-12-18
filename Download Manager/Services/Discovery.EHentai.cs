using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string EHentai = "e-hentai.org";
    internal const string ExHentai = "exhentai.org";
    private static readonly Regex EhGalleryPath = new(@"\A/(?<mode>g|mpv)/(?<id>[0-9]{1,18})/(?<key>[a-f0-9]{10})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex EhImagePath = new(@"\A/s/[a-f0-9]{10}/(?<id>[0-9]{1,18})-(?<number>[0-9]{1,8})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex EhViewerList = new(@"\bimagelist\s*=\s*(?<list>\[\s*\{.*?\}\s*\])", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex EhTags = new(@"<img\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex EhLegacyArchive = new(
        @"\Aehentaiarchive://(?<id>[0-9]{1,18})/(?<key>[a-f0-9]{10})/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly ConditionalWeakTable<DownloadFile, EhArchiveDelivery> ehArchiveDeliveries = new();

    private sealed class EhArchiveDelivery
    {
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal Uri Address { get; set; }
    }

    private static bool IsEhPage(Uri address) => address is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        address.Host is EHentai or ExHentai or "g.e-hentai.org" or "www.e-hentai.org" or "www.exhentai.org";

    private static bool IsEhImageMedia(Uri uri) => uri is { Scheme: "https" } && IsDebridPublicLink(uri) &&
        (IsEhPage(uri) || IsHost(uri, "ehgt.org") || IsHost(uri, "hath.network") || IsHost(uri, "hathcdn.org")) &&
        uri.AbsolutePath is not ("/img/509.gif" or "/g/509.gif");

    private static string EhSession(SavedAccount account, Uri target) => account?.Enabled == true && account.Provider == EHentai && IsEhPage(target)
        ? ReadSiteCookieHeader(account.Secret(), IsHost(target, EHentai) ? EHentai : ExHentai, target.Host) : null;

    private static void ApplyEhHeaders(HttpRequestMessage request, Uri target, Uri page, SavedAccount account)
    {
        if (target.Host == page.Host && EhSession(account, target) is { } cookie)
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (target.Host != page.Host) request.Headers.Referrer = new Uri(page.GetLeftPart(UriPartial.Authority) + "/");
    }

    private async Task<(Uri Page, string Html)> ReadEhPage(Uri page, SavedAccount account, CancellationToken token)
    {
        using var response = await GetFollowing(page, token, (request, target) =>
        {
            if (!IsEhPage(target)) throw new InvalidDataException("The gallery redirected outside its site.");
            ApplyEhHeaders(request, target, page, account);
        });
        if (!response.IsSuccessStatusCode) return default;
        return (response.RequestMessage.RequestUri, await ReadText(response.Content, token));
    }

    private async Task CheckEhAccount(SavedAccount account, CancellationToken token)
    {
        var profile = new Uri("https://e-hentai.org/uconfig.php");
        if (EhSession(account, profile) == null) throw new IOException("Enter the gallery site session cookies from your browser.");
        var (_, html) = await ReadEhPage(profile, account, token);
        if (string.IsNullOrWhiteSpace(html) || !Regex.IsMatch(html, """\b(?:act=Login&CODE=03|logout(?:\.php|=)|uconfig\.php[^>]*method\s*=\s*["']post)""",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            throw new IOException("The gallery site did not confirm the saved session.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Package> DiscoverEhGallery(Uri address, string destination, SavedAccount account, CancellationToken token)
    {
        if (address is not { IsAbsoluteUri: true } || !IsWeb(address)) return null;
        var source = address.Scheme == "https" ? address : new UriBuilder(address) { Scheme = "https", Port = address.IsDefaultPort ? -1 : address.Port }.Uri;
        if (!IsEhPage(source) || account != null && (!account.Enabled || account.Provider != EHentai)) return null;
        var gallery = EhGalleryPath.Match(source.AbsolutePath);
        var individual = EhImagePath.Match(source.AbsolutePath);
        if (!gallery.Success && !individual.Success) return null;
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (individual.Success)
        {
            var (image, name) = await ReadEhImage(source, account, token);
            if (image == null) return null;
            package.Name = name;
            package.Files.Add(CreateEhImage(source, name, account));
            return package;
        }

        string id = gallery.Groups["id"].Value;
        var queue = new Queue<Uri>();
        var pages = new HashSet<Uri>();
        var images = new SortedDictionary<int, (Uri Address, string Name)>();
        queue.Enqueue(new UriBuilder(source) { Fragment = "" }.Uri);
        while (queue.Count > 0 && pages.Count < 500)
        {
            var next = queue.Dequeue();
            if (!pages.Add(next)) continue;
            var (page, html) = await ReadEhPage(next, account, token);
            if (string.IsNullOrWhiteSpace(html)) continue;
            var currentGallery = EhGalleryPath.Match(page.AbsolutePath);
            if (!currentGallery.Success || currentGallery.Groups["id"].Value != id ||
                currentGallery.Groups["key"].Value != gallery.Groups["key"].Value) continue;
            package.Name ??= FileNames.Safe(WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim());
            string items = EhViewerList.Match(html).Groups["list"].Value;
            if (items.Length > 0 && DocumentData("{\"items\":" + items + "}") is { } list)
            {
                int index = 0;
                foreach (var item in ArdObjects(list, "items"))
                {
                    index++;
                    string key = Get(item, "k") ?? "";
                    string name = Get(item, "n");
                    if (key.Length != 10 || !key.All(Uri.IsHexDigit) || string.IsNullOrEmpty(name)) continue;
                    images[index] = (new Uri(page, $"/s/{key}/{id}-{index}"), FileNames.Safe(name));
                }
            }
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (!Uri.TryCreate(page, href, out var target) || !IsEhPage(target) || target.Host != page.Host) continue;
                var picture = EhImagePath.Match(target.AbsolutePath);
                if (picture.Success && picture.Groups["id"].Value == id && int.TryParse(picture.Groups["number"].Value, out int number) &&
                    (!images.TryGetValue(number, out var existing) || existing.Name == null))
                    images[number] = (target, null);
                if (target.AbsolutePath.TrimEnd('/') != page.AbsolutePath.TrimEnd('/') || target.Fragment.Length != 0) continue;
                if (int.TryParse(HttpUtility.ParseQueryString(target.Query)["p"], out int offset) && offset is >= 0 and < 500 && !pages.Contains(target))
                    queue.Enqueue(target);
            }
        }
        int? selected = int.TryParse(source.Fragment.Replace("#page", ""), out int imageIndex) ? imageIndex : null;
        foreach (var image in images)
        {
            if (selected.HasValue && selected != image.Key) continue;
            if (selected.HasValue)
            {
                var (media, name) = await ReadEhImage(image.Value.Address, account, token);
                if (media == null) continue;
                package.Files.Add(CreateEhImage(image.Value.Address, name, account));
            }
            else package.Files.Add(CreateEhImage(image.Value.Address, image.Value.Name ?? $"{id}-{image.Key:D4}.jpg", account));
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static DownloadFile CreateEhImage(Uri page, string name, SavedAccount account) => new()
    {
        Url = page, Name = name, Category = FileCategory.Images, EhImage = true, EhAccountName = account?.Name,
        RequiresAccount = account != null, HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 1)
    };

    private async Task<(Uri Image, string Name)> ReadEhImage(Uri address, SavedAccount account, CancellationToken token)
    {
        var (page, html) = await ReadEhPage(address, account, token);
        if (string.IsNullOrEmpty(html)) return default;
        var expected = EhImagePath.Match(address.AbsolutePath);
        var resolved = EhImagePath.Match(page.AbsolutePath);
        if (!resolved.Success || resolved.Groups["id"].Value != expected.Groups["id"].Value ||
            resolved.Groups["number"].Value != expected.Groups["number"].Value) return default;
        Uri display = null;
        foreach (Match element in EhTags.Matches(html))
        {
            string attrs = element.Groups["attrs"].Value;
            if (ReadHtmlAttribute(attrs, "id") != "img") continue;
            string src = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "src"));
            if (Uri.TryCreate(page, src, out var image) && IsEhImageMedia(image)) display = image;
            break;
        }
        string name = display == null ? null : FileNames.Safe(Uri.UnescapeDataString(display.Segments.Last()));
        if (account != null && name != null)
        {
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (Uri.TryCreate(page, href, out var original) && IsEhPage(original) && original.Host == page.Host &&
                    (original.AbsolutePath == "/fullimg.php" || original.AbsolutePath.StartsWith("/fullimg/", StringComparison.Ordinal)))
                    return (original, name);
            }
        }
        return (display, name);
    }

    private async Task<HttpResponseMessage> OpenEhImage(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (!IsEhPage(file.Url) || file.RequiresAccount &&
            (EhSession(account, file.Url) == null || !string.Equals(file.EhAccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The selected gallery session or saved image is unavailable.");
        if (file.RequiresAccount && file.Url.Fragment == "#archive" && EhGalleryPath.IsMatch(file.Url.AbsolutePath))
            return await OpenEhArchive(file, range, token);
        if (!EhImagePath.IsMatch(file.Url.AbsolutePath)) throw new IOException("The saved gallery image address is invalid.");
        var (image, _) = await ReadEhImage(file.Url, file.RequiresAccount ? account : null, token);
        if (image == null) throw new IOException("The gallery did not return an image.");
        return await SendEhImage(file, image, file.RequiresAccount ? account : null, range, token);
    }

    private static bool IsEhArchiveDelivery(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (IsHost(address, EHentai) || IsHost(address, ExHentai) || IsHost(address, "hath.network") || IsHost(address, "hathcdn.org"));

    private async Task<HttpResponseMessage> OpenEhArchive(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (RequestBrowserLink == null) throw new IOException("Open the gallery in your browser and use Archive Download.");
        var page = new UriBuilder(file.Url) { Fragment = "" }.Uri;
        var delivery = ehArchiveDeliveries.GetValue(file, _ => new EhArchiveDelivery());
        await delivery.Gate.WaitAsync(token);
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (delivery.Address == null)
                {
                    var (selected, _) = await RequestBrowserLink(page, token);
                    token.ThrowIfCancellationRequested();
                    if (!IsEhArchiveDelivery(selected)) throw new IOException("Paste the archive download link from the gallery.");
                    var metadata = await DiscoverHttpAttachment(page, selected, "", token, IsEhArchiveDelivery,
                        getOnUnsupportedHead: true);
                    var archive = metadata?.Files.SingleOrDefault();
                    if (archive?.Size != file.Size || !string.Equals(archive.Name, file.Name, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Select the original archive with the saved name and size.");
                    delivery.Address = selected;
                }
                var response = await GetFollowing(delivery.Address, token, (request, target) =>
                {
                    if (!IsEhArchiveDelivery(target)) throw new InvalidDataException("The archive redirected outside its download service.");
                    range(request, target);
                });
                if (attempt == 0 && response.StatusCode is (HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone))
                {
                    response.Dispose();
                    delivery.Address = null;
                    continue;
                }
                if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
                {
                    using (response) throw new IOException("The gallery returned a page instead of the archive.");
                }
                return RequireSavedDeliverySize(response, file, "Gallery archive");
            }
            throw new IOException("The gallery did not return an archive.");
        }
        finally { delivery.Gate.Release(); }
    }

    private async Task<HttpResponseMessage> SendEhImage(DownloadFile file, Uri image, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await GetFollowing(image, token, (request, target) =>
        {
            if (!IsEhImageMedia(target)) throw new InvalidDataException("The image redirected outside its file service.");
            ApplyEhHeaders(request, target, file.Url, account);
            range(request, target);
        });
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true)
        {
            using (response) throw new IOException("The gallery returned a page instead of an image.");
        }
        return RequireSavedDeliverySize(response, file, "E-Hentai");
    }

    private async Task<DownloadFile> ResolveQueuedEhImage(DownloadFile saved, Uri source, SavedAccount account,
        CancellationToken token)
    {
        if (saved.RequiresAccount && account == null || saved.FileAccount?.Matches(account) == false ||
            account != null && account is not { Enabled: true, Provider: EHentai } ||
            saved.EhAccountName is { } name && !string.Equals(name, account?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        string originalLink = Get(descriptor, "URL") ?? Get(descriptor, "url");
        Uri ToSecurePage(Uri address) => address is { Scheme: "http", IsDefaultPort: true }
            ? new UriBuilder(address) { Scheme = "https", Port = -1 }.Uri : address;
        var origins = ReadQueuedStreamPages(saved, source, address => IsEhPage(ToSecurePage(address)))
            .Append(DirectHttpAddress(originalLink)).Append(DirectHttpAddress(Get(properties, "gallery_url")))
            .Append(DirectHttpAddress(Get(descriptor, "gallery_url"))).Select(ToSecurePage)
            .Where(IsEhPage).ToArray();
        var archive = EhLegacyArchive.Match(saved.Url?.OriginalString ?? "");
        if (!archive.Success) archive = EhLegacyArchive.Match(originalLink ?? "");
        if (archive.Success)
        {
            if (account == null || RequestBrowserLink == null || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
            var matchingGalleries = origins.Where(address =>
                EhGalleryPath.Match(address.AbsolutePath) is { Success: true } match &&
                match.Groups["id"].Value == archive.Groups["id"].Value &&
                string.Equals(match.Groups["key"].Value, archive.Groups["key"].Value, StringComparison.OrdinalIgnoreCase)).ToArray();
            string host = saved.EngineHost == ExHentai ? ExHentai : EHentai;
            var gallery = matchingGalleries.FirstOrDefault(address => IsHost(address, host));
            if (gallery == null && matchingGalleries.Length > 0) gallery = matchingGalleries[0];
            if (gallery == null || !EhGalleryPath.Match(gallery.AbsolutePath).Groups["mode"].Value.Equals("g", StringComparison.Ordinal))
                gallery = new Uri($"https://{gallery?.Host ?? host}/g/{archive.Groups["id"].Value}/{archive.Groups["key"].Value.ToLowerInvariant()}");
            if (EhSession(account, gallery) == null) return null;
            var selected = CreateEhImage(new UriBuilder(gallery) { Fragment = "archive", Query = "" }.Uri, saved.Name, account);
            selected.Category = saved.Category;
            selected.Size = saved.Size;
            selected.RelativeFolder = saved.RelativeFolder;
            return RestoreIdentifiedQueuedFile(saved, selected, ReadQueuedChecksum(saved));
        }
        var images = origins.Where(address => EhImagePath.IsMatch(address.AbsolutePath))
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        if (images.Length > 1) return null;
        var savedPage = ToSecurePage(saved.Url);
        var page = IsEhPage(savedPage) && EhImagePath.IsMatch(savedPage.AbsolutePath) ? savedPage :
            images.Length == 1 ? images[0].First() : null;
        if (page == null && images.Length == 0)
        {
            var viewers = origins.Where(address => EhGalleryPath.IsMatch(address.AbsolutePath) &&
                Regex.IsMatch(address.Fragment, @"\A#page[0-9]{1,8}\z", RegexOptions.CultureInvariant))
                .GroupBy(address => address.AbsolutePath.TrimEnd('/') + address.Fragment, StringComparer.Ordinal).Take(2).ToArray();
            if (viewers.Length == 1)
                page = (await DiscoverEhGallery(viewers[0].First(), "", account, token))?.Files.SingleOrDefault()?.Url;
        }
        if (page == null || account != null && EhSession(account, page) == null) return null;
        var (address, publishedName) = await ReadEhImage(page, account, token);
        if (address == null || IsEhImageMedia(saved.Url) && !EhImagePath.IsMatch(saved.Url.AbsolutePath) &&
            saved.Url.GetLeftPart(UriPartial.Path) != address.GetLeftPart(UriPartial.Path)) return null;
        var current = CreateEhImage(page, saved.Name, account);
        using var response = await SendEhImage(current, address, account, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        var headers = response.Content.Headers;
        if (headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))) return null;
        long? length = response.StatusCode switch
        {
            HttpStatusCode.PartialContent when headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } identity => identity.Length,
            HttpStatusCode.OK when headers.ContentRange == null => headers.ContentLength,
            _ => null
        };
        if (length is not > 0 || !saved.HasEstimatedSize && saved.Size.HasValue && saved.Size != length) return null;
        var disposition = response.Content.Headers.ContentDisposition;
        string filename = FileNames.Safe(disposition?.FileNameStar ?? disposition?.FileName?.Trim('"') ?? publishedName);
        var selection = EhImagePath.Match(page.AbsolutePath);
        string numberedName = $"{selection.Groups["id"].Value}-{int.Parse(selection.Groups["number"].Value):D4}.jpg";
        if (!string.Equals(saved.Name, filename, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(saved.Name, numberedName, StringComparison.OrdinalIgnoreCase)) return null;
        current.Size = length;
        current.RelativeFolder = saved.RelativeFolder;
        current.Checksum = ReadQueuedChecksum(saved);
        if (response.StatusCode == HttpStatusCode.OK)
            current.HttpPolicy = current.HttpPolicy with { Resume = false, ProbeRanges = false };
        return current;
    }
}
