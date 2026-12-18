using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Huaban = "huaban.com";
    private const string Animestigma = "hentai.animestigma.com";
    private const string HornOxe = "hornoxe.com";
    private static readonly Regex HuabanPage = new(@"\A/(?<kind>pins|boards)/(?<id>[0-9]{1,20})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HuabanState = new("""<script\b[^>]*\bid\s*=\s*["']__NEXT_DATA__["'][^>]*>\s*(?<value>\{.*?)</script>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex HuabanKey = new(@"\A[a-z0-9_.-]{12,180}\z", RegexOptions.IgnoreCase);
    private static readonly Regex AnimestigmaPost = new(@"\A/[a-z0-9-]{2,180}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HornOxePost = new(@"\A/(?!category/|wp-json/|page/)[a-z0-9-]{2,180}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HornOxeAsset = new("""["'](?<value>https://(?:videos|gifdumps|www)\.hornoxe\.com/[^"'<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<DownloadFile> ResolveQueuedHCatalogFile(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize ||
            !IsPublishedFileDelivery(saved.Url)) return null;
        if (IsPostVideoAddress(saved.Url, "hornoxedecrypted.com") &&
            saved.EngineHost is HornOxe or "hornoxedecrypted.com" or "hornoxecom" or "hornoxecomcrawler")
        {
            var legacy = await DiscoverHornOxe(saved.Url, destination, false, token, followMirrors: false);
            var current = legacy?.SingleOrDefault()?.Files.SingleOrDefault();
            if (!string.Equals(saved.Name, current?.Name, StringComparison.OrdinalIgnoreCase)) return null;
            return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        }

        IReadOnlyList<Package> packages = null;
        if (saved.EngineHost is Huaban or "huabancom" or "huabancomdecrypter")
        {
            if (!IsPostVideoAddress(source, Huaban) || saved.Url.Host != "hbimg.huaban.com") return null;
            var pins = await DiscoverHuaban(source, destination, true, token);
            if (pins != null) packages = new[] { pins };
        }
        else if (IsPostVideoAddress(source, HornOxe) && IsPostVideoAddress(saved.Url, HornOxe))
            packages = await DiscoverHornOxe(source, destination, true, token, followMirrors: false);

        var matches = packages?.SelectMany(package => package.Files.Select(file => (package.Source, File: file)))
            .Where(item => item.File.Url == saved.Url && string.Equals(saved.Name, item.File.Name, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var match = matches[0];
        return await RestorePublicListedFile(saved, match.File, match.Source, address => address == saved.Url, token);
    }

    private async Task<Package> DiscoverHuaban(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Huaban)) return null;
        var route = HuabanPage.Match(source.AbsolutePath);
        if (!route.Success) return null;
        string id = route.Groups["id"].Value;
        bool board = route.Groups["kind"].Value.Equals("boards", StringComparison.OrdinalIgnoreCase);
        if (board && !expand) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (view, html) = await ReadPublicVideoPost(page, Huaban, token);
        if (html == null) return null;
        string raw = FilePageValue(HuabanState, html);
        if (raw.Length == 0) return null;
        var state = Map(Map(Parse(raw), "props"), "pageProps");
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(view, html) };
        if (!board)
        {
            AddPin(id, Map(state, "pin"), view);
            return package.Files.Count == 0 ? null : package;
        }
        var boardData = Map(state, "serversideBoard");
        package.Name = FileNames.Safe(Get(boardData, "title") ?? package.Name);
        long count = Number(boardData, "pin_count") ?? long.MaxValue;
        var pins = ArdObjects(state, "serverSidePins");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int batch = 0; batch < 100 && package.Files.Count < count; batch++)
        {
            string last = null;
            foreach (var pin in pins)
            {
                string pinId = Get(pin, "pin_id");
                if (string.IsNullOrEmpty(pinId) || !pinId.All(char.IsDigit) || !seen.Add(pinId)) continue;
                last = pinId;
                AddPin(pinId, pin, view);
            }
            if (last == null || package.Files.Count >= count) break;
            var endpoint = new Uri(view, "/v3/boards/" + id + "/pins?limit=40&max=" + last + "&fields=pins:PIN%7Cboard:BOARD_DETAIL%7Ccheck");
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            request.Headers.TryAddWithoutValidation("X-Request", "JSON");
            using var reply = await SendForHeaders(request, token);
            if (!reply.IsSuccessStatusCode) break;
            pins = ArdObjects(Parse(await ReadText(reply.Content, token)), "pins");
        }
        return package.Files.Count == 0 ? null : package;

        void AddPin(string pinId, Dictionary<string, object> pin, Uri referer)
        {
            string key = Get(Map(pin, "file"), "key");
            if (!HuabanKey.IsMatch(key ?? "")) return;
            var address = new Uri("https://hbimg.huaban.com/" + key);
            AddEGalleryFile(package, address, pinId + ".jpg");
            package.Files.Last().ProtectedHttpHeaders = ProtectSavedHttpRequest(address,
                new Dictionary<string, string> { ["Referer"] = referer.AbsoluteUri }, null);
        }
    }

    private async Task<DownloadFile> ResolveQueuedAnimestigma(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        bool IsRelease(Uri address) => IsPostVideoAddress(address, Animestigma) && AnimestigmaPost.IsMatch(address.AbsolutePath);
        if (saved.RequiresAccount) return null;
        var page = IsRelease(saved.Url) ? saved.Url : IsRelease(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverAnimestigma(page, destination, true, token);
        if (packages == null) return null;
        var matches = packages.SelectMany(package => package.Files.Select(file => (Package: package, File: file)))
            .Where(item => string.Equals(item.File.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
                (item.File.Hls != null ? saved.Hls?.Variant == item.File.Hls.Variant && saved.Hls != null :
                    item.File.Url == saved.Url)).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var match = matches[0];
        if (match.File.Hls != null) return MatchQueuedHlsVariant(saved, match.Package);
        return await RestorePublicListedFile(saved, match.File, match.Package.Source, address => address == saved.Url, token);
    }

    private async Task<IReadOnlyList<Package>> DiscoverAnimestigma(Uri source, string destination, bool expand, CancellationToken token)
    {
        bool direct = IsDebridPublicLink(source) && source.Fragment.Equals("#hentai.animestigma.com-direct", StringComparison.OrdinalIgnoreCase);
        if (!direct && (!expand || !IsPostVideoAddress(source, Animestigma) || !AnimestigmaPost.IsMatch(source.AbsolutePath))) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (direct)
        {
            var file = await DiscoverHttpAttachment(page, page, destination, token, IsPublishedFileDelivery, getOnUnsupportedHead: true, allowInline: true);
            if (file != null) return new[] { file };
            var (frame, html) = await ReadPublicVideoPost(page, page.Host, token);
            if (html == null) return null;
            return await MakeStigmaPackage(page, frame, EGalleryTitle(frame, html), HPublishedVideo(frame, html).FirstOrDefault(), destination, token);
        }
        var (view, content) = await ReadPublicVideoPost(page, Animestigma, token);
        if (content == null) return null;
        string title = EGalleryTitle(view, content);
        var packages = new List<Package>();
        var pages = new Queue<Uri>();
        pages.Enqueue(view);
        var seen = new HashSet<Uri>();
        while (pages.Count > 0 && seen.Count < 60)
        {
            var episode = pages.Dequeue();
            if (!seen.Add(episode)) continue;
            var (address, markup) = episode == view ? (view, content) : await ReadPublicVideoPost(episode, Animestigma, token);
            if (markup == null) continue;
            var files = HPublishedVideo(address, markup).ToList();
            foreach (Match tag in PostMediaTags.Matches(markup))
            {
                if (!tag.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase)) continue;
                var embed = ReadMediaLink(address, ReadHtmlAttribute(tag.Groups["attributes"].Value, "src"));
                if (embed == null || embed == address) continue;
                if (FileNames.Category(embed.AbsolutePath) == FileCategory.Video) files.Add(embed);
                else
                {
                    var (player, frame) = await ReadPublicVideoPost(embed, embed.Host, token);
                    if (frame != null) files.AddRange(HPublishedVideo(player, frame));
                }
                if (files.Count > 0) break;
            }
            var episodeFiles = await MakeStigmaPackage(source, address, episode == view ? title : EGalleryTitle(address, markup),
                files.OrderByDescending(EMediaQuality).FirstOrDefault(), destination, token);
            if (episodeFiles != null) packages.AddRange(episodeFiles);
            foreach (Match tag in AlphaEpisodeAnchors.Matches(markup))
            {
                string text = AlphaMarkupTags.Replace(tag.Groups["label"].Value, "").Trim();
                if (text.IndexOf("episode", StringComparison.OrdinalIgnoreCase) < 0 && !text.Equals("Next", StringComparison.OrdinalIgnoreCase)) continue;
                var link = ReadMediaLink(address, ReadHtmlAttribute(tag.Groups["attributes"].Value, "href"));
                if (IsPostVideoAddress(link, Animestigma) && AnimestigmaPost.IsMatch(link.AbsolutePath) && !seen.Contains(link)) pages.Enqueue(link);
            }
        }
        return packages.Count == 0 ? null : packages;
    }

    private async Task<IReadOnlyList<Package>> MakeStigmaPackage(Uri source, Uri page, string title, Uri media, string destination, CancellationToken token)
    {
        if (media == null) return null;
        if (FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var stream = await DiscoverHlsPackage(page, media, title, destination, token);
            return stream == null ? null : new[] { stream };
        }
        var package = new Package { Source = source, Destination = destination, Name = title };
        AddEGalleryFile(package, media, title + FileNames.Extension(media.AbsolutePath));
        var file = package.Files[0];
        file.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        file.ProtectedHttpHeaders = ProtectSavedHttpRequest(media, new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, null);
        return new[] { package };
    }

    private async Task<IReadOnlyList<Package>> DiscoverHornOxe(Uri source, string destination, bool expand, CancellationToken token,
        bool followMirrors = true)
    {
        if (IsPostVideoAddress(source, "hornoxedecrypted.com"))
        {
            string prefix = source.Host.Substring(0, source.Host.Length - "hornoxedecrypted.com".Length);
            var real = new UriBuilder(source) { Host = prefix + HornOxe, Scheme = "https", Port = -1, Fragment = "" }.Uri;
            var file = await DiscoverHttpAttachment(source, real, destination, token, target => IsHost(target, HornOxe),
                getOnUnsupportedHead: true, allowInline: true);
            return file == null ? null : new[] { file };
        }
        if (!expand || !IsPostVideoAddress(source, HornOxe) || !HornOxePost.IsMatch(source.AbsolutePath)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, HornOxe, token);
        if (html == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        var mirrors = new HashSet<Uri>();
        var assets = new HashSet<Uri>();
        var pages = new Queue<Uri>();
        var visited = new HashSet<Uri>();
        pages.Enqueue(page);
        while (pages.Count > 0 && visited.Count < 50)
        {
            var current = pages.Dequeue();
            if (!visited.Add(current)) continue;
            var (address, markup) = current == page ? (page, html) : await ReadPublicVideoPost(current, HornOxe, token);
            if (markup == null) continue;
            foreach (Match item in HornOxeAsset.Matches(markup))
            {
                var asset = ReadMediaLink(address, item.Groups["value"].Value);
                if (asset != null && (asset.Host is "videos.hornoxe.com" or "gifdumps.hornoxe.com" ||
                    asset.AbsolutePath.StartsWith("/wp-content/picdumps/", StringComparison.OrdinalIgnoreCase) ||
                    asset.AbsolutePath.StartsWith("/wp-content/uploads/", StringComparison.OrdinalIgnoreCase) &&
                    asset.AbsolutePath.IndexOf("/thumb", StringComparison.OrdinalIgnoreCase) < 0))
                    assets.Add(asset);
            }
            foreach (Match tag in AlphaEpisodeAnchors.Matches(markup))
            {
                string attrs = tag.Groups["attributes"].Value;
                if (!ReadHtmlAttribute(attrs, "class").Split(' ').Contains("page-numbers")) continue;
                var next = ReadMediaLink(address, ReadHtmlAttribute(attrs, "href"));
                if (IsPostVideoAddress(next, HornOxe) && !visited.Contains(next)) pages.Enqueue(next);
            }
            foreach (Match tag in PostMediaTags.Matches(markup))
            {
                var embed = ReadMediaLink(address, ReadHtmlAttribute(tag.Groups["attributes"].Value, "src"));
                if (embed != null && IsHost(embed, "youtube.com") && embed.AbsolutePath.StartsWith("/embed/", StringComparison.Ordinal))
                    mirrors.Add(embed);
            }
        }
        foreach (var asset in assets)
        {
            if (FileNames.Category(asset.AbsolutePath) is not (FileCategory.Images or FileCategory.Video)) continue;
            AddEGalleryFile(package, asset);
            package.Files.Last().ProtectedHttpHeaders = ProtectSavedHttpRequest(asset,
                new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, null);
        }
        var results = followMirrors ? new List<Package>(await DiscoverBundleTargets(mirrors, destination, token)) : new List<Package>();
        if (package.Files.Count > 0) results.Insert(0, package);
        return results.Count == 0 ? null : results;
    }
}
