using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Hotpic = "hotpic.cc";
    private const string Hypem = "hypem.com";
    private static readonly Uri HideApi = new("https://api.hide.cx/");
    private static readonly Regex HideContainer = new(@"\A/(?:container|state)/(?<value>[a-f0-9-]{32,36})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HideLinkId = new(@"\A[a-z0-9_-]{1,100}\z", RegexOptions.IgnoreCase);
    private static readonly Regex HubCloudPage = new(@"\A/drive/[a-z0-9]{10,100}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HubCloudStep = new("""\bvar\s+url\s*=\s*["'](?<value>https://[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HubCloudPixel = new("""\bvar\s+pxl\s*=\s*["'](?<value>https://[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HubCloudSize = new(
        """\bFile Size\s*<i\b[^>]*>\s*(?<size>[0-9][^<]+)</i>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HypemTrack = new(@"\A/(?:track|item)/(?<value>[a-z0-9]{1,30})(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HypemTrackList = new("""<script[^>]+id=["']displayList-data["'][^>]*>\s*(?<value>.*?)\s*</script>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex HotpicPath = new(@"\A/(?<type>i|album)/[a-z0-9]{1,100}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HotpicTag = new("""<(?:a|button|img)\b(?<attributes>[^>]+)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<IReadOnlyList<Package>> DiscoverHideContainer(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "hide.cx")) return null;
        string id = FilePageValue(HideContainer, source.AbsolutePath);
        if (!Guid.TryParse(id, out Guid container)) return null;
        string path = "containers/" + container.ToString("D");
        var jar = new CookieContainer();
        var (status, data) = await ReadHideApi(path, null);
        if (status == HttpStatusCode.Forbidden && RequestAllsyncPassword != null)
        {
            string password = await RequestAllsyncPassword("hide.cx", token);
            if (string.IsNullOrEmpty(password)) return null;
            (status, data) = await ReadHideApi(path + "/unlock", password);
        }
        if (status == HttpStatusCode.Forbidden) throw new IOException("The Hide.cx container requires a valid password.");
        if (status == HttpStatusCode.NotFound) throw new FileNotFoundException("The Hide.cx container was not found.");
        var targets = new HashSet<Uri>();
        foreach (var item in ArdObjects(data, "links").Take(2000))
        {
            var address = ReadMediaLink(HideApi, Get(item, "hoster_url"));
            string key = Get(item, "id");
            if (address == null && HideLinkId.IsMatch(key ?? ""))
            {
                var (_, link) = await ReadHideApi(path + "/links/" + key, null);
                address = ReadMediaLink(HideApi, Get(link, "url"));
            }
            if (address != null && !IsHost(address, "hide.cx")) targets.Add(address);
        }
        var packages = await DiscoverBundleTargets(targets, destination, token);
        string title = Get(data, "name");
        if (!string.IsNullOrWhiteSpace(title))
            foreach (var package in packages) package.Name = FileNames.Safe(title);
        return packages;

        async Task<(HttpStatusCode Status, Dictionary<string, object> Data)> ReadHideApi(string resource, string password)
        {
            var address = new Uri(HideApi, resource);
            using var request = new HttpRequestMessage(password == null ? HttpMethod.Get : HttpMethod.Post, address);
            request.Headers.Accept.ParseAdd("application/json");
            string cookies = jar.GetCookieHeader(address);
            if (cookies.Length != 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
            if (password != null)
                request.Content = new StringContent(new JavaScriptSerializer().Serialize(new { password }), Encoding.UTF8, "application/json");
            using var response = await SendForHeaders(request, token);
            if (response.Headers.TryGetValues("Set-Cookie", out var updates))
                foreach (string update in updates)
                    try { jar.SetCookies(address, update); }
                    catch (CookieException) { }
            return (response.StatusCode, response.IsSuccessStatusCode ? Parse(await ReadText(response.Content, token)) :
                new Dictionary<string, object>());
        }
    }

    private static bool IsHubCloudDrive(Uri address) => IsPostVideoAddress(address, "hubcloud.foo") &&
        HubCloudPage.IsMatch(address.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverHubCloud(Uri source, string destination, CancellationToken token,
        bool includeMirrors = true, Uri savedDelivery = null)
    {
        if (!IsHubCloudDrive(source)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, "hubcloud.foo", token);
        if (html == null) return null;
        var next = ReadMediaLink(page, FilePageValue(HubCloudStep, html));
        if (next != null && next != page && (IsHost(next, "hubcloud.foo") || IsHost(next, "hubcdn.fans")))
            (page, html) = await ReadPublicVideoPost(next, next.Host, token);
        if (html == null) return null;
        string title = EGalleryTitle(page, html);
        long? estimatedSize = ParseDataHuSize(WebUtility.HtmlDecode(HubCloudSize.Match(html).Groups["size"].Value));
        var package = new Package { Source = source, Destination = destination, Name = title };
        var mirrors = new HashSet<Uri>();
        foreach (Match tag in AlphaEpisodeAnchors.Matches(html))
        {
            string attributes = tag.Groups["attributes"].Value;
            var link = ReadMediaLink(page, ReadHtmlAttribute(attributes, "href"));
            if (link == null || link == page) continue;
            if (ReadHtmlAttribute(attributes, "id") == "fsl" ||
                savedDelivery != null && link.Host == "gpdl.hubcdn.fans" && link.GetLeftPart(UriPartial.Path) ==
                    savedDelivery.GetLeftPart(UriPartial.Path))
            {
                AddEGalleryFile(package, link, title, estimatedSize);
                package.Files.Last().HasEstimatedSize = estimatedSize.HasValue;
                package.Files.Last().ProtectedHttpHeaders = ProtectSavedHttpRequest(link,
                    new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, null);
            }
            else if (link.Host == "gpdl.hubcdn.fans" || IsHost(link, "pixeldrain.com")) mirrors.Add(link);
        }
        var pixel = ReadMediaLink(page, FilePageValue(HubCloudPixel, html));
        if (pixel != null) mirrors.Add(pixel);
        var results = includeMirrors
            ? new List<Package>(await DiscoverBundleTargets(mirrors.Take(12), destination, token))
            : new List<Package>();
        if (package.Files.Count != 0) results.Insert(0, package);
        return results.Count > 0 ? results : null;
    }

    private async Task<DownloadFile> ResolveQueuedHubCloud(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.RequiresAccount || saved.FileAccount != null) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var retained = DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"));
        var original = DirectHttpAddress(saved.Url?.OriginalString);
        if (!IsPublishedFileDelivery(original) || IsHubCloudDrive(original)) original = retained;
        if (!IsPublishedFileDelivery(original) || IsHubCloudDrive(original)) return null;
        var pages = ReadQueuedStreamPages(saved, source, IsHubCloudDrive).Append(retained)
            .Concat(ReadQueuedDescriptorPages(saved, IsHubCloudDrive))
            .Append(DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink"))).Where(IsHubCloudDrive).ToArray();
        if (pages.Length == 0 || pages.Select(page => page.AbsolutePath.TrimEnd('/')).Distinct(StringComparer.Ordinal).Skip(1).Any())
            return null;
        var packages = await DiscoverHubCloud(pages[0], destination, token, includeMirrors: false, savedDelivery: original);
        var item = packages?.SelectMany(package => package.Files).Where(candidate => candidate.Url.Host == original.Host &&
            candidate.Url.AbsolutePath == original.AbsolutePath).Take(2).ToArray();
        if (item?.Length != 1) return null;
        var candidate = item[0];
        var referrer = pages[0];
        var (headers, _) = ReadSavedHttpRequest(candidate);
        if (headers?.TryGetValue("Referer", out string value) == true && DirectHttpAddress(value) is { } retainedReferrer)
            referrer = retainedReferrer;
        var current = await RestorePublicListedFile(saved, candidate, referrer, address =>
            address.Host == candidate.Url.Host && address.AbsolutePath == candidate.Url.AbsolutePath, token, allowUnknownSize: true);
        if (current != null) current.RelativeFolder = saved.RelativeFolder;
        return current;
    }

    private async Task<DownloadFile> ResolveQueuedHypem(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool IsTrack(Uri page) => IsPostVideoAddress(page, Hypem) && HypemTrack.IsMatch(page.AbsolutePath);
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = IsTrack(saved.Url) ? saved.Url : IsTrack(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverHypem(page, destination, token, followMirror: false);
        var current = packages?.SingleOrDefault()?.Files.SingleOrDefault();
        if (current == null || IsPublishedFileDelivery(saved.Url) && !IsTrack(saved.Url) &&
            (current.Url.Host != saved.Url.Host || current.Url.AbsolutePath != saved.Url.AbsolutePath)) return null;
        return await RestorePublicListedFile(saved, current, page, address => address == current.Url, token);
    }

    private async Task<IReadOnlyList<Package>> DiscoverHypem(Uri source, string destination, CancellationToken token,
        bool followMirror = true)
    {
        if (!IsPostVideoAddress(source, Hypem)) return null;
        string id = FilePageValue(HypemTrack, source.AbsolutePath);
        if (id.Length == 0) return null;
        var start = new Uri("https://hypem.com" + source.AbsolutePath);
        var (page, html) = await ReadPublicVideoPost(start, Hypem, token);
        if (html == null) return null;
        string json = FilePageValue(HypemTrackList, html);
        if (json.Length == 0) return null;
        var track = ArdObjects(Parse(json), "tracks").FirstOrDefault();
        if (track == null) return null;
        string key = Get(track, "key");
        if (!HideLinkId.IsMatch(key ?? "")) return null;
        var endpoint = new Uri(page, "/serve/source/" + id + "/" + key);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Referrer = page;
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        var address = ReadMediaLink(page, Get(Parse(await ReadText(response.Content, token)), "url"));
        if (address == null) return null;
        if (IsHost(address, "soundcloud.com"))
            return followMirror ? await DiscoverBundleTargets(new[] { address }, destination, token) : null;
        string title = string.Join(" - ", new[] { Get(track, "artist"), Get(track, "song") }.Where(value => !string.IsNullOrWhiteSpace(value)));
        var package = new Package { Source = source, Destination = destination, Name = title };
        AddEGalleryFile(package, address, FileNames.Safe(title) + ".mp3");
        return new[] { package };
    }

    private static bool IsHotpic(Uri source) =>
        (IsPostVideoAddress(source, Hotpic) || IsPostVideoAddress(source, "hotpic.me")) && HotpicPath.IsMatch(source.AbsolutePath);

    private async Task<Package> DiscoverHotpic(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsHotpic(source)) return null;
        bool album = HotpicPath.Match(source.AbsolutePath).Groups["type"].Value.Equals("album", StringComparison.OrdinalIgnoreCase);
        if (album && !expand) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        string site = IsHost(start, Hotpic) ? Hotpic : "hotpic.me";
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        if (!album)
        {
            var image = ReadHotpicImage(page, html);
            if (image == null) return null;
            AddImagePage(page, package.Name, image, site);
        }
        else
        {
            var seen = new HashSet<Uri>();
            foreach (Match tag in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = tag.Groups["attributes"].Value;
                var imagePage = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                if (!IsHotpic(imagePage) || !imagePage.AbsolutePath.StartsWith("/i/", StringComparison.OrdinalIgnoreCase) ||
                    !seen.Add(imagePage)) continue;
                AddImagePage(imagePage, ReadHtmlAttribute(attrs, "title"), null, IsHost(imagePage, Hotpic) ? Hotpic : "hotpic.me");
            }
        }
        return package.Files.Count == 0 ? null : package;

        void AddImagePage(Uri imagePage, string name, Uri image, string provider)
        {
            string extension = image == null ? ".jpg" : FileNames.Extension(image.AbsolutePath);
            if (string.IsNullOrWhiteSpace(name)) name = imagePage.Segments.Last();
            if (FileNames.Extension(name).Length == 0) name += extension;
            AddEGalleryFile(package, imagePage, name);
            package.Files.Last().FFilePage = new PublishedFilePage(provider, imagePage, null, null);
        }
    }

    private async Task<Uri> ResolveHotpic(Uri page, string site, CancellationToken token)
    {
        var (address, html) = await ReadPublicVideoPost(page, site, token);
        return html == null ? null : ReadHotpicImage(address, html);
    }

    private static Uri ReadHotpicImage(Uri page, string html)
    {
        Uri preview = null;
        foreach (Match tag in HotpicTag.Matches(html))
        {
            string attrs = tag.Groups["attributes"].Value;
            string id = ReadHtmlAttribute(attrs, "id");
            if (id == "download-button" && ReadMediaLink(page, ReadHtmlAttribute(attrs, "data-media")) is { } image) return image;
            if (id == "main-image") preview = ReadMediaLink(page, ReadHtmlAttribute(attrs, "src"));
        }
        return preview ?? ReadMediaLink(page, HVideoValue.Match(html).Groups["address"].Value);
    }
}
