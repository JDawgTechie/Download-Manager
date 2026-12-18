using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string LStorySite = "literotica.com";
    private const string LGallerySite = "luscious.net";
    private const string LStoryMarker = "#dm-literotica-html";
    private const string LGalleryAssetMarker = "#gallery-asset=";
    private static readonly string[] LTlDomains = { "link.tl", "lnkload.com", "lnk.parts", "lnk.news", "pubiza.com" };
    private static readonly Regex LShortPath = new(@"\A/[a-z0-9-]{4,}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LPastePath = new(@"\A/[a-z0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LLockPath = new(@"\A/container/[0-9]+/?\z");
    private static readonly Regex LRelayAnchor = new("""<a\b(?<attributes>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LRelayScript = new("""(?:top\.location\.href|\bredirectPage)\s*=\s*["'](?<url>https?://[^"'<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LRelayVerification = new("""display_go_form|inapp_go_form|captcha_circle\.php|g-recaptcha|h-captcha|cf-turnstile""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LPasteBody = new("""<div\b[^>]*class\s*=\s*["'][^"']*\bbase-block\b[^"']*["'][^>]*>(?<body>.*?)<footer\b""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex LContainerLinks = new("""\bwindow\.CNL_LINKS\s*=\s*(?<json>\[\s*(?:"(?:\\.|[^"\\])*"\s*(?:,\s*)?)*\])""",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex LStoryRoute = new(@"\A/s/(?<slug>[a-z0-9-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LStoryId = new("""["']?favorite_count["']?\s*:\s*[0-9]+\s*,\s*["']?id["']?\s*:\s*(?<id>[0-9]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LStoryTitle = new("""/c/[^"']+["'][^>]*>\s*(?<author>[^<]+)\s*</a>.*?>\s*(?<title>[^<]+)\s*</(?:div|span)>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex LGalleryAlbum = new(@"\A/albums/(?<slug>[a-z0-9_-]+)_(?<id>[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LGalleryItem = new(@"\A/(?:videos/[\w-]+|(?!albums/)[^?#]+/id/[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LGallerySource = new("""<source\b(?<attributes>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LGalleryHeight = new(@"(?<height>[0-9]{2,4})(?:p)?\.mp4$", RegexOptions.IgnoreCase);
    private static readonly Regex LGalleryZip = new("""["'](?<url>/download/r/[0-9]+/[0-9]+/?)["']""", RegexOptions.IgnoreCase);
    private const string LGalleryQuery = "query PictureListInsideAlbum($input: PictureListInput!) { picture { list(input: $input) { info { has_next_page total_pages } items { id url_to_video url_to_original thumbnails { height size url } } } } }";

    private static string LRelaySite(Uri address)
    {
        if (!IsPublishedFileDelivery(address)) return null;
        if (IsPostVideoAddress(address, "linkinpork.com") && address.AbsolutePath == "/" &&
            !string.IsNullOrWhiteSpace(HttpUtility.ParseQueryString(address.Query)["s"])) return "linkinpork.com";
        if (IsPostVideoAddress(address, "lnk.acb.im") && LPastePath.IsMatch(address.AbsolutePath)) return "lnk.acb.im";
        if (IsPostVideoAddress(address, "locknex.com") && LLockPath.IsMatch(address.AbsolutePath)) return "locknex.com";
        if (!LShortPath.IsMatch(address.AbsolutePath) || address.AbsolutePath.Trim('/').ToLowerInvariant() is
            "login" or "payout-rates" or "register") return null;
        return LTlDomains.FirstOrDefault(domain => IsPostVideoAddress(address, domain));
    }

    private async Task<DownloadFile> ResolveQueuedLRelay(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        string checksum = ReadQueuedChecksum(saved);
        if (saved.RequiresAccount || checksum == null && (saved.Size is not > 0 || saved.HasEstimatedSize)) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        bool IsTarget(Uri candidate) => IsPublishedFileDelivery(candidate) && LRelaySite(candidate) == null;
        var target = DirectHttpAddress(saved.Url?.OriginalString);
        if (!IsTarget(target))
        {
            var targets = ReadSavedCrawlerValues(descriptor, properties, "URL", "url").Select(DirectHttpAddress)
                .Where(IsTarget).Distinct().Take(2).ToArray();
            target = targets.Length == 1 ? targets[0] : null;
        }
        if (target == null) return null;
        bool IsRelay(Uri address) => LRelaySite(address) is { } site &&
            (saved.EngineHost == "locknexcom" ? site == "locknex.com" : LTlDomains.Contains(site));
        var pages = ReadQueuedStreamPages(saved, source, IsRelay).Concat(ReadQueuedDescriptorPages(saved, IsRelay))
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        if (pages.Length != 1) return null;
        foreach (var relay in pages[0].Distinct().Take(3))
        {
            var packages = await DiscoverLRelays(relay, destination, token, target, allowRefreshedTarget: checksum != null);
            var matches = packages?.SelectMany(package => package.Files)
                .Where(file => IsSameRelayTarget(file.Url, target, checksum != null)).Take(2).ToArray();
            if (matches?.Length != 1) continue;
            var selected = matches[0];
            selected.RelativeFolder = saved.RelativeFolder ?? selected.RelativeFolder;
            var restored = await RestorePublicListedFile(saved, selected, relay, address => address == selected.Url, token,
                allowUnknownSize: checksum != null);
            if (restored != null) return restored;
        }
        return null;
    }

    private static bool IsSameRelayTarget(Uri address, Uri saved, bool allowRefreshedTarget) =>
        IsPublishedFileDelivery(address) && (address.AbsoluteUri == saved.AbsoluteUri ||
            allowRefreshedTarget && address.GetLeftPart(UriPartial.Path) == saved.GetLeftPart(UriPartial.Path) &&
                address.Fragment == saved.Fragment);

    private async Task<IReadOnlyList<Package>> DiscoverLRelays(Uri source, string destination, CancellationToken token,
        Uri savedTarget = null, bool allowRefreshedTarget = false)
    {
        string site = LRelaySite(source);
        if (site == null) return null;
        Task<IReadOnlyList<Package>> ExpandTargets(IEnumerable<Uri> links)
        {
            var targets = links.Where(link => IsPublishedFileDelivery(link) && LRelaySite(link) == null);
            if (savedTarget == null) return DiscoverBundleTargets(targets, destination, token);
            var matches = targets.Where(link => IsSameRelayTarget(link, savedTarget, allowRefreshedTarget))
                .GroupBy(link => link.AbsoluteUri, StringComparer.Ordinal).Select(group => group.First()).ToArray();
            var selected = matches.FirstOrDefault(link => link.AbsoluteUri == savedTarget.AbsoluteUri) ??
                (matches.Length == 1 ? matches[0] : null);
            return selected == null ? Task.FromResult<IReadOnlyList<Package>>(null) :
                DiscoverBundleTargets(new[] { selected }, destination, token);
        }

        async Task<IReadOnlyList<Package>> BrowserTarget()
        {
            if (savedTarget != null || RequestBrowserLink == null || (site != "locknex.com" && !LTlDomains.Contains(site)))
                return null;
            var (target, _) = await RequestBrowserLink(source, token);
            return await ExpandTargets(new[] { target });
        }
        var page = JPublicAddress(source);
        if (site is "pubiza.com" or "lnk.parts") page = new UriBuilder(page) { Host = "link.tl" }.Uri;
        var visits = new HashSet<Uri>();
        bool readLinkPage = false;
        while (visits.Count < 8 && visits.Add(page))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, page);
            request.Headers.Referrer = visits.Count == 1 ? null : JPublicAddress(source);
            using var response = await SendForHeaders(request, token);
            var redirect = response.Headers.Location;
            if ((int)response.StatusCode is >= 300 and < 400 && redirect != null)
            {
                var next = ReadMediaLink(page, redirect.OriginalString);
                if (next == null) return null;
                if (LRelaySite(next) != null)
                {
                    page = next;
                    continue;
                }
                return await ExpandTargets(new[] { next });
            }
            if (!response.IsSuccessStatusCode) return null;
            string html = await ReadText(response.Content, token);
            if (LRelayVerification.IsMatch(html)) return await BrowserTarget();
            if (site == "lnk.acb.im")
            {
                string content = WebUtility.HtmlDecode(LPasteBody.Match(html).Groups["body"].Value);
                return await DiscoverBundleTargets(LinkListAddresses.Matches(content).Cast<Match>()
                    .Select(match => ReadMediaLink(page, match.Value)).Where(link => LRelaySite(link) == null), destination, token);
            }
            if (site == "locknex.com")
            {
                string json = LContainerLinks.Match(html).Groups["json"].Value;
                if (json.Length == 0) return await BrowserTarget();
                string[] values;
                try { values = new JavaScriptSerializer().Deserialize<string[]>(json); }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return await BrowserTarget(); }
                return await ExpandTargets((values ?? Array.Empty<string>()).Select(raw => ReadMediaLink(page, raw)));
            }

            var target = LRelayAnchor.Matches(html).Cast<Match>().Select(match => match.Groups["attributes"].Value)
                .Where(attributes => site == "linkinpork.com"
                    ? ReadHtmlAttribute(attributes, "class")?.Split(' ').Contains("dwnl-btn") == true
                    : ReadHtmlAttribute(attributes, "id") == "get_link_btn")
                .Select(attributes => ReadMediaLink(page, ReadHtmlAttribute(attributes, "href"))).FirstOrDefault(address => address != null);
            if (site != "linkinpork.com")
                target ??= ReadMediaLink(page, LRelayScript.Match(html).Groups["url"].Value);
            if (target != null)
            {
                if (LRelaySite(target) == null) return await ExpandTargets(new[] { target });
                page = target;
                continue;
            }
            if (readLinkPage || !LTlDomains.Contains(site)) return null;
            readLinkPage = true;
            page = new Uri(page, "/d" + page.AbsolutePath);
        }
        return null;
    }

    private static bool IsLStoryPage(Uri source) => IsPostVideoAddress(source, LStorySite) && LStoryRoute.IsMatch(source.AbsolutePath);
    private static bool IsLGalleryItem(Uri source) => IsPostVideoAddress(source, LGallerySite) && LGalleryItem.IsMatch(source.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedLReading(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var address = saved.Url;
        if (saved.EngineHost is LStorySite or "literoticacom")
        {
            var page = IsLStoryPage(address) ? address : IsLStoryPage(source) ? source : null;
            if (page == null) return null;
            var stories = await DiscoverLReadingAndGallery(page, destination, false, token);
            var story = stories?.SingleOrDefault()?.Files.SingleOrDefault();
            if (story == null || !string.Equals(saved.Name, story.Name, StringComparison.OrdinalIgnoreCase)) return null;
            if (saved.Size is > 0 && !saved.HasEstimatedSize)
            {
                using var document = await OpenLStory(story.Url, token);
                story.Size = document.Content.Headers.ContentLength;
            }
            return RestoreIdentifiedQueuedFile(saved, story, ReadQueuedChecksum(saved));
        }

        bool exactSize = saved.Size is > 0 && !saved.HasEstimatedSize;
        string checksum = ReadQueuedChecksum(saved);
        if (!exactSize && checksum == null) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var originalAddresses = ReadSavedCrawlerValues(descriptor, properties, "URL", "url").Select(DirectHttpAddress)
            .Where(IsPublishedFileDelivery).Distinct().Take(2).ToArray();
        var original = originalAddresses.Length == 1 ? originalAddresses[0] : null;
        if (!IsPublishedFileDelivery(address) && IsPublishedFileDelivery(original)) address = original;
        var itemPages = ReadQueuedStreamPages(saved, source, IsLGalleryItem).Concat(ReadQueuedDescriptorPages(saved, IsLGalleryItem))
            .GroupBy(page => page.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        if (itemPages.Length > 1) return null;
        var item = IsLGalleryItem(address) ? address : itemPages.SingleOrDefault()?.First();
        if (item != null)
        {
            string identity = item.Fragment.StartsWith(LGalleryAssetMarker, StringComparison.Ordinal) ?
                item.Fragment.Substring(LGalleryAssetMarker.Length) :
                IsPublishedFileDelivery(address) && !IsLGalleryItem(address) ? PublishedMediaIdentity(address) :
                original != null && !IsLGalleryItem(original) ? PublishedMediaIdentity(original) : null;
            if (!exactSize && identity == null) return null;
            var (page, published, title) = await ReadLGalleryItem(item, token, identity);
            if (published == null) return null;
            string extension = Path.GetExtension(published.AbsolutePath);
            string name = FileNames.Safe(title) + (extension.Length > 0 ? extension : ".mp4");
            var current = new DownloadFile
            {
                Url = new UriBuilder(page) { Fragment = LGalleryAssetMarker.Substring(1) + PublishedMediaIdentity(published) }.Uri,
                Name = name, Category = FileNames.Category(name)
            };
            return await ProbeQueuedFile(saved, current, OpenLGalleryItem, token, allowUnknownSize: checksum != null);
        }

        if (!IsPublishedFileDelivery(address)) return null;
        bool IsAlbum(Uri page) => IsPostVideoAddress(page, LGallerySite) && LGalleryAlbum.IsMatch(page.AbsolutePath);
        var albumPages = ReadQueuedStreamPages(saved, source, IsAlbum).Concat(ReadQueuedDescriptorPages(saved, IsAlbum)).ToArray();
        if (albumPages.Select(page => LGalleryAlbum.Match(page.AbsolutePath).Groups["id"].Value).Distinct().Count() != 1)
            return null;
        var albumPage = albumPages[0];
        var album = LGalleryAlbum.Match(albumPage.AbsolutePath);
        var packages = await DiscoverLGalleryAlbum(albumPage, album, destination, token, followMirrors: false, expectedAsset: address);
        var file = packages?.SelectMany(package => package.Files).SingleOrDefault(entry => entry.Url == address);
        if (file != null)
        {
            file.Name = saved.Name;
            file.Category = saved.Category;
            file.RelativeFolder = saved.RelativeFolder ?? file.RelativeFolder;
        }
        return await RestorePublicListedFile(saved, file, albumPage, target => target == address, token, allowUnknownSize: checksum != null);
    }

    private async Task<IReadOnlyList<Package>> DiscoverLReadingAndGallery(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (IsLStoryPage(source))
        {
            var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), LStorySite, token);
            if (html == null || !LStoryId.IsMatch(html)) return null;
            var label = LStoryTitle.Match(html);
            string title = label.Success
                ? WebUtility.HtmlDecode(label.Groups["author"].Value).Trim() + " - " + WebUtility.HtmlDecode(label.Groups["title"].Value).Trim()
                : LStoryRoute.Match(page.AbsolutePath).Groups["slug"].Value;
            var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title) };
            AddEGalleryFile(package, new UriBuilder(page) { Fragment = LStoryMarker.TrimStart('#') }.Uri, package.Name + ".html");
            package.Files[0].HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
            return new[] { package };
        }

        if (!IsPostVideoAddress(source, LGallerySite)) return null;
        if (IsLGalleryItem(source))
        {
            var (page, media, title) = await ReadLGalleryItem(source, token);
            if (media == null) return null;
            var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title) };
            string extension = Path.GetExtension(media.AbsolutePath);
            AddEGalleryFile(package, page, package.Name + (extension.Length > 0 ? extension : ".mp4"));
            return new[] { package };
        }
        var album = LGalleryAlbum.Match(source.AbsolutePath);
        if (!expand || !album.Success) return null;
        var albums = await DiscoverLGalleryAlbum(source, album, destination, token);
        if (albums?.Count > 0 || RequestBrowserLink == null) return albums;
        var (address, _) = await RequestBrowserLink(source, token);
        if (!IsPublishedFileDelivery(address) || address == source) return null;
        var headers = new Dictionary<string, string> { ["Referer"] = source.AbsoluteUri };
        var attachment = await DiscoverHttpAttachment(source, address, destination, token, IsPublishedFileDelivery,
            getOnUnsupportedHead: true, savedHeaders: headers, allowInline: true);
        if (attachment == null) return null;
        attachment.Files[0].SavedHttpHeaders = headers;
        return new[] { attachment };
    }

    private async Task<HttpResponseMessage> OpenLStory(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), LStorySite, token);
        string id = html == null ? "" : LStoryId.Match(html).Groups["id"].Value;
        if (id.Length == 0) throw new IOException("The story is no longer available.");
        var output = new StringBuilder("<!doctype html><meta charset=\"utf-8\"><title>Saved story</title>");
        long pages = 1;
        for (int index = 1; index <= pages; index++)
        {
            string query = Uri.EscapeDataString("{\"contentPage\":" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}");
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(page, "/api/3/stories/" + id + "?params=" + query));
            request.Headers.Referrer = page;
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) throw new IOException("The story service could not provide every page.");
            var document = Parse(await ReadText(response.Content, token));
            if (index == 1)
            {
                pages = Number(Map(document, "meta"), "pages_count") ?? 1;
                if (pages is < 1 or > 10000) throw new InvalidDataException("The story has an invalid page count.");
            }
            string data = Get(document, "pageText");
            if (string.IsNullOrWhiteSpace(data)) throw new InvalidDataException("A story page was empty.");
            output.Append("<p>***** Page ").Append(index).Append(" *****</p>").Append(data.Replace("\r\n", "<br />"));
        }
        var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(output.ToString())) };
        result.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html") { CharSet = "utf-8" };
        return result;
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadLGalleryItem(Uri source, CancellationToken token, string identity = null)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), LGallerySite, token);
        if (html == null || !IsLGalleryItem(page)) return default;
        var sources = LGallerySource.Matches(html).Cast<Match>().Select(match => match.Groups["attributes"].Value).ToArray();
        var media = sources.Select(attrs => ReadMediaLink(page, ReadHtmlAttribute(attrs, "src"))).Where(Matches)
            .OrderByDescending(address => int.TryParse(LGalleryHeight.Match(address.AbsolutePath).Groups["height"].Value, out int height) ? height : 0)
            .FirstOrDefault() ?? sources.Select(attrs => ReadHtmlAttribute(attrs, "srcset")?.Split(' ', ',').FirstOrDefault())
                .Select(value => ReadMediaLink(page, value)).FirstOrDefault(Matches);
        return (page, media, EGalleryTitle(page, html));

        bool Matches(Uri address) => address != null && (identity == null || PublishedMediaIdentity(address) == identity);
    }

    private async Task<HttpResponseMessage> OpenLGalleryItem(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string identity = file.Url.Fragment.StartsWith(LGalleryAssetMarker, StringComparison.Ordinal) ?
            file.Url.Fragment.Substring(LGalleryAssetMarker.Length) : null;
        var (_, media, _) = await ReadLGalleryItem(file.Url, token, identity);
        if (media == null) throw new IOException("The gallery no longer provides this file.");
        return await OpenKFileDelivery(file, media, range, token);
    }

    private async Task<IReadOnlyList<Package>> DiscoverLGalleryAlbum(Uri source, Match album, string destination, CancellationToken token,
        bool followMirrors = true, Uri expectedAsset = null)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), LGallerySite, token);
        if (html == null || LGalleryAlbum.Match(page.AbsolutePath).Groups["id"].Value != album.Groups["id"].Value) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(album.Groups["slug"].Value.Replace('-', ' ')) };
        var result = new List<Package> { package };
        var zip = ReadMediaLink(page, LGalleryZip.Match(html).Groups["url"].Value);
        if (zip != null && (expectedAsset == null || zip == expectedAsset))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, zip);
            request.Headers.Referrer = page;
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location != null)
            {
                var target = ReadMediaLink(zip, response.Headers.Location.OriginalString);
                if (followMirrors && target != null && !IsPostVideoAddress(target, LGallerySite))
                    result.AddRange(await DiscoverBundleTargets(new[] { target }, destination, token));
            }
            else if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/zip")
            {
                AddEGalleryFile(package, zip, package.Name + ".zip", response.Content.Headers.ContentLength);
                if (expectedAsset != null) return result;
            }
        }

        var seen = new HashSet<Uri>();
        var pictures = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 1; index <= 10000; index++)
        {
            string parameters = new JavaScriptSerializer().Serialize(new
            {
                input = new { filters = new[] { new { name = "album_id", value = album.Groups["id"].Value } },
                    display = "rating_all_time", items_per_page = 50, page = index }
            });
            var endpoint = new Uri("https://www.luscious.net/graphql/nobatch/?operationName=PictureListInsideAlbum&query=" +
                Uri.EscapeDataString(Uri.EscapeDataString(LGalleryQuery)) + "&variables=" + Uri.EscapeDataString(parameters));
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Referrer = page;
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) break;
            string json = (await ReadText(response.Content, token)).TrimStart();
            if (!json.StartsWith("{", StringComparison.Ordinal)) break;
            var list = Map(Map(Map(Parse(json), "data"), "picture"), "list");
            int previousCount = seen.Count;
            var items = ArdObjects(list, "items");
            if (items.Length == 0) break;
            int previousPictures = pictures.Count;
            foreach (var entry in items)
            {
                string id = Get(entry, "id");
                if (id != null) pictures.Add(id);
                var mediaLinks = ArdObjects(entry, "thumbnails").OrderByDescending(item => Get(item, "size") == "xMax")
                    .ThenByDescending(item => Number(item, "height") ?? 0).Select(item => Get(item, "url"))
                    .Prepend(Get(entry, "url_to_original")).Prepend(Get(entry, "url_to_video"))
                    .Select(raw => ReadMediaLink(page, raw)).Where(address => address != null);
                var media = expectedAsset == null ? mediaLinks.FirstOrDefault() : mediaLinks.FirstOrDefault(address => address == expectedAsset);
                if (media == null || !seen.Add(media)) continue;
                AddEGalleryFile(package, media);
                package.Files.Last().SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
                if (expectedAsset != null) return result;
            }
            var info = Map(list, "info");
            if (expectedAsset == null && seen.Count == previousCount ||
                expectedAsset != null && previousPictures > 0 && pictures.Count == previousPictures &&
                    items.All(entry => Get(entry, "id") != null) ||
                !KFileTrue(info, "has_next_page") && index >= (Number(info, "total_pages") ?? 0)) break;
        }
        return result.Where(item => item.Files.Count > 0).ToArray();
    }
}
