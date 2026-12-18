using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string GameMaps = "gamemaps.com";
    private static readonly Uri GameMapsOrigin = new("https://www.gamemaps.com/");
    private static readonly Regex GameMapsPage = new(@"\A/(?:details/|mirrors/|mirrors/mirror/(?:[0-9]+/)?)(?<value>[0-9]{1,18})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GameMapsFilename = new("""<p\b[^>]*\btitle\s*=\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GameMapsFileSize = new(@"\b[0-9]{4}\s*</time>\s*\((?<value>[^)]+)\)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<Package> DiscoverGameMaps(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, GameMaps) || !GameMapsPage.IsMatch(source.AbsolutePath)) return null;
        var start = new Uri(GameMapsOrigin, source.PathAndQuery);
        var (_, html) = await ReadScopedMemberPage(GameMapsOrigin, start, new CookieContainer(), token, siteName: "GameMaps");
        string name = FilePageValue(GameMapsFilename, html);
        if (name.Length == 0) name = FilePageValue(GameMapsPage, source.AbsolutePath);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        string sizeLabel = FilePageValue(GameMapsFileSize, html);
        AddEGalleryFile(package, start, name, ParseDataHuSize(sizeLabel));
        var file = package.Files[0];
        file.HasEstimatedSize = file.Size.HasValue && IsFFileSizeEstimate(sizeLabel);
        file.FFilePage = new PublishedFilePage(GameMaps, start, null, null);
        file.HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: 1);
        return package;
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveGameMaps(PublishedFilePage saved, CancellationToken token)
    {
        if (!IsTakefileOrigin(GameMapsOrigin, saved.Page) || !GameMapsPage.IsMatch(saved.Page.AbsolutePath)) return default;
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(GameMapsOrigin, saved.Page, jar, token, siteName: "GameMaps");
        var (action, fields) = ReadRegionalForm(GameMapsOrigin, page, html, (address, _) =>
            address.AbsolutePath.StartsWith("/downloads/download", StringComparison.OrdinalIgnoreCase));
        if (action == null) return (null, jar);
        using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Referrer = page;
        string cookie = jar.GetCookieHeader(action);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await SendForHeaders(request, token);
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
            foreach (string entry in cookies)
                try { jar.SetCookies(action, entry); }
                catch (CookieException) { }
        if ((int)response.StatusCode is not (301 or 302 or 303) || response.Headers.Location is not { } target)
            return (null, jar);
        var delivery = new Uri(action, target);
        return (IsPublishedFileDelivery(delivery) ? delivery : null, jar);
    }
}
