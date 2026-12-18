using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] FanFoxSites = { "fanfox.net", "mangafox.com", "mangafox.me", "mangafox.mobi", "mangafox.la" };
    private static readonly Regex MangaReaderRoute = new(
        @"\A/manga/(?<series>[\w-]+)(?:/(?<chapterPath>(?:v[a-z0-9]+/)?c(?<chapter>[0-9]+(?:\.[0-9]+)?))(?:/(?<page>[0-9]+)\.html)?)?/?\z",
        RegexOptions.IgnoreCase);
    private static readonly Regex KakalotRoute = new(@"\A/(?:manga[-/]|chapter/)(?<series>[\w-]+)(?:/chapter[-_](?<chapter>[0-9]+(?:[.-][0-9]+)?))?/?\z",
        RegexOptions.IgnoreCase);
    private static readonly Regex ChapterOption = new("""(?:\bdata-page\s*=\s*["']|<option\b[^>]*>\s*)(?<page>[0-9]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ChapterPageCount = new("""(?:\bimagecount\s*=\s*|\bof\s+)(?<page>[0-9]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ChapterImages = new("""<img\b(?<attributes>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ChapterReaderStart = new("""<div\b[^>]*\bclass\s*=\s*["'][^"']*\bcontainer-chapter-reader\b[^"']*["'][^>]*>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ChapterSiteBlocked = new("""has been licensed|class\s*=\s*["'](?:panel-not-found|mangaread_next_info)["']|id\s*=\s*["']checkAdult["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ChapterPlayerId = new(@"\bchapter_?id\s*=\s*(?<id>[0-9]+)\s*;", RegexOptions.IgnoreCase);
    private static readonly Regex ChapterStoredImage = new("""["'](?<url>(?:https?:)?//[^/"']+/store/manga/[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ChapterImageRoot = new("""\bpix\s*=\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex ChapterImageValue = new("""\bpvalue\s*=\s*\[\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex ChapterPacking = new(
        """\}\s*\(\s*'(?<body>(?:\\.|[^'\\])*)'\s*,\s*(?<base>[0-9]{1,2})\s*,\s*[0-9]+\s*,\s*'(?<table>(?:\\.|[^'\\])*)'\s*\.split\(\s*'\|'\s*\)""",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex ChapterCodeToken = new(@"\b[0-9A-Za-z]+\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string MangaReaderSite(Uri source)
    {
        if (source == null || !MangaReaderRoute.IsMatch(source.AbsolutePath)) return null;
        if (FanFoxSites.Any(site => IsPostVideoAddress(source, site))) return "fanfox.net";
        if (IsPostVideoAddress(source, "mangahome.com") || IsPostVideoAddress(source, "mangakoi.com")) return "mangahome.com";
        return IsPostVideoAddress(source, "mangatown.com") ? "mangatown.com" : null;
    }

    private static bool IsMangaReaderFile(Uri source) =>
        MangaReaderSite(source) != null && MangaReaderRoute.Match(source.AbsolutePath).Groups["page"].Success;

    private async Task<DownloadFile> ResolveQueuedMangaImage(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        string site = saved.EngineHost switch
        {
            "mangahomecomcrawler" => "mangahome.com",
            "mangatowncom" or "mangatowncomcrawler" => "mangatown.com",
            "mangakakalot" => "mangakakalot.gg",
            _ => "fanfox.net"
        };
        if (IsMangaReaderFile(saved.Url) && MangaReaderSite(saved.Url) == site)
        {
            var pages = await DiscoverMangaReader(saved.Url, destination, false, token);
            var page = pages?.SingleOrDefault()?.Files.SingleOrDefault();
            return await ProbeQueuedFile(saved, page, OpenMangaReaderFile, token);
        }

        if (!IsPublishedFileDelivery(saved.Url)) return null;
        bool chapter = site == "mangakakalot.gg"
            ? (IsPostVideoAddress(source, site) || IsPostVideoAddress(source, "mangakakalot.com")) &&
                KakalotRoute.Match(source.AbsolutePath).Groups["chapter"].Success
            : MangaReaderSite(source) == site && MangaReaderRoute.Match(source.AbsolutePath).Groups["chapter"].Success;
        if (!chapter) return null;
        var packages = await DiscoverMangaReader(source, destination, false, token);
        var images = packages?.SelectMany(package => package.Files).Where(file => file.Url == saved.Url &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (images?.Length != 1) return null;
        var image = images[0];
        Uri referrer = image.SavedHttpHeaders?.TryGetValue("Referer", out string value) == true ? new Uri(value) : source;
        return await ProbeQueuedFile(saved, image,
            (file, range, cancellation) => OpenKFileDelivery(file, file.Url, range, cancellation, referrer), token, saved.Url);
    }

    private async Task<IReadOnlyList<Package>> DiscoverMangaReader(Uri source, string destination, bool expand, CancellationToken token)
    {
        const string kakalot = "mangakakalot.gg";
        if ((IsPostVideoAddress(source, kakalot) || IsPostVideoAddress(source, "mangakakalot.com")) && KakalotRoute.IsMatch(source.AbsolutePath))
            return await DiscoverKakalot(source, destination, expand, token);
        string site = MangaReaderSite(source);
        if (site == null) return null;
        var route = MangaReaderRoute.Match(source.AbsolutePath);
        var start = MangaReaderAddress(source, site);
        string series = route.Groups["series"].Value;
        string chapter = route.Groups["chapter"].Value;
        if (chapter.Length == 0)
        {
            if (!expand) return null;
            var (overview, markup) = await ReadPublicVideoPost(start, site, token);
            if (markup == null) return null;
            var chapters = new HashSet<Uri>();
            foreach (Match link in LCatalogLink.Matches(markup))
            {
                var target = ReadMediaLink(overview, link.Groups["url"].Value);
                if (MangaReaderSite(target) != site) continue;
                var targetRoute = MangaReaderRoute.Match(target.AbsolutePath);
                if (!targetRoute.Groups["chapter"].Success || !string.Equals(series, targetRoute.Groups["series"].Value, StringComparison.OrdinalIgnoreCase))
                    continue;
                chapters.Add(new Uri(start, "/manga/" + series + "/" + targetRoute.Groups["chapterPath"].Value + "/"));
            }
            var completed = new List<Package>();
            foreach (var target in chapters)
            {
                token.ThrowIfCancellationRequested();
                var found = await DiscoverMangaReader(target, destination, false, token);
                if (found != null) completed.AddRange(found);
            }
            return completed;
        }

        bool single = route.Groups["page"].Success;
        var root = new Uri(start, "/manga/" + series + "/" + route.Groups["chapterPath"].Value + "/");
        var requested = single ? start : site == "mangatown.com" ? root : new Uri(root, "1.html");
        var (page, html) = await ReadPublicVideoPost(requested, site, token);
        if (html == null || MangaReaderSite(page) != site || ChapterSiteBlocked.IsMatch(html)) return null;
        var package = new Package { Source = source, Name = FileNames.Safe(series + "_chapter_" + chapter), Destination = destination };
        var images = ReadChapterImages(page, html, false).ToArray();
        string extension = images.Length == 0 ? ".jpg" : ChapterImageExtension(images[0]);
        if (single && int.TryParse(route.Groups["page"].Value, out int chosen) && chosen > 0)
        {
            AddEGalleryFile(package, start, MangaReaderFilename(series, chapter, chosen, extension));
            return new[] { package };
        }

        int count = ChapterOption.Matches(html).Cast<Match>().Concat(ChapterPageCount.Matches(html).Cast<Match>())
            .Select(item => int.TryParse(item.Groups["page"].Value, out int value) ? value : 0)
            .Where(value => value <= 10000).DefaultIfEmpty(0).Max();
        if (count > 0)
            for (int index = 1; index <= count; index++)
                AddEGalleryFile(package, new Uri(root, index.ToString(CultureInfo.InvariantCulture) + ".html"),
                    MangaReaderFilename(series, chapter, index, extension));
        else if (images.Length > 0)
            for (int index = 0; index < images.Length; index++)
                AddMangaImage(package, images[index], page, MangaReaderFilename(series, chapter, index + 1, ChapterImageExtension(images[index])));
        return package.Files.Count > 0 ? new[] { package } : null;
    }

    private static Uri MangaReaderAddress(Uri source, string site) =>
        new UriBuilder(JPublicAddress(source)) { Host = site == "mangatown.com" ? "www.mangatown.com" : site }.Uri;

    private static string MangaReaderFilename(string series, string chapter, int index, string extension)
    {
        string[] number = chapter.Split('.');
        string formatted = number[0].PadLeft(4, '0') + (number.Length > 1 ? "." + number[1] : "");
        return series + "_" + formatted + "_" + index.ToString("000", CultureInfo.InvariantCulture) + extension;
    }

    private static string ChapterImageExtension(Uri address) =>
        FileNames.Extension(address.AbsolutePath) is { Length: > 0 } extension ? extension : ".jpg";

    private static void AddMangaImage(Package package, Uri address, Uri page, string name)
    {
        AddEGalleryFile(package, address, name);
        package.Files.Last().SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
    }

    private static IEnumerable<Uri> ReadChapterImages(Uri page, string html, bool kakalot)
    {
        var reader = ChapterReaderStart.Match(html);
        if (kakalot && reader.Success)
        {
            int start = reader.Index + reader.Length;
            int end = html.IndexOf("</div", start, StringComparison.OrdinalIgnoreCase);
            html = end < 0 ? html.Substring(start) : html.Substring(start, end - start);
        }
        var files = new List<Uri>();
        foreach (Match tag in ChapterImages.Matches(html))
        {
            string attributes = tag.Groups["attributes"].Value;
            if (ReadHtmlAttribute(attributes, "id") != "image" &&
                !ReadHtmlAttribute(attributes, "class").Split(' ').Contains("image") &&
                !(kakalot && (reader.Success || ReadHtmlAttribute(attributes, "loading") == "lazy"))) continue;
            string lazy = ReadHtmlAttribute(attributes, "data-src");
            var address = ReadMediaLink(page, lazy.Length > 0 ? lazy : ReadHtmlAttribute(attributes, "src"));
            if (address != null) files.Add(address);
        }
        return files.Distinct();
    }

    private async Task<HttpResponseMessage> OpenMangaReaderFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string site = MangaReaderSite(file.Url);
        var start = MangaReaderAddress(file.Url, site);
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null || MangaReaderSite(page) != site || ChapterSiteBlocked.IsMatch(html))
            throw new IOException("The manga reader did not provide this page.");
        var image = ReadChapterImages(page, html, false).FirstOrDefault() ??
            ReadMediaLink(page, ChapterStoredImage.Match(html).Groups["url"].Value);
        if (image == null && site != "mangatown.com")
        {
            string id = ChapterPlayerId.Match(html).Groups["id"].Value;
            string index = MangaReaderRoute.Match(start.AbsolutePath).Groups["page"].Value;
            if (id.Length > 0)
            {
                var scriptUrl = new Uri(start, "chapterfun.ashx?cid=" + id + "&page=" + index + "&key=");
                using var request = new HttpRequestMessage(HttpMethod.Get, scriptUrl);
                request.Headers.Referrer = page;
                request.Headers.Add("X-Requested-With", "XMLHttpRequest");
                using var response = await SendForHeaders(request, token);
                if (response.IsSuccessStatusCode) image = ReadChapterScriptImage(page, await ReadText(response.Content, token));
            }
        }
        if (image == null) throw new IOException("The manga reader did not publish an image for this page.");
        return await OpenKFileDelivery(file, image, range, token, page);
    }

    private static Uri ReadChapterScriptImage(Uri page, string script)
    {
        var packed = ChapterPacking.Match(script);
        if (packed.Success && int.TryParse(packed.Groups["base"].Value, out int radix) && radix is >= 2 and <= 62)
        {
            var entries = packed.Groups["table"].Value.Split('|');
            script = ChapterCodeToken.Replace(packed.Groups["body"].Value, token =>
            {
                int index = 0;
                foreach (char character in token.Value)
                {
                    int digit = character <= '9' ? character - '0' : character <= 'Z' ? character - 'A' + 36 : character - 'a' + 10;
                    if (radix <= 36 && char.IsUpper(character)) digit -= 26;
                    if (digit < 0 || digit >= radix || index > entries.Length / radix) return token.Value;
                    index = index * radix + digit;
                    if (index >= entries.Length) return token.Value;
                }
                return entries[index].Length == 0 ? token.Value : entries[index];
            }).Replace("\\\"", "\"").Replace("\\/", "/").Replace("\\'", "'");
        }
        string prefix = ChapterImageRoot.Match(script).Groups["value"].Value;
        string item = ChapterImageValue.Match(script).Groups["value"].Value;
        return prefix.Length == 0 || item.Length == 0 ? null : ReadMediaLink(page, prefix + item);
    }

    private async Task<IReadOnlyList<Package>> DiscoverKakalot(Uri source, string destination, bool expand, CancellationToken token)
    {
        const string site = "mangakakalot.gg";
        var address = new UriBuilder(JPublicAddress(source)) { Host = site }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, site, token);
        if (html == null || ChapterSiteBlocked.IsMatch(html)) return null;
        var entry = KakalotRoute.Match(page.AbsolutePath);
        string series = entry.Groups["series"].Value;
        string chapter = entry.Groups["chapter"].Value;
        if (series.Length == 0) return null;
        if (chapter.Length > 0)
        {
            var images = ReadChapterImages(page, html, true).ToArray();
            var result = new Package { Source = source, Name = FileNames.Safe(series + "_chapter_" + chapter), Destination = destination };
            var referrer = ChapterReaderStart.IsMatch(html) ? page : new Uri(page, "/");
            for (int index = 0; index < images.Length; index++)
                AddMangaImage(result, images[index], referrer, MangaReaderFilename(series, chapter, index + 1, ChapterImageExtension(images[index])));
            return result.Files.Count > 0 ? new[] { result } : null;
        }

        if (!expand) return null;
        var chapters = new HashSet<Uri>();
        int offset = 0;
        for (int batch = 0; batch < 1000; batch++)
        {
            var endpoint = new Uri(page, "/api/manga/" + series + "/chapters?limit=50&offset=" + offset.ToString(CultureInfo.InvariantCulture));
            var data = Map(await ReadMProviderJson(endpoint, page, token), "data");
            var rows = ArdObjects(data, "chapters");
            int previous = chapters.Count;
            foreach (var row in rows)
            {
                string slug = Get(row, "chapter_slug") ?? "";
                if (slug.Length == 0 || slug.Contains("/") || slug.Contains("\\") || slug.Contains("?") || slug.Contains("#")) continue;
                var chapterPage = new Uri(page, "/manga/" + series + "/" + slug);
                if (KakalotRoute.Match(chapterPage.AbsolutePath).Groups["chapter"].Success) chapters.Add(chapterPage);
            }
            if (chapters.Count == previous || !KFileTrue(Map(data, "pagination"), "has_more")) break;
            offset += rows.Length;
        }
        if (chapters.Count == 0)
            foreach (Match href in LCatalogLink.Matches(html))
            {
                var target = ReadMediaLink(page, href.Groups["url"].Value);
                if (!IsPostVideoAddress(target, site)) continue;
                var match = KakalotRoute.Match(target.AbsolutePath);
                if (match.Groups["chapter"].Success && string.Equals(match.Groups["series"].Value, series, StringComparison.OrdinalIgnoreCase))
                    chapters.Add(target);
            }
        return await DiscoverBundleTargets(chapters, destination, token);
    }
}
