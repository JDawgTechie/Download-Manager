using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Uflash = "uflash.tv";
    private static readonly Regex UflashVideoPath = Route(@"/video/(?<value>[0-9]{1,20})");
    private static readonly Regex UflashPrivate = new(@"\bThis is a private video\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UflashPlayerValue = new("""
        \b(?:var|let|const)\s+[a-z0-9_]+\s*=\s*["'](?<value>aHR0c[A-Za-z0-9+/=_-]{5,4096})["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UiiApiKey = new(@"\A[a-f0-9]{1,128}\z", RegexOptions.IgnoreCase);

    private static bool IsUflashVideo(Uri source) =>
        IsPostVideoAddress(source, Uflash) && UflashVideoPath.IsMatch(source.AbsolutePath);

    private static Uri ReadUiiEncodedDestination(Uri source)
    {
        if (!(IsPostVideoAddress(source, "uii.io") || IsPostVideoAddress(source, "szs.pw") || IsPostVideoAddress(source, "passgen.icu") ||
            IsPostVideoAddress(source, "wordcounter.icu") || IsPostVideoAddress(source, "wordcount.im") ||
            IsPostVideoAddress(source, "pwrpa.cc")) || source.AbsolutePath.TrimEnd('/') != "/full") return null;
        var query = HttpUtility.ParseQueryString(source.Query);
        if (query["type"] != "1" || !UiiApiKey.IsMatch(query["api"] ?? "")) return null;
        string encoded = query["url"];
        if (string.IsNullOrWhiteSpace(encoded) || encoded.Length > 16384) return null;
        var decoded = ReadEncodedLinks(encoded.Replace(' ', '+'));
        return decoded.Count == 1 && IsDebridPublicLink(decoded[0]) ? decoded[0] : null;
    }

    private async Task<(Uri Page, Uri Media, string Name)> ReadUflashVideo(Uri source, CancellationToken token)
    {
        var address = JPublicAddress(source);
        var (page, html) = await ReadPublicVideoPost(address, Uflash, token);
        if (html == null || !IsUflashVideo(page) || UflashPrivate.IsMatch(html) || ShareChallenge.IsMatch(html)) return default;
        string id = FilePageValue(UflashVideoPath, page.AbsolutePath);
        var asset = SMediaCandidates(page, html, false, false).OrderByDescending(item => item.Height)
            .Select(item => item.Address).FirstOrDefault(item => IsPublishedFileDelivery(item) && !IsPlaylist(item));
        if (asset == null)
        {
            foreach (Match item in UflashPlayerValue.Matches(html))
            {
                var candidate = ReadEncodedLinks(item.Groups["value"].Value).FirstOrDefault(url => IsPublishedFileDelivery(url) &&
                    url.AbsolutePath.IndexOf(id, StringComparison.Ordinal) >= 0 && !IsPlaylist(url));
                if (candidate == null) continue;
                asset = candidate;
                break;
            }
        }
        if (asset == null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(page, "/ajax/getvideo"))
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["vid"] = id })
            };
            request.Headers.Referrer = page;
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return default;
            var data = ReadProviderJsonObject(await ReadText(response.Content, token));
            if (string.Equals(Get(data, "private"), "true", StringComparison.OrdinalIgnoreCase)) return default;
            asset = ReadMediaLink(page, Get(data, "video_src"));
        }
        if (!IsPublishedFileDelivery(asset) || IsPlaylist(asset)) return default;
        string title = EGalleryTitle(page, html);
        var display = Regex.Match(title, @"\AVIDEO\s*\|\s*(?<value>.+?)\s*\|\s*UFLASH\.TV\z", RegexOptions.IgnoreCase);
        string name = (display.Success ? display.Groups["value"].Value.Trim() : title) + ".mp4";
        return (page, asset, name);
    }

    private async Task<Package> DiscoverUflash(Uri source, string destination, CancellationToken token)
    {
        if (!IsUflashVideo(source)) return null;
        var (page, media, name) = await ReadUflashVideo(source, token);
        if (media == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        AddEGalleryFile(package, page, name);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 1, MaximumChunks: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenUflash(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _) = await ReadUflashVideo(file.Url, token);
        if (media == null) throw new IOException("Uflash did not renew this video.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
