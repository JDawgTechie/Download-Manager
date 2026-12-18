using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri WsjVideoApi = new("https://video-api.wsj.com/api-video/");
    private static readonly Regex WsjVideoPage = Route(@"/video/(?:[^/]+/)+(?<value>[a-f0-9-]{36})\.html");
    private static readonly Regex WsjVideoBitrate = new(@"\Avideo(?<value>[0-9]+)kMP4Url\z", RegexOptions.CultureInvariant);

    private static string WsjVideoId(Uri source)
    {
        string id = IsPostVideoAddress(source, "wsj.com") || IsPostVideoAddress(source, "barrons.com") ?
            FilePageValue(WsjVideoPage, source.AbsolutePath) :
            IsPostVideoAddress(source, "allthingsd.com") && source.AbsolutePath.TrimEnd('/') == "/video" ?
                HttpUtility.ParseQueryString(source.Query)["video_id"] : null;
        return Guid.TryParseExact(id, "D", out var identifier) ? identifier.ToString("D").ToUpperInvariant() : null;
    }

    private static bool IsWsjDelivery(Uri source) => IsPublishedFileDelivery(source) &&
        (IsHost(source, "wsj.com") || IsHost(source, "wsj.net") || IsHost(source, "barrons.com") ||
            source.Host is "wsjvod-i.akamaihd.net" or "wsjvod-i.akamaized.net" or "wsjvod-i.akamaized.net.edgesuite.net");

    private async Task<(Uri Address, string Name)> ReadWsjVideo(Uri source, CancellationToken token)
    {
        string id = WsjVideoId(source);
        if (id == null) return default;
        const string fields = "guid,name,formattedCreationDate,video174kMP4Url,video320kMP4Url,video664kMP4Url,video1264kMP4Url,video1864kMP4Url,video2564kMP4Url,hls";
        var address = new Uri(WsjVideoApi, $"find_all_videos.asp?type=guid&count=1&query={id}&fields={fields}");
        var data = await ReadSProviderJson(address, token) as Dictionary<string, object>;
        if (data?.TryGetValue("items", out var rows) != true) return default;
        var item = SProviderRows(rows).FirstOrDefault(row => string.Equals(Get(row, "guid"), id, StringComparison.OrdinalIgnoreCase));
        if (item == null || string.IsNullOrWhiteSpace(Get(item, "name"))) return default;
        var selected = item.Select(field => (field.Value, Bitrate: FilePageValue(WsjVideoBitrate, field.Key)))
            .Where(field => field.Value is string && int.TryParse(field.Bitrate, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .OrderByDescending(field => int.Parse(field.Bitrate, CultureInfo.InvariantCulture))
            .Select(field => ReadMediaLink(source, (string)field.Value))
            .FirstOrDefault(value => IsWsjDelivery(value) && FileNames.Extension(value.AbsolutePath).Equals(".mp4", StringComparison.OrdinalIgnoreCase));
        if (selected == null)
        {
            var hls = ReadMediaLink(source, Get(item, "hls"));
            if (IsWsjDelivery(hls) && IsPlaylist(hls)) selected = hls;
        }
        return (selected, FileNames.Safe(System.Net.WebUtility.HtmlDecode(Get(item, "name"))));
    }

    private async Task<Package> DiscoverWsjVideo(Uri source, string destination, CancellationToken token)
    {
        var (address, name) = await ReadWsjVideo(source, token);
        if (address == null) return null;
        if (IsPlaylist(address)) return await DiscoverHlsPackage(source, address, name, destination, token, JPublicAddress(source));
        var package = new Package { Name = name, Source = source, Destination = destination };
        AddEGalleryFile(package, source, name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? name : name + ".mp4");
        return package;
    }

    private async Task<HttpResponseMessage> OpenWsjVideo(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var selected = await ReadWsjVideo(file.Url, token);
        if (!IsWsjDelivery(selected.Address) || IsPlaylist(selected.Address))
            throw new IOException("The publisher did not renew the selected video.");
        return await OpenAdditionalUFile(file, JPublicAddress(file.Url), selected.Address, IsWsjDelivery, range, token);
    }
}
