using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex PlessGalleryPath = Route(@"/galeria/[0-9]+/[0-9]+");
    private static readonly Regex PlessGalleryImage = new("""<(?:img|a)\b(?<attrs>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private const string WebmShare = "webmshare.com";
    private const string WcoPlayer = "embed.wcostream.com";
    private static readonly string[] WcoSites = { "wcoforever.tv", "wcoforever.net", "wcoforever.com", "wcostream.com" };
    private static readonly string[] WatchMdhSites =
        { "fyxxr.to", "watchdirty.org", "watchdirty.is", "watchdirty.to", "watchmdh.to", "mdhstream.cc", "fyxstream.cc", "mdhporn.co", "fyxporn.co" };
    private static readonly string[] WebcamsbabeSites =
        { "sexcams-24.com", "webcamsbabe.com", "privaterecords.life", "private-records.com", "webcamvau.com", "privat-zapisi.biz" };
    private static readonly Regex WcoPage = Route(@"/(?:anime/)?[a-z0-9_-]+");
    private static readonly Regex WcoFrame = Route(@"/(?:[a-z0-9_-]+/)*[a-z0-9_-]+(?:\.php)?");
    private static readonly Regex WatchMdhPath = Route(@"/(?:(?:videos?/)?[a-z0-9_-]+|embed/[0-9]+)");
    private static readonly Regex WebcamsbabePage = Route(@"/(?:videos/[0-9]+-[a-z0-9-]+\.html|embed/[0-9]+)");
    private static readonly Regex WebmSharePath = Route(@"/(?<value>[a-z0-9]{1,48})");
    private static readonly Regex WebMagazine = Route(@"/magazine/(?:[^/]+/)*[^/]+");
    private static readonly Regex WeltPage = Route(@"/(?:[^/]+/)*(?:video|sendung)(?:[0-9]+|[a-f0-9]{24})/[a-z0-9-]+\.html");
    private static readonly Regex WcoEpisode = new(
        """<div\b[^>]*\bclass\s*=\s*["'][^"']*\bcat-eps\b[^"']*["'][^>]*>\s*<a\b(?<attrs>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WcoEncodedFrame = new("""\bvar\s+\w+\s*=\s*"\s*"\s*;\s*var\s+\w+\s*=\s*\[(?<values>[^\]]{1,32768})\][^<]{0,2000}\breplace\b[^<]{0,2000}-\s*(?<offset>[0-9]{1,5})\b""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex WcoEncodedCharacter = new("""["'](?<value>[a-zA-Z0-9+/=]{1,64})["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex WcoPlayerEndpoint = new("""\bgetJSON\s*\(\s*["'](?<value>[^"']*getvidlink\.php[^"']*)["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex WcoEmbedMeta = new("""<meta\b(?=[^>]*\bitemprop\s*=\s*["']embedURL["'])(?<attrs>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsWcoSource(Uri source) => WcoSites.Any(host => IsPostVideoAddress(source, host)) && WcoPage.IsMatch(source.AbsolutePath);

    private static Regex WMediaPath(string host) => host switch
    {
        WebmShare => WebmSharePath,
        "web.de" => WebMagazine,
        "wickedsick.tv" => SMediaNumbered,
        WildPornstars => WildPornstarsPage,
        "welt.de" => WeltPage,
        WcoPlayer => WcoFrame,
        WorldStar or WorldStarHipHop => WorldStarPage,
        _ => WatchMdhSites.Contains(host) ? WatchMdhPath : WebcamsbabeSites.Contains(host) ? WebcamsbabePage :
            WcoSites.Contains(host) ? WcoPage : null
    };

    private static bool IsWMediaFrame(string provider, Uri address) =>
        address is { Scheme: "https" } && (WatchMdhSites.Contains(provider) && WatchMdhSites.Any(host => IsPostVideoAddress(address, host)) &&
            WatchMdhPath.IsMatch(address.AbsolutePath) ||
        WebcamsbabeSites.Contains(provider) && WebcamsbabeSites.Any(host => IsPostVideoAddress(address, host)) &&
            WebcamsbabePage.IsMatch(address.AbsolutePath) ||
        WcoSites.Contains(provider) && IsPostVideoAddress(address, WcoPlayer) && WcoFrame.IsMatch(address.AbsolutePath) ||
        provider is (WorldStar or WorldStarHipHop) && IsWorldStarVideo(address) &&
            address.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase));

    private async Task<Package> DiscoverPlessGallery(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "pless.pl") || !PlessGalleryPath.IsMatch(source.AbsolutePath)) return null;
        var listing = new UriBuilder(JPublicAddress(source)) { Path = source.AbsolutePath.TrimEnd('/') + "/", Query = "p=lista", Fragment = "" }.Uri;
        var (page, markup) = await ReadPublicVideoPost(listing, "pless.pl", token);
        if (markup == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, markup) };
        var images = PlessGalleryImage.Matches(markup).Cast<Match>()
            .Select(match => ReadMediaLink(page, ReadHtmlAttribute(match.Groups["attrs"].Value, "data-url")))
            .Where(address => address is { Scheme: "https" } && address.Host == "gal.pless.pl" &&
                FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg").Distinct();
        foreach (var image in images) AddEGalleryFile(package, image);
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<IReadOnlyList<Package>> DiscoverWcoEpisodes(Uri source, string destination, CancellationToken token)
    {
        if (!IsWcoSource(source) || !source.AbsolutePath.StartsWith("/anime/", StringComparison.OrdinalIgnoreCase)) return null;
        var (page, markup) = await ReadPublicVideoPost(JPublicAddress(source), source.Host, token);
        if (markup == null) return null;
        var links = WcoEpisode.Matches(markup).Cast<Match>()
            .Select(match => ReadMediaLink(page, ReadHtmlAttribute(match.Groups["attrs"].Value, "href")))
            .Where(address => address is { Scheme: "https" } && IsWcoSource(address) &&
                !address.AbsolutePath.StartsWith("/anime/", StringComparison.OrdinalIgnoreCase))
            .Distinct().Take(400);
        var packages = await DiscoverBundleTargets(links, destination, token);
        return packages.Count == 0 ? null : packages;
    }

    private async Task<DownloadFile> ResolveQueuedWMedia(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account is not { Enabled: true } ||
            file.Dash != null || file.Hds != null) return null;
        bool IsItem(Uri address)
        {
            string provider = SMediaProvider(address);
            return file.EngineHost switch
            {
                Wallhaven => IsWallhavenSource(address),
                "wallpaperscraftcom" => IsWallpaperCraftSource(address),
                "watchmdhto" => WatchMdhSites.Contains(provider),
                "wcoforever" or "wcostream" => WcoSites.Contains(provider) || provider == WcoPlayer,
                "webcamsbabecom" => WebcamsbabeSites.Contains(provider),
                "webde" => provider == "web.de",
                "webmsharecom" => provider == WebmShare,
                "weltdemediathek" => provider == "welt.de",
                "wickedsicktv" => provider == "wickedsick.tv",
                "worldstarhiphopcom" or "worldstarhiphopcomdecrypter" => IsWorldStarVideo(address),
                _ => IsWallhavenSource(address) || IsWallpaperCraftSource(address) || provider != null && WMediaPath(provider) != null
            };
        }
        var page = IsItem(file.Url) ? file.Url : IsItem(source) ? source : null;
        bool wco = file.EngineHost is "wcoforever" or "wcostream";
        if (wco)
        {
            bool IsEpisode(Uri address) => IsWcoSource(address) &&
                !address.AbsolutePath.StartsWith("/anime/", StringComparison.OrdinalIgnoreCase);
            var episodes = ReadQueuedStreamPages(file, source, IsEpisode)
                .Concat(ReadQueuedDescriptorPages(file, IsEpisode))
                .GroupBy(address => address.PathAndQuery.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
            if (episodes.Length > 1) return null;
            if (episodes.Length == 1) page = episodes[0].First();
        }
        try
        {
            bool wallpaper = IsWallhavenSource(page) || IsWallpaperCraftSource(page);
            var package = page == null ? null : wallpaper ? await DiscoverWallpaper(page, destination, account,
                expand: IsWallpaperCraftSource(page) && page != file.Url, token) :
                account == null ? await DiscoverSMedia(page, destination, token) : null;
            if (package != null)
            {
                if (wco && file.Hls == null && TryRestoreRetainedHls(file, package, out var restoredStream)) return restoredStream;
                if (file.Hls != null || file.Size is not > 0 && package.Files.Any(item => item.Hls != null))
                    return MatchQueuedHlsVariant(file, package);
                var matches = package.Files.Where(item => !item.HasSegmentedMedia &&
                    string.Equals(item.Name, file.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (matches.Length == 1)
                {
                    var current = matches[0];
                    current.RelativeFolder = file.RelativeFolder;
                    if (page == file.Url &&
                        RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file)) is { } restored) return restored;
                    var result = await ProbeQueuedFile(file, current, (item, range, cancel) => wallpaper ?
                        OpenWallpaper(item, account, range, cancel) : OpenSMedia(item, range, cancel), token,
                        page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
                    if (result != null) return result;
                }
            }
            if (account != null || !IsPublishedFileDelivery(file.Url)) return null;
            var relayed = file.EngineHost switch
            {
                "wcoforever" or "wcostream" when page == null || page.AbsolutePath.StartsWith("/anime/", StringComparison.OrdinalIgnoreCase) =>
                    await DiscoverWcoEpisodes(source ?? page, destination, token),
                "worldstarhiphopcomdecrypter" => await DiscoverWorldStarRelays(source, destination, token),
                _ => null
            };
            return await MatchQueuedSCollection(file, source, relayed, probeDirect: false, token);
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }

    private async Task<(Uri Page, Uri Asset)> ReadPublishedWMediaFrame(Uri page, string provider, string html,
        CancellationToken token)
    {
        var frames = UVideoFrames(page, html);
        if (WcoSites.Contains(provider)) frames = frames.Concat(ReadEncodedWcoFrames(page, html));
        foreach (var frame in frames.Where(address => IsWMediaFrame(provider, address) && address != page).Distinct().Take(5))
        {
            var (player, markup) = await ReadUVideoEmbed(frame, page, token);
            if (markup == null || ShareChallenge.IsMatch(markup)) continue;
            var selected = SMediaCandidates(player, markup, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
            if (selected == null && IsPostVideoAddress(player, WcoPlayer)) selected = await ReadWcoPublishedSource(player, markup, token);
            if (selected != null) return (player, selected);
        }
        return default;
    }

    private static IEnumerable<Uri> ReadEncodedWcoFrames(Uri page, string html)
    {
        foreach (Match tag in WcoEmbedMeta.Matches(html))
            yield return ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attrs"].Value, "content"));
        foreach (Match block in WcoEncodedFrame.Matches(html).Cast<Match>().Take(8))
        {
            if (!int.TryParse(block.Groups["offset"].Value, out int shift)) continue;
            var result = new StringBuilder();
            bool valid = true;
            foreach (Match entry in WcoEncodedCharacter.Matches(block.Groups["values"].Value))
            {
                try
                {
                    var bytes = Convert.FromBase64String(entry.Groups["value"].Value);
                    string number = new(Encoding.ASCII.GetString(bytes).Where(value => value is >= '0' and <= '9').ToArray());
                    if (!int.TryParse(number, out int code) || code - shift is < 9 or > 126) { valid = false; break; }
                    result.Append((char)(code - shift));
                }
                catch (FormatException) { valid = false; break; }
            }
            if (valid)
                foreach (var address in UVideoFrames(page, result.ToString())) yield return address;
        }
    }

    private async Task<Uri> ReadWcoPublishedSource(Uri player, string markup, CancellationToken token)
    {
        var endpoint = ReadMediaLink(player, FilePageValue(WcoPlayerEndpoint, markup));
        if (!IsTakefileOrigin(player, endpoint) || !endpoint.AbsolutePath.EndsWith("/getvidlink.php", StringComparison.OrdinalIgnoreCase)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Referrer = player;
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        var result = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (IsArchiveFlagSet(Get(result, "encrypted")) || IsArchiveFlagSet(Get(result, "drm"))) return null;
        var server = ReadMediaLink(player, Get(result, "server"));
        if (!IsPublishedFileDelivery(server)) return null;
        foreach (string quality in new[] { "fhd", "hd", "enc" })
        {
            string id = Get(result, quality);
            if (id == null || !Regex.IsMatch(id, @"\A[a-zA-Z0-9_+/=.-]{1,512}\z")) continue;
            var address = new Uri(server, "/getvid?evid=" + Uri.EscapeDataString(id));
            using var open = new HttpRequestMessage(HttpMethod.Get, address);
            open.Headers.Referrer = player;
            using var reply = await SendForHeaders(open, token);
            if ((int)reply.StatusCode is 301 or 302 or 303 or 307 or 308 && reply.Headers.Location is { } location)
            {
                var signed = ReadMediaLink(address, location.OriginalString);
                if (IsSMediaDelivery(signed, false, false)) return signed;
            }
        }
        return null;
    }

    private async Task<DownloadFile> ResolveQueuedWPlayer(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null || saved.Hds != null) return null;
        bool wsj = saved.EngineHost == "wsjcom";
        bool IsPage(Uri address) => wsj ? WsjVideoId(address) != null : WistiaId(address).Length > 0;
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = wsj ? await DiscoverWsjVideo(page, destination, token) : await DiscoverWistia(page, destination, token);
        if (saved.Hls != null || saved.Size is not > 0 && package?.Files.Any(file => file.Hls != null) == true)
            return MatchQueuedHlsVariant(saved, package);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(file => !file.HasSegmentedMedia),
            wsj ? OpenWsjVideo : OpenWistia, token,
            page != saved.Url && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}
