using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string BildFilm = "bild.de";
    private const string Filmpalast = "filmpalast.to";
    private const string Firestream = "firestream.to";
    private const string FiveSing = "5sing.kugou.com";
    private const string Fkbae = "fkbae.to";
    private static readonly Regex BildFilmPage = new(@"\A/video/.+[0-9]{5,8}[^/]*\.bild\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex FilmpalastPage = new(@"\A/stream/[a-z0-9-]{1,220}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FirestreamPage = new(@"\A/e/(?<id>[a-z0-9]{1,200})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FiveSingPage = new(@"\A/(?:yc|fc|bz)/[0-9]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex FiveSingTicket = new("""["']ticket["']\s*:\s*["'](?<data>[a-z0-9+/=_-]{1,8192})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FkbaePost = new(@"\A/[0-9]{1,20}/\z");
    private static readonly Regex FkbaeEmbed = new(@"\A/(?:snstr|snstrhls)\.php\?fileid=[a-z0-9]{1,200}\z", RegexOptions.IgnoreCase);
    private static readonly Regex FkbaePublished = new("""(?<url>/(?:snstr|snstrhls)\.php\?fileid=[a-z0-9]{1,200})""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FPublishedTags = new(@"<(?:a|button|div|iframe|script|source|video)\b(?<attrs>[^>]+)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilmMediaReference = new("""(?:["']?(?:src|file)["']?\s*:\s*["'])(?<url>https?:[^'"<>\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilmTitle = new("""["']title["']\s*:\s*["'](?<value>[^"'<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilmHeadline = new("""["']headline["']\s*:\s*["'](?<value>[^"'<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PalastTitle = new(@"<title>\s*(?:Serie|Film)\s+(?<value>[^<]+?)\s+kostenlos online", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FirestreamScripts = new(@"<script\b(?<attrs>[^>]*)>(?<body>[^<]*)</script>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<DownloadFile> ResolveQueuedFPublicMedia(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        string site = saved.EngineHost is FiveSing or "fivesingcom" ? FiveSing : BildFilm;
        bool IsMediaPage(Uri address) => IsPostVideoAddress(address, site) &&
            (site == FiveSing ? FiveSingPage : BildFilmPage).IsMatch(address.AbsolutePath);
        var page = IsMediaPage(saved.Url) ? saved.Url : IsMediaPage(source) ? source : null;
        if (page == null || saved.RequiresAccount) return null;
        var package = (await DiscoverFVideoLinks(page, destination, false, token, allowBrowser: false))?.SingleOrDefault();
        if (package == null) return null;
        if (IsPublishedFileDelivery(saved.Url) && !IsMediaPage(saved.Url))
            package.Files.RemoveAll(file => file.Url.AbsolutePath != saved.Url.AbsolutePath);
        return await MatchQueuedPublishedMedia(saved, package, IsPublishedFileDelivery, token, requireName: true);
    }

    private async Task<IReadOnlyList<Package>> DiscoverFVideoLinks(Uri source, string destination, bool expand, CancellationToken token,
        bool allowBrowser = true)
    {
        string site = IsPostVideoAddress(source, BildFilm) && BildFilmPage.IsMatch(source.AbsolutePath) ? BildFilm :
            expand && IsPostVideoAddress(source, Filmpalast) && FilmpalastPage.IsMatch(source.AbsolutePath) ? Filmpalast :
            IsFirestream(source) && FirestreamPage.IsMatch(source.AbsolutePath) ? Firestream :
            IsPostVideoAddress(source, FiveSing) && FiveSingPage.IsMatch(source.AbsolutePath) ? FiveSing :
            expand && IsPostVideoAddress(source, Fkbae) && (FkbaePost.IsMatch(source.AbsolutePath) || FkbaeEmbed.IsMatch(source.PathAndQuery)) ? Fkbae : null;
        if (site == null) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, site == Firestream ? start.Host : site, token);
        if (html == null) return null;
        string name = EGalleryTitle(page, html);
        if (site == Filmpalast)
        {
            var links = new HashSet<Uri>();
            foreach (Match tag in FPublishedTags.Matches(html))
            {
                string attrs = tag.Groups["attrs"].Value;
                string address = ReadHtmlAttribute(attrs, "data-player-url");
                if (address.Length == 0 && ReadHtmlAttribute(attrs, "class").IndexOf("iconPlay", StringComparison.OrdinalIgnoreCase) >= 0)
                    address = ReadHtmlAttribute(attrs, "href");
                if (Uri.TryCreate(page, WebUtility.HtmlDecode(address), out var link) && IsDebridPublicLink(link) &&
                    !IsHost(link, Filmpalast)) links.Add(link);
            }
            if (links.Count == 0) return null;
            string title = FilePageValue(PalastTitle, html);
            var bundles = await DiscoverBundleTargets(links.Take(60), destination, token);
            if (title.Length > 0)
                foreach (var bundle in bundles) bundle.Name = FileNames.Safe(title);
            return bundles;
        }

        if (site == Firestream)
        {
            var metadata = ParseFirestreamData(html);
            if (!string.Equals(Get(metadata, "encodingStatus"), "completed", StringComparison.OrdinalIgnoreCase)) return null;
            string title = Get(metadata, "originalName") ?? Get(metadata, "title") ?? name;
            string videoName = Path.GetFileNameWithoutExtension(title) + ".mp4";
            var video = new Package { Source = source, Destination = destination, Name = FileNames.Safe(videoName) };
            AddEGalleryFile(video, page, videoName, Number(metadata, "size"));
            video.Files[0].FFilePage = new PublishedFilePage(Firestream, page, null, null);
            video.Files[0].HttpPolicy = new SavedHttpPolicy(true, true, 0);
            return new[] { video };
        }

        if (site == Fkbae && !FkbaeEmbed.IsMatch(page.PathAndQuery))
        {
            string endpoint = FkbaePublished.Match(html).Groups["url"].Value;
            if (endpoint.Length == 0) return null;
            (page, html) = await ReadPublicVideoPost(new Uri(page, endpoint), Fkbae, token);
            if (html == null) return null;
        }

        var candidates = new HashSet<Uri>();
        if (site == FiveSing && FiveSingTicket.Match(html) is { Success: true } ticket)
        {
            try
            {
                var decoded = Parse(Encoding.UTF8.GetString(DecodeBundleBase64(ticket.Groups["data"].Value)));
                if (Uri.TryCreate(Get(decoded, "file"), UriKind.Absolute, out var audio) && IsPublishedFileDelivery(audio)) candidates.Add(audio);
            }
            catch (Exception error) when (error is FormatException or ArgumentException) { }
        }
        if (site == BildFilm)
        {
            string title = FilePageValue(FilmTitle, html);
            string headline = FilePageValue(FilmHeadline, html);
            if (title.Length > 0) name = headline.Length == 0 ? title : title + " - " + headline;
        }
        foreach (Match item in FilmMediaReference.Matches(html.Replace(@"\/", "/")))
            if (Uri.TryCreate(WebUtility.HtmlDecode(item.Groups["url"].Value), UriKind.Absolute, out var media) &&
                IsPublishedFileDelivery(media)) candidates.Add(media);
        foreach (Match tag in FPublishedTags.Matches(html))
        {
            string attrs = tag.Groups["attrs"].Value;
            if (Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "src")), out var media) &&
                IsPublishedFileDelivery(media)) candidates.Add(media);
        }
        foreach (Uri candidate in candidates.OrderByDescending(EMediaQuality))
        {
            string extension = FileNames.Extension(candidate.AbsolutePath).ToLowerInvariant();
            if (extension == ".m3u8")
            {
                var stream = await DiscoverHlsPackage(page, candidate, name, destination, token);
                if (stream != null) return new[] { stream };
            }
            if (site == FiveSing ? extension is not (".mp3" or ".m4a" or ".wav" or ".flac") : extension is not (".mp4" or ".webm"))
                continue;
            var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
            AddEGalleryFile(package, candidate, name + extension);
            var file = package.Files[0];
            file.ProtectedHttpHeaders = ProtectSavedHttpRequest(candidate, new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, null);
            return new[] { package };
        }
        if (!allowBrowser || RequestBrowserLink == null || site == BildFilm) return null;
        var (chosen, _) = await RequestBrowserLink(start, token);
        if (!IsPublishedFileDelivery(chosen) || chosen == start) return null;
        if (FileNames.Extension(chosen.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var stream = await DiscoverHlsPackage(page, chosen, name, destination, token);
            return stream == null ? null : new[] { stream };
        }
        var selected = await DiscoverHttpAttachment(page, chosen, destination, token, IsPublishedFileDelivery, getOnUnsupportedHead: true, allowInline: true);
        return selected == null ? null : new[] { selected };
    }

    private static bool IsFirestream(Uri address) => IsPostVideoAddress(address, Firestream) || IsPostVideoAddress(address, "frstream.life");

    private static Dictionary<string, object> ParseFirestreamData(string html)
    {
        string json = ReadFirestreamScript(html, "video-data");
        return json.StartsWith("{", StringComparison.Ordinal) ? Map(Parse(json), "video") : null;
    }

    private static string ReadFirestreamScript(string html, string key) => FirestreamScripts.Matches(html).Cast<Match>()
        .Where(item => ReadHtmlAttribute(item.Groups["attrs"].Value, "id").Equals(key, StringComparison.OrdinalIgnoreCase))
        .Select(item => item.Groups["body"].Value.Trim()).FirstOrDefault() ?? "";

    private async Task<Uri> ResolveFirestream(Uri page, CancellationToken token)
    {
        if (!IsFirestream(page) || !FirestreamPage.IsMatch(page.AbsolutePath)) return null;
        var (_, html) = await ReadPublicVideoPost(page, page.Host, token);
        if (html == null || ShareChallenge.IsMatch(html)) return null;
        string blob = ReadFirestreamScript(html, "token-blob");
        if (blob.Length is 0 or > 8192) return null;
        string id = FirestreamPage.Match(page.AbsolutePath).Groups["id"].Value;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(page, "/api/videos/" + id + "/resolve"))
        {
            Content = new StringContent(new JavaScriptSerializer().Serialize(new { blob }), Encoding.UTF8, "application/json")
        };
        request.Headers.Referrer = page;
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        var data = Parse(await ReadText(response.Content, token));
        return Uri.TryCreate(Get(data, "signedVideoUrl"), UriKind.Absolute, out var delivery) && IsPublishedFileDelivery(delivery) ? delivery : null;
    }
}
