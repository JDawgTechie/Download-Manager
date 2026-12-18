using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Wistia = "wistia.com";
    private static readonly Uri WistiaPlayer = new("https://fast.wistia.com/");
    private static readonly Regex WistiaPath = Route(@"/(?:medias|m|embed/(?:iframe|medias))/(?<value>[a-zA-Z0-9]{6,32})(?:\.jsonp?)?");
    private static readonly Regex WistiaAssetType = new(@"\A(?:original|original_file|(?:[a-z0-9]+_)*video)\z", RegexOptions.IgnoreCase);
    private static readonly Regex WistiaConfig = new(
        """\A\s*(?:(?:window\.)?[_a-zA-Z][\w.\[\]"'-]*\s*=\s*|[a-zA-Z_][\w.]*\s*\(\s*)(?<value>\{[\s\S]+\})\s*\)?\s*;?\s*\z""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string WistiaId(Uri address) =>
        IsPostVideoAddress(address, Wistia) || IsPostVideoAddress(address, "wistia.net") || IsPostVideoAddress(address, "wi.st")
            ? FilePageValue(WistiaPath, address.AbsolutePath) : "";

    private static bool IsWistiaDelivery(Uri address) => IsPublishedFileDelivery(address) && (IsHost(address, Wistia) ||
        IsHost(address, "wistia.net") || address.Host is "embedwistia-a.akamaihd.net" or "embedwistia-a.akamaized.net");

    private async Task<(Uri Page, Uri Media, string Name, long? Size)> ReadWistia(Uri source, CancellationToken token)
    {
        string id = WistiaId(source);
        if (id.Length == 0) return default;
        var page = new Uri(WistiaPlayer, "embed/iframe/" + id);
        var metadata = await ReadSProviderJson(new Uri(WistiaPlayer, "oembed?url=" + Uri.EscapeDataString(page.AbsoluteUri)), token)
            as Dictionary<string, object>;
        if (Get(metadata, "type") != "video" || !UVideoFrames(page, Get(metadata, "html") ?? "")
            .Any(frame => IsWistiaDelivery(frame) && WistiaId(frame) == id)) return default;
        string name = FileNames.Safe(Get(metadata, "title") ?? id);
        var configAddress = new Uri(WistiaPlayer, "embed/medias/" + id + ".jsonp");
        using var request = new HttpRequestMessage(HttpMethod.Get, configAddress);
        request.Headers.Referrer = page;
        using var response = await SendForHeaders(request, token);
        if (response.IsSuccessStatusCode)
        {
            string json = (await ReadText(response.Content, token)).TrimStart();
            if (json.Length > 0 && json[0] != '{') json = WistiaConfig.Match(json).Groups["value"].Value;
            var config = ReadProviderJsonObject(json);
            var media = Map(config, "media");
            if (config?.TryGetValue("error", out var error) == true && error is true ||
                Get(media, "hashedId") is { Length: > 0 } reported && reported != id) return default;
            if (media?.TryGetValue("assets", out var assets) == true)
            {
                var selected = SProviderRows(assets).Where(item =>
                    WistiaAssetType.IsMatch(Get(item, "type") ?? "") && Get(item, "ext") == "mp4" &&
                    (!item.TryGetValue("public", out var published) || published is true) &&
                    (!string.Equals(Get(item, "type"), "original", StringComparison.OrdinalIgnoreCase) ||
                        item.TryGetValue("public", out published) && published is true))
                    .Select(item => (Address: ReadMediaLink(page, Get(item, "url")), Size: Number(item, "size"), Height: Number(item, "height")))
                    .Where(item => IsWistiaDelivery(item.Address) && !IsPlaylist(item.Address))
                    .OrderByDescending(item => item.Height).ThenByDescending(item => item.Size).FirstOrDefault();
                if (selected.Address != null) return (page, selected.Address, name, selected.Size);
            }
        }
        if (response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized) return default;
        return (page, new Uri(WistiaPlayer, "embed/medias/" + id + ".m3u8"), name, null);
    }

    private async Task<Package> DiscoverWistia(Uri source, string destination, CancellationToken token)
    {
        var (page, asset, title, size) = await ReadWistia(source, token);
        if (asset == null) return null;
        if (IsPlaylist(asset)) return await DiscoverHlsPackage(source, asset, title, destination, token, page);
        var package = new Package { Source = source, Destination = destination, Name = title };
        AddEGalleryFile(package, source, title.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? title : title + ".mp4", size);
        return package;
    }

    private async Task<HttpResponseMessage> OpenWistia(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, asset, _, size) = await ReadWistia(file.Url, token);
        if (!IsWistiaDelivery(asset) || IsPlaylist(asset) || file.Size.HasValue && size != file.Size)
            throw new IOException("Wistia did not renew the matching video.");
        return await OpenAdditionalUFile(file, page, asset, IsWistiaDelivery, range, token);
    }
}
