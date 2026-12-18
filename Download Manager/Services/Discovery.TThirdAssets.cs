using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex TurboVipPath = Route(@"/t/[a-z0-9]{10,}");
    private static readonly Regex TurboVipPlaylist = new("""
        \bdata-hash\s*=\s*["'](?<value>[^"']+\.m3u8(?:\?[^"']*)?)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private const string TnaFlix = "tnaflix.com";
    private static readonly Regex TistoryPath = Route(@"/[0-9]+");
    private static readonly Regex TistoryBlock = new("""
        <(?:span|figure|div)\b[^>]*\bclass\s*=\s*["'][^"']*\bimageblock\b[^"']*["'][^>]*>(?<markup>[\s\S]{0,8000}?)</(?:span|figure|div)>
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TmzPath = Route(@"/videos/[a-z0-9_-]+");
    private static readonly Regex TnaPath = Route(@"/(?:(?:[^/]+/)*[^/]*video[0-9]+|video/[0-9]+|view_video\.php|embedding_player/embedding_feed\.php)");
    private static readonly Regex TnaId = new(@"(?:video/?|/video/)(?<value>[0-9]+)(?:/|$)", RegexOptions.IgnoreCase);
    private static readonly Regex TokyVideoPath = Route(@"/(?:video/[a-z0-9_-]+|embed/[0-9]+)");
    private static readonly Regex TookapicPath = Route(@"/photos/[0-9]+");
    private static readonly Regex Top4topPath = Route(@"/downloadf-(?<value>[a-z0-9-]+)\.html");
    private static readonly Regex ToplikPath = Route(@"/(?<id>[a-f0-9]{8})(?:/(?<value>[^/]+))?");
    private static readonly Regex DocumentaryPath = Route(@"/(?!(?:category|tag|about|contact|privacy|submit)(?:/|$))[a-z0-9-]+");
    private static readonly Regex TopkyPath = Route(@"/cl?/(?<section>[0-9]+)/(?:[0-9]+/)?[a-z0-9-]+");
    private static readonly Regex TrannyOnePath = Route(@"/view/[0-9]+");
    private static readonly Regex TrannyTubePath = Route(@"/(?:[a-z]{2}/)?(?:movies/[0-9]+/[a-z0-9-]+|embed/[0-9]+)");
    private static readonly Regex TTopkyPublicClip = new("""
        ["'](?<value>https://img\.(?:topky\.sk|zoznam\.sk)/(?:video/[0-9]+/master\.m3u8|spuntik/big/[^"']+))["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TTop4topFile = new("""
        ["'](?<value>(?:https://[^/"']+)?/f_[^"'<>]+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TToplikSize = new(@"\bRozmiar</span>\s*<span[^>]*>(?<value>[^<]+)",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string TThirdMediaProvider(Uri address)
    {
        if (UVideoProvider(address) is { } uVideo) return uVideo;
        if (IsUpload18Source(address)) return Upload18;
        if (IsTube8Source(address)) return Tube8;
        if ((IsPostVideoAddress(address, "turboviplay.com") || IsPostVideoAddress(address, "emturbovid.com")) &&
            TurboVipPath.IsMatch(address.AbsolutePath)) return address.Host.EndsWith("emturbovid.com", StringComparison.OrdinalIgnoreCase)
                ? "emturbovid.com" : "turboviplay.com";
        if (IsPostVideoAddress(address, "trendyporn.com") && TrendyPath.IsMatch(address.AbsolutePath)) return "trendyporn.com";
        if (IsPostVideoAddress(address, "tmz.com") && TmzPath.IsMatch(address.AbsolutePath)) return "tmz.com";
        if (IsPostVideoAddress(address, TnaFlix) && TnaPath.IsMatch(address.AbsolutePath)) return TnaFlix;
        if (IsPostVideoAddress(address, "tokyvideo.com") && TokyVideoPath.IsMatch(address.AbsolutePath)) return "tokyvideo.com";
        if (IsPostVideoAddress(address, "tookapic.com") && TookapicPath.IsMatch(address.AbsolutePath)) return "tookapic.com";
        if (IsPostVideoAddress(address, "tranny.one") && TrannyOnePath.IsMatch(address.AbsolutePath)) return "tranny.one";
        if (IsPostVideoAddress(address, "trannytube.tv") && TrannyTubePath.IsMatch(address.AbsolutePath)) return "trannytube.tv";
        return null;
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadTThirdMedia(Uri source, string provider, CancellationToken token, SavedAccount account = null)
    {
        if (provider == Tube8) return await ReadTube8(source, account, token);
        if (provider == Upload18) return await ReadUpload18(source, token);
        if (UVideoRuleFor(source) != null)
        {
            var (publication, video, name, _) = await ReadUVideo(source, provider, token);
            return (publication, video, name);
        }
        var address = JPublicAddress(source);
        if (provider == TnaFlix && source.AbsolutePath == "/embedding_player/embedding_feed.php")
        {
            string key = HttpUtility.ParseQueryString(source.Query)["viewkey"];
            if (key == null || !Regex.IsMatch(key, @"\A[a-z0-9]{1,64}\z", RegexOptions.IgnoreCase)) return default;
            address = new Uri("https://www.tnaflix.com/view_video.php?viewkey=" + key);
        }
        if (provider == "trendyporn.com" && address.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase))
            address = new Uri("https://www.trendyporn.com/video/-" + TrendyPath.Match(address.AbsolutePath).Groups["id"].Value + ".html");
        var (page, html) = await ReadPublicVideoPost(address, provider, token);
        if (html == null || ShareChallenge.IsMatch(html)) return default;
        string title = EGalleryTitle(page, html);
        if (provider is "turboviplay.com" or "emturbovid.com")
        {
            var playlist = ReadMediaLink(page, FilePageValue(TurboVipPlaylist, html));
            if (IsPublishedFileDelivery(playlist) && IsPlaylist(playlist)) return (page, playlist, title);
        }
        bool pictures = provider == "tookapic.com";
        var listed = SMediaCandidates(page, html, pictures, false).OrderByDescending(item => item.Height).Select(item => item.Address);
        Uri asset = null;
        foreach (Match match in SMediaTag.Matches(html))
        {
            var attrs = match.Groups["value"].Value;
            if (provider == "tmz.com" && ReadHtmlAttribute(attrs, "name").Equals("VideoURL", StringComparison.OrdinalIgnoreCase))
                asset = ReadMediaLink(page, ReadHtmlAttribute(attrs, "content"));
            else if (pictures && ReadHtmlAttribute(attrs, "class").IndexOf("zoom-in", StringComparison.OrdinalIgnoreCase) >= 0)
                asset = ReadHtmlAttribute(attrs, "data-src").Split('|').Reverse().Select(value => ReadMediaLink(page, value))
                    .FirstOrDefault(value => IsSMediaDelivery(value, true, false));
            if (IsPublishedFileDelivery(asset)) break;
        }
        asset ??= listed.FirstOrDefault();
        if (asset == null && provider == TnaFlix)
        {
            string id = FilePageValue(TnaId, page.AbsolutePath);
            if (id.Length > 0)
            {
                var player = new Uri("https://www.tnaflix.com/ajax/video-player/" + id);
                using var request = new HttpRequestMessage(HttpMethod.Get, player);
                request.Headers.Referrer = page;
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                using var response = await SendForHeaders(request, token);
                if (response.IsSuccessStatusCode)
                {
                    string result = await ReadText(response.Content, token);
                    asset = SMediaCandidates(player, result, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
                }
            }
        }
        return (page, asset, title);
    }

    private static string TThirdFileProvider(Uri source)
    {
        if ((IsPostVideoAddress(source, "top4top.io") || IsPostVideoAddress(source, "top4top.net")) && Top4topPath.IsMatch(source.AbsolutePath)) return "top4top.io";
        if (IsPostVideoAddress(source, "toplik.pl") && ToplikPath.IsMatch(source.AbsolutePath)) return "toplik.pl";
        if (!IsPostVideoAddress(source, "titulky.com") || source.AbsolutePath != "/idown.php") return null;
        var query = HttpUtility.ParseQueryString(source.Query);
        return SaveTvId.IsMatch(query["titulky"] ?? "") && SaveTvId.IsMatch(query["R"] ?? "") ? "titulky.com" : null;
    }

    private async Task<(Uri Page, Uri Media, string Title, long? Size)> ReadTThirdFile(Uri source, string provider, CancellationToken token)
    {
        var address = JPublicAddress(source);
        if (provider == "top4top.io") address = new UriBuilder(address) { Host = provider }.Uri;
        if (provider == "trendyporn.com" && address.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase))
            address = new Uri("https://www.trendyporn.com/video/-" + TrendyPath.Match(address.AbsolutePath).Groups["id"].Value + ".html");
        var (page, html) = await ReadPublicVideoPost(address, provider, token);
        if (html == null) return default;
        if (provider == "top4top.io")
        {
            var direct = ReadMediaLink(page, FilePageValue(TTop4topFile, html));
            string name = FilePageValue(Top4topPath, page.AbsolutePath);
            int separator = name.LastIndexOf('-');
            if (separator > 0) name = name.Substring(0, separator) + "." + name.Substring(separator + 1);
            return (page, direct, name, null);
        }
        if (provider == "titulky.com")
        {
            var direct = SPageLinks(page, html).FirstOrDefault(link => IsPostVideoAddress(link, provider) &&
                link.AbsolutePath == "/idown.php" && SaveTvId.IsMatch(HttpUtility.ParseQueryString(link.Query)["id"] ?? ""));
            return (page, direct, HttpUtility.ParseQueryString(page.Query)["titulky"] + ".srt", null);
        }
        string title = FilePageValue(ToplikPath, page.AbsolutePath);
        if (title.Length == 0) title = EGalleryTitle(page, html);
        var target = AlphaEpisodeAnchors.Matches(html).Cast<Match>().Where(anchor =>
            ReadHtmlAttribute(anchor.Groups["attributes"].Value, "download").Length > 0 ||
            anchor.Groups["label"].Value.IndexOf("Pobierz", StringComparison.OrdinalIgnoreCase) >= 0)
            .Select(anchor => ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href")))
            .FirstOrDefault(link => IsPublishedFileDelivery(link) && link != page);
        target ??= SMediaCandidates(page, html, false, false).Select(item => item.Address)
            .FirstOrDefault(link => HttpUtility.ParseQueryString(link.Query)["preview"] != "1");
        return (page, target, Uri.UnescapeDataString(title), ReadPublishedSize(FilePageValue(TToplikSize, html)));
    }

    private async Task<Package> DiscoverTThirdAsset(Uri source, string destination, CancellationToken token, SavedAccount account = null)
    {
        if (account != null && (account.Provider != Tube8 || !IsTube8Source(source))) return null;
        string fileProvider = TThirdFileProvider(source);
        var package = new Package { Source = source, Destination = destination };
        if (fileProvider != null)
        {
            var (page, media, title, size) = await ReadTThirdFile(source, fileProvider, token);
            if (page == null || media == null && RequestBrowserLink == null) return null;
            package.Name = FileNames.Safe(title);
            AddEGalleryFile(package, JPublicAddress(source), title, size);
            if (fileProvider is "toplik.pl" or "titulky.com")
                package.Files[0].HttpPolicy = new SavedHttpPolicy(fileProvider == "toplik.pl", false, 0, MaximumChunks: 1);
            return package;
        }
        string provider = TThirdMediaProvider(source);
        if (provider == null) return null;
        var (publication, asset, name) = await ReadTThirdMedia(source, provider, token, account);
        if (!IsPublishedFileDelivery(asset)) return null;
        if (IsPlaylist(asset))
        {
            package = await DiscoverHlsPackage(JPublicAddress(source), asset, name, destination, token, publication,
                provider == Upload18 ? Upload18PlaylistHeaders(publication, asset) : null);
            if (package == null) return null;
        }
        else
        {
            package.Name = name;
            string ext = FileNames.Extension(asset.AbsolutePath);
            if (ext.Length == 0) ext = provider == "tookapic.com" ? ".jpg" : ".mp4";
            AddEGalleryFile(package, JPublicAddress(source), name + ext);
        }
        package.Account = account;
        foreach (var file in package.Files) BindFileToAccount(file, account);
        return package;
    }

    private async Task<HttpResponseMessage> OpenTThirdAsset(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        if (file.FileAccount?.Matches(account) == false) throw new IOException("Select the saved account for this download.");
        if (IsTube8Source(file.Url) && file.RequiresAccount && account is not { Enabled: true, Provider: Tube8 })
            throw new IOException("Select the enabled Tube8 account for this download.");
        string fileProvider = TThirdFileProvider(file.Url);
        Uri page, media;
        if (fileProvider != null)
        {
            (page, media, _, _) = await ReadTThirdFile(file.Url, fileProvider, token);
            if (media == null && allowBrowser && RequestBrowserLink != null)
            {
                var (selected, _) = await RequestBrowserLink(file.Url, token);
                if (IsPublishedFileDelivery(selected) && selected != file.Url) media = selected;
            }
        }
        else (page, media, _) = await ReadTThirdMedia(file.Url, TThirdMediaProvider(file.Url), token, account);
        if (!IsPublishedFileDelivery(media) || IsPlaylist(media)) throw new IOException("The provider did not renew this download.");
        return await OpenKFileDelivery(file, media, fileProvider == "titulky.com" ? (_, _) => { } : range, token, page ?? file.Url);
    }

    private async Task<IReadOnlyList<Package>> DiscoverTPublication(Uri source, string destination, CancellationToken token)
    {
        string site = IsPostVideoAddress(source, "tistory.com") && TistoryPath.IsMatch(source.AbsolutePath) ? "tistory.com" :
            IsPostVideoAddress(source, "topdocumentaryfilms.com") && DocumentaryPath.IsMatch(source.AbsolutePath) ? "topdocumentaryfilms.com" :
            IsPostVideoAddress(source, "topky.sk") && TopkyPath.IsMatch(source.AbsolutePath) ? "topky.sk" :
            IsPostVideoAddress(source, "zoznam.sk") && TopkyPath.IsMatch(source.AbsolutePath) ? "zoznam.sk" : null;
        if (site == null) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), site, token);
        if (html == null) return null;
        string title = EGalleryTitle(page, html);
        if (site == "tistory.com")
        {
            var package = new Package { Source = source, Destination = destination, Name = title };
            var seen = new HashSet<Uri>();
            foreach (Match block in TistoryBlock.Matches(html))
                foreach (Match img in ThingLinks.Matches(block.Groups["markup"].Value))
                {
                    string attrs = img.Groups["attrs"].Value;
                    string original = ReadHtmlAttribute(attrs, "data-origin-src");
                    var image = ReadMediaLink(page, original.Length == 0 ? ReadHtmlAttribute(attrs, "src") : original);
                    if (!IsPublishedFileDelivery(image) || !seen.Add(image)) continue;
                    string ext = FileNames.Extension(image.AbsolutePath).ToLowerInvariant();
                    if (ext is not (".png" or ".webp" or ".jpeg" or ".jpg" or ".gif")) ext = ".jpg";
                    AddEGalleryFile(package, image, title + " - " + seen.Count + ext);
                }
            return package.Files.Count > 0 ? new[] { package } : null;
        }

        var media = new HashSet<Uri>();
        foreach (Match tag in SMediaTag.Matches(html))
        {
            string attrs = tag.Groups["value"].Value;
            string embed = ReadHtmlAttribute(attrs, "itemprop") == "embedUrl" ? ReadHtmlAttribute(attrs, "content") :
                tag.Groups["kind"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase) ? ReadHtmlAttribute(attrs, "src") :
                ReadHtmlAttribute(attrs, "data-instgrm-permalink");
            var target = ReadMediaLink(page, embed);
            if (IsPublicRelayTarget(target, site)) media.Add(target);
        }
        var own = new Package { Source = source, Destination = destination, Name = title };
        var results = new List<Package>();
        if (site != "topdocumentaryfilms.com")
        {
            var addresses = SMediaCandidates(page, html, true, true).Select(item => item.Address).Concat(
                TTopkyPublicClip.Matches(html).Cast<Match>().Select(match => ReadMediaLink(page, match.Groups["value"].Value)));
            foreach (var address in addresses.Where(IsPublishedFileDelivery).Distinct())
            {
                if (IsPlaylist(address))
                {
                    if (await DiscoverHlsPackage(address, address, title, destination, token, page) is { } stream) results.Add(stream);
                }
                else AddEGalleryFile(own, address, title + " - " + (own.Files.Count + 1) + FileNames.Extension(address.AbsolutePath));
            }
            if (own.Files.Count > 0) results.Add(own);
        }
        if (media.Count > 0) results.AddRange(await DiscoverBundleTargets(media, destination, token));
        return results;
    }

    private async Task<DownloadFile> ResolveQueuedTThirdAsset(DownloadFile saved, Uri source, string destination, CancellationToken token,
        SavedAccount account = null)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != Tube8 ||
            saved.Dash != null || saved.Hds != null) return null;
        bool IsItem(Uri address)
        {
            string site = TThirdFileProvider(address) ?? TThirdMediaProvider(address);
            return site != null && (site == saved.EngineHost || site.Replace(".", "") == saved.EngineHost ||
                saved.EngineHost == "turboviplaycom" && site == "emturbovid.com");
        }
        var page = IsItem(saved.Url) ? saved.Url : IsItem(source) ? source : null;
        bool upload18 = saved.EngineHost is "upload18to" or Upload18;
        if (upload18)
        {
            var pages = ReadQueuedStreamPages(saved, source, IsItem)
                .Concat(ReadQueuedDescriptorPages(saved, IsItem))
                .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
            if (pages.Length != 1) return null;
            page = pages[0].First();
        }
        if (page == null) return null;
        var package = await DiscoverTThirdAsset(page, destination, token, account);
        if (upload18 && saved.Hls == null && TryRestoreRetainedHls(saved, package, out var restored)) return restored;
        if (package?.Files.Any(file => file.Hls != null) == true) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null) return null;
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancel) => OpenTThirdAsset(file, account, range, cancel, allowBrowser: false), token,
            !IsItem(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedTPublication(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || source == null || !IsPublishedFileDelivery(saved.Url)) return null;
        var packages = await DiscoverTPublication(source, destination, token);
        return await MatchQueuedSCollection(saved, source, packages, probeDirect: saved.EngineHost == "tistorycom", token);
    }
}

