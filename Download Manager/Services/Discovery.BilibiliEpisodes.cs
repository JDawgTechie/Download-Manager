using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex BilibiliSeriesPath = new(
        @"\A/bangumi/(?:(?:play/(?<kind>ep|ss))|(?:media/(?<kind>md)))(?<id>[0-9]{1,18})/?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex BilibiliPageState = new(
        @"\bwindow\.__INITIAL_STATE__\s*=\s*(?<data>\{.*?\})\s*;|\bwindow\.__INITIAL_STATE__\s*=\s*(?<data>\{.*?\})\s*</script>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BilibiliPagePlayback = new(
        @"\bwindow\.__playinfo__\s*=\s*(?<data>\{.*?\})\s*(?:;|</script>)",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static Match BilibiliSeriesSelection(Uri page) =>
        IsPostVideoAddress(page, Bilibili) ? BilibiliSeriesPath.Match(page.AbsolutePath) : null;

    private static string BilibiliEpisodeReference(Uri page) =>
        BilibiliSeriesSelection(page) is { Success: true } selection && selection.Groups["kind"].Value == "ep"
            ? "ep" + selection.Groups["id"].Value : null;

    private async Task<(Dictionary<string, object> State, Dictionary<string, object> Playback)> ReadBilibiliEpisodePage(
        Uri address, CancellationToken token)
    {
        using var response = await GetFollowing(address, token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsPostVideoAddress(target, Bilibili) ||
                !string.Equals(target.AbsolutePath.TrimEnd('/'), address.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal))
                throw new InvalidDataException("Bilibili redirected outside the selected episode or season.");
            request.Headers.Accept.ParseAdd("text/html");
        });
        if (!response.IsSuccessStatusCode) return default;
        string html = await ReadText(response.Content, token);
        var state = ReadProviderJsonObject(BilibiliPageState.Match(html).Groups["data"].Value);
        var published = ReadProviderJsonObject(BilibiliPagePlayback.Match(html).Groups["data"].Value);
        var playback = Number(published, "code") == 0 ? Map(published, "data") ?? Map(published, "result") :
            Get(published, "code") == null ? published : null;
        return (state, playback);
    }

    private async Task<Package> DiscoverBilibiliEpisodes(Uri source, string destination, CancellationToken token)
    {
        if (BilibiliSeriesSelection(source) is not { Success: true } selection) return null;
        var page = new Uri("https://www.bilibili.com" + source.AbsolutePath.TrimEnd('/'));
        var (state, published) = await ReadBilibiliEpisodePage(page, token);
        if (state == null) return null;
        var media = Map(state, "mediaInfo");
        string title = FileNames.Safe(Get(media, "title") ?? Get(media, "chn_name") ?? "Bilibili");
        var package = new Package { Source = page, Destination = destination, Name = title };
        if (selection.Groups["kind"].Value == "ep")
        {
            long? id = BilibiliNumber(selection.Groups["id"].Value);
            var episode = Map(state, "epInfo");
            if (id != (Number(episode, "id") ?? Number(episode, "ep_id")) ||
                Number(episode, "cid") is not > 0) return null;
            AddBilibiliEpisodeFiles(package, page, episode, published);
        }
        else
        {
            var seen = new HashSet<long>();
            var episodes = ArdObjects(state, "epList").Concat(ArdObjects(media, "episodes"));
            foreach (var listed in episodes)
            {
                long? id = Number(listed, "id") ?? Number(listed, "ep_id") ?? Number(listed, "episode_id");
                if (id is not > 0 || !seen.Add(id.Value)) continue;
                var episodePage = new Uri("https://www.bilibili.com/bangumi/play/ep" + id.Value.ToString(CultureInfo.InvariantCulture));
                try
                {
                    var (episodeState, playback) = await ReadBilibiliEpisodePage(episodePage, token);
                    var episode = Map(episodeState, "epInfo");
                    if ((Number(episode, "id") ?? Number(episode, "ep_id")) != id ||
                        Number(listed, "cid") is long cid && Number(episode, "cid") != cid) continue;
                    AddBilibiliEpisodeFiles(package, episodePage, episode, playback);
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
                { }
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static bool IsBilibiliEpisodePlayable(Dictionary<string, object> episode, Dictionary<string, object> playback) =>
        episode != null && playback != null && !ArdFlag(episode, "is_preview") &&
        Number(Map(episode, "rights"), "area_limit") != 1 && !ArdFlag(Map(episode, "rights"), "area_limit") &&
        Number(playback, "is_preview") != 1 && !ArdFlag(playback, "is_preview") && !ArdFlag(playback, "drm") &&
        Number(playback, "drm_type") is not > 0;

    private static void AddBilibiliEpisodeFiles(Package package, Uri page,
        Dictionary<string, object> episode, Dictionary<string, object> publication)
    {
        if (!IsBilibiliEpisodePlayable(episode, publication) ||
            Number(episode, "cid") is not long cid || cid <= 0 ||
            Number(publication, "quality") is not long quality || quality <= 0) return;
        string id = BilibiliEpisodeReference(page);
        string number = Get(episode, "title") ?? Get(episode, "index") ?? id;
        string description = Get(episode, "long_title") ?? Get(episode, "index_title");
        string title = FileNames.Safe(package.Name + " - " + number + (string.IsNullOrEmpty(description) ? "" : " " + description));
        var progressive = ReadBilibiliProgressivePlan(publication);
        if (progressive != null)
        {
            AddBilibiliSegments(package, page, id, cid, title, progressive);
            return;
        }
        var tracks = ReadBilibiliDashPlan(publication, page, id, cid, quality);
        var file = CreateBilibiliDashFile(page, id, cid, title, quality, tracks);
        if (file != null) package.Files.Add(file);
    }

    private async Task<Dictionary<string, object>> RenewBilibiliEpisode(Uri page, string id, long cid, CancellationToken token)
    {
        if (BilibiliEpisodeReference(page) != id) return null;
        var (state, playback) = await ReadBilibiliEpisodePage(page, token);
        var episode = Map(state, "epInfo");
        return IsBilibiliEpisodePlayable(episode, playback) &&
            (Number(episode, "id") ?? Number(episode, "ep_id")) == BilibiliNumber(id.Substring(2)) &&
            Number(episode, "cid") == cid ? playback : null;
    }
}
