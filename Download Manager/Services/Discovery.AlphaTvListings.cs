using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex AlphaShowPage = new(
        @"\A/(?:show|shows|series)/(?<show>[^/]+)(?:/episodes(?:/paged/[0-9]+)?)?/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AlphaShowLink = new(
        @"\A/(?:show|shows|series)/(?<show>[^/]+)/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AlphaEpisodeAnchors = new(
        @"<a\b(?<attributes>[^>]*)>(?<label>.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex AlphaMarkupTags = new(@"<[^>]*>", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex AlphaPreviousShowId = new(
        @"\bwindow\.Episodes\.ShowId\s*=\s*(?<id>[0-9]{1,20})", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex AlphaPreviousCategories = new(
        """["']CategoryId["']\s*:\s*(?<id>[0-9]{1,20})""", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex AlphaPreviousEpisodeId = new(
        """(?:["']WebTvVideoId["']|\bepisodesContext\(\)\s*,\s*\{\s*id)\s*:\s*(?<id>[0-9]{1,20})""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string AlphaShowName(string html, string slug)
    {
        string heading = WebUtility.HtmlDecode(AlphaTitles.Match(html).Groups["name"].Value).Trim();
        const string brand = " | AlphaTV";
        if (heading.EndsWith(brand, StringComparison.OrdinalIgnoreCase))
            heading = heading.Substring(0, heading.Length - brand.Length).Trim();
        return FileNames.Safe(heading.Length == 0 ? Uri.UnescapeDataString(slug).Replace('-', ' ') : heading);
    }

    private async Task<Package> DiscoverAlphaShow(Uri source, string destination, CancellationToken token)
    {
        if (!IsAlphaSite(source) || IsAlphaEpisode(source)) return null;
        string slug = AlphaShowPage.Match(source.AbsolutePath).Groups["show"].Value;
        if (slug.Length == 0) return null;
        string season = HttpUtility.ParseQueryString(source.Query)["season"];
        if (season != null && !AlphaVideoNumber.IsMatch(season)) return null;
        Uri Listing(Uri address) => new UriBuilder(address)
        {
            Scheme = "https", Port = -1, Fragment = "", Query = season == null ? "" : "season=" + season
        }.Uri;

        var first = Listing(source);
        var pending = new Queue<Uri>();
        pending.Enqueue(first);
        var pages = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { first.PathAndQuery };
        var videos = new Dictionary<string, DownloadFile>(StringComparer.Ordinal);
        var package = new Package { Source = first, Destination = destination, Name = AlphaShowName("", slug), UseSubfolder = true };
        string firstPageHtml = null;
        while (pending.Count != 0)
        {
            var address = pending.Dequeue();
            using var response = await GetFollowing(address, token, (_, target) =>
            {
                if (!IsAlphaSite(target) || target.Scheme != "https" ||
                    !string.Equals(AlphaShowPage.Match(target.AbsolutePath).Groups["show"].Value, slug, StringComparison.OrdinalIgnoreCase) ||
                    HttpUtility.ParseQueryString(target.Query)["season"] != season)
                    throw new InvalidDataException("Alpha TV redirected outside the selected show listing.");
            });
            if (!response.IsSuccessStatusCode) continue;
            var actual = response.RequestMessage.RequestUri;
            pages.Add(actual.PathAndQuery);
            string html = await ReadText(response.Content, token);
            if (firstPageHtml == null)
            {
                firstPageHtml = html;
                package.Name = AlphaShowName(html, slug);
            }

            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
                if (href.Length == 0 || !Uri.TryCreate(actual, href, out var link) || !IsAlphaSite(link) ||
                    !string.Equals(AlphaShowLink.Match(link.AbsolutePath).Groups["show"].Value, slug, StringComparison.OrdinalIgnoreCase))
                    continue;
                string id = AlphaEpisodePath.Match(link.AbsolutePath).Groups["id"].Value;
                if (id.Length > 0)
                {
                    string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim();
                    if (!videos.TryGetValue(id, out var file))
                    {
                        var episode = new UriBuilder(link) { Scheme = "https", Port = -1, Query = "", Fragment = "" }.Uri;
                        file = QueueAlphaEpisode(episode, package.Name, id);
                        videos.Add(id, file);
                    }
                    if (label.Length > 0) file.Name = FileNames.Safe(package.Name + " - " + label) + ".mp4";
                    continue;
                }
                if (!AlphaShowPage.IsMatch(link.AbsolutePath) || HttpUtility.ParseQueryString(link.Query)["season"] != season)
                    continue;
                var next = Listing(link);
                if (pages.Add(next.PathAndQuery)) pending.Enqueue(next);
            }
        }
        if (videos.Count == 0 && firstPageHtml != null)
            await DiscoverPreviousAlphaShow(first, firstPageHtml, package.Name, videos, token);
        foreach (var group in videos.GroupBy(entry => entry.Value.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() < 2) continue;
            foreach (var entry in group)
                entry.Value.Name = FileNames.Safe(Path.GetFileNameWithoutExtension(entry.Value.Name) + " - " + entry.Key) + ".mp4";
        }
        package.Files.AddRange(videos.Values);
        return package.Files.Count > 0 ? package : null;
    }

    private async Task DiscoverPreviousAlphaShow(Uri source, string html, string title,
        Dictionary<string, DownloadFile> videos, CancellationToken token)
    {
        string showId = AlphaPreviousShowId.Match(html).Groups["id"].Value;
        if (showId.Length == 0) return;
        const int pageSize = 50;
        foreach (string category in AlphaPreviousCategories.Matches(WebUtility.HtmlDecode(html)).Cast<Match>()
            .Select(match => match.Groups["id"].Value).Distinct(StringComparer.Ordinal))
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int page = 1; ; page++)
            {
                string path = "https://www.alphatv.gr/ajax/Isobar.AlphaTv.Components.Shows.Show.episodeslist";
                string query = "?Key=" + category + "&ShowId=" + showId + "&PageSize=" + pageSize.ToString(CultureInfo.InvariantCulture) +
                    "&Page=" + page.ToString(CultureInfo.InvariantCulture);
                var address = new Uri(path + query);
                using var response = await GetFollowing(address, token, (request, target) =>
                {
                    if (target != address) throw new InvalidDataException("Alpha TV redirected outside the selected episode listing.");
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                });
                if (!response.IsSuccessStatusCode) break;
                string markup = WebUtility.HtmlDecode(await ReadText(response.Content, token));
                var ids = AlphaPreviousEpisodeId.Matches(markup).Cast<Match>()
                    .Select(match => match.Groups["id"].Value).Distinct(StringComparer.Ordinal).ToArray();
                int before = seen.Count;
                foreach (string id in ids)
                {
                    seen.Add(id);
                    if (videos.ContainsKey(id)) continue;
                    var video = new UriBuilder(source) { Query = "vtype=episodes&vid=" + id + "&year=" + category + "&showId=" + showId }.Uri;
                    videos.Add(id, QueueAlphaEpisode(video, title, id));
                }
                if (ids.Length < pageSize || seen.Count == before) break;
            }
        }
    }

    private static DownloadFile QueueAlphaEpisode(Uri source, string title, string id) => new()
    {
        Url = source, Name = FileNames.Safe(title + " - " + id) + ".mp4",
        Category = FileCategory.Video, AlphaTvPending = true
    };

    internal async Task<HlsFile> PrepareListedAlphaEpisode(DownloadFile file, string destination, CancellationToken token)
    {
        var package = await DiscoverAlphaEpisode(file.Url, destination, token);
        if (package == null) throw new IOException("Alpha TV did not provide a supported video for this episode.");
        return package.Files[0].Hls;
    }
}
