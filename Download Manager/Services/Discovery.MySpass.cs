using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string MySpass = "myspass.de";
    private static readonly Uri MySpassOrigin = new("https://www.myspass.de/");
    private static readonly Uri MySpassCms = new("https://cms-myspass.vanilla-ott.com/");
    private static readonly Regex MySpassPlayer = new(@"\A/player/(?:[^/]+/)+(?<id>[0-9]{1,18})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MySpassScripts = new(
        """<script\b[^>]*\bsrc=["'](?<value>[^"'<>]+\.js(?:\?[^"'<>]*)?)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MySpassWebToken = new(@"\bBearer\s+(?<value>[a-f0-9]{256})\b", RegexOptions.IgnoreCase);
    private static readonly Regex MySpassCdn = new(@"\buri\s*:\s*\x60(?<value>https://[a-z0-9.-]+)\$\{", RegexOptions.IgnoreCase);

    private static string MySpassId(Uri address)
    {
        if (!IsPostVideoAddress(address, MySpass)) return null;
        if (MySpassPlayer.Match(address.AbsolutePath) is { Success: true } player) return player.Groups["id"].Value;
        string path = address.AbsolutePath.TrimEnd('/');
        var query = HttpUtility.ParseQueryString(address.Query);
        string id = path == "/player" ? query["video"] : path == "/details" ? query["videoId"] : null;
        return LNumericId.IsMatch(id ?? "") ? id : null;
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadMySpass(Uri source, CancellationToken token)
    {
        string id = MySpassId(source);
        var canonical = source.AbsolutePath.TrimEnd('/') == "/details"
            ? new Uri(MySpassOrigin, "player?video=" + id) : JPublicAddress(source);
        var (page, html) = await ReadPublicVideoPost(canonical, MySpass, token);
        if (html == null) return default;
        var direct = HPublishedVideo(page, html).FirstOrDefault();
        if (direct != null) return (page, direct, EGalleryTitle(page, html));
        string access = FilePageValue(MySpassWebToken, html);
        string cdn = FilePageValue(MySpassCdn, html);
        var scripts = MySpassScripts.Matches(html).Cast<Match>()
            .Select(match => ReadMediaLink(page, match.Groups["value"].Value))
            .Where(candidate => IsPostVideoAddress(candidate, MySpass)).Distinct();
        foreach (var script in scripts)
        {
            if (access.Length > 0 && cdn.Length > 0) break;
            using var response = await GetFollowing(script, token, (_, address) =>
            {
                if (address.Scheme != "https" || !IsPostVideoAddress(address, MySpass))
                    throw new InvalidDataException("MySpass redirected outside its public player.");
            });
            if (!response.IsSuccessStatusCode) continue;
            string body = await ReadText(response.Content, token);
            if (access.Length == 0) access = FilePageValue(MySpassWebToken, body);
            if (cdn.Length == 0) cdn = FilePageValue(MySpassCdn, body);
        }
        if (access.Length == 0) return default;

        var endpoint = new Uri(MySpassCms, "api/videos/" + id + "?populate[season][fields]=name&populate[format][fields]=name");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", access);
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        using var metadata = await SendForHeaders(request, token);
        if (!metadata.IsSuccessStatusCode) return default;
        var data = Map(Map(Parse(await ReadText(metadata.Content, token)), "data"), "attributes");
        string title = Get(data, "title") ?? EGalleryTitle(page, html);
        string format = Get(Map(Map(Map(data, "format"), "data"), "attributes"), "name");
        var episode = Regex.Match(Get(data, "unique_name") ?? "", @"\bStaffel\s+(?<s>[0-9]+).*?\bFolge\s+(?<e>[0-9]+)", RegexOptions.IgnoreCase);
        string show = string.IsNullOrWhiteSpace(format) ? title : format;
        if (episode.Success) show += " - S" + episode.Groups["s"].Value.PadLeft(2, '0') + "E" + episode.Groups["e"].Value.PadLeft(2, '0');
        if (show.IndexOf(title, StringComparison.OrdinalIgnoreCase) < 0) show += " - " + title;

        string published = Get(data, "video_url");
        Uri media = null;
        if (Uri.TryCreate(published, UriKind.Absolute, out var absolute) && IsPublishedFileDelivery(absolute))
            media = absolute;
        else if (Uri.TryCreate(cdn, UriKind.Absolute, out var origin) && IsPublishedFileDelivery(origin))
            media = ReadMediaLink(origin, published);
        return (page, media, FileNames.Safe(show));
    }

    private async Task<DownloadFile> ResolveQueuedMyVideo(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        bool daddy = saved.EngineHost == "mydaddycc";
        bool IsEpisode(Uri address) => daddy ? IsMyDaddy(address) : MySpassId(address) != null;
        var page = IsEpisode(saved.Url) ? saved.Url : IsEpisode(source) ? source : null;
        Package package;
        if (page != null)
            package = daddy ? await DiscoverMyDaddy(page, destination, token) :
                (await DiscoverMySpass(page, destination, token, preferBest: false))?.SingleOrDefault();
        else if (!daddy && IsPostVideoAddress(source, MySpass) && source.AbsolutePath.TrimEnd('/') == "/details" &&
            IsPublishedFileDelivery(saved.Url) && saved.Size is > 0 && !saved.HasEstimatedSize)
        {
            var episodes = await DiscoverMySpass(source, destination, token, preferBest: false);
            var matches = episodes?.SelectMany(episode => episode.Files).Where(file => file.Hls == null &&
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            return matches?.Length == 1 ? await ProbeQueuedFile(saved, matches[0], OpenMySpass, token, saved.Url) : null;
        }
        else return null;
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        var target = !IsEpisode(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(), daddy ? OpenMyDaddy : OpenMySpass, token, target);
    }

    private async Task<IReadOnlyList<Package>> DiscoverMySpass(Uri source, string destination, CancellationToken token,
        bool preferBest = true)
    {
        if (MySpassId(source) != null)
        {
            var (page, media, title) = await ReadMySpass(source, token);
            if (media == null) return null;
            if (FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var playlist = await DiscoverHlsPackage(page, media, title, destination, token, page);
                if (playlist == null) return null;
                if (preferBest && playlist.Files.Count > 1)
                {
                    var best = playlist.Files.OrderByDescending(file => int.TryParse(
                        PublicKvsQuality.Match(file.Name).Groups["height"].Value, out int height) ? height : 0).First();
                    playlist.Files.RemoveAll(file => !ReferenceEquals(file, best));
                }
                return new[] { playlist };
            }
            var single = new Package { Source = source, Name = title, Destination = destination };
            AddEGalleryFile(single, page, title + ".mp4");
            return new[] { single };
        }

        if (!IsPostVideoAddress(source, MySpass) || source.AbsolutePath.TrimEnd('/') != "/details") return null;
        var (listing, html) = await ReadPublicVideoPost(JPublicAddress(source), MySpass, token);
        if (html == null) return null;
        var related = MirrorAnchors.Matches(html).Cast<Match>()
            .Select(link => ReadMediaLink(listing, ReadHtmlAttribute(link.Groups["attrs"].Value, "href")))
            .Where(uri => MySpassId(uri) != null).GroupBy(MySpassId, StringComparer.Ordinal).Select(group => group.First());
        var episodes = new List<Package>();
        foreach (var address in related)
        {
            var found = await DiscoverMySpass(address, destination, token, preferBest);
            if (found != null) episodes.AddRange(found);
        }
        return episodes;
    }

    private async Task<HttpResponseMessage> OpenMySpass(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _) = await ReadMySpass(file.Url, token);
        if (media == null) throw new IOException("MySpass did not renew the episode file.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
