using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri PbsPlayer = new("https://player.pbs.org/");
    private static readonly Regex PbsPath = new(@"\A/(?:video|viralplayer|widget/partnerplayer|partnerplayer)/(?<value>[0-9]{1,18})/?\z",
        RegexOptions.IgnoreCase);
    private static readonly Regex PbsPageIds = new(
        """(?:data-mediaid\s*=\s*["']|mediaid\s*:\s*["']|startVideo\(\s*["']|wnetvid_videoid["'][^>]*>|video-|viralplayer/)(?<value>[0-9]{1,18})\b""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PbsPlayerState = new(@"(?:window\.)?videoBridge\s*=\s*(?<value>\{.*?\})\s*;",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex PbsPublishedUrls = new("""https://[^<>"'\s]+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Uri PdfDriveOrigin = new("https://www.pdfdrive.com/");
    private static readonly Regex PdfDriveBook = new(@"\A/(?<slug>[a-z0-9-]+)-[ed](?<id>[0-9]{1,18})\.html\z", RegexOptions.IgnoreCase);

    private static string PbsVideoId(Uri source) =>
        IsPostVideoAddress(source, "pbs.org") ? FilePageValue(PbsPath, source.AbsolutePath) : "";

    private static bool IsPbsPlayerItem(Uri source) => source?.Host == PbsPlayer.Host && PbsVideoId(source).Length > 0;

    private async Task<(Uri Page, string Title, Uri Media)> ReadPbsPlayer(Uri address, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(address, "pbs.org", token);
        if (html == null) return default;
        var data = ReadProviderJsonObject(PbsPlayerState.Match(html).Groups["value"].Value);
        string availability = Get(data, "availability");
        if (!string.IsNullOrWhiteSpace(availability) && !availability.Equals("available", StringComparison.OrdinalIgnoreCase))
            return default;
        string title = Get(data, "title") ?? "PBS - " + PbsVideoId(address);
        html = WebUtility.HtmlDecode(html.Replace(@"\/", "/").Replace(@"\u0026", "&"));
        var urls = PbsPublishedUrls.Matches(html).Cast<Match>().Select(match => ReadMediaLink(page, match.Value))
            .Where(IsPublishedFileDelivery).Distinct().Take(80).ToList();
        var media = urls.Where(PbsMediaLink).ToList();
        foreach (var link in urls.Where(link => link.Host == "urs.pbs.org" && link.AbsolutePath.StartsWith("/redirect/", StringComparison.Ordinal)).Take(12))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, link);
            request.Headers.Referrer = page;
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                var target = new Uri(link, location);
                if (PbsMediaLink(target)) media.Add(target);
            }
        }
        var best = media.FirstOrDefault(link => FileNames.Extension(link.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase)) ??
            media.FirstOrDefault();
        return (page, FileNames.Safe(WebUtility.HtmlDecode(title)), best);
    }

    private static bool PbsMediaLink(Uri address) => IsPublishedFileDelivery(address) &&
        FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp4" or ".m3u8";

    private async Task<DownloadFile> ResolveQueuedPbsOrPdf(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        if (saved.EngineHost == "pdfdrivecom")
        {
            bool IsBook(Uri url) => PdfDriveSelection(url)?.Success == true;
            var book = IsBook(saved.Url) ? saved.Url : IsBook(source) ? source : null;
            if (book == null) return null;
            var package = await DiscoverPdfDrive(book, destination, token);
            return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), OpenPdfDrive, token,
                !IsBook(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
        }

        var page = IsPbsPlayerItem(saved.Url) || PbsVideoId(saved.Url).Length > 0 ? saved.Url :
            IsPostVideoAddress(source, "pbs.org") ? source : null;
        if (page == null) return null;
        var packages = await DiscoverPbsMedia(page, destination, token);
        if (packages == null) return null;
        if (saved.Hls != null || saved.Size == null || saved.HasEstimatedSize)
        {
            var matches = packages.Select(package => MatchQueuedHlsVariant(saved, package)).Where(file => file != null).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }
        var candidates = packages.SelectMany(package => package.Files).Where(file => file.Hls == null &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (candidates.Length != 1 || saved.Dash != null) return null;
        return await ProbeQueuedFile(saved, candidates[0], OpenPbsMedia, token,
            !IsPostVideoAddress(saved.Url, "pbs.org") && PbsMediaLink(saved.Url) ? saved.Url : null);
    }

    private async Task<IReadOnlyList<Package>> DiscoverPbsMedia(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "pbs.org") || source.AbsolutePath == "/") return null;
        var ids = new HashSet<string>();
        if (PbsVideoId(source) is { Length: > 0 } id) ids.Add(id);
        else
        {
            var (_, html) = await ReadPublicVideoPost(JPublicAddress(source), "pbs.org", token);
            if (html == null) return null;
            foreach (Match item in PbsPageIds.Matches(html)) ids.Add(item.Groups["value"].Value);
        }
        var packages = new List<Package>();
        foreach (string video in ids.Take(30))
        {
            var player = new Uri(PbsPlayer, "viralplayer/" + video);
            var (page, title, media) = await ReadPbsPlayer(player, token);
            if (media == null) continue;
            if (FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var stream = await DiscoverHlsPackage(player, media, title, destination, token, page);
                if (stream != null) packages.Add(stream);
            }
            else
            {
                var package = new Package { Source = source, Name = title, Destination = destination };
                AddEGalleryFile(package, player, title + ".mp4", null);
                packages.Add(package);
            }
        }
        return packages.Count > 0 ? packages : null;
    }

    private async Task<HttpResponseMessage> OpenPbsMedia(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, _, media) = await ReadPbsPlayer(file.Url, token);
        if (media == null || !FileNames.Extension(media.AbsolutePath).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            throw new IOException("PBS no longer publishes a progressive download for this video.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private static Match PdfDriveSelection(Uri address) =>
        IsPostVideoAddress(address, "pdfdrive.com") ? PdfDriveBook.Match(address.AbsolutePath) : null;

    private static IEnumerable<(Uri Link, string Text)> PdfDriveLinks(Uri page, string html) =>
        Regex.Matches(html, """<a\b(?<attrs>[^>]*)>(?<text>.*?)</a>""", RegexOptions.IgnoreCase | RegexOptions.Singleline,
            TimeSpan.FromSeconds(1)).Cast<Match>()
            .Select(anchor => (ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attrs"].Value, "href")),
                WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["text"].Value, "")).Trim()))
            .Where(item => IsPublishedFileDelivery(item.Item1));

    private async Task<Package> DiscoverPdfDrive(Uri source, string destination, CancellationToken token)
    {
        var selection = PdfDriveSelection(source);
        if (selection?.Success != true) return null;
        var address = new Uri(PdfDriveOrigin, source.PathAndQuery);
        var (page, html) = await ReadScopedMemberPage(PdfDriveOrigin, address, new CookieContainer(), token, siteName: "PDF Drive");
        if (string.Equals(html.Trim(), "no file.", StringComparison.OrdinalIgnoreCase)) throw new FileNotFoundException("PDF Drive no longer has this book.");
        string title = FilePageValue(PasteTitle, html);
        if (title.Length == 0) title = selection.Groups["slug"].Value.Replace('-', ' ');
        var package = new Package { Source = page, Name = FileNames.Safe(title), Destination = destination };
        AddEGalleryFile(package, address, package.Name + ".pdf", null);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenPdfDrive(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string id = PdfDriveSelection(file.Url).Groups["id"].Value;
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(PdfDriveOrigin, new Uri(PdfDriveOrigin, file.Url.PathAndQuery),
            jar, token, siteName: "PDF Drive");
        var visited = new HashSet<Uri> { page };
        for (int step = 0; step < 4; step++)
        {
            var links = PdfDriveLinks(page, html).ToArray();
            var delivery = links.FirstOrDefault(item =>
                IsTakefileOrigin(PdfDriveOrigin, item.Link) && item.Link.AbsolutePath == "/download.pdf" ||
                item.Text.Equals("Go to PDF", StringComparison.OrdinalIgnoreCase) &&
                FileNames.Extension(item.Link.AbsolutePath).Equals(".pdf", StringComparison.OrdinalIgnoreCase)).Link;
            if (delivery != null)
            {
                var response = await GetFollowing(delivery, token, (request, address) =>
                {
                    if (!IsPublishedFileDelivery(address)) throw new IOException("PDF Drive redirected to an unsupported file address.");
                    if (IsTakefileOrigin(PdfDriveOrigin, address))
                    {
                        string cookies = jar.GetCookieHeader(address);
                        if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
                        request.Headers.Referrer = page;
                    }
                    range(request, address);
                });
                if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
                {
                    using (response) throw new IOException("PDF Drive returned a page instead of the selected PDF.");
                }
                return response;
            }
            var next = links.Select(item => item.Link).FirstOrDefault(link => IsTakefileOrigin(PdfDriveOrigin, link) &&
                link.AbsolutePath.StartsWith("/ebook/", StringComparison.Ordinal) &&
                HttpUtility.ParseQueryString(link.Query)["id"] == id && visited.Add(link));
            if (next == null) break;
            (page, html) = await ReadScopedMemberPage(PdfDriveOrigin, next, jar, token, siteName: "PDF Drive");
        }
        throw new IOException("PDF Drive did not offer a download link for this book.");
    }
}
