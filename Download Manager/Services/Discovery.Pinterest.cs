using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Pinterest = "pinterest.com";
    private static readonly Uri PinterestOrigin = new("https://www.pinterest.com/");
    private static readonly string[] PinterestDomains =
        { Pinterest, "pinterest.at", "pinterest.de", "pinterest.fr", "pinterest.it", "pinterest.es", "pinterest.co.uk", "pinterest.se" };
    private static readonly Regex PinItem = Route(@"/pin/(?<value>[a-z0-9_-]{1,100})");
    private static readonly Regex PinShort = Route(@"/[a-z0-9]+");
    private static readonly Regex PinShortApi = Route(@"/url_shortener/[a-z0-9]+/redirect");
    private static readonly Regex PinJson = new("""<script\b[^>]*\btype\s*=\s*["']application/(?:ld\+)?json["'][^>]*>\s*(?<value>.*?)</script>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex PinMember = new(@"""isAuth(?:enticated)?""\s*:\s*true\b", RegexOptions.IgnoreCase);
    private static readonly Regex PinBoardPath = Route(@"/(?!ideas(?:/|$)|login(?:/|$)|search(?:/|$)|settings(?:/|$)|resource(?:/|$)|pin(?:/|$))[a-z0-9_.-]+(?:/[a-z0-9_.-]+){0,2}");
    private static readonly string[] PinResources =
        { "PinResource", "BoardResource", "BoardFeedResource", "BoardSectionsResource", "BoardSectionPinsResource", "UserPinsResource", "BoardsFeedResource" };

    internal static bool IsPinterestSource(Uri source) => PinterestDomains.Any(domain => IsPostVideoAddress(source, domain)) ||
        IsPostVideoAddress(source, "pin.it") && PinShort.IsMatch(source.AbsolutePath);

    private static bool IsPinterestItem(Uri source) => IsPinterestSource(source) && PinItem.IsMatch(source.AbsolutePath);
    private static bool IsPinAsset(Uri address) => IsPublishedFileDelivery(address) && IsHost(address, "pinimg.com");

    private static CookieContainer PinterestJar(SavedAccount account)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true, Provider: Pinterest }) return jar;
        string secret = account.Secret() ?? "";
        if (!IsAbbyWintersCookie(secret) && !secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            throw new IOException("Save the browser session from a signed-in Pinterest account.");
        ImportTakefileSession(jar, PinterestOrigin, secret, Pinterest);
        return jar;
    }

    private async Task CheckPinterest(SavedAccount account, CancellationToken token)
    {
        var (_, html) = await ReadScopedMemberPage(PinterestOrigin, PinterestOrigin, PinterestJar(account), token, siteName: "Pinterest");
        if (!PinMember.IsMatch(html)) throw new IOException("Pinterest did not accept the saved browser session.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Uri> ResolvePinterestShort(Uri source, CancellationToken token)
    {
        if (!(IsPostVideoAddress(source, "pin.it") && PinShort.IsMatch(source.AbsolutePath) ||
            source.Host == "api.pinterest.com" && PinShortApi.IsMatch(source.AbsolutePath))) return source;
        var address = JPublicAddress(source);
        for (int hop = 0; hop < 5; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location == null) break;
            address = new Uri(address, response.Headers.Location);
            if (address.Scheme != "https" || !IsPinterestSource(address)) break;
            if (IsPinterestItem(address) || PinBoardPath.IsMatch(address.AbsolutePath) &&
                !IsHost(address, "pin.it") && address.Host != "api.pinterest.com") return address;
        }
        throw new IOException("Pinterest did not resolve this short link.");
    }

    private static IEnumerable<Dictionary<string, object>> PinPageNodes(string html) =>
        PinJson.Matches(html).Cast<Match>().SelectMany(script =>
            IJsonObjects(ReadProviderJsonObject(WebUtility.HtmlDecode(script.Groups["value"].Value))));

    private async Task<Dictionary<string, object>> ReadPinResource(Uri page, string resource, Dictionary<string, object> options,
        CookieContainer jar, CancellationToken token)
    {
        var data = new JavaScriptSerializer().Serialize(new { options, context = new Dictionary<string, object>() });
        var request = new Uri(PinterestOrigin, "resource/" + resource + "/get/?source_url=" + Uri.EscapeDataString(page.PathAndQuery) +
            "&data=" + Uri.EscapeDataString(data));
        var (_, json) = await ReadScopedMemberPage(PinterestOrigin, request, jar, token, siteName: "Pinterest",
            headers: outgoing =>
            {
                outgoing.Headers.Referrer = page;
                outgoing.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            });
        return Map(ReadProviderJsonObject(json), "resource_response");
    }

    private static Uri PinMedia(Uri page, Dictionary<string, object> item, bool videoOnly)
    {
        var variants = Map(Map(item, "videos"), "video_list") ?? Map(Map(item, "videoDataV2"), "video_list");
        if (variants != null)
            foreach (var variant in variants.Values.OfType<Dictionary<string, object>>().OrderByDescending(row => Number(row, "height")))
            {
                var address = ReadMediaLink(page, Get(variant, "url"));
                if (IsPinAsset(address) && FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp4" or ".m3u8")
                    return address;
            }
        if (videoOnly) return null;
        var images = Map(item, "images");
        var original = ReadMediaLink(page, Get(Map(images, "orig"), "url") ?? Get(images, "url"));
        if (IsPinAsset(original)) return original;
        return images?.Values.OfType<Dictionary<string, object>>().OrderByDescending(row => Number(row, "width"))
            .Select(row => ReadMediaLink(page, Get(row, "url"))).FirstOrDefault(IsPinAsset);
    }

    private async Task<(Uri Page, string Name, Uri Media)> ReadPinterestItem(Uri source, CookieContainer jar, CancellationToken token)
    {
        var address = new Uri(PinterestOrigin, source.PathAndQuery);
        var (page, html) = await ReadScopedMemberPage(PinterestOrigin, address, jar, token, siteName: "Pinterest");
        string id = FilePageValue(PinItem, address.AbsolutePath);
        var item = PinPageNodes(html).FirstOrDefault(node => Get(node, "id") == id && PinMedia(page, node, false) != null);
        var media = PinMedia(page, item, false);
        if (media == null)
        {
            var response = await ReadPinResource(page, "PinResource", new() { ["id"] = id, ["field_set_key"] = "detailed" }, jar, token);
            item = Map(response, "data");
            media = PinMedia(page, item, false);
        }
        var title = Get(item, "title") ?? Get(item, "grid_title") ?? FilePageValue(PasteTitle, html);
        return (page, FileNames.Safe(string.IsNullOrWhiteSpace(title) ? "Pinterest - " + id : title), media);
    }

    private async Task<Package> DiscoverPinterest(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPinterestSource(source) || account != null && account.Provider != Pinterest) return null;
        var jar = PinterestJar(account);
        var address = new Uri(PinterestOrigin, source.PathAndQuery);
        if (IsPinterestItem(address))
        {
            var (page, title, media) = await ReadPinterestItem(address, jar, token);
            if (media == null) return null;
            if (FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var stream = await DiscoverHlsPackage(page, media, title, destination, token, page);
                if (stream != null)
                {
                    stream.Account = account;
                    foreach (var file in stream.Files) BindFileToAccount(file, account);
                }
                return stream;
            }
            var single = new Package { Source = source, Name = title, Destination = destination, Account = account };
            AddPin(single, page, title, media, account);
            return single;
        }
        if (!expand || !PinBoardPath.IsMatch(address.AbsolutePath)) return null;
        var (boardPage, html) = await ReadScopedMemberPage(PinterestOrigin, address, jar, token, siteName: "Pinterest");
        var nodes = PinPageNodes(html).ToArray();
        var titleText = FilePageValue(PasteTitle, html);
        var package = new Package { Source = source, Destination = destination, Account = account,
            Name = FileNames.Safe(titleText.Length > 0 ? titleText : boardPage.AbsolutePath.Trim('/')) };
        var pins = new HashSet<string>(StringComparer.Ordinal);
        AddNodes(nodes);
        var resources = nodes.Where(node => PinResources.Any(node.ContainsKey)).ToArray();
        foreach (var root in resources)
        foreach (string name in PinResources.Skip(2))
        {
            var resource = Map(root, name);
            if (resource == null) continue;
            foreach (var entry in resource.Values.OfType<Dictionary<string, object>>())
            {
                var options = Map(entry, "options") ?? Map(Map(entry, "resource"), "options");
                string cursor = Get(entry, "bookmark") ?? Get(Map(entry, "response"), "bookmark");
                if (options == null || string.IsNullOrWhiteSpace(cursor)) continue;
                var nextOptions = new Dictionary<string, object>(options);
                var seen = new HashSet<string>();
                for (int page = 0; page < 100 && package.Files.Count < 10000 && cursor != "-end-" && seen.Add(cursor); page++)
                {
                    nextOptions["bookmarks"] = new[] { cursor };
                    var result = await ReadPinResource(boardPage, name, nextOptions, jar, token);
                    if (result == null) break;
                    AddNodes(IJsonObjects(result));
                    cursor = Get(result, "bookmark") ?? "-end-";
                }
            }
        }
        return package.Files.Count == 0 ? null : package;

        void AddNodes(IEnumerable<Dictionary<string, object>> entries)
        {
            foreach (var item in entries)
            {
                if (package.Files.Count >= 10000) break;
                string id = Get(item, "id");
                if (string.IsNullOrWhiteSpace(id) || !PinItem.IsMatch("/pin/" + id) || pins.Contains(id)) continue;
                var media = PinMedia(boardPage, item, false);
                if (media == null || FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase)) continue;
                pins.Add(id);
                string title = Get(item, "title") ?? Get(item, "grid_title");
                AddPin(package, new Uri(PinterestOrigin, "pin/" + id + "/"), string.IsNullOrWhiteSpace(title) ? id : title, media, account);
            }
        }
    }

    private static void AddPin(Package package, Uri page, string title, Uri media, SavedAccount account)
    {
        string extension = FileNames.Extension(media.AbsolutePath);
        AddEGalleryFile(package, page, FileNames.Safe(title) + (extension.Length > 0 ? extension : ".jpg"), null);
        BindFileToAccount(package.Files.Last(), account);
    }

    private async Task<DownloadFile> ResolveQueuedPinterest(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != Pinterest) return null;
        var page = IsPinterestItem(saved.Url) ? saved.Url : IsPinterestSource(source) ? await ResolvePinterestShort(source, token) : null;
        if (!IsPinterestItem(page)) return null;
        var package = await DiscoverPinterest(page, destination, account, false, token);
        if (package?.Files.Any(file => file.Hls != null) == true) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenPinterest(file, account, range, cancellation), token,
            IsPinAsset(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenPinterest(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, Pinterest);
        var (page, _, media) = await ReadPinterestItem(file.Url, PinterestJar(account), token);
        if (!IsPinAsset(media)) throw new IOException("Pinterest did not publish the selected media.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
