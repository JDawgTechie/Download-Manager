using System.Collections;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] ZdfSites = { "zdf.de", "logo.de", "zdfheute.de", "3sat.de", "phoenix.de" };
    private static readonly string[] ZdfApiHosts = { "api.zdf.de", "api.3sat.de" };
    private static readonly Regex ZdfApiToken = new("""["']?apiToken["']?\s*:\s*["'](?<value>[a-zA-Z0-9_.-]{12,512})["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ZdfContent = new(
        """["']content["']\s*:\s*(?<json>"(?:\\.|[^"\\])+?")""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ZdfPlayerId = new("""["']playerId["']\s*:\s*["'](?<value>[a-z0-9_-]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ZdfKey = new(@"\A#zdf-(?<value>[a-f0-9]{24})\z");
    private static readonly Regex ZdfTrack = new("""<track\b(?<attributes>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string ZdfSite(Uri source) => source is { IsAbsoluteUri: true, AbsolutePath.Length: > 1 } &&
        source.Host is not ("kurz.zdf.de" or "api.zdf.de" or "api.3sat.de")
        ? ZdfSites.FirstOrDefault(domain => IsPostVideoAddress(source, domain)) : null;

    private static bool IsZdfApi(Uri address) =>
        address is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        ZdfApiHosts.Contains(address.Host) && address.AbsolutePath.StartsWith("/content/", StringComparison.Ordinal);

    private static bool IsZdfMedia(Uri address) => IsPublishedFileDelivery(address) && address.Scheme == "https" &&
        FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp4" or ".m3u8" or ".mp3" or ".m4a" or ".vtt" or ".srt" or ".ttml";

    private static bool IsZdfTimedText(Uri address) => IsPublishedFileDelivery(address) && address.Scheme == "https" &&
        FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".ttml" or ".xml";

    private static string ZdfAssetKey(Uri address)
    {
        using var sha = SHA256.Create();
        return Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(address.AbsolutePath))).Substring(0, 24);
    }

    private async Task<object> ReadZdfApi(Uri address, Uri page, string key, CancellationToken token)
    {
        if (!IsZdfApi(address)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("Api-Auth", "Bearer " + key);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        try { return ParseSProviderBody(await ReadText(response.Content, token)); }
        catch (InvalidDataException) { return null; }
    }

    private static IEnumerable<Dictionary<string, object>> ZdfObjects(object node, int depth = 0)
    {
        if (depth >= 24) yield break;
        if (node is Dictionary<string, object> map)
        {
            if (IsArchiveFlagSet(Get(map, "drm")) || IsArchiveFlagSet(Get(map, "geoBlocked"))) yield break;
            yield return map;
            foreach (var child in map.Values)
                foreach (var item in ZdfObjects(child, depth + 1))
                    yield return item;
        }
        else if (node is IList list)
        {
            foreach (var child in list)
                foreach (var item in ZdfObjects(child, depth + 1))
                    yield return item;
        }
    }

    private static IEnumerable<Uri> ZdfJsonMedia(Uri page, object data)
    {
        foreach (var row in ZdfObjects(data))
        {
            if (row.TryGetValue("captions", out var captions))
                foreach (var caption in ZdfObjects(captions))
                {
                    var address = ReadMediaLink(page, Get(caption, "uri") ?? Get(caption, "url") ?? Get(caption, "src"));
                    if (IsZdfTimedText(address)) yield return address;
                }
            foreach (string field in new[] { "uri", "url", "src", "downloadUrl" })
            {
                var media = ReadMediaLink(page, Get(row, field));
                if (IsZdfMedia(media) || IsZdfTimedText(media) &&
                    (Get(row, "format")?.ToLowerInvariant() is "ttml" or "ebu-tt" or "ebu-tt-d-basic-de" ||
                     Get(row, "mimeType") == "application/ttml+xml")) yield return media;
            }
        }
    }

    private async Task<(Uri Page, string Html, List<Uri> Media)> ReadZdfPage(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), ZdfSite(source), token);
        if (html == null) return default;
        var assets = SMediaCandidates(page, html, false, true).Select(option => option.Address)
            .Concat(SPageLinks(page, html)).Where(IsZdfMedia).ToList();
        assets.AddRange(ZdfTrack.Matches(html).Cast<Match>()
            .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attributes"].Value, "src")))
            .Where(asset => IsZdfMedia(asset) || IsZdfTimedText(asset)));
        string apiToken = FilePageValue(ZdfApiToken, html);
        if (apiToken.Length == 0) return (page, html, assets);
        string player = FilePageValue(ZdfPlayerId, html);
        if (player.Length == 0) player = "ngplayer_2_4";
        var documents = new HashSet<Uri>();
        foreach (Match reference in ZdfContent.Matches(html))
        {
            string raw;
            try { raw = ParseSProviderBody(reference.Groups["json"].Value) as string; }
            catch (InvalidDataException) { continue; }
            var document = ReadMediaLink(page, raw);
            if (!IsZdfApi(document) || !document.AbsolutePath.StartsWith("/content/documents/", StringComparison.Ordinal) ||
                !documents.Add(document)) continue;
            var metadata = await ReadZdfApi(document, page, apiToken, token);
            assets.AddRange(ZdfJsonMedia(page, metadata));
            var players = ZdfObjects(metadata).Select(row => Get(row, "ptmd-template") ?? Get(row, "ptmd"))
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => ReadMediaLink(document, path.Replace("{playerId}", player)))
                .Where(IsZdfApi).Distinct().Take(10);
            foreach (var endpoint in players)
                assets.AddRange(ZdfJsonMedia(page, await ReadZdfApi(endpoint, page, apiToken, token)));
            if (documents.Count >= 12) break;
        }
        return (page, html, assets);
    }

    private async Task<Package> DiscoverZdf(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (ZdfSite(source) == null) return null;
        var data = await ReadZdfPage(source, token);
        if (data.Page == null) return null;
        var title = EGalleryTitle(data.Page, data.Html);
        var package = new Package { Source = source, Name = title, Destination = destination };
        await AddZdfFiles(package, data.Page, title, data.Media, token);
        if (package.Files.Count > 0 || !expand) return package.Files.Count == 0 ? null : package;
        var directory = data.Page.AbsolutePath.TrimEnd('/') + "/";
        foreach (var episode in SPageLinks(data.Page, data.Html).Where(link => ZdfSite(link) == ZdfSite(data.Page) &&
                 link.AbsolutePath.StartsWith(directory, StringComparison.Ordinal) && link.AbsolutePath.Length > directory.Length)
                 .Select(JPublicAddress).Distinct().Take(40))
        {
            token.ThrowIfCancellationRequested();
            var child = await ReadZdfPage(episode, token);
            if (child.Page != null)
                await AddZdfFiles(package, child.Page, EGalleryTitle(child.Page, child.Html), child.Media, token);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task AddZdfFiles(Package package, Uri page, string title, List<Uri> media, CancellationToken token)
    {
        var seen = new HashSet<string>();
        foreach (var asset in media)
        {
            string key = ZdfAssetKey(asset);
            if (!seen.Add(key)) continue;
            var stable = new UriBuilder(page) { Fragment = "zdf-" + key }.Uri;
            string name = title + (seen.Count == 1 ? "" : " - " + seen.Count);
            if (IsPlaylist(asset))
            {
                var stream = await DiscoverHlsPackage(stable, asset, name, package.Destination, token, page);
                if (stream != null) foreach (var file in stream.Files) package.Files.Add(file);
            }
            else
            {
                AddEGalleryFile(package, stable, name + FileNames.Extension(asset.AbsolutePath));
                if (IsZdfTimedText(asset)) package.Files.Last().Category = FileCategory.Subtitles;
            }
        }
    }

    private async Task<(Uri Page, Uri Asset)> RenewZdf(Uri source, CancellationToken token)
    {
        var loaded = await ReadZdfPage(source, token);
        string key = FilePageValue(ZdfKey, source.Fragment);
        return (loaded.Page, loaded.Media?.FirstOrDefault(asset => ZdfAssetKey(asset) == key));
    }

    private async Task<HttpResponseMessage> OpenZdfFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, asset) = await RenewZdf(file.Url, token);
        if (asset == null || IsPlaylist(asset)) throw new IOException("ZDF did not renew the selected media.");
        return await OpenKFileDelivery(file, asset, range, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedZdf(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || file.Dash != null || file.Hds != null) return null;
        Dictionary<string, object> descriptor;
        try { descriptor = Parse(file.EngineLink); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return null; }
        var properties = Map(descriptor, "properties");
        bool convertSubtitle = file.ConvertArdSubtitle || SavedHttpFlag(properties, "convertsubtitle") ||
            SavedHttpFlag(descriptor, "convertsubtitle");
        bool IsProgram(Uri address) => ZdfSite(address) != null && !IsZdfMedia(address) && !IsZdfTimedText(address);
        var pages = ReadQueuedStreamPages(file, source, IsProgram).Concat(ReadQueuedDescriptorPages(file, IsProgram))
            .GroupBy(address => JPublicAddress(address).AbsoluteUri, StringComparer.Ordinal).Take(2).ToArray();
        if (pages.Length > 1) return null;
        var page = pages.SingleOrDefault()?.First();
        if (ZdfSite(page) == null && (IsPostVideoAddress(source, "kurz.zdf.de") || IsPostVideoAddress(source, "maithinkx.de")))
            page = await ResolveShortLinks(source, token);
        if (ZdfSite(page) == null) return null;

        string raw = Get(descriptor, "URL") ?? Get(descriptor, "url") ?? file.Url?.OriginalString;
        string wrapper = raw?.StartsWith("decryptedmediathek://", StringComparison.OrdinalIgnoreCase) == true ? "decryptedmediathek://" :
            raw?.StartsWith("decrypted://", StringComparison.OrdinalIgnoreCase) == true ? "decrypted://" : null;
        var legacyAsset = wrapper != null ? DirectHttpAddress("https://" + raw.Substring(wrapper.Length)) :
            DirectHttpAddress(raw) ?? file.Url;
        bool legacyPlaylist = IsZdfMedia(legacyAsset) && IsPlaylist(legacyAsset);
        var bandwidths = new[] { Number(properties, "hlsBandwidth"), Number(descriptor, "hlsBandwidth") }
            .Where(value => value is > 0).Distinct().ToArray();
        if (bandwidths.Length > 1) return null;
        long? bandwidth = bandwidths.SingleOrDefault();
        var keys = (pages.SingleOrDefault() ?? Enumerable.Empty<Uri>())
            .Select(address => FilePageValue(ZdfKey, address.Fragment)).Append(FilePageValue(ZdfKey, file.Url?.Fragment ?? ""))
            .Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (keys.Length > 1) return null;
        string key = keys.FirstOrDefault() ?? "";
        if (!legacyPlaylist && (IsZdfMedia(legacyAsset) || convertSubtitle && IsZdfTimedText(legacyAsset)))
        {
            string assetKey = ZdfAssetKey(legacyAsset);
            if (key.Length > 0 && key != assetKey) return null;
            key = assetKey;
        }
        if (convertSubtitle && (key.Length == 0 ||
            !FileNames.Extension(file.Name).Equals(".srt", StringComparison.OrdinalIgnoreCase))) return null;
        var package = await DiscoverZdf(page, destination, false, token);
        if (package == null) return null;
        bool wasPlaylist = legacyPlaylist || bandwidth != null ||
            string.Equals(Get(properties, "streamingType"), "hls", StringComparison.OrdinalIgnoreCase);
        bool Matches(DownloadFile candidate)
        {
            if (key.Length > 0 && candidate.Url.Fragment != "#zdf-" + key) return false;
            var stream = candidate.Hls;
            bool sameName = string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase);
            if (legacyPlaylist)
            {
                if (stream == null) return false;
                string locator = legacyAsset.GetLeftPart(UriPartial.Path);
                bool sameRendition = stream.RenditionPlaylist?.GetLeftPart(UriPartial.Path) == locator;
                bool sameMaster = stream.Playlist?.GetLeftPart(UriPartial.Path) == locator;
                if (!sameRendition && !(sameMaster && (bandwidth.HasValue || file.Hls != null))) return false;
                if (file.Hls != null && stream.Variant != file.Hls.Variant) return false;
                if (sameRendition && string.IsNullOrEmpty(stream.Variant)) return true;
                return !bandwidth.HasValue || long.TryParse(stream.Variant?.Split('|').Skip(1).FirstOrDefault(), out long savedRate) &&
                    savedRate == bandwidth;
            }
            if (key.Length == 0 && !sameName) return false;
            if (file.Hls != null) return stream?.Variant == file.Hls.Variant;
            if (stream == null) return !wasPlaylist;
            return bandwidth.HasValue
                ? long.TryParse(stream.Variant?.Split('|').Skip(1).FirstOrDefault(), out long rate) && rate == bandwidth
                : file.Size is not > 0 && sameName;
        }
        var matches = package.Files.Where(Matches).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var current = matches[0];
        if (convertSubtitle && (current.HasSegmentedMedia || current.Category != FileCategory.Subtitles ||
            FileNames.Extension(current.Name).ToLowerInvariant() is not (".xml" or ".ttml")) ||
            !convertSubtitle && !string.Equals(FileNames.Extension(current.Name), FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
            return null;
        current.Name = file.Name;
        current.RelativeFolder = file.RelativeFolder;
        if (convertSubtitle)
        {
            current.ConvertArdSubtitle = true;
            return current;
        }
        if (current.Hls != null)
        {
            current.Checksum = ReadQueuedChecksum(file);
            return current;
        }
        return await ProbeQueuedFile(file, current, OpenZdfFile, token);
    }
}
