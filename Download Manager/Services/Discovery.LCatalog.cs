using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string LhTranslation = "lhtranslation.net";
    private const string LiteApks = "liteapks.com";
    private const string Listal = "listal.com";
    private const string Likee = "likee.video";
    private const string LezLegacy = "lezlezlez.com";
    private static readonly Uri LikeeApi = new("https://api.like-video.com/");
    private static readonly Regex LhRoute = new(@"\A/manga/(?<series>[a-z0-9-]+)(?:/chapter-(?<chapter>[0-9]+(?:-[0-9]+)?))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LhImage = new("""<img\b(?=[^>]*\bid\s*=\s*["']image-(?<index>[0-9]+)["'])[^>]*\bdata-src\s*=\s*["'](?<url>[^"']+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LhChapterTitle = new("""<h1\b[^>]*>\s*(?:<font\b[^>]*>\s*)?(?<title>[^<]+?)\s+Chapter\s+[0-9-]+""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LiteApksFile = new(@"\A/download/[\w-]+-[0-9]+/[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LiteApksOverview = new(@"\A/download/[\w-]+-[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LiteApksArticle = new(@"\A/[\w-]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex LCatalogLink = new("""\bhref\s*=\s*["'](?<url>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LiteApksDownload = new("""<a\b(?=[^>]*\sdownload(?:\s|=|>))[^>]*\bhref\s*=\s*["'](?<url>[^"']+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LiteApksEncoded = new("""\bdata-link\s*=\s*["'](?<url>aHR0[A-Za-z0-9+/=_-]+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex LiteApksSize = new("""\bid\s*=\s*["']download-size-label["'][^>]*>\s*\((?<size>[^)<]+)\)""", RegexOptions.IgnoreCase);
    private static readonly Regex ListalRoute = new(@"\A/viewimage/[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex ListalImage = new("""<center\b[^>]*>\s*<img\b[^>]*\bsrc\s*=\s*["'](?<url>[^"']+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LikeePost = new(@"\A/@[^/]+/video/(?<id>[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LikeeShort = new(@"\A/v/[a-z0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LNumericId = new(@"\A[0-9]{1,30}\z");
    private static readonly Regex LezClipName = new(@"\A(?<name>[^/\\<>:""?#]+)\.flv\z", RegexOptions.IgnoreCase);

    private static string LikeePostId(Uri address)
    {
        if (!IsPostVideoAddress(address, Likee)) return "";
        return address.AbsolutePath.TrimEnd('/').Equals("/trending", StringComparison.OrdinalIgnoreCase)
            ? HttpUtility.ParseQueryString(address.Query)["postId"] ?? ""
            : LikeePost.Match(address.AbsolutePath).Groups["id"].Value;
    }

    private static bool IsLCatalogDelivery(Uri address) =>
        IsPostVideoAddress(address, LiteApks) && LiteApksFile.IsMatch(address.AbsolutePath) ||
        IsPostVideoAddress(address, Likee) && LNumericId.IsMatch(LikeePostId(address));

    private async Task<DownloadFile> ResolveQueuedLCatalog(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool liteApks = saved.EngineHost is LiteApks or "liteapkscom" or "liteapkscomcrawler";
        bool exactSize = saved.Size is > 0 && !saved.HasEstimatedSize;
        string checksum = ReadQueuedChecksum(saved);
        if (saved.RequiresAccount || !exactSize && (!liteApks || checksum == null)) return null;
        bool IsOriginalPage(Uri page) => saved.EngineHost switch
        {
            Likee or "likeevideo" => IsPostVideoAddress(page, Likee) &&
                (LNumericId.IsMatch(LikeePostId(page)) || page.Host == "l." + Likee && LikeeShort.IsMatch(page.AbsolutePath)),
            LiteApks or "liteapkscom" or "liteapkscomcrawler" => IsPostVideoAddress(page, LiteApks) && LiteApksFile.IsMatch(page.AbsolutePath),
            Listal or "listalcom" => IsPostVideoAddress(page, Listal) && ListalRoute.IsMatch(page.AbsolutePath),
            LhTranslation or "lhtranslation" => IsPostVideoAddress(page, LhTranslation) && LhRoute.Match(page.AbsolutePath).Groups["chapter"].Success,
            _ => IsPostVideoAddress(page, LezLegacy) && page.AbsolutePath.Equals("/mediaswf.php", StringComparison.OrdinalIgnoreCase)
        };
        var original = IsOriginalPage(saved.Url) ? saved.Url : IsOriginalPage(source) ? source : null;
        if (liteApks)
        {
            var pages = ReadQueuedStreamPages(saved, source, IsOriginalPage).Prepend(saved.FFilePage?.Page)
                .Concat(ReadQueuedDescriptorPages(saved, IsOriginalPage))
                .Where(IsOriginalPage).ToArray();
            if (pages.Select(page => page.AbsolutePath.TrimEnd('/')).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
                return null;
            original = pages.FirstOrDefault();
        }
        if (original == null) return null;
        if (liteApks && IsPublishedFileDelivery(saved.Url) && !IsOriginalPage(saved.Url) &&
            FileNames.Extension(saved.Name).ToLowerInvariant() is ".apk" or ".apks" or ".xapk")
        {
            var headers = new Dictionary<string, string> { ["Referer"] = original.AbsoluteUri };
            var previous = await DiscoverHttpAttachment(original, saved.Url, destination, token,
                candidate => candidate.Host == saved.Url.Host && candidate.AbsolutePath == saved.Url.AbsolutePath &&
                    IsPublishedFileDelivery(candidate), getOnUnsupportedHead: true, savedHeaders: headers);
            var attachment = previous?.Files.SingleOrDefault();
            if (attachment != null)
            {
                if (attachment.Size is not > 0 || attachment.HasEstimatedSize || exactSize && attachment.Size != saved.Size ||
                    !MatchesLiteApksName(saved.Name, attachment.Name, original)) return null;
                attachment.Name = saved.Name;
                attachment.Category = saved.Category;
                attachment.RelativeFolder = saved.RelativeFolder;
                attachment.SavedHttpHeaders = headers;
                attachment.Checksum = checksum;
                return RestoreIdentifiedQueuedFile(saved, attachment, checksum);
            }
        }
        var packages = await DiscoverLCatalog(original, destination, false, token);
        var package = packages?.SingleOrDefault();
        if (package?.Files.Count == 1 && IsLCatalogDelivery(package.Files[0].Url))
        {
            var file = package.Files[0];
            if (IsPostVideoAddress(file.Url, LiteApks))
            {
                string[] segments = file.Url.AbsolutePath.Trim('/').Split('/');
                if (string.Equals(saved.Name, segments[1] + "-" + segments[2] + ".apk", StringComparison.OrdinalIgnoreCase))
                    file.Name = saved.Name;
            }
            return await ProbeQueuedFile(saved, file, (item, range, ct) => OpenLCatalogDelivery(item, range, ct, allowBrowser: false), token,
                IsPublishedFileDelivery(saved.Url) && !IsOriginalPage(saved.Url) ? saved.Url : null,
                allowUnknownSize: liteApks && checksum != null);
        }
        var matches = package?.Files.Where(file => string.Equals(saved.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
            (saved.Url == file.Url || saved.Url == original)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        return await RestorePublicListedFile(saved, current, original, address => address == current.Url, token,
            allowUnknownSize: liteApks && checksum != null);
    }

    private async Task<IReadOnlyList<Package>> DiscoverLCatalog(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (IsPostVideoAddress(source, LhTranslation) && LhRoute.IsMatch(source.AbsolutePath))
            return await DiscoverLhChapters(source, destination, expand, token);
        if (IsPostVideoAddress(source, LiteApks))
            return await DiscoverLiteApks(source, destination, expand, token);

        var package = new Package { Source = source, Destination = destination };
        if (IsPostVideoAddress(source, LezLegacy) && source.AbsolutePath.Equals("/mediaswf.php", StringComparison.OrdinalIgnoreCase))
        {
            var query = HttpUtility.ParseQueryString(source.Query);
            var clip = LezClipName.Match(query["name"] ?? "");
            if (query["type"] != "vid" || !clip.Success) return null;
            package.Name = FileNames.Safe(clip.Groups["name"].Value);
            AddEGalleryFile(package, new Uri($"https://www.{LezLegacy}/vidz/" + Uri.EscapeDataString(clip.Groups["name"].Value) + ".mp4"),
                package.Name + ".mp4");
        }
        else if (IsPostVideoAddress(source, Listal) && ListalRoute.IsMatch(source.AbsolutePath))
        {
            var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Listal, token);
            if (html == null) return null;
            var image = ReadMediaLink(page, ListalImage.Match(html).Groups["url"].Value);
            if (image == null) return null;
            AddEGalleryFile(package, image);
            package.Name = package.Files[0].Name;
        }
        else if (IsPostVideoAddress(source, Likee))
        {
            var page = JPublicAddress(source);
            if (page.Host == "l." + Likee && LikeeShort.IsMatch(page.AbsolutePath))
            {
                using var response = await GetFollowing(page, token, (_, target) =>
                {
                    if (target.Scheme != "https" || !IsPostVideoAddress(target, Likee))
                        throw new InvalidDataException("The Likee short link redirected outside Likee.");
                });
                if (!response.IsSuccessStatusCode) return null;
                page = response.RequestMessage.RequestUri;
            }
            string id = LikeePostId(page);
            if (!LNumericId.IsMatch(id)) return null;
            var (delivery, name, _) = await ReadLCatalogDelivery(page, token);
            if (delivery == null) return null;
            package.Name = Path.GetFileNameWithoutExtension(name);
            AddEGalleryFile(package, page, name);
        }
        else return null;
        return new[] { package };
    }

    private async Task<IReadOnlyList<Package>> DiscoverLhChapters(Uri source, string destination, bool expand, CancellationToken token)
    {
        var route = LhRoute.Match(source.AbsolutePath);
        string chapter = route.Groups["chapter"].Value;
        string series = route.Groups["series"].Value;
        if (chapter.Length == 0 && !expand) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), LhTranslation, token);
        if (html == null) return null;
        if (chapter.Length == 0)
        {
            var listing = new Uri(page, "/manga/" + series + "/ajax/chapters/");
            using var request = new HttpRequestMessage(HttpMethod.Post, listing) { Content = new StringContent("") };
            request.Headers.Referrer = page;
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) return null;
            var addresses = LCatalogLink.Matches(await ReadText(response.Content, token)).Cast<Match>()
                .Select(link => ReadMediaLink(page, link.Groups["url"].Value))
                .Where(link => IsPostVideoAddress(link, LhTranslation))
                .Where(link =>
                {
                    var match = LhRoute.Match(link.AbsolutePath);
                    return match.Groups["chapter"].Success && string.Equals(match.Groups["series"].Value, series, StringComparison.OrdinalIgnoreCase);
                });
            return await DiscoverBundleTargets(addresses, destination, token);
        }

        var images = LhImage.Matches(html).Cast<Match>()
            .OrderBy(match => int.TryParse(match.Groups["index"].Value, out int index) ? index : int.MaxValue)
            .Select(match => ReadMediaLink(page, match.Groups["url"].Value.Trim())).Where(address => address != null).Distinct().ToArray();
        if (images.Length == 0) return null;
        string title = WebUtility.HtmlDecode(LhChapterTitle.Match(html).Groups["title"].Value).Trim();
        string name = FileNames.Safe((title.Length > 0 ? title : series) + "_" + chapter);
        var package = new Package { Source = source, Name = name, Destination = destination };
        int width = images.Length.ToString(CultureInfo.InvariantCulture).Length;
        for (int i = 0; i < images.Length; i++)
        {
            string extension = Path.GetExtension(images[i].AbsolutePath);
            AddEGalleryFile(package, images[i], name + "_" + (i + 1).ToString("D" + width, CultureInfo.InvariantCulture) +
                (extension.Length > 0 ? extension : ".jpg"));
            package.Files[i].SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
        }
        return new[] { package };
    }

    private async Task<IReadOnlyList<Package>> DiscoverLiteApks(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (LiteApksFile.IsMatch(source.AbsolutePath))
        {
            var (delivery, name, size) = await ReadLCatalogDelivery(JPublicAddress(source), token);
            if (delivery == null)
            {
                if (!expand) return null;
                var browserDownload = await RequestLiteApksDownload(source, destination, token);
                return browserDownload == null ? null : new[] { browserDownload };
            }
            var single = new Package { Source = source, Name = name, Destination = destination };
            AddEGalleryFile(single, JPublicAddress(source), name, size);
            return new[] { single };
        }
        if (!expand || !LiteApksArticle.IsMatch(source.AbsolutePath) && !LiteApksOverview.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), LiteApks, token);
        if (html == null) return null;
        var links = LiteApksLinks(page, html);
        if (LiteApksArticle.IsMatch(source.AbsolutePath))
        {
            var overview = links.FirstOrDefault(link => LiteApksOverview.IsMatch(link.AbsolutePath));
            if (overview == null) return null;
            (page, html) = await ReadPublicVideoPost(overview, LiteApks, token);
            if (html == null) return null;
            links = LiteApksLinks(page, html);
        }
        var package = new Package { Source = source, Name = EGalleryTitle(page, html), Destination = destination };
        foreach (var address in links.Where(link => LiteApksFile.IsMatch(link.AbsolutePath)))
        {
            string[] segments = address.AbsolutePath.Trim('/').Split('/');
            AddEGalleryFile(package, address, segments[1] + "-" + segments[2] + ".apk");
        }
        return package.Files.Count == 0 ? null : new[] { package };
    }

    private static IEnumerable<Uri> LiteApksLinks(Uri page, string html) => LCatalogLink.Matches(html).Cast<Match>()
        .Select(match => ReadMediaLink(page, match.Groups["url"].Value))
        .Where(link => IsPostVideoAddress(link, LiteApks)).Distinct();

    private static bool MatchesLiteApksName(string saved, string current, Uri page)
    {
        if (string.Equals(saved, current, StringComparison.OrdinalIgnoreCase)) return true;
        var parts = page.AbsolutePath.Trim('/').Split('/');
        return parts.Length == 3 && string.Equals(saved, parts[1] + "-" + parts[2] + ".apk", StringComparison.OrdinalIgnoreCase) &&
            FileNames.Extension(current).ToLowerInvariant() is ".apk" or ".apks" or ".xapk";
    }

    private async Task<(Uri Delivery, string Name, long? Size)> ReadLCatalogDelivery(Uri page, CancellationToken token)
    {
        if (IsPostVideoAddress(page, Likee))
        {
            string id = LikeePostId(page);
            var result = await PostKFileJson(LikeeApi, "likee-activity-flow-micro/videoApi/getVideoInfo",
                new Dictionary<string, object> { ["postIds"] = id }, token, referrer: new Uri("https://" + Likee + "/"));
            var info = ArdObjects(Map(result, "data"), "videoList").FirstOrDefault(item => Get(item, "postId") == id);
            Uri video = ReadMediaLink(page, Get(info, "videoUrl"));
            if (video == null) return default;
            string title = Get(info, "title");
            string author = Get(info, "nickname");
            string date = Number(info, "postTime") is long epoch && epoch is > 0 and <= 253402300799
                ? DateTimeOffset.FromUnixTimeSeconds(epoch).ToString("yyyy-dd-MM", CultureInfo.InvariantCulture) : null;
            string name = string.Join(" - ", new[] { date, string.IsNullOrWhiteSpace(author) ? null : "@" + author, title }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
            return (video, FileNames.Safe((name.Length > 0 ? name : id) + ".mp4"), null);
        }

        var (final, html) = await ReadPublicVideoPost(page, LiteApks, token);
        if (html == null || !string.Equals(final.AbsolutePath.TrimEnd('/'), page.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            return default;
        Uri download = ReadMediaLink(final, LiteApksDownload.Match(html).Groups["url"].Value);
        string encoded = LiteApksEncoded.Match(html).Groups["url"].Value;
        if (download == null && encoded.Length > 0)
        {
            try
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.Replace('-', '+').Replace('_', '/').PadRight((encoded.Length + 3) / 4 * 4, '=')));
                download = ReadMediaLink(final, decoded);
            }
            catch (FormatException) { }
        }
        if (download == null || download == final || IsPostVideoAddress(download, LiteApks) && LiteApksFile.IsMatch(download.AbsolutePath))
            return default;
        string label = LiteApksSize.Match(html).Groups["size"].Value.Trim();
        if (label.EndsWith("M", StringComparison.OrdinalIgnoreCase)) label += "B";
        string filename = Uri.UnescapeDataString(download.Segments.Last().Trim('/'));
        return (download, FileNames.Safe(filename), ParseDataHuSize(label));
    }

    private async Task<Package> RequestLiteApksDownload(Uri source, string destination, CancellationToken token)
    {
        if (RequestBrowserLink == null) return null;
        var (address, _) = await RequestBrowserLink(source, token);
        if (!IsPublishedFileDelivery(address) || address == source ||
            IsPostVideoAddress(address, LiteApks) && LiteApksFile.IsMatch(address.AbsolutePath)) return null;
        var headers = new Dictionary<string, string> { ["Referer"] = source.AbsoluteUri };
        var package = await DiscoverHttpAttachment(source, address, destination, token, IsPublishedFileDelivery,
            getOnUnsupportedHead: true, savedHeaders: headers);
        if (package != null) package.Files[0].SavedHttpHeaders = headers;
        return package;
    }

    private async Task<HttpResponseMessage> OpenLCatalogDelivery(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        var (delivery, _, _) = await ReadLCatalogDelivery(JPublicAddress(file.Url), token);
        if (delivery == null && allowBrowser && IsPostVideoAddress(file.Url, LiteApks) && file.Size is > 0 && !file.HasEstimatedSize)
        {
            var selected = await RequestLiteApksDownload(file.Url, null, token);
            var candidate = selected?.Files.SingleOrDefault();
            if (candidate?.Size == file.Size && MatchesLiteApksName(file.Name, candidate.Name, file.Url))
                delivery = candidate.Url;
        }
        if (delivery == null) throw new IOException("The service did not publish a download for this file.");
        return await OpenKFileDelivery(file, delivery, range, token);
    }
}
