using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Gronkh = "gronkh.tv";
    private const string GxPlayer = "gxplayer.xyz";
    private const string GtaMods = "gta5-mods.com";
    private static readonly Regex GronkhEpisode = new(@"\A/(?:watch/stream|streams)/(?<value>[0-9]{1,18})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GxPlayerCode = new(@"\A[a-z0-9]{8}\z", RegexOptions.IgnoreCase);
    private static readonly Regex GxPlayerHash = new("""["']md5["']\s*:\s*["'](?<value>[a-f0-9]{32})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GxPlayerUid = new("""["']uid["']\s*:\s*["']?(?<value>[0-9]{1,18})""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GxPlayerMediaId = new("""["']id["']\s*:\s*["']?(?<value>[0-9]{1,18})""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GtaModPath = new(@"\A/(?:tools|vehicles|paintjobs|weapons|scripts|player|maps|misc)/[a-z0-9-]{4,160}(?:/download/[0-9]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GtaModSize = new("""\bclass\s*=\s*["']file-size["'][^>]*>\s*,?\s*(?<value>[0-9][^<]*)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GrosShare = new(@"\A/(?<value>[a-z0-9]{3,100})(?:_[a-z0-9]{1,100})?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GrosMember = new(@"\A/[a-z0-9]{3,100}_[a-z0-9]{1,100}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GrosFile = new("""\bclass\s*=\s*["']file_name["'][^>]*>\s*<a\b(?<attrs>[^>]*)>(?<name>.*?)</a>""", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex GrosSize = new("""\bclass\s*=\s*["']file_size["'][^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsGxPlayer(Uri address) => IsPostVideoAddress(address, GxPlayer) &&
        address.Host == "watch.gxplayer.xyz" && address.AbsolutePath == "/watch" &&
        GxPlayerCode.IsMatch(HttpUtility.ParseQueryString(address.Query)["v"] ?? "");

    private async Task<Package> DiscoverGronkhOrGx(Uri source, string destination, CancellationToken token)
    {
        bool gronkh = IsPostVideoAddress(source, Gronkh) && GronkhEpisode.IsMatch(source.AbsolutePath);
        if (!gronkh && !IsGxPlayer(source)) return null;
        var (address, name) = gronkh ? await ReadGronkhVideo(source, token) : await ReadGxVideo(source, token);
        return address == null ? null : await DiscoverHlsPackage(source, address, FileNames.Safe(name), destination, token,
            new Uri(source.GetLeftPart(UriPartial.Authority) + "/"));
    }

    private async Task<DownloadFile> ResolveQueuedGStream(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool gronkh = saved.EngineHost is Gronkh or "gronkhtv";
        bool IsStreamPage(Uri address) => gronkh
            ? IsPostVideoAddress(address, Gronkh) && GronkhEpisode.IsMatch(address.AbsolutePath)
            : IsGxPlayer(address);
        if (saved.RequiresAccount) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var pages = ReadQueuedStreamPages(saved, source, IsStreamPage)
            .Concat(ReadQueuedDescriptorPages(saved, IsStreamPage))
            .Append(DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink")))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"))).Where(IsStreamPage).ToArray();
        if (pages.Length == 0 || pages.Select(page => gronkh ? FilePageValue(GronkhEpisode, page.AbsolutePath) :
                HttpUtility.ParseQueryString(page.Query)["v"]).Distinct(StringComparer.Ordinal).Skip(1).Any())
            return null;
        if (saved.Hls == null && ReadRetainedLegacyHls(saved).Length > 1) return null;
        var package = await DiscoverGronkhOrGx(pages[0], destination, token);
        if (TryRestoreRetainedHls(saved, package, out var stream) && stream != null) return stream;
        return MatchQueuedHlsVariant(saved, package);
    }

    private async Task<DownloadFile> ResolveQueuedGAttachment(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        if (saved.EngineHost == "grosfichierscomfolder")
        {
            if (!IsGrosFichiers(saved.Url) || !GrosMember.IsMatch(saved.Url.AbsolutePath)) return null;
            var share = IsGrosFichiers(source) ? source : saved.Url;
            var package = await DiscoverGrosFichiers(share, destination, token);
            var current = package?.Files.SingleOrDefault(file => file.Url == saved.Url);
            return await RestorePublicListedFile(saved, current, share, address => address == saved.Url, token);
        }

        bool IsModPage(Uri address) => IsPostVideoAddress(address, GtaMods) && GtaModPath.IsMatch(address.AbsolutePath);
        var page = IsModPage(saved.Url) ? saved.Url : IsModPage(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverGtaMods(page, destination, token, followMirror: false);
        var download = packages?.SingleOrDefault()?.Files.SingleOrDefault();
        if (download == null || IsGtaModFile(saved.Url) && saved.Url.AbsolutePath != download.Url.AbsolutePath) return null;
        return await RestorePublicListedFile(saved, download, page, address => address == download.Url, token);
    }

    private static bool IsGtaModFile(Uri address) => address is { Scheme: "https", Host: "files.gta5-mods.com" } &&
        address.AbsolutePath.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase);

    private async Task<(Uri Playlist, string Name)> ReadGronkhVideo(Uri source, CancellationToken token)
    {
        string id = FilePageValue(GronkhEpisode, source.AbsolutePath);
        var info = await ReadApi("info");
        var playback = await ReadApi("playlist");
        string name = Get(info, "title") ?? id;
        return (ReadMediaLink(source, Get(playback, "playlist_url")), name);

        async Task<Dictionary<string, object>> ReadApi(string resource)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.gronkh.tv/v1/video/" + resource + "?episode=" + id);
            request.Headers.Referrer = new Uri("https://www.gronkh.tv/");
            request.Headers.TryAddWithoutValidation("Origin", "https://www.gronkh.tv");
            using var response = await SendForHeaders(request, token);
            response.EnsureSuccessStatusCode();
            return Parse(await ReadText(response.Content, token));
        }
    }

    private async Task<(Uri Playlist, string Name)> ReadGxVideo(Uri source, CancellationToken token)
    {
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, GxPlayer, token);
        if (html == null || !IsGxPlayer(page) || HttpUtility.ParseQueryString(page.Query)["v"] !=
            HttpUtility.ParseQueryString(source.Query)["v"]) return default;
        string hash = FilePageValue(GxPlayerHash, html);
        string user = FilePageValue(GxPlayerUid, html);
        string video = FilePageValue(GxPlayerMediaId, html);
        if (hash.Length == 0 || user.Length == 0 || video.Length == 0) return default;
        return (new Uri(page, "/m3u8/" + user + "/" + hash + "/master.txt?s=1&id=" + video + "&cache=1"), EGalleryTitle(page, html));
    }

    private async Task<IReadOnlyList<Package>> DiscoverGtaMods(Uri source, string destination, CancellationToken token, bool followMirror = true)
    {
        if (!IsPostVideoAddress(source, GtaMods) || !GtaModPath.IsMatch(source.AbsolutePath)) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var visited = new HashSet<Uri>();
        long? size = null;
        for (int index = 0; index < 4 && visited.Add(page); index++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, page);
            request.Headers.Referrer = source;
            using var response = await SendForHeaders(request, token);
            var location = response.Headers.Location;
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && location != null)
            {
                var address = new Uri(page, location);
                if (!IsDebridPublicLink(address)) return null;
                if (!IsHost(address, GtaMods))
                    return followMirror ? await DiscoverBundleTargets(new[] { address }, destination, token) : null;
                if (IsGtaModFile(address))
                    return new[] { CreateDownload(address) };
                if (address.Scheme != "https") return null;
                page = address;
                continue;
            }
            if (!response.IsSuccessStatusCode) return null;
            string html = await ReadText(response.Content, token);
            size ??= ParseDataHuSize(FilePageValue(GtaModSize, html));
            Uri button = null;
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                string attributes = anchor.Groups["attributes"].Value;
                if (ReadHtmlAttribute(attributes, "class").IndexOf("btn-download", StringComparison.OrdinalIgnoreCase) < 0) continue;
                var address = ReadMediaLink(page, ReadHtmlAttribute(attributes, "href"));
                if (address == null) continue;
                if (IsGtaModFile(address))
                    return new[] { CreateDownload(address) };
                button = address;
                break;
            }
            if (button == null) return null;
            if (!IsHost(button, GtaMods))
                return followMirror ? await DiscoverBundleTargets(new[] { button }, destination, token) : null;
            page = button;
        }
        return null;

        Package CreateDownload(Uri address)
        {
            string name = Uri.UnescapeDataString(address.Segments.Last());
            name = Regex.Replace(name, @"\A[a-f0-9]{6,64}-", "", RegexOptions.IgnoreCase);
            var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
            AddEGalleryFile(package, address, name, size);
            package.Files.Last().ProtectedHttpHeaders = ProtectSavedHttpRequest(address, new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, null);
            return package;
        }
    }

    private static bool IsGrosFichiers(Uri address) =>
        IsPostVideoAddress(address, "grosfichiers.com") || IsPostVideoAddress(address, "grosfi.ch");

    private async Task<Package> DiscoverGrosFichiers(Uri source, string destination, CancellationToken token)
    {
        if (!IsGrosFichiers(source)) return null;
        string id = FilePageValue(GrosShare, source.AbsolutePath);
        if (id.Length == 0 || !id.Any(char.IsUpper)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var response = await GetFollowing(start, token, (_, address) =>
        {
            if (!IsGrosFichiers(address) || address.Scheme != "https")
                throw new InvalidDataException("The transfer redirected outside GrosFichiers.");
        });
        if (!response.IsSuccessStatusCode) return null;
        var page = response.RequestMessage.RequestUri;
        if (HasAnonymousAttachment(response))
        {
            var (_, name, size) = AnonymousAttachment(response);
            var single = new Package { Source = source, Destination = destination, Name = name };
            AddEGalleryFile(single, page, name, size);
            return single;
        }
        string html = await ReadText(response.Content, token);
        if (html.IndexOf("Sorry, the files are no longer available", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new FileNotFoundException("The GrosFichiers transfer has expired.");
        var package = new Package { Source = source, Destination = destination, Name = id };
        var items = GrosFile.Matches(html).Cast<Match>().ToArray();
        var sizes = GrosSize.Matches(html).Cast<Match>().ToArray();
        var seen = new HashSet<Uri>();
        for (int index = 0; index < items.Length; index++)
        {
            var item = items[index];
            var address = ReadMediaLink(page, ReadHtmlAttribute(item.Groups["attrs"].Value, "href"));
            if (address == null || !IsGrosFichiers(address) || !GrosMember.IsMatch(address.AbsolutePath) || !seen.Add(address)) continue;
            string name = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(item.Groups["name"].Value, "")).Trim();
            AddEGalleryFile(package, address, name.Length == 0 ? null : name,
                sizes.Length == items.Length ? ParseDataHuSize(sizes[index].Groups["value"].Value) : null);
        }
        if (items.Length == 0)
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                var address = ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (address != null && IsGrosFichiers(address) && GrosMember.IsMatch(address.AbsolutePath) && address != page && seen.Add(address))
                    AddEGalleryFile(package, address);
            }
        return package.Files.Count == 0 ? null : package;
    }
}
