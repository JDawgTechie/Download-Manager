using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal static bool IsRetiredGfycat(Uri source) =>
        IsPostVideoAddress(source, "gfycat.com") && Regex.IsMatch(source.AbsolutePath, @"\A/(?:ifr/)?[a-z0-9]+/?\z", RegexOptions.IgnoreCase);

    private const string Gettr = "gettr.com";
    private static readonly Regex GettrPath = new(@"\A/streaming/(?<value>[a-z0-9]{1,80})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GenshinMangaPath = new(@"\A/(?:[a-z]{2}/)?manga/detail/(?<value>[0-9]{1,18})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GenshinNuxtArgs = new("""\}\s*\}\s*\((?<args>.*?)\)\)\s*;""", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex GenshinArray = new(@"\bArray\([0-9]+\)", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex GenshinNuxtParams = new("""function\s*\(\s*(?<names>[a-zA-Z_$][a-zA-Z0-9_$]*(?:\s*,\s*[a-zA-Z_$][a-zA-Z0-9_$]*)*)\s*\)""", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex GenshinPages = new("""\bext\s*:\s*\[\s*\{\s*arrtName\b[\s\S]*?\bvalue\s*:\s*\[(?<pages>.*?)\]""", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex GenshinUrlToken = new("""\burl\s*:\s*(?<token>"(?:\\.|[^"\\])*"|[a-zA-Z_$][a-zA-Z0-9_$]*)""", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex GenshinChapter = new("""\bid\s*:\s*(?<id>"(?:\\.|[^"\\])*"|[a-zA-Z0-9_$]+)\s*,\s*title\s*:\s*(?<title>"(?:\\.|[^"\\])*"|[a-zA-Z_$][a-zA-Z0-9_$]*)""", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly string[] GermanMediathekHosts = { "frankenfernsehen.tv", "baden-tv.com", "muenchen.tv", "tvingolstadt.de", "niederbayerntv.de" };

    private async Task<DownloadFile> ResolveQueuedGPublicMedia(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool manga = saved.EngineHost == "genshinmanga";
        bool IsPage(Uri address) => manga
            ? IsPostVideoAddress(address, "genshin.hoyoverse.com") && GenshinMangaPath.IsMatch(address.AbsolutePath)
            : GermanMediathekHosts.Any(host => IsPostVideoAddress(address, host)) &&
                address.AbsolutePath.StartsWith("/mediathek/video/", StringComparison.OrdinalIgnoreCase);
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null || saved.RequiresAccount) return null;
        var package = manga ? await DiscoverGenshinManga(page, destination, token) :
            await DiscoverGermanMediathek(page, destination, token);
        if (package == null) return null;
        if (IsPublishedFileDelivery(saved.Url) && !IsPage(saved.Url))
            package.Files.RemoveAll(file => file.Url.AbsolutePath != saved.Url.AbsolutePath);
        return await MatchQueuedPublishedMedia(saved, package, IsPublishedFileDelivery, token, requireName: true);
    }

    private async Task<Package> DiscoverGenshinManga(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "genshin.hoyoverse.com")) return null;
        string id = FilePageValue(GenshinMangaPath, source.AbsolutePath);
        if (id.Length == 0) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, start.Host, token);
        if (html == null) return null;
        var names = GenshinNuxtParams.Match(html).Groups["names"].Value.Split(',').Select(name => name.Trim()).ToArray();
        var arguments = GenshinNuxtArgs.Match(html).Groups["args"].Value;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (arguments.Length > 0 && names.Length > 0)
        {
            try
            {
                var raw = Parse("{\"args\":[" + GenshinArray.Replace(arguments, "null") + "]}");
                if (raw.TryGetValue("args", out var args) && args is object[] list)
                    for (int index = 0; index < Math.Min(names.Length, list.Length); index++)
                        if (list[index] is string value) values[names[index]] = value;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException) { }
        }

        string title = EGalleryTitle(page, html);
        foreach (Match chapter in GenshinChapter.Matches(html))
        {
            if (DecodeToken(chapter.Groups["id"].Value) != id) continue;
            string chapterTitle = DecodeToken(chapter.Groups["title"].Value);
            if (!string.IsNullOrWhiteSpace(chapterTitle)) title += " - " + chapterTitle;
            break;
        }
        var addresses = new List<Uri>();
        var seen = new HashSet<Uri>();
        string entries = GenshinPages.Match(html).Groups["pages"].Value;
        foreach (Match picture in GenshinUrlToken.Matches(entries))
        {
            var address = ReadMediaLink(page, DecodeToken(picture.Groups["token"].Value));
            if (address != null && seen.Add(address)) addresses.Add(address);
        }
        if (addresses.Count == 0) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title) };
        int width = addresses.Count.ToString(CultureInfo.InvariantCulture).Length;
        foreach (var address in addresses)
        {
            string extension = FileNames.Extension(address.AbsolutePath);
            if (FileNames.Category(address.AbsolutePath) != FileCategory.Images) extension = ".jpg";
            string name = (package.Files.Count + 1).ToString("D" + width, CultureInfo.InvariantCulture) + extension;
            AddEGalleryFile(package, address, name);
        }
        return package;

        string DecodeToken(string raw)
        {
            if (raw.StartsWith("\"", StringComparison.Ordinal)) return Get(Parse("{\"value\":" + raw + "}"), "value");
            return values.TryGetValue(raw, out var value) ? value : raw;
        }
    }

    private async Task<Package> DiscoverGermanMediathek(Uri source, string destination, CancellationToken token)
    {
        if (!source.AbsolutePath.StartsWith("/mediathek/video/", StringComparison.OrdinalIgnoreCase) ||
            source.AbsolutePath.Length <= "/mediathek/video/".Length) return null;
        string site = GermanMediathekHosts.FirstOrDefault(host => IsPostVideoAddress(source, host));
        if (site == null) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        var seen = new HashSet<Uri>();
        AddPublishedMedia(package, html, page, seen);
        if (package.Files.Count > 0) return package;
        foreach (Match script in BibelTvPageData.Matches(html))
        {
            Dictionary<string, object> data;
            try { data = Parse("{\"nodes\":" + script.Groups["json"].Value + "}"); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException) { continue; }
            if (!data.TryGetValue("nodes", out var nodes)) continue;
            foreach (var entry in MediaMetadataNodes(nodes))
            {
                var address = ReadMediaLink(page, Get(entry, "contentUrl"));
                if (address == null || !seen.Add(address)) continue;
                string title = FileNames.Safe(Get(entry, "name") ?? package.Name);
                if (FileNames.Extension(address.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
                {
                    var playlist = await DiscoverHlsPackage(page, address, title, destination, token);
                    if (playlist != null) return playlist;
                }
                else
                {
                    AddEGalleryFile(package, address, title + ".mp4");
                }
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedGettr(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool IsReplay(Uri address) => IsPostVideoAddress(address, Gettr) && GettrPath.IsMatch(address.AbsolutePath);
        if (saved.RequiresAccount) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var pages = ReadQueuedStreamPages(saved, source, IsReplay)
            .Concat(ReadQueuedDescriptorPages(saved, IsReplay))
            .Append(DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink")))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"))).Where(IsReplay).ToArray();
        if (pages.Length == 0 || pages.Select(page => FilePageValue(GettrPath, page.AbsolutePath))
                .Distinct(StringComparer.Ordinal).Skip(1).Any()) return null;
        if (saved.Hls == null && ReadRetainedLegacyHls(saved).Length > 1) return null;
        var package = await DiscoverGettr(pages[0], destination, token);
        if (TryRestoreRetainedHls(saved, package, out var stream) && stream != null) return stream;
        return MatchQueuedHlsVariant(saved, package);
    }

    private static Uri[] ReadQueuedStreamPages(DownloadFile saved, Uri source, Func<Uri, bool> applies)
    {
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        return new[] { "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER" }
            .Select(key =>
            {
                var nested = DirectHttpAddress(Get(properties, key));
                return applies(nested) ? nested : DirectHttpAddress(Get(descriptor, key));
            }).Prepend(saved.Hls?.Referrer).Prepend(source)
            .Prepend(saved.Url).Where(applies).GroupBy(address => address.AbsoluteUri, StringComparer.Ordinal)
            .Select(group => group.First()).ToArray();
    }

    private static IEnumerable<Uri> ReadQueuedDescriptorPages(DownloadFile saved, Func<Uri, bool> applies)
    {
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        return new[] { Get(descriptor, "URL"), Get(descriptor, "url"), Get(descriptor, "mainlink"),
            Get(properties, "mainlink") }.Select(DirectHttpAddress).Where(applies);
    }

    private static DownloadFile MatchQueuedHlsVariant(DownloadFile saved, Package package)
    {
        if (package == null) return null;
        var properties = ReadQueuedProperties(saved);
        var oldPlaylist = DirectHttpAddress(saved.Url?.OriginalString);
        if (oldPlaylist == null && saved.Url?.Scheme is "m3u8" or "m3u8s")
        {
            string protocol = saved.Url.Scheme == "m3u8s" ? "https" : "http";
            oldPlaylist = DirectHttpAddress(protocol + saved.Url.OriginalString.Substring(saved.Url.Scheme.Length));
        }
        var known = package.Files.Where(file => IsMatchingPublishedHls(file.Hls, saved.Hls, oldPlaylist)).ToArray();
        var candidates = saved.Hls != null || known.Length == 1 ? known :
            (known.Length > 1 ? known : package.Files.Where(file => file.Hls != null))
                .Where(file => LegacyHlsQualityOrName(saved, file, properties)).Take(2).ToArray();
        if (candidates?.Length != 1) return null;
        candidates[0].Name = saved.Name;
        candidates[0].RelativeFolder = saved.RelativeFolder;
        candidates[0].Checksum = ReadQueuedChecksum(saved);
        return candidates[0];
    }

    private async Task<Package> DiscoverGettr(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Gettr) || FilePageValue(GettrPath, source.AbsolutePath).Length == 0) return null;
        var (playlist, title) = await GettrReplay(source, token);
        return playlist == null ? null : await DiscoverHlsPackage(source, playlist, title, destination, token, source);
    }

    private async Task<(Uri Playlist, string Title)> GettrReplay(Uri source, CancellationToken token)
    {
        string id = FilePageValue(GettrPath, source.AbsolutePath);
        var endpoint = new Uri("https://api.gettr.com/u/live/join/" + id);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent("") };
        request.Headers.Referrer = new Uri("https://www.gettr.com/");
        request.Headers.TryAddWithoutValidation("Origin", "https://www.gettr.com");
        request.Headers.TryAddWithoutValidation("ver", "2.6.0");
        request.Headers.TryAddWithoutValidation("x-app-auth", "{\"user\":null,\"token\":null}");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode is 400 or 404) return default;
        response.EnsureSuccessStatusCode();
        var result = Map(Parse(await ReadText(response.Content, token)), "result");
        var broadcast = Map(result, "broadcast");
        if (ArdFlag(broadcast, "isLive")) throw new IOException("GETTR live broadcasts are unavailable until the replay is posted.");
        if (ArdFlag(broadcast, "isRemoved")) return default;
        var playlist = ReadMediaLink(endpoint, Get(broadcast, "url"));
        if (playlist == null) return default;
        string title = Get(Map(result, "postData"), "ttl") ?? id;
        long? timestamp = Number(result, "timestamp");
        if (timestamp is >= 0 and <= 253402300799999)
            title = DateTimeOffset.FromUnixTimeMilliseconds(timestamp.Value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " - " + title;
        return (playlist, FileNames.Safe(title));
    }
}
