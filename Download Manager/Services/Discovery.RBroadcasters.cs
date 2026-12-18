using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] RtlCmsSites = { "rtl.de", "vox.de", "frauenzimmer.de", "vip.de", "wetter.de", "sport.de", "kochbar.de" };
    private static readonly Regex RtlBePage = Route(@"/(?:[^/]+/)*video/(?<value>[0-9]+)(?:\.aspx)?");
    private static readonly Regex RtvePage = Route(
        @"/(?:m/)?(?:(?:play|alacarta)/(?<kind>videos|audios)/[^/]+/[^/]+|infantil/serie/[^/]+/video/[^/]+|filmoteca/[^/]+/[^/]+)/(?<value>[0-9]+)");
    private static readonly Regex RumblePage = Route(@"/(?:embed(?:js)?/(?<value>[a-z0-9]+)|[^/]+\.html)");
    private static readonly Regex RumblePlayerId = new("""["']video["']\s*:\s*["'](?<value>[a-z0-9]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RutubePage = Route(@"/(?:(?:video/|(?:play/|video/)?embed/)?(?<value>[a-f0-9]{32}|[0-9]+)|tracks/(?<value>[0-9]+)\.html)");
    private static readonly Regex RufoxPage = Route(@"/play/[0-9]+");
    private static readonly Regex RufoxFileKey = new(@"\A[a-z0-9]+\z", RegexOptions.IgnoreCase);
    private static readonly Regex RufoxDelivery = new("""["'](?<value>/download/[a-f0-9]{32})["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RufoxCode = new("""["'](?<value>https?://videos?\.rufox\.ru/code/[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RufoxVideoId = new(@"\bvideo_(?<value>[a-z0-9]+)\b", RegexOptions.IgnoreCase);
    private static readonly Regex RtlMedia = new(
        """<(?<element>url|url_mp4|url_unicorn)>\s*(?:<!\[CDATA\[)?(?<value>https?://[^<\]\s]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RtlXmlTitle = new("""<title>\s*(?:<!\[CDATA\[)?(?<value>[^<\]]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RtlConfig = new(
        """\bdata-player-layer-cfg\s*=\s*(?:'(?<value>[^']+)'|"(?<value>[^"]+)")""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex RtlInlineConfig = new(
        """(?:\bvar\s+videoinfo\s*=|["']videoinfo["']\s*:)\s*(?<start>\{)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RtlKochbarId = new("""\bkbvideo\s*:\s*['"]?(?<value>[0-9]{1,18})""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RtlKochbarPlaylist = new("""\bplaylist\s*:\s*['"](?<value>[a-z0-9_-]{1,80})['"]""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RtlPlayerLayer = new(
        """\bPlayerlayer\.open\(\s*\{(?<value>[^{}]+)\}""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RtlParameter = new(
        """(?<name>[a-z0-9]+)\s*:\s*['"]?(?<value>[a-z0-9:]+)['"]?""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RtveEmbed = new(
        """["'](?<value>https://(?:secure2?|www)\.rtve\.es/drmn/embed/(?:video|audio)/[0-9]+[^"']*)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RtvePublicMedia = new(
        """["'](?<value>https?://[^"'<> ]+\.(?:m3u8|mp4|mp3|m4a)(?:\?[^"'<> ]*)?)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RBroadcastAsset = new(@"\A#quality-(?<value>[a-z0-9-]+)\z", RegexOptions.IgnoreCase);
    private sealed record RBroadcastItem(Uri Address, string Extension, int Height, long? Size);
    private sealed record RBroadcast(Uri Page, string Name, RBroadcastItem[] Items);

    private static string RBroadcaster(Uri source)
    {
        if (RtlBeId(source).Length > 0) return "rtl.be";
        if (IsPostVideoAddress(source, "rtve.es") && RtvePage.IsMatch(source.AbsolutePath)) return "rtve.es";
        if (IsPostVideoAddress(source, "rumble.com") && RumblePage.IsMatch(source.AbsolutePath)) return "rumble.com";
        if (IsPostVideoAddress(source, "rutube.ru") && RutubePage.IsMatch(source.AbsolutePath)) return "rutube.ru";
        if (IsPostVideoAddress(source, "files.rufox.ru") && RufoxFileKey.IsMatch(HttpUtility.ParseQueryString(source.Query)["k"] ?? "") ||
            IsPostVideoAddress(source, "video.rufox.ru") && RufoxPage.IsMatch(source.AbsolutePath)) return "rufox.ru";
        return RtlCmsSites.FirstOrDefault(host => IsPostVideoAddress(source, host) &&
            (source.AbsolutePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || host == "sport.de" && source.AbsolutePath.StartsWith("/video/")));
    }

    private static string RtlBeId(Uri source)
    {
        if (!IsPostVideoAddress(source, "rtl.be")) return "";
        if (source.AbsolutePath.Equals("/videos/vpo_video.asmx", StringComparison.OrdinalIgnoreCase))
        {
            var query = HttpUtility.ParseQueryString(source.Query);
            string id = query["id"];
            return query["action"] == "getinfos" && id is { Length: <= 18 } && id.Length > 0 &&
                id.All(character => character is >= '0' and <= '9') ? id : "";
        }
        return FilePageValue(RtlBePage, source.AbsolutePath);
    }

    private async Task<string> ReadRBroadcastPage(Uri address, Uri referrer, CancellationToken token, bool ajax = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Referrer = referrer;
        if (ajax) request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new IOException($"{address.Host} denied access to the published program.");
        return response.IsSuccessStatusCode ? await ReadText(response.Content, token) : "";
    }

    private async Task<RBroadcast> ReadRBroadcast(Uri source, string provider, CancellationToken token)
    {
        var page = JPublicAddress(source);
        string name = Uri.UnescapeDataString(page.Segments.Last().Trim('/'));
        var items = new List<RBroadcastItem>();
        if (provider == "rumble.com")
        {
            string id = FilePageValue(RumblePage, page.AbsolutePath);
            if (id.Length == 0)
            {
                var (current, html) = await ReadPublicVideoPost(page, provider, token);
                if (html == null) return null;
                page = current;
                id = FilePageValue(RumblePlayerId, html);
            }
            if (id.Length == 0) return null;
            var api = new Uri("https://rumble.com/embedJS/u3/?request=video&ver=2&v=" + id + "&ad_wt=0");
            var data = ReadProviderJsonObject(await ReadRBroadcastPage(api, page, token));
            name = Get(data, "title") ?? name;
            var variants = Map(data, "ua");
            foreach (string format in new[] { "mp4", "hls", "webm", "tar" })
                if (variants?.TryGetValue(format, out var entries) == true)
                    foreach (var item in IJsonObjects(entries))
                    {
                        string value = Get(item, "url");
                        if (value == null) continue;
                        var meta = Map(item, "meta");
                        Add(value, format == "hls" ? ".m3u8" : "." + format,
                            (int)Math.Min(Number(meta, "h") ?? 0, 9999), Number(meta, "size"));
                    }
        }
        else if (provider == "rutube.ru")
        {
            string id = FilePageValue(RutubePage, page.AbsolutePath);
            var fields = HttpUtility.ParseQueryString("");
            fields["format"] = "json";
            fields["referer"] = page.AbsoluteUri;
            string access = HttpUtility.ParseQueryString(source.Query)["p"];
            if (ValidPortalToken(access)) fields["p"] = access;
            var api = new Uri("https://rutube.ru/api/play/options/" + id + "/?" + fields);
            var data = ReadProviderJsonObject(await ReadRBroadcastPage(api, page, token));
            if (Map(data, "detail") is { } detail && Get(detail, "type") == "blocking_rule")
                throw new IOException("Rutube reports that this program is unavailable in your region.");
            name = Get(data, "title") ?? name;
            var options = Map(data, "video_balancer");
            Add(Get(options, "m3u8"), ".m3u8");
            Add(Get(options, "default"));
        }
        else if (provider == "rtve.es")
        {
            var match = RtvePage.Match(page.AbsolutePath);
            string id = match.Groups["value"].Value;
            string kind = match.Groups["kind"].Value == "audios" ? "audios" : "videos";
            var api = new Uri($"https://www.rtve.es/api/{kind}/{id}.json");
            var data = ReadProviderJsonObject(await ReadRBroadcastPage(api, page, token));
            bool published = false;
            foreach (var row in IJsonObjects(data))
            {
                if (!string.Equals(Get(row, "id"), id, StringComparison.Ordinal)) continue;
                name = Get(row, "longTitle") ?? name;
                if (string.Equals(Get(row, "state"), "DESPU", StringComparison.OrdinalIgnoreCase)) return null;
                published = true;
                if (ArdFlag(row, "geoBlocked") || ArdFlag(row, "drm") || ArdFlag(row, "geo_blocked") ||
                    ArdFlag(row, "is_drm_protected") || ArdFlag(row, "isDrm"))
                    throw new IOException("RTVE marks this program as restricted.");
                foreach (string key in new[] { "hls", "mediaUrl", "contentUrl", "file", "url" })
                    Add(Get(row, key));
            }
            if (items.Count == 0)
            {
                var html = await ReadRBroadcastPage(page, page, token);
                foreach (Match field in RtvePublicMedia.Matches(html.Replace(@"\/", "/"))) Add(field.Groups["value"].Value);
                var embed = ReadMediaLink(page, FilePageValue(RtveEmbed, html)) ??
                    new Uri("https://secure2.rtve.es/drmn/embed/" + (kind == "audios" ? "audio/" : "video/") + id);
                string embedPath = "/drmn/embed/" + (kind == "audios" ? "audio/" : "video/") + id;
                if (items.Count == 0 && IsPostVideoAddress(embed, provider) &&
                    embed.AbsolutePath.TrimEnd('/') == embedPath)
                    foreach (Match field in RtvePublicMedia.Matches((await ReadRBroadcastPage(embed, page, token)).Replace(@"\/", "/")))
                        Add(field.Groups["value"].Value);
            }
            if (items.Count == 0 && published)
                foreach (var (quality, media) in await ReadRtvePublishedThumbnails(page, kind, id, token))
                    Add(media.AbsoluteUri, height: quality);
        }
        else if (provider == "rtl.be")
        {
            string id = RtlBeId(page);
            var api = new Uri("https://www.rtl.be/videos/vpo_video.asmx?action=getinfos&id=" + id);
            if (!page.AbsolutePath.Equals(api.AbsolutePath, StringComparison.OrdinalIgnoreCase))
            {
                using var response = await GetFollowing(page, token, (_, target) =>
                {
                    if (!IsPublishedFileDelivery(target) || RtlBeId(target) != id)
                        throw new InvalidDataException("RTL redirected outside the selected video.");
                });
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                    throw new IOException("RTL denied access to the published program.");
                if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html")
                {
                    page = response.RequestMessage.RequestUri;
                    string html = await ReadText(response.Content, token);
                    name = EGalleryTitle(page, html);
                    foreach (Match item in PixabayContent.Matches(html)) Add(item.Groups["value"].Value.Replace(@"\/", "/"));
                    foreach (var media in HPublishedVideo(page, html)) Add(media.AbsoluteUri);
                }
            }
            if (items.Count == 0)
            {
                string xml = WebUtility.HtmlDecode(await ReadRBroadcastPage(api, page, token));
                string title = FilePageValue(RtlXmlTitle, xml);
                if (title.Length > 0) name = title;
                foreach (Match item in RtlMedia.Matches(xml))
                {
                    string field = item.Groups["element"].Value.ToLowerInvariant();
                    string link = item.Groups["value"].Value;
                    var address = ReadMediaLink(page, link);
                    string extension = address == null ? "" : FileNames.Extension(address.AbsolutePath);
                    Add(link, field == "url_mp4" ? ".mp4" : field == "url_unicorn" && extension.Length == 0 ? ".m3u8" : null);
                }
            }
        }
        else
        {
            var (address, html) = await ReadPublicVideoPost(page, provider, token);
            if (html == null) return null;
            page = address;
            name = EGalleryTitle(page, html);
            if (provider == "rufox.ru")
            {
                Add(FilePageValue(RufoxDelivery, html), ".bin");
                if (items.Count == 0)
                {
                    var code = ReadMediaLink(page, FilePageValue(RufoxCode, html));
                    if (IsPostVideoAddress(code, provider))
                    {
                        string id = FilePageValue(RufoxVideoId, await ReadRBroadcastPage(code, page, token));
                        if (id.Length > 0) Add("https://videos.rufox.ru/video/video_" + id + ".mp4");
                    }
                }
            }
            else
            {
                var config = ReadRtlCmsConfiguration(html);
                if (config == null)
                {
                    var endpoint = RtlCmsLegacyEndpoint(page, html);
                    if (endpoint != null)
                    {
                        string response = await ReadRBroadcastPage(endpoint, page, token, ajax: true);
                        config = ReadProviderJsonObject(response) ?? ReadRtlCmsConfiguration(response);
                    }
                }
                string headline = string.Join(" - ", new[] { Get(config, "headline1"), Get(config, "headline2") }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (headline.Length > 0) name = WebUtility.HtmlDecode(headline);
                if (ArdFlag(config, "drm") || ArdFlag(config, "is_drm_protected"))
                    throw new IOException("RTL marks this program as protected.");
                foreach (var row in IJsonObjects(config))
                {
                    if (ArdFlag(row, "drm") || ArdFlag(row, "is_drm_protected")) continue;
                    Add(Get(row, "mp4url"), ".mp4");
                    Add(Get(row, "hlsurl"), ".m3u8");
                }
            }
            foreach (var media in HPublishedVideo(page, html)) Add(media.AbsoluteUri);
        }
        var selected = items.OrderByDescending(item => item.Height).ThenBy(item => item.Extension == ".tar").ToArray();
        return selected.Length > 0 ? new(page, FileNames.Safe(name), selected) : null;

        void Add(string raw, string extension = null, int height = 0, long? size = null)
        {
            var media = ReadMediaLink(page, raw);
            if (!IsPublishedFileDelivery(media) || items.Any(item => item.Address == media)) return;
            extension ??= FileNames.Extension(media.AbsolutePath).ToLowerInvariant();
            if (extension is not (".mp4" or ".m3u8" or ".webm" or ".mp3" or ".m4a" or ".tar" or ".f4m" or ".bin")) return;
            items.Add(new(media, extension, height, size));
        }
    }

    private static Dictionary<string, object> ReadRtlCmsConfiguration(string html) =>
        ReadProviderJsonObject(FilePageValue(RtlConfig, html)) ?? ReadScriptObject(html, RtlInlineConfig);

    private static Uri RtlCmsLegacyEndpoint(Uri page, string html)
    {
        const string route = "/video/playerlayer/show/format/html/";
        if (IsPostVideoAddress(page, "kochbar.de"))
        {
            string id = FilePageValue(RtlKochbarId, html);
            string playlist = FilePageValue(RtlKochbarPlaylist, html);
            if (id.Length != 0 && playlist.Length != 0)
                return new Uri(page, route + "contensobject/0/kbvideo/" + id + "/start/00:00:00:00/farbwelt//playlist/" + playlist + "/modul/");
        }
        string fields = FilePageValue(RtlPlayerLayer, html);
        var components = RtlParameter.Matches(fields).Cast<Match>().Take(30).SelectMany(match =>
            new[] { match.Groups["name"].Value, Uri.EscapeDataString(match.Groups["value"].Value) }).ToArray();
        return components.Length == 0 ? null : new Uri(page, route + string.Join("/", components));
    }

    private static string RBroadcastKey(RBroadcastItem item) =>
        item.Extension.TrimStart('.') + "-" + item.Height.ToString(CultureInfo.InvariantCulture);
    private static string RBroadcastFileKey(RBroadcastItem item) =>
        RBroadcastKey(item) + "-asset-" + PublishedMediaIdentity(item.Address).ToLowerInvariant();

    private async Task<IReadOnlyList<Package>> DiscoverRBroadcaster(Uri source, string destination, CancellationToken token)
    {
        string provider = RBroadcaster(source);
        if (provider == null) return null;
        var result = await ReadRBroadcast(source, provider, token);
        if (result == null) return null;
        return await BuildRBroadcastPackages(result, provider, destination, token);
    }

    private async Task<IReadOnlyList<Package>> BuildRBroadcastPackages(RBroadcast result, string provider,
        string destination, CancellationToken token)
    {
        var output = new List<Package>();
        var filePackage = new Package { Source = result.Page, Destination = destination, Name = result.Name };
        foreach (var item in result.Items.GroupBy(RBroadcastKey).Select(group => group.First()))
        {
            var reference = new UriBuilder(result.Page) { Fragment = "quality-" + RBroadcastKey(item) }.Uri;
            if (item.Extension == ".m3u8")
            {
                var stream = await DiscoverHlsPackage(reference, item.Address, result.Name, destination, token, result.Page);
                if (stream != null) output.Add(stream);
            }
            else if (item.Extension == ".f4m")
            {
                var stream = await DiscoverHds(item.Address, destination, token);
                if (stream != null) output.Add(stream);
            }
            else
            {
                string label = item.Height > 0 ? " - " + item.Height.ToString(CultureInfo.InvariantCulture) + "p" : "";
                AddEGalleryFile(filePackage, reference, result.Name + label + item.Extension, item.Size);
                if (provider == "rufox.ru") filePackage.Files.Last().HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
            }
        }
        if (filePackage.Files.Count > 0) output.Insert(0, filePackage);
        return output.Count > 0 ? output : null;
    }

    private async Task<DownloadFile> ResolveQueuedRBroadcaster(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null) return null;
        bool IsPage(Uri page)
        {
            string provider = RBroadcaster(page);
            return saved.EngineHost switch
            {
                "rtlcms" => RtlCmsSites.Contains(provider),
                "rutuberudecrypter" => provider == "rutube.ru",
                _ => provider != null && (provider == saved.EngineHost || provider.Replace(".", "") == saved.EngineHost)
            };
        }
        string ProgramIdentity(Uri address)
        {
            string provider = RBroadcaster(address);
            if (provider == "rtl.be") return provider + "/" + RtlBeId(address);
            if (provider == "rtve.es")
            {
                var match = RtvePage.Match(address.AbsolutePath);
                string kind = match.Groups["kind"].Value == "audios" ? "audios" : "videos";
                return provider + "/" + kind + "/" + match.Groups["value"].Value;
            }
            return JPublicAddress(address).AbsoluteUri;
        }
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var retained = ReadSavedCrawlerValues(descriptor, properties, "URL", "url", "mainlink", "URL_CONTENT",
            "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER").Select(DirectHttpAddress).Where(IsPage);
        var pages = ReadQueuedStreamPages(saved, source, IsPage).Concat(retained).ToArray();
        var programs = pages.GroupBy(ProgramIdentity, StringComparer.Ordinal).Take(2).ToArray();
        if (programs.Length != 1) return null;
        var page = programs[0].First();
        var selectors = programs[0].Where(candidate => RBroadcastAsset.IsMatch(candidate.Fragment))
            .Select(candidate => candidate.Fragment).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (selectors.Length > 1) return null;
        string selection = selectors.FirstOrDefault();
        string provider = RBroadcaster(page);
        var result = await ReadRBroadcast(page, provider, token);
        if (result == null) return null;
        string checksum = ReadQueuedChecksum(saved);
        var delivery = !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        var candidates = ReadSavedCrawlerValues(descriptor, properties, "directURL", "directurl", "directlink")
            .Select(DirectHttpAddress).Where(address => IsPublishedFileDelivery(address) && !IsPage(address))
            .Prepend(delivery).Where(address => address != null)
            .GroupBy(address => address.GetLeftPart(UriPartial.Path), StringComparer.Ordinal).Take(2).ToArray();
        if (candidates.Length > 1) return null;
        var retainedDelivery = candidates.SingleOrDefault()?.First();
        var published = result.Items.Where(item =>
            retainedDelivery == null ? selection == "#quality-" + RBroadcastFileKey(item) :
            IsSameRelayTarget(item.Address, retainedDelivery, allowRefreshedTarget: checksum != null) &&
                (selection == null || selection == "#quality-" + RBroadcastKey(item) ||
                    selection == "#quality-" + RBroadcastFileKey(item))).Take(2).ToArray();
        if (published.Length > 1) return null;
        var exactMedia = published.SingleOrDefault();
        var legacyHls = saved.Hls == null ? ReadRetainedLegacyHls(saved) : Array.Empty<(Uri Playlist, Uri Referrer)>();
        if (legacyHls.Length > 1) return null;
        if (exactMedia != null && exactMedia.Extension is not (".m3u8" or ".f4m") && saved.Hls == null &&
            saved.Hds == null && legacyHls.Length == 0)
        {
            var currentFile = new DownloadFile
            {
                Url = new UriBuilder(result.Page) { Fragment = "quality-" + RBroadcastFileKey(exactMedia) }.Uri,
                Name = saved.Name, Category = saved.Category, RelativeFolder = saved.RelativeFolder, Size = exactMedia.Size
            };
            return await ProbeQueuedFile(saved, currentFile, (file, range, cancel) =>
                OpenKFileDelivery(file, exactMedia.Address, range, cancel, result.Page), token, exactMedia.Address,
                allowUnknownSize: checksum != null);
        }
        var packages = await BuildRBroadcastPackages(result, provider, destination, token);
        if (packages == null) return null;
        var eligible = packages.SelectMany(package => package.Files)
            .Where(file => selection == null || file.Url.Fragment == selection ||
                file.Hds != null && selection.StartsWith("#quality-f4m-", StringComparison.Ordinal)).ToArray();
        if (saved.Hls != null || legacyHls.Length != 0)
        {
            var streams = new Package();
            streams.Files.AddRange(eligible);
            if (TryRestoreRetainedHls(saved, streams, out var stream)) return stream;
            stream = MatchQueuedHlsVariant(saved, streams);
            if (stream != null) stream.RelativeFolder = saved.RelativeFolder ?? stream.RelativeFolder;
            return stream;
        }
        var matches = eligible.Where(file =>
            saved.Hds != null ? file.Hds?.Manifest == saved.Hds.Manifest && file.Hds?.Track == saved.Hds.Track :
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.HasSegmentedMedia)
        {
            current.Checksum = ReadQueuedChecksum(saved);
            return current;
        }
        return await ProbeQueuedFile(saved, current, async (file, range, cancel) =>
        {
            var (referer, media) = await RenewRBroadcast(file.Url, RBroadcaster(page), cancel);
            return await OpenKFileDelivery(file, media, range, cancel, referer);
        }, token, retainedDelivery);
    }

    private async Task<(Uri Page, Uri Media)> RenewRBroadcast(Uri file, string provider, CancellationToken token)
    {
        var state = await ReadRBroadcast(file, provider, token);
        string key = FilePageValue(RBroadcastAsset, file.Fragment);
        var item = state?.Items.FirstOrDefault(value => RBroadcastKey(value) == key || RBroadcastFileKey(value) == key);
        if (item == null) throw new IOException("The broadcaster did not renew the selected stream.");
        return (state.Page, item.Address);
    }
}
