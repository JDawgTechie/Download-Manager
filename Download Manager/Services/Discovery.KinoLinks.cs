using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex KinoHost = new(@"\A(?:kinos\.to|kinox\.ae|(?:kinox|kinoy|kinoz)\.(?:af|ai|am|click|cloud|club|digital|direct|express|fan|fun|bar|fyi|gratis|gs|gy|io|li|lol|me|mobi|ms|nu|pe|party|pub|sg|si|space|sx|tel|to|tube|tv|wtf|salon|fast))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex KinoSeries = new(@"\A/Stream/(?<slug>[\w-]+)\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex KinoMovie = new(@"\A/[0-9]+-[\w-]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex KinoDataLink = new("""\bdata-link\s*=\s*["'](?<url>https://[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KinoSeriesAddress = new("""\bAddr=(?<value>[^<>"'&\s]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KinoSeriesId = new(@"\bSeriesID=(?<value>[0-9]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KinoSeasonOptions = new(
        """<option\b(?<attrs>[^>]*)>\s*Staffel\s+(?<season>[0-9]+)\s*</option>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KinoMirrorEntries = new(
        """<li\b[^>]*\bid\s*=\s*["']Hoster_(?<host>[0-9]+)["'][^>]*>(?<markup>.*?)</li>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex KinoMirrorIndex = new(@"\bMirror=(?<value>[0-9]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KinoStreamUrl = new("""\b(?:href|src)\s*=\s*["'](?<url>[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KinoEpisodeList = new(@"\A[0-9]+(?:,[0-9]+)*\z", RegexOptions.CultureInvariant);

    private static string KinoSite(Uri source)
    {
        if (!IsWebDestination(source) || !source.IsDefaultPort) return null;
        string host = FolderDomain(source);
        if (KinoHost.IsMatch(host)) return host;
        int offset = host.IndexOf('.');
        return offset > 0 && host.Substring(0, offset).All(letter => letter == 'w' || char.IsDigit(letter)) &&
            KinoHost.IsMatch(host.Substring(offset + 1)) ? host.Substring(offset + 1) : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverKinoLinks(Uri source, string destination, CancellationToken token)
    {
        string site = KinoSite(source);
        if (site == null || !KinoSeries.IsMatch(source.AbsolutePath) && !KinoMovie.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), site, token);
        if (html == null) return null;
        var targets = new HashSet<Uri>();
        var trailers = new HashSet<Uri>();
        var blocked = new HashSet<Uri>();
        foreach (Match item in KinoDataLink.Matches(html)) Add(item.Groups["url"].Value);
        foreach (Match tag in HMediaTag.Matches(html))
        {
            if (!tag.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase)) continue;
            string src = ReadHtmlAttribute(tag.Groups["attrs"].Value, "src");
            if (src.IndexOf("/embed/download/", StringComparison.OrdinalIgnoreCase) >= 0) Add(src);
        }
        string series = KinoSeriesId.Match(html).Groups["value"].Value;
        string addr = KinoSeriesAddress.Match(html).Groups["value"].Value;
        if (addr.Length == 0) addr = KinoSeries.Match(page.AbsolutePath).Groups["slug"].Value;
        if (addr.Length > 0)
        {
            var seasons = KinoSeasonOptions.Matches(html).Cast<Match>().ToArray();
            if (seasons.Length == 0) await ReadMirrors(html, null, null);
            else if (series.Length > 0)
                foreach (var season in seasons)
                {
                    string episodes = ReadHtmlAttribute(season.Groups["attrs"].Value, "rel");
                    if (!KinoEpisodeList.IsMatch(episodes)) continue;
                    string number = season.Groups["season"].Value;
                    foreach (string episode in episodes.Split(',').Distinct())
                    {
                        string query = "/aGET/MirrorByEpisode/?Addr=" + Uri.EscapeDataString(WebUtility.UrlDecode(addr)) +
                            "&SeriesID=" + series + "&Season=" + number + "&Episode=" + episode;
                        string markup = await ReadKinoResponse(new Uri(page, query));
                        if (markup != null) await ReadMirrors(markup, number, episode);
                    }
                }
        }
        var packages = await DiscoverBundleTargets(targets.Count > 0 ? targets : trailers, destination, token);
        if (packages.Count > 0 || RequestBrowserLink == null || blocked.Count == 0) return packages;
        var handoff = new HashSet<Uri>();
        foreach (Uri relay in blocked)
        {
            var (picked, _) = await RequestBrowserLink(relay, token);
            if (IsPublishedFileDelivery(picked) && KinoSite(picked) == null) handoff.Add(picked);
        }
        return await DiscoverBundleTargets(handoff, destination, token);

        void Add(string raw)
        {
            var target = ReadMediaLink(page, raw);
            if (target == null || target == page) return;
            if (KinoSite(target) != null)
            {
                if (target.AbsolutePath.StartsWith("/redirect", StringComparison.OrdinalIgnoreCase)) blocked.Add(target);
                return;
            }
            if (IsHost(target, "youtube.com") || IsHost(target, "youtu.be")) trailers.Add(target);
            else targets.Add(target);
        }

        async Task ReadMirrors(string markup, string season, string episode)
        {
            foreach (Match item in KinoMirrorEntries.Matches(markup))
            {
                string host = item.Groups["host"].Value;
                string body = item.Groups["markup"].Value;
                string mirror = KinoMirrorIndex.Match(body).Groups["value"].Value;
                if (mirror.Length == 0 && body.IndexOf("1/1", StringComparison.Ordinal) >= 0) mirror = "1";
                if (mirror.Length == 0) continue;
                string location = "/aGET/Mirror/" + Uri.EscapeDataString(WebUtility.UrlDecode(addr)) + "&Hoster=" + host + "&Mirror=" + mirror;
                if (season != null) location += "&Season=" + season + "&Episode=" + episode;
                string json = await ReadKinoResponse(new Uri(page, location));
                if (json == null || !json.TrimStart().StartsWith("{", StringComparison.Ordinal)) continue;
                var data = Parse(json);
                string stream = Get(data, "Stream");
                if (string.IsNullOrWhiteSpace(stream)) continue;
                string url = KinoStreamUrl.Match(stream).Groups["url"].Value;
                Add(url.Length == 0 ? stream.Trim() : url);
            }
        }

        async Task<string> ReadKinoResponse(Uri address)
        {
            using var response = await GetFollowing(address, token, (request, target) =>
            {
                if (target.Scheme != "https" || !IsPostVideoAddress(target, site))
                    throw new InvalidDataException("The mirror catalog redirected outside its provider.");
                request.Headers.Referrer = page;
                request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            });
            return response.IsSuccessStatusCode ? await ReadText(response.Content, token) : null;
        }
    }
}