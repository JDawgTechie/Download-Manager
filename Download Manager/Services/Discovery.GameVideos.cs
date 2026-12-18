using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string GameStar = "gamestar.de";
    private const string Gaskrank = "gaskrank.tv";
    private static readonly Regex GameStarEmbedded = new("""["'](?<url>/videos/media[^"'<>\s]*)["']|<content\b[^>]*\burl\s*=\s*["'](?<url>https://[^"']+)["'][^>]*\btype\s*=\s*["']video""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GameStarDailyMotion = new("""["']dmId["']\s*:\s*["'](?<value>[a-z0-9]{4,32})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GaskrankVideo = new(@"\A/tv/[^/]+/[^/]+\.htm\z", RegexOptions.IgnoreCase);
    private static readonly Regex GaskrankList = new(@"\A/tv/(?:[^/]+/)*[^/]*(?:/|\.htm)\z", RegexOptions.IgnoreCase);

    private async Task<DownloadFile> ResolveQueuedGameVideo(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        string site = saved.EngineHost is GameStar or "gamestardecrawler" ? GameStar : Gaskrank;
        bool IsVideoPage(Uri address) => IsPostVideoAddress(address, site) && (site == GameStar
            ? address.AbsolutePath.StartsWith("/videos/", StringComparison.OrdinalIgnoreCase) && FileNames.Extension(address.AbsolutePath) is not (".mp4" or ".webm" or ".m3u8")
            : GaskrankVideo.IsMatch(address.AbsolutePath));
        var page = IsVideoPage(saved.Url) ? saved.Url : IsVideoPage(source) ? source : null;
        if (page == null || saved.RequiresAccount) return null;
        var videos = await DiscoverGameVideos(page, destination, false, token);
        if (videos == null) return null;
        var package = new Package { Source = page, Destination = destination };
        package.Files.AddRange(videos.SelectMany(item => item.Files).Where(file => file.Hls == null &&
            (!IsPublishedFileDelivery(saved.Url) || IsVideoPage(saved.Url) || file.Url.AbsolutePath == saved.Url.AbsolutePath)));
        return await MatchQueuedPublishedMedia(saved, package,
            address => IsPublishedFileDelivery(address) && (site != Gaskrank || IsHost(address, Gaskrank)), token, requireName: true);
    }

    private async Task<IReadOnlyList<Package>> DiscoverGameVideos(Uri source, string destination, bool expand, CancellationToken token)
    {
        bool gameStar = IsPostVideoAddress(source, GameStar) && source.AbsolutePath.StartsWith("/videos/", StringComparison.OrdinalIgnoreCase);
        bool gaskrank = IsPostVideoAddress(source, Gaskrank) && GaskrankList.IsMatch(source.AbsolutePath);
        if (!gameStar && !gaskrank || !expand && gaskrank && !GaskrankVideo.IsMatch(source.AbsolutePath)) return null;
        string site = gameStar ? GameStar : Gaskrank;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;

        var results = new List<Package>();
        var targets = new HashSet<Uri>();
        var published = new HashSet<Uri>();
        string title = EGalleryTitle(page, html);
        if (gameStar)
        {
            ReadGameStarPage(page, html, true);
            foreach (var endpoint in targets.Where(target => IsHost(target, GameStar)).Take(16).ToArray())
            {
                using var response = await GetFollowing(endpoint, token, (_, target) =>
                {
                    if (target.Scheme != "https" || !IsPostVideoAddress(target, site))
                        throw new System.IO.InvalidDataException("The video metadata redirected outside GameStar.");
                });
                if (response.IsSuccessStatusCode)
                    ReadGameStarPage(response.RequestMessage.RequestUri, await ReadText(response.Content, token), false);
            }
        }
        else
        {
            await AddGaskrankVideo(page, html);
            if (expand)
                foreach (Match link in AlphaEpisodeAnchors.Matches(html))
                {
                    string attrs = link.Groups["attributes"].Value;
                    if (ReadHtmlAttribute(attrs, "class").IndexOf("gkVidPu", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                    if (address != null && address != page && IsHost(address, Gaskrank) && GaskrankVideo.IsMatch(address.AbsolutePath))
                        targets.Add(address);
                }
            foreach (var address in targets.Take(100))
            {
                var (videoPage, markup) = await ReadPublicVideoPost(address, site, token);
                if (markup != null) await AddGaskrankVideo(videoPage, markup);
            }
        }
        if (gameStar)
        {
            foreach (var stream in published.OrderByDescending(EMediaQuality))
                await AddGameVideo(page, stream, title);
            if (expand)
                results.AddRange(await DiscoverBundleTargets(targets.Where(target => !IsHost(target, GameStar)).Take(32), destination, token));
        }
        return results.Count == 0 ? null : results;

        void ReadGameStarPage(Uri address, string markup, bool collectEndpoints)
        {
            foreach (var media in ReadPublishedEVideo(address, markup, site)) published.Add(media);
            foreach (Match match in GameStarEmbedded.Matches(markup))
            {
                var media = ReadMediaLink(address, match.Groups["url"].Value);
                if (media == null) continue;
                if (IsHost(media, GameStar) && media.AbsolutePath.StartsWith("/videos/media", StringComparison.OrdinalIgnoreCase))
                {
                    if (collectEndpoints && media != address) targets.Add(media);
                }
                else published.Add(media);
            }
            foreach (Match match in GameStarDailyMotion.Matches(markup))
                targets.Add(new Uri("https://www.dailymotion.com/video/" + match.Groups["value"].Value));
        }

        async Task AddGaskrankVideo(Uri address, string markup)
        {
            if (!GaskrankVideo.IsMatch(address.AbsolutePath)) return;
            var media = ReadPublishedEVideo(address, markup, site)
                .Concat(FVideoAbsolute.Matches(markup.Replace(@"\/", "/")).Cast<Match>()
                    .Select(match => ReadMediaLink(address, match.Groups["url"].Value)))
                .Where(link => link != null && IsHost(link, Gaskrank)).Distinct().OrderByDescending(EMediaQuality).FirstOrDefault();
            if (media != null) await AddGameVideo(address, media, EGalleryTitle(address, markup));
        }

        async Task AddGameVideo(Uri address, Uri media, string name)
        {
            string extension = FileNames.Extension(media.AbsolutePath).ToLowerInvariant();
            if (extension == ".m3u8")
            {
                var playlist = await DiscoverHlsPackage(address, media, name, destination, token);
                if (playlist != null) results.Add(playlist);
                return;
            }
            if (extension is not (".mp4" or ".webm")) return;
            var package = new Package { Source = address, Destination = destination, Name = name };
            AddEGalleryFile(package, media, name + extension);
            package.Files[0].ProtectedHttpHeaders = ProtectSavedHttpRequest(media, new Dictionary<string, string> { ["Referer"] = address.AbsoluteUri }, null);
            results.Add(package);
        }
    }
}
