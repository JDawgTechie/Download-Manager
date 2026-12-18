using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Webtoons = "webtoons.com";
    private static readonly Regex WebtoonPath = Route(@"/[a-z-]+/[^/]+/[^/]+/(?:list|[^/]+/viewer)");
    private static readonly Regex WebtoonPanel = new(@"\A#panel-(?<value>[1-9][0-9]{0,3})\z", RegexOptions.CultureInvariant);
    private static readonly Regex WebtoonIdentifier = new(@"\A[0-9]{1,12}\z", RegexOptions.CultureInvariant);
    private static readonly Regex WebtoonEpisodeRow = new(
        """<li\b[^>]*\bid\s*=\s*["']episode_[0-9]+["'][^>]*>\s*<a\b(?<attrs>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static (string Series, string Episode) WebtoonSelection(Uri source)
    {
        if (!IsPostVideoAddress(source, Webtoons) || !WebtoonPath.IsMatch(source.AbsolutePath)) return default;
        var query = HttpUtility.ParseQueryString(source.Query);
        string title = query["title_no"];
        if (!WebtoonIdentifier.IsMatch(title ?? "")) return default;
        if (source.AbsolutePath.TrimEnd('/').EndsWith("/list", StringComparison.OrdinalIgnoreCase)) return (title, null);
        string episode = query["episode_no"];
        return WebtoonIdentifier.IsMatch(episode ?? "") ? (title, episode) : default;
    }

    private static bool IsWebtoonImage(Uri image) => image is { Scheme: "https" } &&
        (IsPostVideoAddress(image, "webtoon-phinf.pstatic.net") || IsPostVideoAddress(image, "webtoon-phinf.pstatic.net.nheos.com") ||
            IsPostVideoAddress(image, "webtoon-phinf.pstatic.net.nimg.jp")) &&
        FileNames.Extension(image.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif";

    private async Task<(Uri Page, string Title, Uri[] Panels)> ReadWebtoonEpisode(Uri source, CancellationToken token)
    {
        var selected = WebtoonSelection(source);
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Webtoons, token);
        if (html == null || selected.Episode == null || WebtoonSelection(page) != selected) return default;
        string title = WebUtility.HtmlDecode(EGalleryTitle(page, html));
        if (title.IndexOf("locked)", StringComparison.OrdinalIgnoreCase) >= 0) return default;
        var panels = SMediaTag.Matches(html).Cast<Match>()
            .Where(match => match.Groups["kind"].Value.Equals("img", StringComparison.OrdinalIgnoreCase) &&
                ReadHtmlAttribute(match.Groups["value"].Value, "class").Split(' ').Contains("_images"))
            .Select(match => ReadMediaLink(page, ReadHtmlAttribute(match.Groups["value"].Value, "data-url")))
            .Where(IsWebtoonImage).Take(9999).ToArray();
        return (page, title, panels);
    }

    private static string WebtoonPanelName(Uri panel, int number) => FileNames.Safe(number.ToString("D4", CultureInfo.InvariantCulture) +
        "_" + Uri.UnescapeDataString(panel.Segments.Last()));

    private async Task<IReadOnlyList<Package>> DiscoverWebtoons(Uri source, string destination, bool expand, CancellationToken token)
    {
        var (series, episode) = WebtoonSelection(source);
        if (series == null) return null;
        if (episode != null)
        {
            var (page, title, panels) = await ReadWebtoonEpisode(source, token);
            if (panels is not { Length: > 0 }) return null;
            var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(title) };
            string requested = FilePageValue(WebtoonPanel, source.Fragment);
            for (int index = 0; index < panels.Length; index++)
            {
                string panel = (index + 1).ToString(CultureInfo.InvariantCulture);
                if (requested.Length > 0 && panel != requested) continue;
                AddEGalleryFile(package, new UriBuilder(page) { Fragment = "panel-" + panel }.Uri, WebtoonPanelName(panels[index], index + 1));
                package.Files.Last().RelativeFolder = FileNames.Safe(episode + " " + title);
            }
            return package.Files.Count == 0 ? null : new[] { package };
        }

        if (!expand) return null;
        var pages = new Queue<Uri>();
        pages.Enqueue(JPublicAddress(source));
        var visitedPages = new HashSet<int>();
        var seenEpisodes = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Package>();
        while (pages.Count > 0 && visitedPages.Count < 100 && seenEpisodes.Count < 1000)
        {
            var next = pages.Dequeue();
            string number = HttpUtility.ParseQueryString(next.Query)["page"] ?? "1";
            if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int current) || current <= 0 ||
                !visitedPages.Add(current)) continue;
            var (page, html) = await ReadPublicVideoPost(next, Webtoons, token);
            if (html == null || WebtoonSelection(page) != (series, null)) continue;
            foreach (Match match in WebtoonEpisodeRow.Matches(html))
            {
                var address = ReadMediaLink(page, ReadHtmlAttribute(match.Groups["attrs"].Value, "href"));
                var selection = WebtoonSelection(address);
                if (selection.Series != series || selection.Episode == null || !seenEpisodes.Add(selection.Episode)) continue;
                var packages = await DiscoverWebtoons(address, destination, false, token);
                if (packages != null) result.AddRange(packages);
                if (seenEpisodes.Count >= 1000) break;
            }
            foreach (var target in SPageLinks(page, html))
                if (WebtoonSelection(target) == (series, null) && target.AbsolutePath == page.AbsolutePath &&
                    int.TryParse(HttpUtility.ParseQueryString(target.Query)["page"], NumberStyles.None, CultureInfo.InvariantCulture, out int pageNumber) &&
                    pageNumber > 0 && !visitedPages.Contains(pageNumber))
                    pages.Enqueue(target);
        }
        return result.Count == 0 ? null : result;
    }

    private async Task<DownloadFile> ResolveQueuedWebtoonPanel(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.HasSegmentedMedia) return null;
        var page = WebtoonSelection(saved.Url).Episode != null ? saved.Url : source;
        if (WebtoonSelection(page).Episode == null) return null;
        var packages = await DiscoverWebtoons(page, destination, false, token);
        var matches = packages?.SelectMany(package => package.Files).Where(file =>
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Url == saved.Url && RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved)) is { } restored)
            return restored;
        return await ProbeQueuedFile(saved, current, OpenWebtoonPanel, token, IsWebtoonImage(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenWebtoonPanel(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string identifier = FilePageValue(WebtoonPanel, file.Url.Fragment);
        if (!int.TryParse(identifier, NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index < 1)
            throw new IOException("The saved Webtoon image has no panel number.");
        var (page, _, panels) = await ReadWebtoonEpisode(file.Url, token);
        if (panels == null || index > panels.Length || WebtoonPanelName(panels[index - 1], index) != file.Name)
            throw new IOException("Webtoons did not return the matching panel.");
        return await OpenAdditionalUFile(file, page, panels[index - 1], IsWebtoonImage, range, token);
    }
}
