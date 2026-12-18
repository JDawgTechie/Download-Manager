using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Vedbam = "vedbam.xyz";
    private const string Veeosync = "veeosync.com";
    private const string Veev = "veev.to";
    private const string Vidello = "vidello.net";
    private const string Vidhide = "vidhide.com";
    private const string Vidmoly = "vidmoly.me";
    private const string Vidnest = "vidnest.live";
    private const string Vidoza = "vidoza.net";
    private const string Vidshar = "vidshar.org";
    private const string Vidroba = "vidoba.org";
    private const string VidSpeed = "vidspeed.space";
    private const string Vidzy = "vidzy.org";
    private const string Vinovo = "vinovo.to";
    private const string Vipfile = "vipfile.cc";
    private const string Vipr = "vipr.im";
    private const string Vtube = "vtube.network";
    private const string Vudeo = "vudeo.ws";
    private static readonly Regex VidzySignOut = new("""\bhref\s*=\s*["'][^"']*/auth/logout(?:/)?["']|[?&]op=logout""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VinovoPath = Route(@"/(?:d|e)/[a-zA-Z0-9]{12,}");
    private static readonly Regex ViprImage = Route(@"/(?:th|i)/[0-9]+/[a-zA-Z0-9]{12}");
    private static readonly Regex VeevPath = Route(@"/(?:d|e)/[a-zA-Z0-9]+");
    private static readonly Regex VidhidePath = Route(@"/(?:f|file|v|embed)/[a-zA-Z0-9]{12}(?:/[^/]+)?");
    private static readonly Regex VidmolyPath = Route(@"/(?:(?:d|dl|w|v)/[a-zA-Z0-9]{12}|[a-zA-Z0-9]{12}\.html)");

    private static string VShareCanonical(string host) => host switch
    {
        "vidbam.org" or "vidbm.com" or "vidbom.com" or "vidbem.com" or "vadbam.net" => Vedbam,
        "doods.to" => Veev,
        "vidhidepro.com" or "vidhidehub.com" or "moflix-stream.click" or "javplaya.com" or "filelions.to" or
            "filelions.com" or "filelions.online" or "filelions.site" or "alions.pro" or "azipcdn.com" or
            "vidhidepre.com" or "dlions.pro" or "playrecord.biz" or "mycloudz.cc" or "vidhideplus.com" or
            "nikaplayer.com" or "niikaplayerr.com" or "vidhidefast.com" or "seraphinapl.com" or "taylorplayer.com" or
            "dinisglows.com" or "dingtezuni.com" or "dintezuvio.com" or "dhtpre.com" or "callistanise.com" or
            "mivalyo.com" or "minochinos.com" or "morencius.com" => Vidhide,
        "vidmoly.biz" or "vidmoly.to" or "vidmoly.net" => Vidmoly,
        "vidnest.io" => Vidnest,
        "vidoza.org" or "videzz.net" => Vidoza,
        "vedshare.com" or "vidshar.tv" or "viidshar.com" => Vidshar,
        "vidoba.net" or "vidroba.com" => Vidroba,
        "vidspeed.org" or "vidspeeds.com" or "vidspeed.net" or "vidspeeds.org" => VidSpeed,
        "vinovo.si" => Vinovo,
        "vtube.to" or "vtplayer.net" or "vtbe.to" => Vtube,
        _ => VoeAliases.Contains(host) ? Voe : host
    };

    private static bool IsVShareProvider(string provider) =>
        provider is Vedbam or Veev or Vidello or Vidhide or Vidmoly or Vidnest or Vidoza or Vidshar or Vidzy or Vidroba or VidSpeed or Vinovo or Vipfile or Vipr or Vtube or Vudeo or Voe;

    private static bool UsesPublishedSharePlaylist(string provider) => IsVShareProvider(provider) ||
        provider is Earnvids or Embedrise or Goodstream;

    private async Task<(Uri Page, Uri Playlist, string Title, string Markup)> ReadVSharePlaylist(Uri source, string provider,
        CookieContainer cookies, CancellationToken token)
    {
        using var response = await OpenAnonymousShareResponse(source, provider, cookies, System.Net.Http.HttpMethod.Get, null, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return default;
        var page = response.RequestMessage.RequestUri;
        string html = await ReadText(response.Content, token);
        if (ShareChallenge.IsMatch(html)) return default;
        var playlist = SMediaCandidates(page, html, false, false).Where(item => IsPlaylist(item.Address) &&
                (provider is not (Earnvids or Embedrise or Goodstream) || IsAnonymousDelivery(item.Address, provider)))
            .OrderByDescending(item => item.Height).Select(item => item.Address).FirstOrDefault();
        if (playlist == null && provider == Voe) playlist = await ReadVoePlayerPlaylist(page, html, token);
        return playlist == null ? default : (page, playlist, EGalleryTitle(page, html), html);
    }

    private static bool IsVShareVariant(string provider, Uri source) => provider switch
    {
        Veev => VeevPath.IsMatch(source.AbsolutePath),
        Vidhide => VidhidePath.IsMatch(source.AbsolutePath),
        Vidmoly => VidmolyPath.IsMatch(source.AbsolutePath),
        Vidroba => VeevPath.IsMatch(source.AbsolutePath),
        Vinovo => VinovoPath.IsMatch(source.AbsolutePath),
        Voe => VoeEmbedPath.IsMatch(source.AbsolutePath),
        Vipr => ViprImage.IsMatch(source.AbsolutePath),
        _ => false
    };
}
