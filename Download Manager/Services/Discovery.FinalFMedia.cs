using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string FullPorner = "fullporner.com";
    private const string Fuqer = "fuqer.com";
    private const string Fuskator = "fuskator.com";
    private const string Fux = "fux.com";
    private const string FourTube = "4tube.com";
    private const string Fyptt = "fyptt.to";
    private static readonly string[] FsiblogHosts = { "fsiblogx.com", "fsiblog.club", "fsiblog2.com", "fsiblog3.club" };
    private static readonly Regex FsiblogPost = new(@"\A/(?!page/|category/|tag/|wp-admin/|wp-content/|wp-includes/)[a-z0-9-]{1,200}/[a-z0-9-]{1,200}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FullPornerPage = new(@"\A/watch/[a-f0-9]{24}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FuqerPage = new(@"\A/(?:videos/[a-z0-9-]+-[0-9]+\.html|nuevo/player/embed\.php\?key=[0-9]+)\z", RegexOptions.IgnoreCase);
    private static readonly Regex FuskatorPage = new(@"\A/(?:thumbs|expanded)/(?<id>[a-z0-9_-]{1,200})/[^/]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex FuxPage = new(@"\A/(?:videos?|embed)/[0-9]+(?:/[a-z0-9_-]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FypttPage = new(@"\A/[0-9]+/[a-z0-9-]{1,200}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FuxState = new("""\bwindow\.INITIALSTATE\s*=\s*["'](?<value>[^"']{1,65536})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FuxMediaId = new("""["']mediaId["']\s*:\s*(?<value>[0-9]{2,20})""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FuxQualities = new(@"\((?<id>[0-9]{2,20})\s*,\s*[0-9]+\s*,\s*\[(?<values>[0-9,\s]+)\]\s*\);", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FVideoAbsolute = new("""["'](?<url>https://[^<>"'\s]+?\.(?:mp4|webm|m3u8)(?:\?[^<>"'\s]+)?)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string FinalFMediaProvider(Uri source, bool expand) =>
        IsPostVideoAddress(source, FullPorner) && FullPornerPage.IsMatch(source.AbsolutePath) && expand ? FullPorner :
        IsPostVideoAddress(source, Fuqer) && FuqerPage.IsMatch(source.PathAndQuery) ? Fuqer :
        IsPostVideoAddress(source, Fuskator) && FuskatorPage.IsMatch(source.AbsolutePath) && expand ? Fuskator :
        IsPostVideoAddress(source, Fux) && FuxPage.IsMatch(source.AbsolutePath) ? Fux :
        IsPostVideoAddress(source, FourTube) && FuxPage.IsMatch(source.AbsolutePath) ? FourTube :
        IsPostVideoAddress(source, Fyptt) && FypttPage.IsMatch(source.AbsolutePath) ? Fyptt :
        expand && source != null && FsiblogPost.IsMatch(source.AbsolutePath) ? FsiblogHosts.FirstOrDefault(host => IsPostVideoAddress(source, host)) : null;

    private async Task<DownloadFile> ResolveQueuedFinalFMedia(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        string site = saved.EngineHost switch
        {
            "fuqercom" => Fuqer,
            "fuxcom" => Fux,
            "fypttto" => Fyptt,
            "fuskatorcom" => Fuskator,
            _ => saved.EngineHost
        };
        var page = FinalFMediaProvider(saved.Url, true) == site ? saved.Url :
            FinalFMediaProvider(source, true) == site ? source : null;
        if (page == null || saved.RequiresAccount) return null;
        var packages = await DiscoverFinalFMedia(page, destination, true, token, allowBrowser: false);
        var package = packages?.SingleOrDefault(item => item.Files.All(file => file.Hls == null));
        if (package == null) return null;
        if (IsPublishedFileDelivery(saved.Url) && FinalFMediaProvider(saved.Url, true) != site)
            package.Files.RemoveAll(file => file.Url.AbsolutePath != saved.Url.AbsolutePath);
        return await MatchQueuedPublishedMedia(saved, package, IsPublishedFileDelivery, token, requireName: true);
    }

    private async Task<IReadOnlyList<Package>> DiscoverFinalFMedia(Uri source, string destination, bool expand, CancellationToken token,
        bool allowBrowser = true)
    {
        string site = FinalFMediaProvider(source, expand);
        if (site == null) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;
        string title = EGalleryTitle(page, html);
        var package = new Package { Source = source, Destination = destination, Name = title };
        var images = new HashSet<Uri>();
        var videos = new HashSet<Uri>();
        var mirrors = new HashSet<Uri>();
        ReadTags(page, html);
        if (site == Fuskator)
        {
            if (images.Count == 0 && !ShareChallenge.IsMatch(html))
            {
                var jar = new CookieContainer();
                var (_, auth) = await ReadScopedMemberPage(start, new Uri(page, "/ajax/auth.aspx"), jar, token,
                    new Dictionary<string, string>(), Fuskator, request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
                auth = auth.Trim();
                if (Regex.IsMatch(auth, @"\A[a-z0-9_-]{1,160}\z", RegexOptions.IgnoreCase))
                {
                    string id = FuskatorPage.Match(page.AbsolutePath).Groups["id"].Value;
                    var endpoint = new Uri(page, "/ajax/gal.aspx?X-Auth=" + Uri.EscapeDataString(auth) + "&hash=" + id);
                    var (_, raw) = await ReadScopedMemberPage(start, endpoint, jar, token, siteName: Fuskator,
                        headers: request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
                    var data = Parse(raw);
                    foreach (var item in ArdObjects(data, "images"))
                        if (Uri.TryCreate(page, Get(item, "imageUrl"), out var image) && IsPublishedFileDelivery(image) && IsHost(image, Fuskator))
                            images.Add(image);
                }
            }
        }
        else if (site is Fux or FourTube)
        {
            if (videos.Count == 0 && !ShareChallenge.IsMatch(html))
                foreach (var media in await ReadFuxMedia(page, html, site, token)) videos.Add(media);
        }

        foreach (var mirror in mirrors.Take(16))
        {
            if (!IsHost(mirror, site))
            {
                if (site == FullPorner) continue;
                if (site != Fyptt || !IsFypttPlayer(mirror)) continue;
            }
            var (_, frameHtml) = await ReadPublicVideoPost(mirror, mirror.Host, token);
            if (frameHtml != null) ReadTags(mirror, frameHtml, collectMirrors: false);
        }
        foreach (var image in images)
        {
            if (FileNames.Category(image.AbsolutePath) == FileCategory.Images) AddEGalleryFile(package, image);
        }
        var output = new List<Package>();
        foreach (var video in videos.OrderByDescending(EMediaQuality))
        {
            string extension = FileNames.Extension(video.AbsolutePath).ToLowerInvariant();
            if (extension == ".m3u8")
            {
                var stream = await DiscoverHlsPackage(page, video, title, destination, token);
                if (stream != null) { output.Add(stream); break; }
                continue;
            }
            if (extension is not (".mp4" or ".webm")) continue;
            AddEGalleryFile(package, video, title + extension);
            var file = package.Files[package.Files.Count - 1];
            file.ProtectedHttpHeaders = ProtectSavedHttpRequest(video, new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, null);
            break;
        }
        if (package.Files.Count != 0) output.Add(package);
        if (site == FullPorner && mirrors.Count != 0)
        {
            var bundles = await DiscoverBundleTargets(mirrors.Where(address => !IsHost(address, site)).Take(24), destination, token);
            foreach (var bundle in bundles)
            {
                bundle.Name = title;
                output.Add(bundle);
            }
        }

        if (allowBrowser && output.Count == 0 && site != Fuskator && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(selected) && selected != page)
            {
                var attachment = await DiscoverHttpAttachment(page, selected, destination, token, IsPublishedFileDelivery,
                    getOnUnsupportedHead: true, allowInline: true);
                if (attachment != null) output.Add(attachment);
            }
        }
        return output.Count == 0 ? null : output;

        void ReadTags(Uri context, string markup, bool collectMirrors = true)
        {
            if (site != Fuskator)
                foreach (Match tokenMatch in FVideoAbsolute.Matches(markup.Replace(@"\/", "/")).Cast<Match>().Concat(FilmMediaReference.Matches(markup).Cast<Match>()))
                    Add(ReadMediaLink(context, tokenMatch.Groups["url"].Value), false);
            foreach (Match tag in FlickrTags.Matches(markup).Cast<Match>().Concat(FPublishedTags.Matches(markup).Cast<Match>()))
            {
                string attrs = tag.Groups["attrs"].Value;
                string property = ReadHtmlAttribute(attrs, "property");
                if (property is "og:video" or "og:video:secure_url") Add(ReadMediaLink(context, ReadHtmlAttribute(attrs, "content")), false);
                foreach (string attribute in new[] { "data-src-no-ap", "data-src", "src", "href" })
                {
                    var target = ReadMediaLink(context, ReadHtmlAttribute(attrs, attribute));
                    if (target == null) continue;
                    bool galleryImage = site == Fuskator && IsHost(target, Fuskator) && target.AbsolutePath.StartsWith("/large/", StringComparison.Ordinal) ||
                        FsiblogHosts.Contains(site) && ReadHtmlAttribute(attrs, "class").IndexOf("e-gallery-item", StringComparison.OrdinalIgnoreCase) >= 0;
                    Add(target, galleryImage);
                    if (collectMirrors && (site == FullPorner && attribute != "href" || site == Fyptt && attribute == "data-src-no-ap") &&
                        FileNames.Extension(target.AbsolutePath).ToLowerInvariant() is not (".js" or ".css" or ".mp4" or ".m3u8" or ".jpg" or ".png"))
                        mirrors.Add(target);
                }
            }
        }

        void Add(Uri address, bool galleryImage)
        {
            if (address == null) return;
            string extension = FileNames.Extension(address.AbsolutePath).ToLowerInvariant();
            if (extension is ".mp4" or ".m3u8" or ".webm") videos.Add(address);
            else if (galleryImage && FileNames.Category(address.AbsolutePath) == FileCategory.Images) images.Add(address);
        }
    }

    private static Uri ReadMediaLink(Uri page, string raw) => !string.IsNullOrWhiteSpace(raw) &&
        Uri.TryCreate(page, WebUtility.HtmlDecode(raw), out var address) && IsPublishedFileDelivery(address) ? address : null;

    private static bool IsFypttPlayer(Uri address) => address.Query.IndexOf("fileid=", StringComparison.OrdinalIgnoreCase) >= 0 &&
        address.AbsolutePath.IndexOf("embed", StringComparison.OrdinalIgnoreCase) >= 0;

    private async Task<IReadOnlyList<Uri>> ReadFuxMedia(Uri page, string html, string site, CancellationToken token)
    {
        string embedded = FilePageValue(FuxState, html);
        string source = html;
        if (embedded.Length > 0)
            try { source = WebUtility.HtmlDecode(Encoding.UTF8.GetString(DecodeBundleBase64(embedded))); }
            catch (FormatException) { }
        var config = FuxQualities.Match(html);
        string id = FilePageValue(FuxMediaId, source);
        if (id.Length == 0) id = config.Groups["id"].Value;
        if (id.Length == 0) return Array.Empty<Uri>();
        int[] qualities = config.Groups["values"].Value.Split(',').Select(raw => int.TryParse(raw, out int q) ? q : 0)
            .Where(q => q is >= 120 and <= 4320).Distinct().OrderByDescending(q => q).Take(12).ToArray();
        if (qualities.Length == 0) qualities = new[] { 1080, 720, 480, 360, 240 };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("https://token." + site + "/" + id + "/desktop/" + string.Join("+", qualities)))
        {
            Content = new FormUrlEncodedContent(Array.Empty<KeyValuePair<string, string>>())
        };
        request.Headers.Referrer = page;
        request.Headers.TryAddWithoutValidation("Origin", page.GetLeftPart(UriPartial.Authority));
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return Array.Empty<Uri>();
        var data = Parse(await ReadText(response.Content, token));
        return qualities.Select(q => Get(Map(data, q.ToString()), "token")).Append(Get(data, "token"))
            .Select(raw => ReadMediaLink(page, raw)).Where(link => link != null).Distinct().ToArray();
    }
}
