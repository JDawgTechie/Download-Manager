using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Orf = "orf.at";
    private static readonly Uri OrfTelevision = new("https://on.orf.at/");
    private static readonly Uri OrfEpisodes = new("https://api-tvthek.orf.at/api/v4.3/public/episode/encrypted/");
    private static readonly Uri OrfAudio = new("https://audioapi.orf.at/");
    private static readonly Regex OrfPublicPath = new(@"\A/(?:video/[0-9]+|(?:index\.php/)?profile/[^/]+/[^/]+/[^/]+/[0-9]+|(?:player|programm)/[0-9]+/[^/]+|[a-z0-9]+/[0-9]+/[^/]+|radio/(?:stories/[0-9]+|[^/]+/sendung/[0-9]+)|artikel/[0-9]+|program/[^/]+/[^/]+\.html|(?:collection|podcast/highlights)/[0-9]+|podcasts?/[^/]+/[^/]+)(?:/[^/]+)*/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OrfOldVideo = new(@"/profile/[^/]+/[^/]+/[^/]+/(?<id>[0-9]+)", RegexOptions.IgnoreCase);
    private static readonly Regex OrfCurrentVideo = new(@"\A/video/(?<id>[0-9]+)(?:/|\z)", RegexOptions.IgnoreCase);
    private static readonly Regex OrfPodcast = new(@"\A/podcasts?/(?<station>[a-z0-9-]+)/(?<series>[a-z0-9-]+)(?:/(?<episode>[a-z0-9-]+))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OrfNuxt = new("""\bid\s*=\s*["']__NUXT_DATA__["'][^>]*>\s*(?<value>\[[^<]+\])""", RegexOptions.IgnoreCase);
    private static readonly Regex OrfEpisodeIndex = new("""["']encrypted_id["']\s*:\s*(?<value>[0-9]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex OrfEpisodeKey = new(@"\A[a-z0-9]{36}\z", RegexOptions.IgnoreCase);
    private static readonly Regex OrfRadioStory = new(@"\A/radio/stories/[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OrfAudioId = new("""\bdata-audio\s*=\s*["'](?<value>[0-9]+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex OrfAudioUrl = new("""["']url["']\s*:\s*["'](?<value>https://[^"']+)""", RegexOptions.IgnoreCase);
    private static readonly Regex OrfDate = new(@"\A(?<value>[0-9]{4}-[0-9]{2}-[0-9]{2})");
    private static readonly Regex OrfSelection = new(@"\A#orf=(?<key>[a-z0-9_.-]+)\z", RegexOptions.IgnoreCase);

    private sealed record OrfPublishedAsset(string Key, Uri Address, string Title, string Extension = null, long? Size = null);

    private static bool IsOrfPublication(Uri address) => IsPostVideoAddress(address, Orf) && OrfPublicPath.IsMatch(address.AbsolutePath);

    private static string OrfPublicationIdentity(Uri page)
    {
        var legacy = OrfOldVideo.Match(page.AbsolutePath);
        if (legacy.Success) return "video/" + legacy.Groups["id"].Value;
        var current = OrfCurrentVideo.Match(page.AbsolutePath);
        return page.Host == OrfTelevision.Host && current.Success
            ? "video/" + current.Groups["id"].Value : JPublicAddress(page).AbsoluteUri.TrimEnd('/');
    }

    private async Task<string> ReadOrfApi(Uri address, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("ORF is limiting requests. Try again later.");
        return response.IsSuccessStatusCode ? await ReadText(response.Content, token) : null;
    }

    private static string ReadOrfEpisodeKey(string html)
    {
        string nuxt = OrfNuxt.Match(html).Groups["value"].Value;
        if (nuxt.Length == 0) return null;
        if (new JavaScriptSerializer().DeserializeObject(nuxt) is not object[] items) return null;
        if (int.TryParse(FilePageValue(OrfEpisodeIndex, nuxt), out int index) && index < items.Length &&
            items[index] is string candidate && OrfEpisodeKey.IsMatch(candidate)) return candidate;
        return items.OfType<string>().FirstOrDefault(OrfEpisodeKey.IsMatch);
    }

    private async Task<(string Title, List<OrfPublishedAsset> Assets)> ReadOrfPublication(Uri source, CancellationToken token)
    {
        var old = OrfOldVideo.Match(source.AbsolutePath);
        var page = old.Success ? new Uri(OrfTelevision, "video/" + old.Groups["id"].Value) : JPublicAddress(source);
        var legacy = await ReadOrfLegacyRadio(page, token);
        if (legacy.Assets?.Count > 0 || OrfCollectionPath.IsMatch(page.AbsolutePath) && legacy.Assets != null) return legacy;
        var list = new List<OrfPublishedAsset>();
        var seen = new HashSet<Uri>();
        var podcast = OrfPodcast.Match(page.AbsolutePath);
        if (podcast.Success)
        {
            var address = new Uri(OrfAudio, $"radiothek/api/2.0/podcast/{podcast.Groups["station"].Value}/{podcast.Groups["series"].Value}?episodes&_o=sound.orf.at");
            var api = ReadProviderJsonObject(await ReadOrfApi(address, token));
            var payload = Map(api, "payload");
            string title = Get(payload, "title") ?? podcast.Groups["series"].Value;
            string selected = podcast.Groups["episode"].Value;
            foreach (var entry in ArdObjects(payload, "episodes"))
            {
                string slug = Get(entry, "slug");
                if (slug == null || !Regex.IsMatch(slug, @"\A[a-z0-9-]+\z", RegexOptions.IgnoreCase) ||
                    selected.Length > 0 && !selected.Equals(slug, StringComparison.OrdinalIgnoreCase)) continue;
                var enclosed = ArdObjects(entry, "enclosures").FirstOrDefault(data => Get(data, "type") == "audio/mpeg");
                Add("podcast-" + slug, Get(enclosed, "url"), Get(entry, "title") ?? title);
            }
            return (FileNames.Safe(title), list);
        }

        var (_, html) = await ReadPublicVideoPost(page, Orf, token);
        if (html == null) return (null, list);
        string name = EGalleryTitle(page, html);
        if (OrfRadioStory.IsMatch(page.AbsolutePath))
        {
            string id = FilePageValue(OrfAudioId, html);
            if (id.Length > 0)
            {
                string body = await ReadOrfApi(new Uri("https://bits.orf.at/filehandler/static-api/json/current/data.json?file=" + id), token);
                Add("radio-" + id, FilePageValue(OrfAudioUrl, (body ?? "").Replace(@"\/", "/")), name);
            }
        }

        var episodes = new List<(string Key, Dictionary<string, object> Data)>();
        string episode = page.Host == OrfTelevision.Host ? ReadOrfEpisodeKey(html) : null;
        if (episode != null)
            episodes.Add(("episode", ReadProviderJsonObject(await ReadOrfApi(new Uri(OrfEpisodes, episode), token))));
        if (page.Host == "tv.orf.at" && page.AbsolutePath.StartsWith("/program/", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var program in await ReadOrfLegacyPrograms(html, token)) episodes.Add(program);
        }
        bool protectedEpisode = false;
        foreach (var entry in episodes)
        {
            var data = entry.Data;
            if (ArdFlag(data, "has_active_youth_protection") || ArdFlag(data, "is_drm_protected"))
            {
                protectedEpisode = true;
                continue;
            }
            string heading = Get(data, "title") ?? name;
            string date = OrfDate.Match(Get(data, "date") ?? "").Groups["value"].Value;
            name = date.Length == 0 ? heading : date + " - " + heading;
            var embedded = Map(data, "_embedded");
            var segmentList = ArdObjects(embedded, "segments");
            for (int index = 0; index < segmentList.Length; index++)
            {
                var segment = Map(Map(segmentList[index], "_embedded"), "playlist");
                string label = segmentList.Length > 1 ? Get(segment, "title") ?? name + " - " + (index + 1) : name;
                string prefix = entry.Key == "episode" ? "" : entry.Key + "-";
                AddSources(ArdObjects(segment, "sources"), prefix + "segment-" + index, label);
                AddSources(ArdObjects(segment, "subtitles"), prefix + "subtitle-" + index, label);
            }
            AddSources(ArdObjects(Map(data, "sources"), "hls"), entry.Key, name);
        }
        if (list.Count == 0 && !protectedEpisode)
            foreach (var candidate in HPublishedVideo(page, html)) Add("public-" + list.Count, candidate.AbsoluteUri, name);
        return (FileNames.Safe(name), list);

        void AddSources(Dictionary<string, object>[] sources, string prefix, string title)
        {
            for (int index = 0; index < sources.Length; index++)
            {
                var item = sources[index];
                if (ArdFlag(item, "is_drm_protected") ||
                    (Get(item, "quality") ?? Get(item, "quality_key") ?? "").IndexOf("DRM", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                string quality = Get(item, "quality") ?? Get(item, "quality_key");
                Add(prefix + "-" + index, Get(item, "src"),
                    quality == null || quality.StartsWith("QX", StringComparison.OrdinalIgnoreCase) ? title : title + " " + quality);
            }
        }

        void Add(string key, string url, string title)
        {
            var media = ReadMediaLink(page, url);
            if (media != null && seen.Add(media)) list.Add(new OrfPublishedAsset(key, media, FileNames.Safe(title)));
        }
    }

    private async Task<Package> DiscoverOrf(Uri source, string destination, CancellationToken token)
    {
        if (!IsOrfPublication(source)) return null;
        var (title, assets) = await ReadOrfPublication(source, token);
        if (assets.Count == 0) return null;
        var package = new Package { Source = source, Destination = destination, Name = title };
        foreach (var asset in assets)
        {
            string extension = asset.Extension ?? FileNames.Extension(asset.Address.AbsolutePath).ToLowerInvariant();
            var page = new UriBuilder(JPublicAddress(source)) { Fragment = "orf=" + asset.Key }.Uri;
            if (extension == ".m3u8")
            {
                var stream = await DiscoverHlsPackage(page, asset.Address, asset.Title, destination, token, source);
                if (stream != null) package.Files.AddRange(stream.Files);
            }
            else AddEGalleryFile(package, page, asset.Title + (extension.Length == 0 && asset.Key.StartsWith("podcast-", StringComparison.Ordinal) ? ".mp3" : extension), asset.Size);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<Uri> ResolveOrfMedia(Uri source, CancellationToken token)
    {
        string key = OrfSelection.Match(source.Fragment).Groups["key"].Value;
        var (_, items) = await ReadOrfPublication(source, token);
        var matches = items.Where(item => item.Key == key).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Address : throw new IOException("ORF did not renew the selected media.");
    }

    private async Task<DownloadFile> ResolveQueuedOrf(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        if (saved.Dash != null) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var retained = ReadSavedCrawlerValues(descriptor, properties, "URL", "url", "mainlink", "URL_CONTENT",
            "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER").Select(DirectHttpAddress).Where(IsOrfPublication);
        var pages = ReadQueuedStreamPages(saved, source, IsOrfPublication).Concat(retained).ToArray();
        if (pages.Select(OrfPublicationIdentity).Distinct(StringComparer.Ordinal).Take(2).Count() != 1) return null;
        var selections = pages.Where(address => OrfSelection.IsMatch(address.Fragment)).Select(address => address.Fragment)
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (selections.Length > 1) return null;
        var page = selections.Length == 1 ? pages.First(address => address.Fragment == selections[0]) :
            IsOrfPublication(saved.Url) ? saved.Url : pages[0];
        var original = DirectHttpAddress(saved.Url?.OriginalString);
        var legacyDeliveries = ReadSavedCrawlerValues(descriptor, properties, "directURL").Select(DirectHttpAddress)
            .Where(address => IsPublishedFileDelivery(address) && !IsOrfPublication(address)).Distinct().Take(2).ToArray();
        if (legacyDeliveries.Length > 1) return null;
        if (!IsPublishedFileDelivery(original) || IsOrfPublication(original)) original = legacyDeliveries.SingleOrDefault();
        if (saved.Hls == null && IsPublishedFileDelivery(original) && !IsOrfPublication(original))
        {
            var (_, assets) = await ReadOrfPublication(page, token);
            string checksum = ReadQueuedChecksum(saved);
            var matches = assets.Where(asset =>
                (selections.Length == 0 || page.Fragment == "#orf=" + asset.Key) &&
                ((asset.Extension ?? FileNames.Extension(asset.Address.AbsolutePath).ToLowerInvariant()) switch
                {
                    ".mp3" or ".m4a" => MatchesOrfAudioAddress(original, asset.Address),
                    ".vtt" or ".srt" or ".ttml" or ".xml" => asset.Key.IndexOf("subtitle-", StringComparison.Ordinal) >= 0 &&
                        IsSameRelayTarget(asset.Address, original, allowRefreshedTarget: checksum != null),
                    _ => false
                })).Take(2).ToArray();
            if (matches.Length > 1) return null;
            if (matches.Length == 1)
            {
                var asset = matches[0];
                var current = new DownloadFile
                {
                    Url = new UriBuilder(JPublicAddress(page)) { Fragment = "orf=" + asset.Key }.Uri,
                    Name = saved.Name, Category = FileNames.Category(saved.Name), Size = asset.Size,
                    RelativeFolder = saved.RelativeFolder, Checksum = checksum
                };
                if (saved.Size is > 0 && !saved.HasEstimatedSize || checksum != null)
                    return await ProbeQueuedFile(saved, current, OpenOrfMedia, token, asset.Address, allowUnknownSize: checksum != null);
                return RestoreIdentifiedQueuedFile(saved, current, current.Checksum);
            }
        }
        var package = await DiscoverOrf(page, destination, token);
        if (package == null) return null;
        bool selected = OrfSelection.IsMatch(page.Fragment);
        var eligible = package.Files.Where(file => !selected || file.Url.Fragment == page.Fragment).ToArray();
        if (saved.Hls != null || LegacyHlsInput(original) != null || !selected && (saved.Size == null || saved.HasEstimatedSize) ||
            eligible.Length > 0 && eligible.All(file => file.Hls != null))
        {
            var streams = new Package();
            long? height = Number(properties, "video_height") ?? Number(descriptor, "video_height");
            var renditions = eligible.Where(file => height is not > 0 || file.Hls?.Variant?.Split('|')[0]
                .EndsWith("x" + height.Value, StringComparison.Ordinal) == true).ToArray();
            streams.Files.AddRange(renditions);
            if (TryRestoreRetainedHls(saved, streams, out var rendition) && rendition != null) return rendition;
            if (saved.Hls == null && LegacyHlsInput(original) != null)
            {
                var previous = HlsInput(LegacyHlsInput(original)).Playlist;
                var matching = renditions.Where(file => file.Hls != null && (file.Hls.RenditionPlaylist == previous ||
                    IsMatchingPublishedHls(file.Hls, null, previous))).ToArray();
                if (matching.Length != 1) return null;
                matching[0].Name = saved.Name;
                matching[0].RelativeFolder = saved.RelativeFolder;
                matching[0].Checksum = ReadQueuedChecksum(saved);
                return matching[0];
            }
            return MatchQueuedHlsVariant(saved, streams);
        }
        var files = eligible.Where(file => file.Hls == null &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (files.Length != 1) return null;
        if (selected && (saved.Size == null || saved.HasEstimatedSize))
        {
            files[0].RelativeFolder = saved.RelativeFolder ?? files[0].RelativeFolder;
            return RestoreIdentifiedQueuedFile(saved, files[0], ReadQueuedChecksum(saved));
        }
        return await ProbeQueuedFile(saved, files[0], OpenOrfMedia, token,
            !IsOrfPublication(original) && IsPublishedFileDelivery(original) ? original : null);
    }

    private async Task<System.Net.Http.HttpResponseMessage> OpenOrfMedia(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token) => await OpenKFileDelivery(file, await ResolveOrfMedia(file.Url, token), range, token, file.Url);
}
