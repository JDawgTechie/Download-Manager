using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private sealed record ImageSite(string Name, Regex File, Regex Gallery, string[] Domains);
    private static readonly ImageSite[] ImageSites =
    {
        new("imagebam.com", Route(@"/(?:image|view)/[a-z0-9]+"), Route(@"/gallery/[a-z0-9]+"), new[] { "imagebam.com" }),
        new("imagefap.com", Route(@"/(?:photo/[0-9]+(?:/[^/]+)?|video/[0-9]+(?:/[^/]+)?)"),
            Route(@"/(?:(?:gallery|pictures|organizer)/[^?]+|(?:gallery|usergallery|showfavorites)\.php)"), new[] { "imagefap.com" }),
        new("imagenetz.de", Route(@"/(?:download/[a-f0-9]{32}\.html|vor-download\.php|[a-z0-9]+)"),
            Route(@"/filesgroup/[a-f0-9]{32}\.html"), new[] { "imagenetz.de" }),
        new("imagepond.net", Route(@"/(?:i|image|videos?)/[a-z0-9_.-]+"),
            Route(@"/(?:album|a)/[a-z0-9_.-]+"), new[] { "imagepond.net" }),
        new("imageshack.com", Route(@"/(?:i|f)/[a-z0-9]+"),
            Route(@"/(?:user|a)/[a-z0-9_-]+"), new[] { "imageshack.com", "imageshack.us" }),
        new("imagetwist.com", Route(@"/[a-z0-9]{5,24}(?:/[^/]+)?"),
            Route(@"/p/[a-z0-9_]+/[0-9]+(?:/[^/]+)?"), new[] { "imagetwist.com", "croea.com", "imageshimage.com", "imagexport.com", "imagenpic.com" }),
        new("imagevenue.com", Route(@"/(?:(?!ga)[a-z0-9]+|img\.php|view/o)"),
            Route(@"/ga[a-z0-9]+"), new[] { "imagevenue.com" }),
        new("imgbank.cz", Route(@"/image/[a-z0-9]+"), null, new[] { "imgbank.cz" }),
        new("imgbaron.com", Route(@"/(?:img-)?[a-z0-9]{6,100}(?:\.html|/[^/]+)?"), null, new[] { "imgbaron.com" }),
        new("imgbb.com", Route(@"/(?!album)[a-z0-9]+"), null, new[] { "imgbb.com", "ibb.co" }),
        new("imgbox.com", Route(@"/[a-z0-9]+"), Route(@"/g/[a-z0-9]+"), new[] { "imgbox.com", "imgbox.net" }),
        new("imgpv.com", Route(@"/(?:img-)?[a-z0-9]{6,100}(?:\.html|/[^/]+)?"), null, new[] { "imgpv.com" }),
        new("imgspice.com", Route(@"/[a-z0-9]{12}(?:/[^/]+)?"), null, new[] { "imgspice.com" }),
        new("imgsrc.ru", Route(@"/[^/]+/[0-9]+\.html"), Route(@"/main/.+"),
            new[] { "imgsrc.ru", "imgsrc.su", "imgsrc.ro", "decryptedimgsrc.ru" }),
        new("imx.to", Route(@"/(?:i/|img-)[a-z0-9]+"), Route(@"/g/[a-z0-9]+"), new[] { "imx.to" }),
        new("picbaron.com", Route(@"/(?:img-)?[a-z0-9]{6,24}(?:\.html|/[^/]+)?"), null, new[] { "picbaron.com" }),
        new("pichost.biz", Route(@"/viewer\.php"), null, new[] { "pichost.biz" }),
        new("picstate.com", Route(@"/view/full/[a-z0-9_-]+"), null, new[] { "picstate.com" }),
        new("pimpandhost.com", Route(@"/(?:image/(?:show/id/)?[0-9]+(?:-original\.html)?|index\.php/image/[0-9]+-[a-z]+\.html)"),
            Route(@"/album/[0-9]+"), new[] { "pimpandhost.com" }),
        new("pixhost.to", Route(@"/(?:show|thumbs|images)/[0-9]+/[0-9]+_[^/]+"), Route(@"/gallery/[a-z0-9]+"),
            new[] { "pixhost.cc", "pixhost.to", "pixho.st", "workingproxy.link" }),
    };

    private static readonly Regex ImageAssetTag = new("""<(?<tag>img|meta|link|a|source|video)\b(?<attrs>[^>]+)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ImageNetzDownload = new("""["'](?<value>/files[^"'<> ]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ImageLegacyHost = new("""\A/(?:u/)?(?:i|t|th)/.+\.(?:jpe?g|webp|png|gif|avif)\z""", RegexOptions.IgnoreCase);
    private static readonly Regex PichostAsset = new("""["'](?<value>/img/[^"'<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PicstateAsset = new("""["'](?<value>(?:https://[^/"'<>]+)?/files/[^"'<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PimpAsset = new("""\bdata-src\s*=\s*["'](?<value>[^"'<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PimpFilename = new("""\bdata-filename\s*=\s*["'](?<value>[^"'<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PixhostOriginal = new("""["'](?<value>https://[^/"'<>]+/images/[^"'<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Uri ImageShackApi = new("https://api.imageshack.com/v2/");
    private const string ImageShack = "imageshack.com";

    private static Regex Route(string expression) => new(@"\A" + expression + @"/?\z", RegexOptions.IgnoreCase);

    private static ImageSite IImageSite(Uri source) => ImageSites.FirstOrDefault(site => site.Domains.Any(domain => IsPostVideoAddress(source, domain)));

    private static bool IsIImageAsset(Uri address, ImageSite site)
    {
        if (!IsPublishedFileDelivery(address)) return false;
        string ext = FileNames.Extension(address.AbsolutePath).ToLowerInvariant();
        if (site.Name == "imagenetz.de") return IsHost(address, site.Name) && address.AbsolutePath.StartsWith("/files/", StringComparison.OrdinalIgnoreCase);
        if (site.Name == "imagepond.net" && (ext is ".mp4" or ".webm" || address.AbsolutePath.EndsWith("/download", StringComparison.OrdinalIgnoreCase)))
            return IsHost(address, site.Name);
        if (site.Name == "imagefap.com" && ext is ".mp4" or ".webm")
            return IsHost(address, site.Name) || IsHost(address, "moviefap.com");
        if (ext is not (".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".avif" or ".bmp" or ".tiff")) return false;
        if (site.Name == "pixhost.to") return address.AbsolutePath.StartsWith("/images/", StringComparison.OrdinalIgnoreCase) &&
            site.Domains.Any(domain => IsHost(address, domain));
        return site.Domains.Any(domain => IsHost(address, domain)) || site.Name == "imgbb.com" && IsHost(address, "ibb.co") ||
            site.Name == ImageShack && IsHost(address, "imageshack.us") ||
            site.Name == "imgsrc.ru" && IsHost(address, "imgsrc.ru") || site.Name == "imagefap.com" && IsHost(address, "fap.to") ||
            site.Name == "imx.to" && IsHost(address, "imxcdn.to");
    }

    private static Uri CanonicalIImage(Uri input, ImageSite site)
    {
        var builder = new UriBuilder(input) { Scheme = "https", Port = -1, Fragment = "" };
        if (input.Host == "decryptedimgsrc.ru") builder.Host = "imgsrc.ru";
        if (site.Name == "pixhost.to" && input.AbsolutePath.StartsWith("/thumbs/", StringComparison.OrdinalIgnoreCase))
        {
            builder.Path = "/show/" + input.AbsolutePath.Substring(8);
            var domain = site.Domains.First(host => IsHost(input, host));
            builder.Host = domain;
        }
        if (site.Name == "pimpandhost.com" && input.AbsolutePath.StartsWith("/image/show/id/", StringComparison.OrdinalIgnoreCase))
            builder.Path = "/image/" + input.Segments.Last().Trim('/');
        if (site.Name == "pimpandhost.com" && input.AbsolutePath.StartsWith("/index.php/image/", StringComparison.OrdinalIgnoreCase))
            builder.Path = "/image/" + input.Segments.Last().Split('-')[0];
        if (site.Name is "imx.to" or "imgspice.com" && ImageLegacyHost.IsMatch(input.AbsolutePath))
        {
            string path = input.AbsolutePath;
            if (site.Name == "imx.to")
                builder.Path = Regex.Replace(path, @"\A(/(?:u/)?)t/", "$1i/", RegexOptions.IgnoreCase);
            else if (path.StartsWith("/th/", StringComparison.OrdinalIgnoreCase))
                builder.Path = "/i/" + path.Substring(4);
        }
        return builder.Uri;
    }

    private static bool IImageGallery(Uri page, ImageSite site) =>
        site.Gallery?.IsMatch(page.AbsolutePath) == true ||
        site.Name == "imagetwist.com" && page.AbsolutePath == "/" && page.Query.Length > 1 ||
        site.Name == "imgsrc.ru" && site.File.IsMatch(page.AbsolutePath) && !HttpUtility.ParseQueryString(page.Query).AllKeys.Contains("single");

    private async Task<DownloadFile> ResolveQueuedIImage(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        string provider = Regex.Replace(saved.EngineHost, "(?:crawler|gallery)$", "", RegexOptions.IgnoreCase).Replace(".", "");
        if (provider == "imgbbco") provider = "imgbbcom";
        if (provider == "imagefap") provider = "imagefapcom";
        if (provider == "pimpandhostcomalbum") provider = "pimpandhostcom";
        var site = ImageSites.FirstOrDefault(item => item.Name.Replace(".", "") == provider);
        if (site == null) return null;
        bool IsLeaf(Uri address) => IImageSite(address) == site &&
            (site.File.IsMatch(address.AbsolutePath) || IsIImageAsset(address, site));
        var page = IsLeaf(saved.FFilePage?.Page) ? saved.FFilePage.Page : IsLeaf(saved.Url) ? saved.Url :
            IImageSite(source) == site ? source : null;
        if (page == null) return null;
        bool expand = !IsLeaf(page) && IImageGallery(page, site);
        var package = await DiscoverIImages(page, destination, expand, token);
        var matches = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (!expand || saved.Url != null && (file.Url == saved.Url || file.Url == CanonicalIImage(saved.Url, site)))).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        if (current.FFilePage == null)
            return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));

        bool verifyAsset = IsIImageAsset(saved.Url, site);
        if (current.Size == saved.Size && !current.HasEstimatedSize && !verifyAsset)
            return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        using var response = await OpenFFilePage(current, null, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token, allowBrowser: false);
        var delivery = response.RequestMessage.RequestUri;
        if (verifyAsset && (delivery.Host != saved.Url.Host || delivery.AbsolutePath != CanonicalIImage(saved.Url, site).AbsolutePath) ||
            response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))) return null;
        current.Size = response.StatusCode switch
        {
            HttpStatusCode.PartialContent when response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
            HttpStatusCode.OK => response.Content.Headers.ContentLength,
            _ => null
        };
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<Package> DiscoverIImages(Uri source, string destination, bool expand, CancellationToken token)
    {
        var site = IImageSite(source);
        if (site == null) return null;
        var start = CanonicalIImage(source, site);
        if (IsIImageAsset(start, site))
            return await DiscoverHttpAttachment(source, start, destination, token, target => IsIImageAsset(target, site),
                getOnUnsupportedHead: true, allowInline: true);
        if (site.Name == "pichost.biz" && string.IsNullOrWhiteSpace(HttpUtility.ParseQueryString(source.Query)["id"])) return null;
        bool gallery = IImageGallery(start, site);
        if (gallery && !expand && !site.File.IsMatch(start.AbsolutePath) || !gallery && !site.File.IsMatch(start.AbsolutePath)) return null;
        if (site.Name == ImageShack) return await DiscoverImageShack(start, destination, expand, token);
        if (site.Name == "imagefap.com" && start.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase))
            gallery = false;
        var (page, markup) = await ReadPublicVideoPost(start, start.Host, token);
        if (markup == null) return null;
        string title = EGalleryTitle(page, markup);
        var package = new Package { Source = source, Destination = destination, Name = title };
        if (!gallery || !expand)
        {
            var asset = ReadIImage(page, markup, site);
            if (asset == null && site.Name != "imx.to") return null;
            string filename = site.Name == "pimpandhost.com" ? FilePageValue(PimpFilename, markup) : "";
            AddEntry(page, asset, filename.Length > 0 ? filename : title);
            return package;
        }

        var seen = new HashSet<Uri>();
        var pages = new Queue<(Uri Address, string Markup)>();
        var visited = new HashSet<Uri>();
        pages.Enqueue((page, markup));
        while (pages.Count > 0 && visited.Count < 100)
        {
            var current = pages.Dequeue();
            if (!visited.Add(current.Address)) continue;
            string html = current.Markup;
            if (html == null) (_, html) = await ReadPublicVideoPost(current.Address, current.Address.Host, token);
            if (html == null) continue;
            int previous = seen.Count;
            foreach (Match item in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = item.Groups["attributes"].Value;
                var address = ReadMediaLink(current.Address, ReadHtmlAttribute(attrs, "href"));
                if (address == null || address == current.Address) continue;
                string label = ReadHtmlAttribute(attrs, "title");
                if (IsIImageAsset(address, site) && !IsThumbnail(address))
                {
                    if (seen.Add(address)) AddEntry(address, address, label);
                    continue;
                }
                if (IImageSite(address)?.Name != site.Name) continue;
                var canonical = CanonicalIImage(address, site);
                bool next = ReadHtmlAttribute(attrs, "rel").Equals("next", StringComparison.OrdinalIgnoreCase) ||
                    (ReadHtmlAttribute(attrs, "class").IndexOf("page-link", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     AlphaMarkupTags.Replace(item.Groups["label"].Value, "").Trim().Equals("Next", StringComparison.OrdinalIgnoreCase)) &&
                    (canonical.AbsolutePath == current.Address.AbsolutePath || IImageGallery(canonical, site));
                if (next)
                {
                    if (!visited.Contains(canonical)) pages.Enqueue((canonical, null));
                    continue;
                }
                if (site.File.IsMatch(canonical.AbsolutePath) &&
                    (!IImageGallery(canonical, site) || site.Name == "imgsrc.ru") && seen.Add(canonical))
                    AddEntry(canonical, null, label);
            }
            if (site.Name == "pimpandhost.com" && pages.Count == 0 && seen.Count - previous >= 100)
            {
                var query = HttpUtility.ParseQueryString(current.Address.Query);
                query["page"] = (int.TryParse(query["page"], out int index) && index > 0 && index < 100 ? index + 1 : 2).ToString();
                query["per-page"] = "100";
                var next = new UriBuilder(current.Address) { Query = query.ToString() }.Uri;
                if (!visited.Contains(next)) pages.Enqueue((next, null));
            }
            if (site.Name is "imgsrc.ru" or "imagefap.com" && ReadIImage(current.Address, html, site) is { } original && seen.Add(original))
                AddEntry(current.Address, original, "");
        }
        if (package.Files.Count == 0 && site.File.IsMatch(page.AbsolutePath) && ReadIImage(page, markup, site) is { } single)
            AddEntry(page, single, title);
        return package.Files.Count == 0 ? null : package;

        void AddEntry(Uri pageLink, Uri asset, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString((asset ?? pageLink).Segments.Last().Trim('/'));
            string ext = asset != null ? FileNames.Extension(asset.AbsolutePath) : "";
            if (FileNames.Extension(name).Length == 0 && site.Name != "imagenetz.de")
                name += ext.Length > 0 ? ext : ".jpg";
            AddEGalleryFile(package, pageLink, name);
            var file = package.Files.Last();
            file.FFilePage = new PublishedFilePage(site.Name, pageLink, null, null);
            bool resume = site.Name is not ("picbaron.com" or "pichost.biz" or "picstate.com");
            file.HttpPolicy = new SavedHttpPolicy(resume, false, site.Name == "imagefap.com" ? 50 : 0, MaximumChunks: 1);
        }
    }

    private static bool IsThumbnail(Uri uri) =>
        Regex.IsMatch(uri.AbsolutePath, @"(?:/(?:thumbs?|small|th)/|(?:_t|_thumb)\.[a-z]+$)", RegexOptions.IgnoreCase);

    private static Uri ReadIImage(Uri page, string html, ImageSite site)
    {
        if (site.Name == "imagenetz.de")
        {
            var link = ReadMediaLink(page, FilePageValue(ImageNetzDownload, html));
            if (IsIImageAsset(link, site)) return link;
        }
        if (site.Name == "imagepond.net")
        {
            var download = ReadMediaLink(page, Regex.Match(html, @"/i/[a-z0-9_.-]+/download\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)).Value);
            if (IsIImageAsset(download, site)) return download;
        }
        var publishedPattern = site.Name switch
        {
            "pichost.biz" => PichostAsset,
            "picstate.com" => PicstateAsset,
            "pimpandhost.com" => PimpAsset,
            "pixhost.to" => PixhostOriginal,
            _ => null
        };
        if (publishedPattern != null)
        {
            var original = publishedPattern.Matches(html).Cast<Match>()
                .Select(match => ReadMediaLink(page, match.Groups["value"].Value))
                .FirstOrDefault(address => IsIImageAsset(address, site) && !IsThumbnail(address));
            if (original != null) return original;
        }
        var candidates = new List<(Uri Url, int Score)>();
        foreach (Match tag in ImageAssetTag.Matches(html))
        {
            string kind = tag.Groups["tag"].Value.ToLowerInvariant();
            string attrs = tag.Groups["attrs"].Value;
            string id = ReadHtmlAttribute(attrs, "id");
            string classes = ReadHtmlAttribute(attrs, "class");
            if (kind == "meta" && ReadHtmlAttribute(attrs, "property") is "og:image" or "og:image:secure_url" or "og:video" or "og:video:url")
                Add(ReadHtmlAttribute(attrs, "content"), 60);
            else if (kind == "link" && ReadHtmlAttribute(attrs, "rel").Equals("image_src", StringComparison.OrdinalIgnoreCase))
                Add(ReadHtmlAttribute(attrs, "href"), 90);
            else if (kind == "a" && Regex.IsMatch(attrs, @"\sdownload(?:\s|=|\z)", RegexOptions.IgnoreCase))
                Add(ReadHtmlAttribute(attrs, "href"), 110);
            else if (kind is "img" or "source" or "video")
            {
                bool main = id is "main-image" or "full_image" or "image" or "original" ||
                    id.StartsWith("big-pic-", StringComparison.OrdinalIgnoreCase) ||
                    Regex.IsMatch(classes, @"(?:^|\s)(?:pic[a-z0-9_-]*|image-viewer|main-image|img-fluid)(?:\s|$)", RegexOptions.IgnoreCase);
                if (main)
                {
                    foreach (string candidate in ReadHtmlAttribute(attrs, "srcset").Split(',').Reverse())
                        Add(candidate.Trim().Split(' ')[0], 101);
                    Add(ReadHtmlAttribute(attrs, "data-src"), 100);
                }
                Add(ReadHtmlAttribute(attrs, "src"), main ? 100 : kind == "img" ? 10 : 95);
            }
        }
        foreach (var video in HPublishedVideo(page, html)) if (IsIImageAsset(video, site)) candidates.Add((video, 90));
        return candidates.OrderByDescending(item => item.Score).Select(item => item.Url).FirstOrDefault();

        void Add(string value, int score)
        {
            var address = ReadMediaLink(page, value);
            if (!IsIImageAsset(address, site) || IsThumbnail(address) || address == page) return;
            string path = address.AbsolutePath;
            if (score <= 10 && Regex.IsMatch(path, @"(?:logo|favicon|avatar|social|banner|blank|placeholder)", RegexOptions.IgnoreCase))
                return;
            candidates.Add((address, score));
        }
    }

    private async Task<Uri> ResolveIImage(PublishedFilePage saved, CancellationToken token)
    {
        var site = ImageSites.FirstOrDefault(entry => entry.Name == saved.Provider);
        if (site == null || IImageSite(saved.Page)?.Name != site.Name) return null;
        if (IsIImageAsset(saved.Page, site)) return saved.Page;
        if (site.Name == ImageShack)
        {
            string id = saved.Page.AbsolutePath.Trim('/').Split('/').Last();
            var (_, item) = await ReadImageShack("images/" + id + "?next_prev_limit=0&related_images_limit=0", token);
            return ImageShackMedia(saved.Page, item, site);
        }
        var (page, markup) = await ReadPublicVideoPost(saved.Page, saved.Page.Host, token);
        if (markup == null) return null;
        return ReadIImage(page, markup, site);
    }

    private async Task<Package> DiscoverImageShack(Uri page, string destination, bool expand, CancellationToken token)
    {
        var site = ImageSites.First(entry => entry.Name == ImageShack);
        string id = page.AbsolutePath.Trim('/').Split('/').Last();
        var package = new Package { Source = page, Destination = destination, Name = id };
        if (site.File.IsMatch(page.AbsolutePath))
        {
            var (status, data) = await ReadImageShack("images/" + id + "?next_prev_limit=0&related_images_limit=0", token);
            if (status != HttpStatusCode.OK || !Add(data)) return null;
        }
        else if (expand)
        {
            string password = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int offset = 0; offset < 10000; offset += 50)
            {
                string path = page.AbsolutePath.StartsWith("/a/", StringComparison.Ordinal) ? "albums/" + id : "user/" + id + "/images";
                string route = path + "?limit=50&offset=" + offset + "&password=";
                var (status, data) = await ReadImageShack(route + Uri.EscapeDataString(password ?? ""), token);
                if (status == HttpStatusCode.Unauthorized && password == null && RequestAllsyncPassword != null)
                {
                    password = await RequestAllsyncPassword(ImageShack, token);
                    if (!string.IsNullOrEmpty(password)) (status, data) = await ReadImageShack(route + Uri.EscapeDataString(password), token);
                }
                if (status != HttpStatusCode.OK) break;
                package.Name = FileNames.Safe(Get(data, "title") ?? Get(data, "name") ?? package.Name);
                var images = ArdObjects(data, "images");
                int before = package.Files.Count;
                foreach (var image in images)
                {
                    string photoId = Get(image, "id");
                    if (string.IsNullOrEmpty(photoId) || !seen.Add(photoId)) continue;
                    Add(image);
                }
                if (images.Length < 50 || package.Files.Count == before) break;
            }
        }
        return package.Files.Count == 0 ? null : package;

        bool Add(Dictionary<string, object> data)
        {
            var address = ImageShackMedia(page, data, site);
            if (address == null) return false;
            AddEGalleryFile(package, address, Get(data, "filename"), Number(data, "filesize"));
            return true;
        }
    }

    private static Uri ImageShackMedia(Uri page, Dictionary<string, object> data, ImageSite site)
    {
        if (ArdFlag(data, "block_downloading")) return null;
        string raw = Get(data, "direct_link");
        if (string.IsNullOrEmpty(raw)) return null;
        if (!raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !raw.StartsWith("//", StringComparison.Ordinal)) raw = "https://" + raw;
        var address = ReadMediaLink(page, raw);
        return IsIImageAsset(address, site) ? address : null;
    }

    private async Task<(HttpStatusCode Status, Dictionary<string, object> Data)> ReadImageShack(string path, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ImageShackApi, path));
        request.Headers.Accept.ParseAdd("application/json");
        using var reply = await SendForHeaders(request, token);
        return (reply.StatusCode, reply.IsSuccessStatusCode ? Map(Parse(await ReadText(reply.Content, token)), "result") : null);
    }
}
