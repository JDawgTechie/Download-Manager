using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Vixeo = "vixeo.io";
    private const string Vizey = "vizey.co";
    private const string Vjav = "vjav.com";
    private const string Vocaroo = "vocaroo.com";
    private const string VPorno = "vporno.tv";
    private const string Vxxx = "vxxx.com";
    private static readonly Regex VixeoPath = Route(@"/(?:e|v)/(?<value>[a-zA-Z0-9]{12})");
    private static readonly Regex VizeyPath = Route(@"/e/(?<value>[a-zA-Z0-9]{10,})");
    private static readonly Regex VjavPath = Route(@"/(?:embed/[0-9]+|videos?/(?:[0-9]+/)?[a-zA-Z0-9-]+)");
    private static readonly Regex VocarooPath = Route(@"/(?<value>[a-zA-Z0-9]{5,64})");
    private static readonly Regex VPornoPath = Route(@"/(?<value>[0-9]+)/[a-zA-Z0-9]");
    private static readonly Regex VxxxPath = Route(@"/(?:video|embed)-[0-9]+");
    private static readonly Regex VixeoConfig = new("""<[^>]*\bid=["']streamsonic-player-root["'][^>]*\bdata-config=["'](?<value>[a-zA-Z0-9+/=]+)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VPornoTitle = new(@"<title>\s*(?<value>[^<]+)</title>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VPornoVideo = new(@"<mp4>\s*(?<value>[^<]+)</mp4>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string VExtraMediaProvider(Uri source)
    {
        if (source is not { IsAbsoluteUri: true }) return null;
        if (IsPostVideoAddress(source, Vixeo) && VixeoPath.IsMatch(source.AbsolutePath)) return Vixeo;
        if (IsPostVideoAddress(source, Vizey) && VizeyPath.IsMatch(source.AbsolutePath)) return Vizey;
        if (IsPostVideoAddress(source, Vjav) && VjavPath.IsMatch(source.AbsolutePath)) return Vjav;
        if ((IsPostVideoAddress(source, Vocaroo) || IsPostVideoAddress(source, "voca.ro")) &&
            VocarooPath.IsMatch(source.AbsolutePath) && source.AbsolutePath.Trim('/').ToLowerInvariant() is not
                ("about" or "schools" or "history" or "record" or "upload" or "privacy" or "login" or "recordings"))
            return Vocaroo;
        if (IsPostVideoAddress(source, VPorno) && VPornoPath.IsMatch(source.AbsolutePath)) return VPorno;
        if (IsPostVideoAddress(source, Vxxx) && VxxxPath.IsMatch(source.AbsolutePath)) return Vxxx;
        return null;
    }

    private static bool IsVocarooAudio(Uri address) => IsPublishedFileDelivery(address) && IsHost(address, Vocaroo) &&
        address.AbsolutePath.StartsWith("/mp3/", StringComparison.Ordinal);

    private static string DecodeVixeoSource(string value)
    {
        string hex = value?.Replace("|", "") ?? "";
        if (hex.Length == 0 || hex.Length > 16384 || hex.Length % 2 != 0 || !hex.All(Uri.IsHexDigit)) return null;
        var bytes = new byte[hex.Length / 2];
        for (int index = 0; index < bytes.Length; index++)
            bytes[bytes.Length - index - 1] = byte.Parse(hex.Substring(index * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    private async Task<(Uri Page, Uri Asset, string Name, long? Size, string Checksum)> ReadVExtraMedia(Uri source, string provider,
        CancellationToken token)
    {
        if (provider == Vocaroo)
        {
            string id = FilePageValue(VocarooPath, source.AbsolutePath);
            var page = new Uri("https://vocaroo.com/" + id);
            var asset = new Uri("https://media1.vocaroo.com/mp3/" + id);
            using var response = await GetFollowing(asset, token, (request, target) =>
            {
                if (!IsVocarooAudio(target)) throw new InvalidDataException("The audio redirected outside Vocaroo.");
                request.Headers.Referrer = page;
            }, HttpMethod.Head);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true)
                return default;
            string checksum = response.Headers.TryGetValues("x-bz-content-sha1", out var values) ? values.FirstOrDefault() : null;
            if (checksum?.Length != 40 || !checksum.All(Uri.IsHexDigit)) checksum = null;
            return (page, asset, id + ".mp3", response.Content.Headers.ContentLength, checksum);
        }
        if (provider == Vizey)
        {
            string id = FilePageValue(VizeyPath, source.AbsolutePath);
            var info = await ReadSProviderJson(new Uri("https://vizey.co/api/videos/public?id=" + id + "&noCount=true"), token)
                as Dictionary<string, object>;
            if (!ArdFlag(info, "success")) return default;
            var video = Map(info, "video");
            var asset = ReadMediaLink(source, Get(video, "url"));
            return (JPublicAddress(source), asset, FileNames.Safe(Get(video, "filename") ?? id + ".mp4"), Number(video, "size"), null);
        }
        Uri canonical = provider == Vixeo ? new Uri("https://vixeo.io/e/" + FilePageValue(VixeoPath, source.AbsolutePath)) :
            JPublicAddress(source);
        var (publication, html) = await ReadPublicVideoPost(canonical, provider, token);
        if (html == null || ShareChallenge.IsMatch(html)) return default;
        string title = EGalleryTitle(publication, html);
        Uri delivery = SMediaCandidates(publication, html, false, false).OrderByDescending(item => item.Height)
            .Select(item => item.Address).FirstOrDefault();
        long? size = null;
        if (provider == Vixeo && delivery == null)
        {
            string encoded = FilePageValue(VixeoConfig, html);
            if (encoded.Length == 0 || encoded.Length > 65536) return default;
            string configJson;
            try { configJson = Encoding.UTF8.GetString(Convert.FromBase64String(encoded)); }
            catch (FormatException) { return default; }
            var config = ReadProviderJsonObject(configJson);
            if (ArdFlag(config, "requiresAuth") || ArdFlag(config, "private")) return default;
            delivery = ReadMediaLink(publication, DecodeVixeoSource(Get(config, "source")));
            title = FileNames.Safe(Get(config, "title") ?? title);
            if (ArdFlag(config, "isMp4")) size = Number(config, "size");
        }
        else if (provider == VPorno && delivery == null)
        {
            string id = FilePageValue(VPornoPath, publication.AbsolutePath);
            if (id.Length == 0) return default;
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.vporno.tv/playerConfig/?id=" + id);
            request.Headers.Referrer = publication;
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) return default;
            string markup = await ReadText(response.Content, token);
            delivery = ReadMediaLink(publication, FilePageValue(VPornoVideo, markup));
            string preferred = FilePageValue(VPornoTitle, markup);
            if (preferred.Length > 0) title = preferred;
        }
        return (publication, delivery, title, size, null);
    }
}
