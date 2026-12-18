using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Zapupload = "zapupload.top";
    private const string Zaycev = "zaycev.net";
    private static readonly Regex ZapuploadPage = Route(@"/(?:[a-z]{2}/)?(?<value>[a-z0-9]+)/file");
    private static readonly Regex ZapName = new("""<[^>]+\bclass=["'][^"']*\btext-break\b[^"']*["'][^>]*>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ZapCsrf = new("""<meta\b(?<attrs>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ZaycevTrack = Route(@"/pages/[0-9]+/(?<value>[0-9]+)\.shtml");
    private static readonly Regex ZaycevArtist = Route(@"/artist/(?<value>[0-9]+)");

    private static bool IsZapupload(Uri address) => IsPostVideoAddress(address, Zapupload) && ZapuploadPage.IsMatch(address.AbsolutePath);
    private static bool IsZaycevTrack(Uri address) => IsPostVideoAddress(address, Zaycev) && ZaycevTrack.IsMatch(address.AbsolutePath);

    private async Task<Package> DiscoverZapupload(Uri source, string destination, CancellationToken token)
    {
        if (!IsZapupload(source)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Zapupload, token);
        if (html == null || !IsZapupload(page)) return null;
        string name = FilePageValue(ZapName, html);
        if (name.Length == 0) return null;
        var package = new Package { Source = source, Name = FileNames.Safe(name), Destination = destination };
        AddEGalleryFile(package, page, name);
        return package;
    }

    private async Task<HttpResponseMessage> OpenZapupload(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowBrowser = true)
    {
        var origin = new Uri(file.Url.GetLeftPart(UriPartial.Authority));
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, file.Url, jar, token, siteName: Zapupload);
        if (FileNames.Safe(FilePageValue(ZapName, html)) != file.Name) throw new IOException("Zapupload did not return the selected file.");
        string id = FilePageValue(ZapuploadPage, file.Url.AbsolutePath);
        for (int stage = 0; stage < 2; stage++)
        {
            if (ShareChallenge.IsMatch(html)) break;
            var (action, fields) = ReadRegionalForm(origin, page, html, (_, form) =>
                HasPublishedFormField(form, "method") || HasPublishedFormField(form, "csrf_token"));
            if (action == null) break;
            var referrer = page;
            (page, html) = await ReadScopedMemberPage(origin, action, jar, token, fields, Zapupload,
                request => request.Headers.Referrer = referrer);
        }
        bool verification = ShareChallenge.IsMatch(html) ||
            Regex.IsMatch(html, """["']?captcha["']?\s*:\s*(?:1|true)\b""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        Uri asset = null;
        if (!verification)
        {
            string csrf = ZapCsrf.Matches(html).Cast<Match>().Select(match => match.Groups["attrs"].Value)
                .Where(attrs => ReadHtmlAttribute(attrs, "name") == "csrf-token")
                .Select(attrs => ReadHtmlAttribute(attrs, "content")).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(csrf))
            {
                var (_, json) = await ReadScopedMemberPage(origin, new Uri(origin, "/" + id + "/file/generate"), jar, token,
                    new Dictionary<string, string>(), Zapupload, request =>
                    {
                        request.Headers.Referrer = page;
                        request.Headers.Accept.ParseAdd("application/json");
                        request.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
                        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                    });
                asset = ReadMediaLink(page, Get(ReadProviderJsonObject(json), "download_link"));
            }
        }
        if (asset == null && allowBrowser && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(file.Url, token);
            if (IsPublishedFileDelivery(selected) && !IsZapupload(selected)) asset = selected;
        }
        if (asset == null || asset.Scheme != "https") throw new IOException("Complete the download steps on Zapupload.");
        return await OpenKFileDelivery(file, asset, range, token, page);
    }

    private async Task<(Uri Page, Uri Track, string Title)> ReadZaycevTrack(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Zaycev, token);
        if (html == null || !IsZaycevTrack(page) ||
            FilePageValue(ZaycevTrack, page.AbsolutePath) != FilePageValue(ZaycevTrack, source.AbsolutePath)) return default;
        var asset = SMediaCandidates(page, html, false, true).Select(item => item.Address)
            .Concat(SPageLinks(page, html))
            .FirstOrDefault(link => IsPublishedFileDelivery(link) && link.Scheme == "https" &&
                FileNames.Extension(link.AbsolutePath).ToLowerInvariant() is ".mp3" or ".m4a" or ".aac");
        return asset == null ? default : (page, asset, EGalleryTitle(page, html));
    }

    private async Task<Package> DiscoverZaycevTrack(Uri source, string destination, CancellationToken token)
    {
        if (!IsZaycevTrack(source)) return null;
        var (page, media, title) = await ReadZaycevTrack(source, token);
        if (media == null) return null;
        var package = new Package { Source = source, Name = title, Destination = destination };
        AddEGalleryFile(package, page, title + FileNames.Extension(media.AbsolutePath));
        return package;
    }

    private async Task<IReadOnlyList<Package>> DiscoverZaycevArtist(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Zaycev) || !ZaycevArtist.IsMatch(source.AbsolutePath)) return null;
        string id = FilePageValue(ZaycevArtist, source.AbsolutePath);
        var listing = JPublicAddress(source);
        var visited = new HashSet<Uri>();
        var tracks = new Dictionary<string, Uri>(StringComparer.Ordinal);
        while (listing != null && visited.Count < 30 && tracks.Count < 500 && visited.Add(listing))
        {
            var (page, html) = await ReadPublicVideoPost(listing, Zaycev, token);
            if (html == null) break;
            var links = SPageLinks(page, html).ToArray();
            foreach (var track in links.Where(IsZaycevTrack).Take(500 - tracks.Count))
                tracks[FilePageValue(ZaycevTrack, track.AbsolutePath)] = track;
            int.TryParse(HttpUtility.ParseQueryString(page.Query)["page"], out int current);
            listing = links.FirstOrDefault(link => IsPostVideoAddress(link, Zaycev) &&
                FilePageValue(ZaycevArtist, link.AbsolutePath) == id &&
                int.TryParse(HttpUtility.ParseQueryString(link.Query)["page"], out int next) && next == Math.Max(current, 1) + 1);
            if (listing != null) listing = JPublicAddress(listing);
        }
        return tracks.Count == 0 ? null : await DiscoverBundleTargets(tracks.Values, destination, token);
    }

    private async Task<HttpResponseMessage> OpenZaycevTrack(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, asset, _) = await ReadZaycevTrack(file.Url, token);
        if (asset == null || !FileNames.Extension(asset.AbsolutePath).Equals(FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Zaycev did not renew the selected audio file.");
        return RequireSavedDeliverySize(await OpenKFileDelivery(file, asset, range, token, page), file, "Zaycev");
    }
}
