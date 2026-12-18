using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml;
using System.Xml.Linq;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string MovieFap = "moviefap.com";
    private const string MetalArea = "metalarea.org";
    private static readonly Uri MetalAreaOrigin = new("https://metalarea.org/");
    private static readonly string[] MovingImageSites = { "filmfans.org", "serienfans.org", "serienfreaks.org" };
    private static readonly Regex MovingImageExternal = new(@"\A/external/(?:[0-9]+/)?[a-z0-9]{32}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MovieFapVideo = new(@"\A/videos/[a-z0-9]+/[\w-]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex MovieFapConfig = new(
        """(?:flashvars\.config\s*=\s*escape\(\s*|name=["']config1["']\s+value=)["'](?<value>[^"'<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MovieFapTitle = new(
        """<div\b[^>]*id=["']view_title["'][^>]*>\s*<h1[^>]*>(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MovieFapPrivate = new(@"\b(?:This video is set to private|video does not exist)\b", RegexOptions.IgnoreCase);
    private static readonly Regex MetalAreaHidden = new(
        @"<!--\s*HideBegin\s*-->(?<links>.*?)<!--\s*HideEnd\s*-->", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex MetalAreaUrls = new("""https?://[^\s"'<>]+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MuchoArchive = new(@"\A/wp-content/uploads/[^/]+/[^/]+/[^/]+\z", RegexOptions.IgnoreCase);

    private static bool IsMovieFap(Uri source) => IsPostVideoAddress(source, MovieFap) &&
        (MovieFapVideo.IsMatch(source.AbsolutePath) ||
            source.AbsolutePath == "/embedding_player/embedding_feed.php" &&
            Regex.IsMatch(HttpUtility.ParseQueryString(source.Query)["viewkey"] ?? "", @"\A[a-z0-9]+\z", RegexOptions.IgnoreCase));

    private async Task<(Uri Page, Uri Media, string Title)> ReadMovieFap(Uri source, CancellationToken token)
    {
        var start = JPublicAddress(source);
        using var response = await GetFollowing(start, token, (_, target) =>
        {
            if (target.Scheme != "https" || !IsPostVideoAddress(target, MovieFap))
                throw new InvalidDataException("MovieFap redirected outside its published player site.");
        });
        if (!response.IsSuccessStatusCode) return default;
        var page = response.RequestMessage.RequestUri;
        string html = await ReadText(response.Content, token);
        if (MovieFapPrivate.IsMatch(html)) return default;
        string title = FilePageValue(MovieFapTitle, html);
        if (title.Length == 0) title = HttpUtility.ParseQueryString(page.Query)["viewkey"] ?? EGalleryTitle(page, html);
        Uri media = HPublishedVideo(page, html).FirstOrDefault();
        if (media == null && page.AbsolutePath == "/embedding_player/embedding_feed.php")
            media = MovieFapXmlMedia(page, html);
        if (media == null && ReadMediaLink(page, FilePageValue(MovieFapConfig, html)) is { } config && IsPostVideoAddress(config, MovieFap))
        {
            using var player = await GetFollowing(config, token, (request, target) =>
            {
                if (target.Scheme != "https" || !IsPostVideoAddress(target, MovieFap))
                    throw new InvalidDataException("MovieFap redirected outside its player configuration site.");
                request.Headers.Referrer = page;
            });
            if (player.IsSuccessStatusCode)
                media = MovieFapXmlMedia(player.RequestMessage.RequestUri, await ReadText(player.Content, token));
        }
        return (page, media, FileNames.Safe(title));
    }

    private static Uri MovieFapXmlMedia(Uri page, string content)
    {
        try
        {
            using var text = new StringReader(content);
            using var reader = XmlReader.Create(text, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 512 * 1024
            });
            return XDocument.Load(reader).Descendants().Where(node => node.Name.LocalName is "file" or "videoLink")
                .Select(node => (Media: ReadMediaLink(page, node.Value),
                    Height: int.TryParse(node.ElementsBeforeSelf().LastOrDefault()?.Value.TrimEnd('p', 'P'), out int quality) ? quality : 0))
                .Where(source => source.Media != null).OrderByDescending(source => source.Height).Select(source => source.Media).FirstOrDefault();
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private async Task<Package> DiscoverMovieFap(Uri source, string destination, CancellationToken token)
    {
        var (page, media, title) = await ReadMovieFap(source, token);
        if (media == null) return null;
        string suffix = FileNames.Extension(media.AbsolutePath).ToLowerInvariant();
        if (suffix == ".m3u8") return await DiscoverHlsPackage(page, media, title, destination, token, page);
        if (suffix is ".fid" or "") suffix = ".flv";
        var package = new Package { Source = source, Name = title, Destination = destination };
        AddEGalleryFile(package, page, title + suffix);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedMovingMedia(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        bool archives = saved.EngineHost == "muchohentaicom";
        Func<Uri, bool> isPage = archives ? IsMuchohentai : IsMovieFap;
        var page = isPage(saved.Url) ? saved.Url : isPage(source) ? source : null;
        if (page == null) return null;
        var package = archives ? await DiscoverMuchohentai(page, destination, token, allowBrowser: false) :
            await DiscoverMovieFap(page, destination, token);
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        var previous = !isPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        Func<DownloadFile, Action<HttpRequestMessage, Uri>, CancellationToken, Task<HttpResponseMessage>> open =
            archives ? (file, range, cancellation) => OpenKFileDelivery(file, file.Url, range, cancellation) : OpenMovieFap;
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(), open, token, previous);
    }

    private async Task<HttpResponseMessage> OpenMovieFap(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _) = await ReadMovieFap(file.Url, token);
        if (media == null) throw new IOException("MovieFap did not renew the video link.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private async Task<IReadOnlyList<Package>> DiscoverMovingImageFans(Uri source, string destination, CancellationToken token)
    {
        string site = MovingImageSites.FirstOrDefault(host => IsPostVideoAddress(source, host));
        if (site == null || !MovingImageExternal.IsMatch(source.AbsolutePath)) return null;
        var (_, redirect, _) = await ReadPublishedRelay(source, site, token);
        return redirect == null ? null : await DiscoverBundleTargets(new[] { redirect }, destination, token);
    }

    private async Task<System.Net.CookieContainer> OpenMetalArea(SavedAccount account, CancellationToken token)
    {
        var jar = new System.Net.CookieContainer();
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, MetalAreaOrigin, secret, MetalArea);
        else
        {
            var (page, html) = await ReadScopedMemberPage(MetalAreaOrigin, new Uri(MetalAreaOrigin, "forum/index.php?act=Login"),
                jar, token, siteName: MetalArea);
            var (address, fields) = ReadRegionalForm(MetalAreaOrigin, page, html ?? "",
                (_, form) => HasPublishedFormField(form, "UserName") && HasPublishedFormField(form, "PassWord"));
            if (address == null) throw new IOException("Sign in to Metal Area in your browser and enter the session cookies.");
            fields["UserName"] = account.Name;
            fields["PassWord"] = secret;
            fields["CookieDate"] = "1";
            await ReadScopedMemberPage(MetalAreaOrigin, address, jar, token, fields, MetalArea);
        }
        var (_, forum) = await ReadScopedMemberPage(MetalAreaOrigin, new Uri(MetalAreaOrigin, "forum/index.php"), jar, token, siteName: MetalArea);
        if (!Regex.IsMatch(forum ?? "", """\bid=["']userlinks["']""", RegexOptions.IgnoreCase))
            throw new IOException("Metal Area did not accept the saved account.");
        return jar;
    }

    private async Task<IReadOnlyList<Package>> DiscoverMetalArea(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, MetalArea) || source.AbsolutePath != "/forum/index.php" ||
            !LNumericId.IsMatch(HttpUtility.ParseQueryString(source.Query)["showtopic"] ?? "")) return null;
        if (account?.Provider != MetalArea) throw new IOException("Select a saved Metal Area account to read forum download links.");
        var jar = await OpenMetalArea(account, token);
        var (page, html) = await ReadScopedMemberPage(MetalAreaOrigin, new Uri(MetalAreaOrigin, source.PathAndQuery), jar, token, siteName: MetalArea);
        if (html == null) return null;
        var links = MetalAreaHidden.Matches(html).Cast<Match>()
            .SelectMany(block => MetalAreaUrls.Matches(block.Groups["links"].Value).Cast<Match>())
            .Select(match => ReadMediaLink(page, match.Value))
            .Where(link => link != null && !IsPostVideoAddress(link, MetalArea) && link.AbsoluteUri.IndexOf("...", StringComparison.Ordinal) < 0);
        return await DiscoverBundleTargets(links, destination, token);
    }

    private static bool IsMuchohentai(Uri source) => IsPublishedFileDelivery(source) &&
        source.Host == "downloads.muchohentai.com" && MuchoArchive.IsMatch(source.AbsolutePath);

    private async Task<Package> DiscoverMuchohentai(Uri source, string destination, CancellationToken token, bool allowBrowser = true)
    {
        var package = await DiscoverHttpAttachment(source, source, destination, token, IsPublishedFileDelivery, getOnUnsupportedHead: true);
        if (package == null && allowBrowser && RequestBrowserLink != null)
        {
            string name = Uri.UnescapeDataString(source.Segments.Last());
            if (FileNames.Extension(name).Length == 0) name += ".zip";
            package = new Package { Source = source, Destination = destination, Name = name };
            AddEGalleryFile(package, source, name);
        }
        if (package != null) package.Files[0].HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenMuchohentai(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        try { return await OpenKFileDelivery(file, file.Url, range, token); }
        catch (IOException) when (!token.IsCancellationRequested && RequestBrowserLink != null)
        {
            var (address, _) = await RequestBrowserLink(file.Url, token);
            if (!IsPublishedFileDelivery(address) || address == file.Url) throw;
            return await OpenKFileDelivery(file, address, range, token);
        }
    }
}
