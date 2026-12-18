using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex GalorePostPath = new(
        @"\A/(?:index/video/[a-z0-9_-]+|[a-z]+/[0-9]+/[a-z0-9-]+\.html)/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AmateurPostPath = new(
        @"\A/(?:[0-9]+/[a-z0-9-]+|video/[\w-]+-[0-9]+\.html)/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LegacyPostFlashTags = new(
        @"<(?<tag>param|embed|object)\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AnafastPostPath = new(
        @"\A/(?:(?:d|e)/(?<id>[a-z0-9]{12})(?:_[a-z0-9]+)?|embed-(?<id>[a-z0-9]{12})\.html|(?<id>[a-z0-9]{12})(?:/[^/]+)?)/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AncensoredPostPath = new(
        @"\A/clip/[a-z0-9-]+/[a-z0-9-]+/[a-f0-9]{24}/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] FrenzyDomains = { "animefrenzy.cc", "animefrenzy.vip", "animefrenzy.net", "animefrenzy.org" };
    private static readonly string[] BiqleVideoDomains = { "biqle.ru", "ukdevilz.com", "novids.com", "mat6tube.com", "noodlemagazine.com", "exporntoons.net" };
    private static readonly Regex BiqleVideoPath = new(
        @"\A/(?:watch|video)/?(?<id>-?[0-9]+_[0-9]+)/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FrenzyWatchPath = new(
        @"\A/(?:anime|cartoon|watch|stream)/[a-z0-9_-]+-[0-9]+/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AnimeggWatchPath = new(
        @"\A/(?:embed/[0-9]+|[a-z0-9_-]+episode-[0-9]+)/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NumberedVideoPath = new(
        @"\A/(?:embed/)?[0-9]+/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex AnysexVideoPath = new(
        @"\A/video/[0-9]+/[a-z0-9_-]+/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AporntvVideoPath = new(
        @"\A/(?:embed/[0-9]+|video/[a-z0-9-]+-[0-9]+\.html)/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ArchivebateVideoPath = new(
        @"\A/(?:embed|watch)/[0-9]+/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NumberedVideoSlug = new(
        @"\A/videos/[0-9]+/[a-z0-9_-]+/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BigCamTubeVideoSlug = new(
        @"\A/videos/[a-z0-9_-]+/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BdsmstreakPath = new(
        @"\A/(?:embed|video)/(?<id>[0-9]{1,18})(?:/[a-z0-9-]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BdsmstreakPublishedVideo = new(
        """["'](?<src>https?://[^"'<>\s]+\.(?:mp4|m3u8)(?:\?[^"'<>\s]*)?)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BigsharePath = new(
        @"\A/watch/[0-9]+/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex BigshareResource = new(
        """\burl\s*:\s*["'](?<src>https?://[^"']+\.mp4(?:\?[^"']*)?)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex CrazyShitPath = new(
        @"\A/cnt/medias/[0-9]+[a-z0-9_-]+/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CollectionVideoPath = new(
        @"\A/video/[a-z0-9_-]+\.html\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BiguzQuery = new(@"(?:\?|&)id=[0-9]+(?:&|\z)", RegexOptions.CultureInvariant);
    private static readonly Regex AnimeggSources = new(
        @"\bvideoSources\s*=\s*(?<data>\[.*?\])\s*;", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex AniStreamConfig = new(
        """\bsrc\s*=\s*["']data:text/javascript;base64,(?<data>[A-Za-z0-9+/=]{1,131072})["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AncensoredPublicHash = new(
        """\bdata\s*:\s*\{\s*hash\s*:\s*["'](?<id>[a-f0-9]{8,128})["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PostMediaTags = new(
        @"<(?<tag>source|video|iframe|meta)\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PostVideoTitle = new(
        @"<(?:title|h1)\b[^>]*>\s*(?<title>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsPostVideoAddress(Uri address, string domain) =>
        address is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } && IsWeb(address) && IsHost(address, domain);

    private static bool IsBiguzVideoPage(Uri address) => IsPostVideoAddress(address, "biguz.net") &&
        address.AbsolutePath is ("/watch.php" or "/video/") && BiguzQuery.IsMatch(address.Query);

    private static string BiqleSite(Uri address) => BiqleVideoDomains.FirstOrDefault(site => IsPostVideoAddress(address, site));
    private static bool IsBiqlePage(Uri address) => BiqleSite(address) != null && BiqleVideoPath.IsMatch(address.AbsolutePath);

    private static Uri PublicPostMediaLink(Uri page, string value, string domain)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(page, WebUtility.HtmlDecode(value), out var address) ||
            !IsPostVideoAddress(address, domain)) return null;
        return new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
    }

    private static bool IsAnyhentaiFile(Uri address) => IsPostVideoAddress(address, "anyhentai.com") &&
        address.Host != "anyhentai.com" && address.Segments.Length == 2 &&
        address.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);

    private async Task<Package> DiscoverAnyhentaiFile(Uri source, string destination, CancellationToken token)
    {
        if (!IsAnyhentaiFile(source)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        void Scope(HttpRequestMessage request, Uri target)
        {
            if (target.Scheme != "https" || !IsAnyhentaiFile(target))
                throw new InvalidDataException("The video redirected outside its file service.");
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }
        using var head = await GetFollowing(address, token, Scope, HttpMethod.Head);
        using var probe = head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ||
            head.IsSuccessStatusCode && head.Content.Headers.ContentLength == null
            ? await GetFollowing(address, token, (request, target) =>
            {
                Scope(request, target);
                request.Headers.Range = new RangeHeaderValue(0, 0);
            })
            : null;
        var response = probe ?? head;
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "video/mp4") return null;
        long? size = response.Content.Headers.ContentLength;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            if (response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0, Length: > 0 } range) return null;
            size = range.Length;
        }
        var package = new Package { Source = address, Destination = destination };
        string name = FileNames.Safe(Uri.UnescapeDataString(address.Segments.Last()));
        AddDirect(package, address, name, size);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedAnyhentai(DownloadFile file, string destination, CancellationToken token)
    {
        if (!IsAnyhentaiFile(file.Url)) return null;
        try
        {
            var package = await DiscoverAnyhentaiFile(file.Url, destination, token);
            var candidate = package?.Files.SingleOrDefault();
            if (!MatchesQueuedMetadata(file, candidate, null) ||
                !string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) &&
                (file.Size is not > 0 || file.HasEstimatedSize || !FileNames.Extension(file.Name).Equals(".mp4", StringComparison.OrdinalIgnoreCase)))
                return null;
            candidate.Name = file.Name;
            candidate.Checksum = ReadQueuedChecksum(file);
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException)
        {
            return null;
        }
    }

    private async Task<(Uri Page, string Html)> ReadPublicVideoPost(Uri address, string domain, CancellationToken token,
        Action<Uri> readRelay = null)
    {
        using var response = await GetFollowing(address, token, (_, target) =>
        {
            if (target.Scheme != "https" || !IsPostVideoAddress(target, domain))
            {
                if (readRelay != null && IsDebridPublicLink(target) && !IsHost(target, domain))
                    readRelay(target);
                throw new InvalidDataException("The page redirected outside its video site.");
            }
        });
        return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"
            ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
    }

    private async Task<(Uri Page, string Html)> ReadBiqlePage(Uri address, CancellationToken token)
    {
        string id = BiqleVideoPath.Match(address.AbsolutePath).Groups["id"].Value;
        using var response = await GetFollowing(address, token, (_, target) =>
        {
            if (target.Scheme != "https" || !IsBiqlePage(target) ||
                BiqleVideoPath.Match(target.AbsolutePath).Groups["id"].Value != id)
                throw new InvalidDataException("The video page redirected outside the selected Biqle post.");
        });
        return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"
            ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
    }

    private async Task<Package> DiscoverPublicVideoPost(Uri source, string destination, CancellationToken token,
        bool allowPublishedRelay = false)
    {
        const string galore = "amateurgalore.net";
        const string amateur = "amateurmasturbations.com";
        string domain = IsPostVideoAddress(source, galore) && GalorePostPath.IsMatch(source.AbsolutePath) ? galore :
            IsPostVideoAddress(source, amateur) && AmateurPostPath.IsMatch(source.AbsolutePath) ? amateur :
            IsPostVideoAddress(source, "anafast.org") && AnafastPostPath.IsMatch(source.AbsolutePath) ? "anafast.org" :
            IsPostVideoAddress(source, "ancensored.com") && AncensoredPostPath.IsMatch(source.AbsolutePath) ? "ancensored.com" :
            IsPostVideoAddress(source, "animegg.org") && AnimeggWatchPath.IsMatch(source.AbsolutePath) ? "animegg.org" :
            IsPostVideoAddress(source, "ani-stream.com") && AnafastPostPath.IsMatch(source.AbsolutePath) ? "ani-stream.com" :
            IsPostVideoAddress(source, "anyporn.com") && NumberedVideoPath.IsMatch(source.AbsolutePath) ? "anyporn.com" :
            IsPostVideoAddress(source, "anysex.com") && (NumberedVideoPath.IsMatch(source.AbsolutePath) ||
                AnysexVideoPath.IsMatch(source.AbsolutePath)) ? "anysex.com" :
            IsPostVideoAddress(source, "aporntv.com") && AporntvVideoPath.IsMatch(source.AbsolutePath) ? "aporntv.com" :
            IsPostVideoAddress(source, "archivebate.com") && ArchivebateVideoPath.IsMatch(source.AbsolutePath) ? "archivebate.com" :
            IsPostVideoAddress(source, "archivebate.cc") && ArchivebateVideoPath.IsMatch(source.AbsolutePath) ? "archivebate.cc" :
            IsPostVideoAddress(source, AshemaleTube) && NumberedVideoSlug.IsMatch(source.AbsolutePath) ? AshemaleTube :
            IsPostVideoAddress(source, "bdsmstreak.com") && BdsmstreakPath.IsMatch(source.AbsolutePath) ? "bdsmstreak.com" :
            IsPostVideoAddress(source, "bestcam.tv") && NumberedVideoPath.IsMatch(source.AbsolutePath) ? "bestcam.tv" :
            IsPostVideoAddress(source, "bigholestube.com") && BrowserPostLink.IsMatch(source.AbsolutePath) ? "bigholestube.com" :
            IsPostVideoAddress(source, "bigshare.io") && BigsharePath.IsMatch(source.AbsolutePath) ? "bigshare.io" :
            IsBiguzVideoPage(source) ? "biguz.net" :
            IsPostVideoAddress(source, "collectionofbestporn.com") && CollectionVideoPath.IsMatch(source.AbsolutePath)
                ? "collectionofbestporn.com" :
            IsPostVideoAddress(source, "crazyshit.com") && CrazyShitPath.IsMatch(source.AbsolutePath) ? "crazyshit.com" :
            IsBigCamTubeVideo(source) ? BigCamTube :
            IsBiqlePage(source) ? BiqleSite(source) :
            source is { IsAbsoluteUri: true } && FrenzyWatchPath.IsMatch(source.AbsolutePath) ?
                FrenzyDomains.FirstOrDefault(site => IsPostVideoAddress(source, site)) : null;
        if (domain == null) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (domain == "bdsmstreak.com" && address.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase))
            address = new UriBuilder(address) { Path = "/video/" + BdsmstreakPath.Match(address.AbsolutePath).Groups["id"].Value }.Uri;
        bool biqle = BiqleVideoDomains.Contains(domain);
        bool legacyPlayer = domain is galore or amateur;
        Uri relay = null;
        Uri page;
        string html;
        try
        {
            (page, html) = biqle ? await ReadBiqlePage(address, token) :
                await ReadPublicVideoPost(address, domain, token, legacyPlayer && allowPublishedRelay ? value => relay = value : null);
        }
        catch (InvalidDataException) when (relay != null)
        {
            var forwarded = await DiscoverPackagesCore(relay, destination, null, null, token, expandModSources: false);
            var first = forwarded.FirstOrDefault();
            if (first == null) return null;
            foreach (var forwardedPackage in forwarded.Skip(1)) first.Files.AddRange(forwardedPackage.Files);
            return first;
        }
        if (html == null) return null;
        if (domain == "bdsmstreak.com" &&
            BdsmstreakPath.Match(page.AbsolutePath).Groups["id"].Value != BdsmstreakPath.Match(address.AbsolutePath).Groups["id"].Value)
            return null;
        if (biqle) domain = BiqleSite(page);
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        if (title.Length == 0) title = Uri.UnescapeDataString(page.Segments.Last().Trim('/'));
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(title) };
        var known = new HashSet<Uri>();
        var embeds = await AddPublicPostMedia(package, page, html, domain, known, token);
        if (domain == "bdsmstreak.com" && package.Files.Count == 0)
            foreach (Match link in BdsmstreakPublishedVideo.Matches(html))
            {
                var addressLink = ReadMediaLink(page, link.Groups["src"].Value);
                if (!IsDebridPublicLink(addressLink) || addressLink.Scheme != "https") continue;
                await AddPostVideoResource(package, addressLink, known, token, referrer: page,
                    configure: (request, target) =>
                    {
                        if (!IsDebridPublicLink(target) || target.Scheme != "https" || target.Host != addressLink.Host)
                            throw new InvalidDataException("The video redirected outside its published delivery site.");
                    });
            }
        if (package.Files.Count == 0 && domain == "ancensored.com" &&
            await ReadAncensoredPublicVideo(page, html, token) is { } media)
            package.Files.Add(new DownloadFile { Name = package.Name + ".mp4", Url = media, Category = FileCategory.Video });
        if (package.Files.Count == 0)
        {
            bool nestedPlayer = legacyPlayer;
            var pending = new Queue<Uri>();
            var seenFrames = new HashSet<Uri> { page };
            foreach (var embed in embeds)
                if (seenFrames.Add(embed)) pending.Enqueue(embed);
            int framesRead = 0;
            while (pending.Count > 0 && (!nestedPlayer || framesRead++ < 8))
            {
                var next = pending.Dequeue();
                Uri frame;
                string content;
                try { (frame, content) = await ReadPublicVideoPost(next, domain, token); }
                catch (InvalidDataException) when (nestedPlayer && !token.IsCancellationRequested) { continue; }
                if (content == null) continue;
                seenFrames.Add(frame);
                var children = await AddPublicPostMedia(package, frame, content, domain, known, token);
                if (package.Files.Count > 0) break;
                if (nestedPlayer)
                    foreach (var child in children)
                        if (seenFrames.Add(child)) pending.Enqueue(child);
            }
        }
        if (package.Files.Count == 0 && legacyPlayer && allowPublishedRelay)
        {
            foreach (var published in PostMediaTags.Matches(html).Cast<Match>()
                .Where(tag => tag.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase))
                .Select(tag =>
                {
                    string attrs = tag.Groups["attributes"].Value;
                    string url = ReadHtmlAttribute(attrs, "src");
                    return ReadMediaLink(page, url.Length == 0 ? ReadHtmlAttribute(attrs, "data-src") : url);
                })
                .Where(link => IsDebridPublicLink(link) && link.Scheme == "https" && !IsPostVideoAddress(link, domain))
                .Distinct().Take(4))
            {
                var forwarded = await DiscoverPackagesCore(published, destination, null, null, token, expandModSources: false);
                foreach (var child in forwarded) package.Files.AddRange(child.Files);
                if (package.Files.Count > 0) break;
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task AddLegacyPostFlashMedia(Package package, Uri page, string html, string domain,
        HashSet<Uri> known, CancellationToken token)
    {
        var configs = new HashSet<Uri>();
        foreach (Match tag in LegacyPostFlashTags.Matches(html))
        {
            string attributes = tag.Groups["attributes"].Value;
            string fields = tag.Groups["tag"].Value.Equals("param", StringComparison.OrdinalIgnoreCase) &&
                ReadHtmlAttribute(attributes, "name").Equals("flashvars", StringComparison.OrdinalIgnoreCase)
                ? ReadHtmlAttribute(attributes, "value") : ReadHtmlAttribute(attributes, "flashvars");
            if (fields.Length == 0) continue;
            var values = HttpUtility.ParseQueryString(WebUtility.HtmlDecode(fields));
            foreach (string key in new[] { "file", "video", "videoUrl", "mp4", "flv", "playlist" })
                await AddPostVideoResource(package, PublicPostMediaLink(page, values[key], domain), known, token, referrer: page);
            foreach (string key in new[] { "config", "options" })
                if (PublicPostMediaLink(page, values[key], domain) is { } address && address != page)
                    configs.Add(address);
        }
        foreach (var config in configs.Take(8))
        {
            try
            {
                using var response = await GetFollowing(config, token, (request, target) =>
                {
                    if (target.Scheme != "https" || !IsPostVideoAddress(target, domain))
                        throw new InvalidDataException("The player configuration redirected outside its site.");
                    request.Headers.Referrer = page;
                });
                if (!response.IsSuccessStatusCode) continue;
                string manifest = await ReadText(response.Content, token);
                using var input = new StringReader(manifest);
                using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                var document = new XmlDocument { XmlResolver = null };
                document.Load(reader);
                foreach (XmlElement media in document.GetElementsByTagName("*"))
                {
                    if (media.LocalName.ToLowerInvariant() is not ("flv_url" or "file" or "location" or "source")) continue;
                    string value = media.HasAttribute("src") ? media.GetAttribute("src") : media.InnerText;
                    await AddPostVideoResource(package, PublicPostMediaLink(config, value, domain), known, token, referrer: page);
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or XmlException or TimeoutException)
            {
            }
        }
    }

    private async Task<Uri> ReadAncensoredPublicVideo(Uri page, string html, CancellationToken token)
    {
        string id = AncensoredPublicHash.Match(html).Groups["id"].Value;
        if (id.Length == 0) return null;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(page, "/video/get-link"));
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["hash"] = id });
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType == "text/html") return null;
        var result = Parse(await ReadText(response.Content, token));
        return PublicPostMediaLink(page, Get(result, "src"), "ancensored.com");
    }

    private async Task<IEnumerable<Uri>> AddPublicPostMedia(Package package, Uri page, string html, string domain,
        HashSet<Uri> known, CancellationToken token, bool allowHls = true, Action<HttpRequestMessage, Uri> configure = null)
    {
        var metadata = new Package();
        AddPublishedMedia(metadata, html, page, new HashSet<Uri>());
        foreach (var file in metadata.Files)
            if (file.Category == FileCategory.Video && IsPostVideoAddress(file.Url, domain) &&
                PublicPostMediaLink(page, file.Url.AbsoluteUri, domain) is { } address && known.Add(address))
                package.Files.Add(new DownloadFile { Name = FileNames.Safe(file.Name), Url = address, Category = FileCategory.Video });

        if (domain == "animegg.org")
        {
            string sources = AnimeggSources.Match(html).Groups["data"].Value;
            if (sources.Length > 0)
            {
                var options = ReadPublicPostSources("{\"sources\":" + sources + "}");
                foreach (var option in options)
                    await AddPostVideoResource(package, PublicPostMediaLink(page, Get(option, "file"), domain), known, token,
                        ReadPublicVideoQuality(Get(option, "label")));
            }
        }
        if (domain == "ani-stream.com")
        {
            var options = ReadAniStreamOptions(html);
            foreach (var option in options)
                await AddPostVideoResource(package, PublicPostMediaLink(page, Get(option, "src"), domain), known, token,
                    Number(option, "res") is > 0 and <= 4320 ? Get(option, "res") + "p" : null);
        }
        if (domain == "bigshare.io")
        {
            string src = BigshareResource.Match(html).Groups["src"].Value;
            await AddPostVideoResource(package, PublicPostMediaLink(page, src, domain), known, token);
        }
        var frames = new HashSet<Uri>();
        foreach (Match match in PostMediaTags.Matches(html))
        {
            string tag = match.Groups["tag"].Value.ToLowerInvariant();
            string attributes = match.Groups["attributes"].Value;
            string value = tag == "meta"
                ? ReadHtmlAttribute(attributes, "property") is ("og:video" or "og:video:secure_url")
                    ? ReadHtmlAttribute(attributes, "content") : null
                : ReadHtmlAttribute(attributes, "src");
            if (tag == "iframe" && string.IsNullOrEmpty(value) &&
                (domain is "amateurgalore.net" or "amateurmasturbations.com"))
                value = ReadHtmlAttribute(attributes, "data-src");
            var address = PublicPostMediaLink(page, value, domain);
            if (address == null) continue;
            if (!allowHls && FileNames.Extension(address.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase)) continue;
            if (tag == "iframe")
            {
                if (address != page && address.AbsolutePath != "/") frames.Add(address);
                continue;
            }
            await AddPostVideoResource(package, address, known, token, referrer: configure == null ? null : page, configure: configure);
        }
        if (package.Files.Count == 0 && domain is "amateurgalore.net" or "amateurmasturbations.com")
            await AddLegacyPostFlashMedia(package, page, html, domain, known, token);
        return frames;
    }

    private static string ReadPublicVideoQuality(string label)
    {
        if (label == null) return null;
        var match = Regex.Match(label, @"\b[0-9]{3,4}p\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? match.Value.ToLowerInvariant() : null;
    }

    private static IEnumerable<Dictionary<string, object>> ReadPublicPostSources(string json)
    {
        try
        {
            var data = Parse(json);
            if (data != null && data.TryGetValue("sources", out var value) && value is IList options)
                return options.OfType<Dictionary<string, object>>();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { }
        return Enumerable.Empty<Dictionary<string, object>>();
    }

    private static IEnumerable<Dictionary<string, object>> ReadAniStreamOptions(string html)
    {
        string encoded = AniStreamConfig.Match(html).Groups["data"].Value;
        if (encoded.Length == 0) return Enumerable.Empty<Dictionary<string, object>>();
        try
        {
            string script = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            int start = script.IndexOf('{');
            int end = script.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                var data = Parse(script.Substring(start, end - start + 1));
                if (data != null && data.TryGetValue("playlist", out var playlist) && playlist is IList { Count: > 0 } entries &&
                    entries[0] is Dictionary<string, object> entry && entry.TryGetValue("sources", out var sources) && sources is IList options)
                    return options.OfType<Dictionary<string, object>>();
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException) { }
        return Enumerable.Empty<Dictionary<string, object>>();
    }

    private async Task AddPostVideoResource(Package package, Uri address, HashSet<Uri> known, CancellationToken token,
        string quality = null, Uri referrer = null, Action<HttpRequestMessage, Uri> configure = null)
    {
        if (address == null) return;
        string extension = FileNames.Extension(address.AbsolutePath).ToLowerInvariant();
        if (extension is not (".mp4" or ".webm" or ".flv" or ".m3u8") || !known.Add(address)) return;
        string name = quality == null ? package.Name : package.Name + " - " + quality;
        if (extension == ".m3u8")
        {
            var stream = await DiscoverHlsPackage(package.Source, address, name, package.Destination, token, referrer, configure);
            if (stream != null) package.Files.AddRange(stream.Files);
        }
        else package.Files.Add(new DownloadFile { Name = name + extension, Url = address, Category = FileCategory.Video });
    }
}
