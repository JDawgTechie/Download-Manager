using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string AbcAustralia = "abc.net.au";
    private static readonly Regex AbcPageData = new(
        """<script\b(?=[^>]*\bid\s*=\s*["']__NEXT_DATA__["'])[^>]*>(?<data>.*?)</script\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex AbcTags = new(
        @"<(?<tag>link|a|video|source)\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AbcHeading = new(
        @"<h1\b[^>]*>(?<title>[^<]+)</h1>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsAbcPage(Uri uri) => uri != null && IsWeb(uri) && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        (IsDoubleJProgram(uri) || uri.Host is (AbcAustralia or "www.abc.net.au") &&
            (uri.AbsolutePath.StartsWith("/news/", StringComparison.Ordinal) ||
             uri.AbsolutePath.StartsWith("/listen/", StringComparison.Ordinal) ||
             uri.AbsolutePath.StartsWith("/local/podcasts/", StringComparison.Ordinal)));

    private static bool IsAbcMedia(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        (IsHost(uri, AbcAustralia) || IsHost(uri, "abc-cdn.net.au") ||
         uri.Host is "abcmedia.akamaized.net" or "mediacore.akamaized.net");

    private static bool IsAbcFeed(Uri uri) => IsAbcMedia(uri) && (IsAbcPage(uri) || IsAbcPodcastXml(uri));

    private static bool IsAbcPodcastXml(Uri uri) => IsWeb(uri) && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        uri.AbsolutePath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) &&
        (uri.Host is AbcAustralia or "www.abc.net.au" || IsHost(uri, "abc-cdn.net.au"));

    private async Task<Package> DiscoverAbcAustralia(Uri source, string destination, CancellationToken token)
    {
        if (!IsAbcPage(source) && !IsAbcPodcastXml(source)) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var response = await GetFollowing(page, token, (_, uri) =>
        {
            if (!IsAbcPage(uri) && !IsAbcFeed(uri) || uri.Scheme != "https")
                throw new IOException("ABC redirected outside its article and podcast service.");
            page = uri;
        });
        if (!response.IsSuccessStatusCode) return null;
        string text = await ReadText(response.Content, token);
        var package = new Package { Source = page, Destination = destination };
        var known = new HashSet<Uri>();
        if (response.Content.Headers.ContentType?.MediaType is "application/rss+xml" or "application/xml" or "text/xml" ||
            page.AbsolutePath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
        {
            ReadAbcFeed(text, page, package, known, token);
            return package.Files.Count > 0 ? package : null;
        }
        if (response.Content.Headers.ContentType?.MediaType != "text/html") return null;

        string heading = WebUtility.HtmlDecode(AbcHeading.Match(text).Groups["title"].Value).Trim();
        package.Name = heading.Length == 0 ? "ABC Australia" : heading;
        if (page.AbsolutePath.StartsWith("/news/", StringComparison.Ordinal))
            ReadAbcPublishedVideo(text, page, package, known, token);
        var feeds = new List<Uri>();
        var feedLinks = new HashSet<Uri>();
        foreach (Match element in AbcTags.Matches(text))
        {
            token.ThrowIfCancellationRequested();
            string kind = element.Groups["tag"].Value.ToLowerInvariant();
            string attributes = element.Groups["attributes"].Value;
            string mime = ReadHtmlAttribute(attributes, "type");
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, kind is "video" or "source" ? "src" : "href"));
            if (href.Length == 0 || !Uri.TryCreate(page, href, out var address)) continue;
            bool rssAlternate = kind == "link" && mime.Equals("application/rss+xml", StringComparison.OrdinalIgnoreCase) &&
                ReadHtmlAttribute(attributes, "rel").Split(' ').Contains("alternate", StringComparer.OrdinalIgnoreCase);
            bool podcastLink = kind == "a" && IsAbcPodcastXml(address) &&
                (IsDoubleJProgram(page) || page.AbsolutePath.StartsWith("/listen/", StringComparison.Ordinal) ||
                 page.AbsolutePath.StartsWith("/local/podcasts/", StringComparison.Ordinal));
            if ((rssAlternate || podcastLink) && IsWeb(address) && address.IsDefaultPort && address.UserInfo.Length == 0)
            {
                var feedAddress = new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
                if (IsAbcFeed(feedAddress) && feedLinks.Add(feedAddress)) feeds.Add(feedAddress);
            }
            bool video = kind is "video" or "source" && page.AbsolutePath.StartsWith("/news/", StringComparison.Ordinal) &&
                (mime.Equals("video/mp4", StringComparison.OrdinalIgnoreCase) ||
                 address.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
            bool explicitDownload = kind == "a" && Regex.IsMatch(attributes, @"\sdownload(?:\s|=|$)", RegexOptions.IgnoreCase);
            if (video || explicitDownload)
                AddAbcMedia(package, known, address, heading, null);
        }
        if (package.Files.Count == 0)
        {
            foreach (var address in feeds)
            {
                using var feed = await GetFollowing(address, token, (_, uri) =>
                {
                    if (!IsAbcFeed(uri)) throw new IOException("ABC redirected outside its podcast feed service.");
                });
                if (!feed.IsSuccessStatusCode) continue;
                ReadAbcFeed(await ReadText(feed.Content, token), feed.RequestMessage?.RequestUri ?? address, package, known, token);
                if (package.Files.Count > 0) break;
            }
        }
        if (package.Files.Count == 0 && (IsDoubleJProgram(source) || IsDoubleJProgram(page)))
            return await ReadDoubleJAudio(package, page, text, heading, token);
        return package.Files.Count > 0 ? package : null;
    }

    private static void ReadAbcPublishedVideo(string html, Uri page, Package package, HashSet<Uri> known, CancellationToken token)
    {
        string json = AbcPageData.Match(html).Groups["data"].Value;
        if (json.Length == 0) return;
        object root;
        try { root = Parse(json); }
        catch (ArgumentException) { return; }
        catch (InvalidOperationException) { return; }
        var pending = new Stack<object>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            object current = pending.Pop();
            if (current is Dictionary<string, object> node)
            {
                if (Get(node, "key") == "video" && Get(node, "type") == "embed")
                {
                    var document = Map(Map(node, "props"), "document");
                    var renditions = Map(Map(Map(document, "media"), "video"), "renditions");
                    if (renditions?.TryGetValue("files", out var entries) == true && entries is IList rows &&
                        !SavedHttpFlag(document, "downloadDisabled") && !SavedHttpFlag(document, "isDrmProtected"))
                    {
                        foreach (var item in rows.OfType<Dictionary<string, object>>())
                        {
                            if (Get(item, "MIMEType") != "video/mp4" ||
                                !Uri.TryCreate(page, Get(item, "url"), out var address)) continue;
                            string title = Get(document, "title");
                            if (Number(item, "height") is long height && !string.IsNullOrWhiteSpace(title))
                                title += " " + height.ToString(CultureInfo.InvariantCulture) + "p";
                            AddAbcMedia(package, known, address, title, Number(item, "size"));
                        }
                    }
                }
                foreach (var item in node.Values.Where(item => item is IDictionary or IList).Reverse()) pending.Push(item);
            }
            else if (current is IList children)
            {
                for (int i = children.Count - 1; i >= 0; i--) pending.Push(children[i]);
            }
        }
    }

    private static void ReadAbcFeed(string text, Uri origin, Package package, HashSet<Uri> known, CancellationToken token) =>
        ReadPodcastFeed(text, origin, package, token, (address, title, size, _) =>
        {
            if (address.Scheme == "http" && address.IsDefaultPort && address.UserInfo.Length == 0)
                address = new UriBuilder(address) { Scheme = "https", Port = -1 }.Uri;
            AddAbcMedia(package, known, address, title, size);
        }, fallbackTitle: "ABC Australia");

    private static void ReadPodcastFeed(string text, Uri origin, Package package, CancellationToken token,
        Action<Uri, string, long?, string> addAudio, string fallbackTitle = "Podcast")
    {
        XElement root;
        try
        {
            using var input = new StringReader(text);
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8 * 1024 * 1024
            });
            root = XDocument.Load(reader).Root;
        }
        catch (XmlException) { return; }
        XNamespace atom = "http://www.w3.org/2005/Atom";
        if (root?.Name == atom + "feed")
        {
            package.Name = (string)root.Element(atom + "title") ?? package.Name ?? fallbackTitle;
            foreach (var item in root.Elements(atom + "entry"))
            {
                token.ThrowIfCancellationRequested();
                foreach (var link in item.Elements(atom + "link").Where(node => (string)node.Attribute("rel") == "enclosure"))
                {
                    string format = (string)link.Attribute("type");
                    if (format?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true ||
                        !Uri.TryCreate(origin, (string)link.Attribute("href"), out var address)) continue;
                    long? size = long.TryParse((string)link.Attribute("length"), NumberStyles.None,
                        CultureInfo.InvariantCulture, out long length) && length > 0 ? length : null;
                    addAudio(address, (string)item.Element(atom + "title"), size, format);
                }
            }
            return;
        }
        var channel = root?.Element("channel");
        if (channel == null) return;
        package.Name = (string)channel.Element("title") ?? package.Name ?? fallbackTitle;
        foreach (var episode in channel.Elements("item"))
        {
            token.ThrowIfCancellationRequested();
            foreach (var enclosure in episode.Elements("enclosure"))
            {
                string mime = (string)enclosure.Attribute("type");
                if (mime?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true ||
                    !Uri.TryCreate(origin, (string)enclosure.Attribute("url"), out var address)) continue;
                long? size = long.TryParse((string)enclosure.Attribute("length"), NumberStyles.None,
                    CultureInfo.InvariantCulture, out long bytes) && bytes > 0 ? bytes : null;
                addAudio(address, (string)episode.Element("title"), size, mime);
            }
        }
    }

    private static void AddAbcMedia(Package package, HashSet<Uri> known, Uri address, string title, long? size)
    {
        if (!IsAbcMedia(address)) return;
        string name = Uri.UnescapeDataString(address.Segments.Last());
        string extension = FileNames.Extension(name).ToLowerInvariant();
        if (extension is not (".mp4" or ".mp3" or ".m4a" or ".aac" or ".ogg") || !known.Add(address)) return;
        if (!string.IsNullOrWhiteSpace(title)) name = FileNames.Safe(title.Trim()) + extension;
        package.Files.Add(new DownloadFile
        {
            Url = address, Name = name, Size = size, Category = FileNames.Category(name), AbcMedia = true,
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: true, RequestIntervalMilliseconds: 0)
        });
    }

    private Task<HttpResponseMessage> OpenAbcMedia(Uri address, Action<HttpRequestMessage, Uri> setRange, CancellationToken token) =>
        GetFollowing(address, token, (request, current) =>
        {
            if (!IsAbcMedia(current)) throw new IOException("ABC redirected outside its media service.");
            setRange(request, current);
        });
}
