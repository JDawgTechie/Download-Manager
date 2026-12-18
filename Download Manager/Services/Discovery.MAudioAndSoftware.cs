using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string MagentaMusic = "magentamusik.de";
    private const string MaisUol = "mais.uol.com.br";
    private const string MajorGeeks = "majorgeeks.com";
    private static readonly Regex MagentaPath = new(@"\A/(?!artists|collection|genre|uploads)[\w%/-]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MagentaItem = new(@"-(?<id>[0-9]{10,})(?:-[0-9]+)?/?\z");
    private static readonly Regex MagentaVersion = new(@"odplayer%2Fv3%2Fseriesdetails%2F(?<id>[0-9]+)%2F", RegexOptions.IgnoreCase);
    private static readonly Regex MagentaAsset = new("""(?:\bdata-asset-id\s*=\s*["']|["']assetId["']\s*:\s*["']DMM_MOVIE_)(?<id>[0-9]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex MagentaHls = new("""\bsrc\s*=\s*["'](?<url>[^"']+\.m3u8[^"']*)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex MaisRoute = new(@"\A/view/(?:(?<id>[0-9]+)|[a-z0-9]+/(?<slug>[a-z0-9-]+))/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MaisMediaId = new("""(?:\bname\s*=\s*["']mediaId["']\s+value\s*=\s*["']|\bmediaId=)(?<id>[0-9]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex MajorDetails = new(@"\A/files/details/(?<name>[^/]+)\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex MajorMirror = new(@"\A/mg/(?<kind>get|getmirror)/(?<name>[^/,]+),(?<version>[0-9]+)\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex MajorLinks = new("""["'](?<url>/?mg/(?:get|getmirror)/[^"',<>]+,[0-9]+\.html)["'](?:[^>]*>\s*<strong>\s*Download(?<label>[^<]*))?""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MajorTitle = new("""<strong>(?<name>[^<]+)</strong>\s*<!--\s*Template: files_details_nav_next""", RegexOptions.IgnoreCase);
    private static readonly Regex MajorSize = new("""\bitemprop\s*=\s*["']fileSize["'][^>]*\bcontent\s*=\s*["'](?<size>[^"']+)""", RegexOptions.IgnoreCase);
    private static readonly Regex MajorAction = new("""["'](?<url>/?index\.php\?ct=files&(?:amp;)?action=download[^"']*)""", RegexOptions.IgnoreCase);
    private static bool IsMagentaMusic(Uri source) => (IsPostVideoAddress(source, MagentaMusic) || IsPostVideoAddress(source, "magenta-musik-360.de")) &&
        MagentaPath.IsMatch(source.AbsolutePath);
    private static bool IsMaisUol(Uri source) => IsPostVideoAddress(source, MaisUol) &&
        (MaisRoute.IsMatch(source.AbsolutePath) || source.Host == "player." + MaisUol &&
            source.AbsolutePath == "/" && LNumericId.IsMatch(HttpUtility.ParseQueryString(source.Query)["mediaId"] ?? ""));
    private static bool IsMajorGeeks(Uri source) => IsPostVideoAddress(source, MajorGeeks) &&
        (MajorDetails.IsMatch(source.AbsolutePath) || MajorMirror.IsMatch(source.AbsolutePath));

    private async Task<DownloadFile> ResolveQueuedMAudioAndSoftware(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        bool IsPage(Uri url) => saved.EngineHost switch
        {
            MajorGeeks or "majorgeekscom" or "majorgeekscomcrawler" => IsMajorGeeks(url),
            MaisUol or "maisuolcombr" => IsMaisUol(url),
            _ => IsMagentaMusic(url)
        };
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;

        bool majorDetails = IsMajorGeeks(page) && MajorDetails.IsMatch(page.AbsolutePath);
        var packages = await DiscoverMAudioAndSoftware(page, destination, majorDetails, token);
        if (packages == null) return null;
        if (IsMagentaMusic(page) || saved.Hls != null || packages.Any(package => package.Files.Any(file => file.Hls != null)))
        {
            var matches = packages
                .Where(package => !page.Fragment.StartsWith("#dm-magenta-", StringComparison.Ordinal) ||
                    package.Files.Any(file => file.Url.Fragment == page.Fragment))
                .Select(package => MatchQueuedHlsVariant(saved, package))
                .Where(file => file != null).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        var files = packages.SelectMany(package => package.Files)
            .Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (files.Length != 1) return null;
        var previousAsset = !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, files[0], OpenMAudioAndSoftware, token, previousAsset);
    }

    private async Task<IReadOnlyList<Package>> DiscoverMAudioAndSoftware(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (IsMagentaMusic(source))
        {
            var (title, players) = await ReadMagentaPlayers(source, token);
            var packages = new List<Package>();
            foreach (var (quality, player) in players)
            {
                var playlist = await ReadMagentaPlaylist(player, token);
                if (playlist == null) continue;
                var marker = new UriBuilder(source) { Fragment = "dm-magenta-" + Uri.EscapeDataString(quality) }.Uri;
                var package = await DiscoverHlsPackage(marker, playlist, FileNames.Safe(title + "_" + quality), destination, token, player);
                if (package != null)
                {
                    package.Source = source;
                    packages.Add(package);
                }
            }
            return packages;
        }
        if (IsMaisUol(source))
        {
            var (delivery, title) = await ReadMaisUol(source, token);
            if (delivery == null) return null;
            string extension = FileNames.Extension(delivery.AbsolutePath).ToLowerInvariant();
            if (extension == ".m3u8")
            {
                var stream = await DiscoverHlsPackage(source, delivery, title, destination, token, JPublicAddress(source));
                return stream == null ? null : new[] { stream };
            }
            var package = new Package { Source = source, Destination = destination, Name = title };
            AddEGalleryFile(package, source, title + (extension == ".mp3" ? ".mp3" : ".mp4"));
            return new[] { package };
        }
        if (!IsMajorGeeks(source)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), MajorGeeks, token);
        if (html == null) return null;
        var details = MajorDetails.Match(page.AbsolutePath);
        var links = MajorGeeksMirrors(page, html);
        string name = WebUtility.HtmlDecode(MajorTitle.Match(html).Groups["name"].Value).Trim();
        if (name.Length == 0) name = details.Success ? details.Groups["name"].Value : MajorMirror.Match(page.AbsolutePath).Groups["name"].Value;
        if (name.Length == 0) return null;
        var software = new Package { Source = source, Destination = destination, Name = FileNames.Safe(Uri.UnescapeDataString(name)) };
        long? size = ParseDataHuSize(MajorSize.Match(html).Groups["size"].Value);
        if (details.Success && expand)
        {
            if (links.All(item => MajorMirror.Match(item.Address.AbsolutePath).Groups["kind"].Value.Equals("getmirror", StringComparison.OrdinalIgnoreCase)))
                links = links.Take(1).ToArray();
            foreach (var (address, label) in links)
            {
                var match = MajorMirror.Match(address.AbsolutePath);
                string suffix = label.Length > 0 ? label : match.Groups["version"].Value;
                AddEGalleryFile(software, address, software.Name + " - " + suffix, size);
            }
        }
        else if (details.Success ? links.Length > 0 : MajorAction.IsMatch(html))
        {
            AddEGalleryFile(software, page, software.Name, size);
        }
        return software.Files.Count == 0 ? null : new[] { software };
    }

    private async Task<(string Title, (string Quality, Uri Player)[] Players)> ReadMagentaPlayers(Uri source, CancellationToken token)
    {
        var page = JPublicAddress(source);
        string id = MagentaItem.Match(page.AbsolutePath).Groups["id"].Value;
        string version = "58938";
        if (id.Length == 0)
        {
            string site = IsPostVideoAddress(page, MagentaMusic) ? MagentaMusic : "magenta-musik-360.de";
            var (_, html) = await ReadPublicVideoPost(page, site, token);
            if (html == null) return ("", Array.Empty<(string, Uri)>());
            id = MagentaAsset.Match(html).Groups["id"].Value;
            if (MagentaVersion.Match(html).Groups["id"].Value is { Length: > 0 } published) version = published;
        }
        if (id.Length == 0) return ("", Array.Empty<(string, Uri)>());
        const string api = "https://wcps.t-online.de/cvss/magentamusic/vodclient/v2/";
        string referee = api + "assetdetails/" + version + "/DMM_MOVIE_" + id;
        var manifest = await ReadMProviderJson(new Uri(api + "player/58935/" + id + "/Main%20Movie?referrer=" + Uri.EscapeDataString(referee)), page, token);
        var feature = Map(Map(manifest, "content"), "feature");
        var metadata = Map(feature, "metadata");
        var titles = new[] { Get(metadata, "title"), Get(metadata, "originalTitle") }.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct();
        string title = string.Join(" - ", titles);
        var players = ArdObjects(feature, "representations")
            .Where(item => string.Equals(Get(item, "type"), "HlsStreaming", StringComparison.OrdinalIgnoreCase))
            .Select(item => (Quality: Get(item, "quality") ?? "Video",
                Player: ReadMediaLink(page, Get(Map(ArdObjects(item, "contentPackages").FirstOrDefault(), "media"), "href"))))
            .Where(item => item.Player != null).GroupBy(item => item.Quality, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
        if (players.Any(item => !item.Quality.Equals("VR", StringComparison.OrdinalIgnoreCase)))
            players = players.Where(item => !item.Quality.Equals("VR", StringComparison.OrdinalIgnoreCase)).ToArray();
        return (title.Length > 0 ? title : id, players);
    }

    private async Task<Uri> ReadMagentaPlaylist(Uri player, CancellationToken token)
    {
        if (FileNames.Extension(player.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase)) return player;
        using var response = await GetFollowing(player, token, (_, candidate) =>
        {
            if (!IsPublishedFileDelivery(candidate)) throw new InvalidDataException("The player redirected to an unsupported address.");
        });
        if (!response.IsSuccessStatusCode) return null;
        var final = response.RequestMessage.RequestUri;
        if (FileNames.Extension(final.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase)) return final;
        return ReadMediaLink(final, MagentaHls.Match(await ReadText(response.Content, token)).Groups["url"].Value);
    }

    private async Task<Uri> RefreshMagentaPlaylist(Uri source, CancellationToken token)
    {
        const string prefix = "#dm-magenta-";
        if (!source.Fragment.StartsWith(prefix, StringComparison.Ordinal)) return null;
        string quality = Uri.UnescapeDataString(source.Fragment.Substring(prefix.Length));
        var (_, players) = await ReadMagentaPlayers(source, token);
        var player = players.FirstOrDefault(item => item.Quality == quality).Player;
        return player == null ? null : await ReadMagentaPlaylist(player, token);
    }

    private async Task<(Uri Delivery, string Title)> ReadMaisUol(Uri source, CancellationToken token)
    {
        var page = JPublicAddress(source);
        var match = MaisRoute.Match(page.AbsolutePath);
        string id = match.Groups["id"].Value;
        if (page.Host == "player." + MaisUol) id = HttpUtility.ParseQueryString(page.Query)["mediaId"];
        const string api = "https://api.mais.uol.com.br/apiuol/";
        if (string.IsNullOrEmpty(id))
        {
            var (_, html) = await ReadPublicVideoPost(page, MaisUol, token);
            if (html != null) id = MaisMediaId.Match(html).Groups["id"].Value;
            if (string.IsNullOrEmpty(id))
            {
                var lookup = await ReadMProviderJson(new Uri(api + "v3/media/detail/" + match.Groups["slug"].Value), page, token);
                id = Get(Map(lookup, "item"), "mediaId");
            }
        }
        if (!LNumericId.IsMatch(id ?? "")) return default;
        var metadata = Map(await ReadMProviderJson(new Uri(api + "v4/player/data/" + id), page, token), "item");
        string title = WebUtility.HtmlDecode(Get(metadata, "title") ?? id).Trim();
        if (metadata == null) return default;
        var formats = Map(metadata, "formats");
        var playlist = formats?.Keys.FirstOrDefault(key => key.Equals("hls", StringComparison.OrdinalIgnoreCase));
        Uri media = ReadMediaLink(page, Get(metadata, "audioUrl")) ??
            (playlist == null ? null : ReadMediaLink(page, Get(Map(formats, playlist), "url"))) ??
            ArdObjects(metadata, "formats").Where(item => Number(item, "id") is 9 or 2)
                .Select(item => ReadMediaLink(page, Get(item, "url"))).FirstOrDefault(address => address != null);
        return (media, FileNames.Safe(title));
    }

    private async Task<Dictionary<string, object>> ReadMProviderJson(Uri endpoint, Uri referrer, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Referrer = referrer;
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        string body = (await ReadText(response.Content, token)).TrimStart();
        return body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
    }

    private static (Uri Address, string Label)[] MajorGeeksMirrors(Uri page, string html) => MajorLinks.Matches(html).Cast<Match>()
        .Select(match => (Address: ReadMediaLink(page, "/" + match.Groups["url"].Value.TrimStart('/')),
            Label: WebUtility.HtmlDecode(match.Groups["label"].Value).Trim()))
        .Where(item => IsPostVideoAddress(item.Address, MajorGeeks) &&
            (item.Label.Length > 0 || !item.Address.AbsolutePath.EndsWith(",1.html", StringComparison.OrdinalIgnoreCase)))
        .GroupBy(item => item.Address).Select(group => group.OrderByDescending(item => item.Label.Length).First()).ToArray();

    private async Task<HttpResponseMessage> OpenMAudioAndSoftware(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (IsMaisUol(file.Url))
        {
            var (media, _) = await ReadMaisUol(file.Url, token);
            if (media == null) throw new IOException("UOL did not publish a media file for this link.");
            return await OpenKFileDelivery(file, media, range, token);
        }

        var (page, html) = await ReadPublicVideoPost(JPublicAddress(file.Url), MajorGeeks, token);
        if (html == null) throw new IOException("MajorGeeks could not find the selected download.");
        if (MajorDetails.IsMatch(page.AbsolutePath))
        {
            var mirror = MajorGeeksMirrors(page, html).FirstOrDefault().Address;
            if (mirror == null) throw new IOException("MajorGeeks did not list a download mirror.");
            (page, html) = await ReadPublicVideoPost(mirror, MajorGeeks, token);
        }
        var action = html == null ? null : ReadMediaLink(page, "/" + MajorAction.Match(html).Groups["url"].Value.TrimStart('/'));
        if (!IsPostVideoAddress(action, MajorGeeks) || action.AbsolutePath != "/index.php")
            throw new IOException("MajorGeeks did not publish a download address.");
        return await OpenKFileDelivery(file, action, range, token);
    }
}
