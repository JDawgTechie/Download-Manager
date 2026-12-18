using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string TheFilesLocker = "thefileslocker.com";
    internal const string TheUserCloud = "theuser.cloud";
    internal const string TheyAreHuge = "theyarehuge.com";
    internal const string ThisVid = "thisvid.com";
    internal const string ThotHub = "thothub.org";
    private const string ThotPorn = "thotporn.tv";
    private const string ThreeADisk = "3adisk.com";
    private const string Ti1ca = "ti1ca.com";
    private static readonly Regex ThinfiPath = Route(@"/[a-z0-9]{1,100}");
    private static readonly Regex ThingPath = Route(@"/(?<kind>thing|make):(?<id>[0-9]{1,16})(?:/files)?");
    private static readonly Regex ThingListing = Route(@"/(?:groups/[a-z0-9_-]+(?:/(?:things|about))?|[a-z0-9_-]+/(?:about|designs|collections(?:/[^/]+)?|makes|likes|things))");
    private static readonly Regex ThingFilePath = Route(@"/(?:download:[0-9]+|thing:[0-9]+/zip)");
    private static readonly Regex ThisAlbum = Route(@"/albums/(?<value>(?!most-popular(?:/|$))[a-z0-9-]+)");
    private static readonly Regex ThisPlaylistVideo = Route(@"/playlist/[0-9]+/videos?/(?<value>[a-z0-9_-]+)");
    private static readonly Regex ThisAlbumAsset = new(@"\A/contents/albums/main/(?<size>[0-9]+x[0-9]+)/(?<item>[0-9]+/[0-9]+/[0-9]+)\.jpg$", RegexOptions.IgnoreCase);
    private static readonly Regex ThisAlbumMain = new("""
        \bclass\s*=\s*["'][^"']*\bphoto-holder\b[^"']*["'][^>]*>\s*<img\b(?<attrs>[^>]*)>
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ThotPornPost = Route(@"/[a-z0-9_-]+/(?<kind>photo|video)/[0-9]+");
    private static readonly Regex ThotPornPhoto = new("""
        \bclass\s*=\s*["'][^"']*\bactor-detail-image\b[^"']*["'][^>]*>\s*<img\b(?<attrs>[^>]*)>
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ThreeADiskPath = Route(@"/down_[0-9]+\.shtml");
    private static readonly Regex ThreeADiskName = new("""
        \bclass\s*=\s*["']downtb["'][^>]*\btitle\s*=\s*["'](?<value>[^"']+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DiskQuoted = new("""
        ["'](?<value>(?:https?://(?:www\.)?3adisk\.com)?/mypane\.aspx\?[^"'<>]+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Ti1caFile = Route(@"/[a-z0-9]+-(?<value>[^/]+)\.html");
    private static readonly Regex Ti1caAlbum = Route(@"/Album-(?<value>[^/]+)");
    private static readonly Regex Ti1caDownload = new("""
        ["'](?<value>(?:https://[^/"']+)?/get/[^"'<>]+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Ti1caName = new("""
        \btitle\s*=\s*["']Téléchargez\s*(?<value>[^"']+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ThingLinks = new("""
        <(?:img|source|link|a)\b(?<attrs>[^>]*)>
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsThinfiLink(Uri source) => IsPostVideoAddress(source, "thinfi.com") && ThinfiPath.IsMatch(source.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverThinfi(Uri source, string destination, CancellationToken token,
        bool allowPrompt = true, string savedPassword = null)
    {
        if (!IsThinfiLink(source)) return null;
        var origin = new Uri("https://" + source.Host + "/");
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, JPublicAddress(source), jar, token, siteName: "Thinfi");
        if (!allowPrompt && (!IsThinfiLink(page) ||
            !string.Equals(page.AbsolutePath.TrimEnd('/'), source.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal))) return null;
        var (endpoint, fields) = ReadRegionalForm(origin, page, html, (_, body) => HasPublishedFormField(body, "password"));
        Uri target = null;
        if (endpoint != null)
        {
            string password = savedPassword;
            if (password == null && allowPrompt && RequestPastePassword != null)
                password = await RequestPastePassword("Thinfi link", token);
            if (password == null && !allowPrompt) return null;
            if (string.IsNullOrEmpty(password)) throw new IOException("Enter the password for this Thinfi link.");
            fields["password"] = password;
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(fields) };
            request.Headers.Referrer = page;
            if (jar.GetCookieHeader(endpoint) is { Length: > 0 } cookie) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                target = new Uri(endpoint, location);
            else if (response.IsSuccessStatusCode) html = await ReadText(response.Content, token);
        }
        if (target == null)
        {
            foreach (Match tag in SMediaTag.Matches(html))
            {
                if (!tag.Groups["kind"].Value.Equals("meta", StringComparison.OrdinalIgnoreCase)) continue;
                var attrs = tag.Groups["value"].Value;
                if (!ReadHtmlAttribute(attrs, "http-equiv").Equals("refresh", StringComparison.OrdinalIgnoreCase)) continue;
                string refresh = ReadHtmlAttribute(attrs, "content");
                var route = Regex.Match(refresh, """;\s*url\s*=\s*(?<target>.+)\z""", RegexOptions.IgnoreCase);
                if (route.Success) target = ReadMediaLink(page, route.Groups["target"].Value.Trim(' ', '"', '\''));
                if (target != null) break;
            }
        }
        return IsPublicRelayTarget(target, "thinfi.com") ? await DiscoverBundleTargets(new[] { target }, destination, token) : null;
    }

    private static bool ThingPublicAsset(Uri address)
    {
        if (!IsPublishedFileDelivery(address)) return false;
        if (IsPostVideoAddress(address, "thingiverse.com") && ThingFilePath.IsMatch(address.AbsolutePath)) return true;
        if (!IsPostVideoAddress(address, "thingiverse.com") && !IsPostVideoAddress(address, "thingiverse-production-new.s3.amazonaws.com") &&
            !IsPostVideoAddress(address, "thingiverse-production.s3.amazonaws.com")) return false;
        return FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".stl" or ".3mf" or ".obj" or ".step" or ".stp" or
            ".zip" or ".scad" or ".gcode" or ".amf" or ".jpg" or ".jpeg" or ".png" or ".webp";
    }

    private async Task<IReadOnlyList<Package>> DiscoverThingiverse(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "thingiverse.com")) return null;
        var route = ThingPath.Match(source.AbsolutePath);
        if (!route.Success && (!expand || !ThingListing.IsMatch(source.AbsolutePath))) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), "thingiverse.com", token);
        if (html == null) return null;
        if (route.Success && route.Groups["kind"].Value == "thing")
        {
            var resolvedModel = ThingPath.Match(page.AbsolutePath);
            if (resolvedModel.Groups["kind"].Value != "thing" ||
                resolvedModel.Groups["id"].Value != route.Groups["id"].Value) return null;
        }
        var state = ReadTNextState(html);
        var rows = state == null ? Array.Empty<Dictionary<string, object>>() : IJsonObjects(state).ToArray();
        var links = SPageLinks(page, html).Concat(rows.Select(row => ReadMediaLink(page,
            Get(row, "public_url") ?? Get(row, "download_url") ?? Get(row, "url")))).Where(link => link != null).Distinct().ToArray();
        if (!route.Success || route.Groups["kind"].Value.Equals("make", StringComparison.OrdinalIgnoreCase))
        {
            return await DiscoverBundleTargets(links.Where(link => IsPostVideoAddress(link, "thingiverse.com") &&
                ThingPath.Match(link.AbsolutePath) is { Success: true } child && child.Groups["kind"].Value == "thing"),
                destination, token);
        }

        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        var emitted = new HashSet<Uri>();
        string thingId = route.Groups["id"].Value;
        foreach (var thing in rows.Where(row => (Get(row, "id") ?? Get(row, "thing_id")) == thingId))
        {
            var archive = Map(thing, "zip_data") ?? Map(thing, "zipData");
            foreach (var asset in AlfafileRows(archive, "files").Concat(AlfafileRows(archive, "images")))
            {
                var address = ReadMediaLink(page, Get(asset, "url") ?? Get(asset, "download_url"));
                string name = Get(asset, "name") ?? Get(asset, "file_name");
                if (!ThingPublicAsset(address) || string.IsNullOrWhiteSpace(name) || !emitted.Add(address)) continue;
                AddEGalleryFile(package, address, name, Number(asset, "size"));
            }
        }
        foreach (var link in links.Where(ThingPublicAsset))
        {
            var fileRoute = ThingPath.Match(link.AbsolutePath.Replace("/zip", ""));
            if (fileRoute.Success && fileRoute.Groups["id"].Value != thingId) continue;
            if (!emitted.Add(link)) continue;
            string name = Uri.UnescapeDataString(link.Segments.Last().TrimEnd('/'));
            if (name == "zip") name = package.Name + ".zip";
            if (name.StartsWith("download:", StringComparison.OrdinalIgnoreCase))
            {
                var match = AlphaEpisodeAnchors.Matches(html).Cast<Match>()
                    .FirstOrDefault(anchor => ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href")) == link);
                string label = match == null ? null : WebUtility.HtmlDecode(AlphaMarkupTags.Replace(match.Groups["label"].Value, "")).Trim();
                if (!string.IsNullOrWhiteSpace(label)) name = label;
                else name = "Thingiverse file " + name.Substring(9);
            }
            AddEGalleryFile(package, link, name);
        }
        return package.Files.Count > 0 ? new[] { package } : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverThisVidCollection(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, ThisVid) || account != null && account.Provider != ThisVid) return null;
        if (ThisPlaylistVideo.IsMatch(source.AbsolutePath))
        {
            var video = new UriBuilder(JPublicAddress(source)) { Path = "/videos/" + FilePageValue(ThisPlaylistVideo, source.AbsolutePath) + "/" }.Uri;
            return await DiscoverKvsPublicSite(video, destination, account, true, token);
        }
        if (!ThisAlbum.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), ThisVid, token);
        if (html == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        var main = ReadMediaLink(page, ReadHtmlAttribute(ThisAlbumMain.Match(html).Groups["attrs"].Value, "src"));
        string resolution = main != null && main.Host == "media.thisvid.com" ?
            ThisAlbumAsset.Match(main.AbsolutePath).Groups["size"].Value : "";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match tag in ThingLinks.Matches(html))
        {
            var attrs = tag.Groups["attrs"].Value;
            var image = ReadMediaLink(page, ReadHtmlAttribute(attrs, "src"));
            if (image == null || !IsPublishedFileDelivery(image) || image.Host != "media.thisvid.com") continue;
            var match = ThisAlbumAsset.Match(image.AbsolutePath);
            if (!match.Success || !seen.Add(match.Groups["item"].Value)) continue;
            if (resolution.Length != 0)
                image = new UriBuilder(image) { Path = "/contents/albums/main/" + resolution + "/" + match.Groups["item"].Value + ".jpg" }.Uri;
            AddEGalleryFile(package, image, package.Name + "_" + seen.Count + ".jpg");
        }
        return package.Files.Count > 0 ? new[] { package } : null;
    }

    private static string TArchiveHost(Uri source)
    {
        if (IsPostVideoAddress(source, ThreeADisk) && ThreeADiskPath.IsMatch(source.AbsolutePath)) return ThreeADisk;
        if (IsPostVideoAddress(source, Ti1ca) && Ti1caFile.IsMatch(source.AbsolutePath)) return Ti1ca;
        if (IsPostVideoAddress(source, ThotPorn) && ThotPornPost.IsMatch(source.AbsolutePath)) return ThotPorn;
        return null;
    }

    private async Task<(Uri Page, Uri Asset, string Name)> ReadTArchivePage(Uri source, string site, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), site, token);
        if (html == null) return default;
        if (site == ThreeADisk)
        {
            string filename = FilePageValue(ThreeADiskName, html);
            var asset = ReadMediaLink(page, FilePageValue(DiskQuoted, html));
            if (IsPostVideoAddress(asset, ThreeADisk)) asset = JPublicAddress(asset);
            return (page, IsPostVideoAddress(asset, ThreeADisk) ? asset : null,
                filename.Length > 0 ? filename : EGalleryTitle(page, html));
        }
        if (site == Ti1ca)
        {
            string filename = FilePageValue(Ti1caName, html);
            if (filename.Length == 0 || filename.EndsWith("...", StringComparison.Ordinal))
                filename = Uri.UnescapeDataString(FilePageValue(Ti1caFile, source.AbsolutePath)).Replace('-', ' ');
            return (page, ReadMediaLink(page, FilePageValue(Ti1caDownload, html)), filename);
        }
        bool photo = ThotPornPost.Match(source.AbsolutePath).Groups["kind"].Value.Equals("photo", StringComparison.OrdinalIgnoreCase);
        var primary = photo ? ReadMediaLink(page, ReadHtmlAttribute(ThotPornPhoto.Match(html).Groups["attrs"].Value, "src")) : null;
        return (page, primary ?? SMediaCandidates(page, html, photo, false).OrderByDescending(item => item.Height).FirstOrDefault().Address,
            EGalleryTitle(page, html));
    }

    private async Task<Package> DiscoverTArchivePage(Uri source, string destination, bool expand, CancellationToken token)
    {
        string site = TArchiveHost(source);
        if (site == null)
        {
            if (!expand || !IsPostVideoAddress(source, Ti1ca) || !Ti1caAlbum.IsMatch(source.AbsolutePath)) return null;
            var (publication, html) = await ReadPublicVideoPost(JPublicAddress(source), Ti1ca, token);
            if (html == null) return null;
            var album = new Package { Source = source, Destination = destination, Name = EGalleryTitle(publication, html) };
            foreach (var address in SPageLinks(publication, html).Where(link => TArchiveHost(link) == Ti1ca)
                .Select(JPublicAddress).Distinct())
            {
                var (_, media, name) = await ReadTArchivePage(address, Ti1ca, token);
                if (IsPublishedFileDelivery(media)) AddEGalleryFile(album, address, name);
            }
            return album.Files.Count > 0 ? album : null;
        }
        var (page, asset, title) = await ReadTArchivePage(source, site, token);
        if (!IsPublishedFileDelivery(asset)) return null;
        if (site == ThotPorn && IsPlaylist(asset)) return await DiscoverHlsPackage(page, asset, title, destination, token, page);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title) };
        string ext = FileNames.Extension(asset.AbsolutePath);
        if (site == ThotPorn && ext.Length > 0 && !title.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) title += ext;
        AddEGalleryFile(package, JPublicAddress(source), title);
        if (site == ThreeADisk) package.Files[0].HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumChunks: 1, ProbeRanges: false);
        return package;
    }

    private async Task<HttpResponseMessage> OpenTArchiveFile(DownloadFile file, string site, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var (page, asset, _) = await ReadTArchivePage(file.Url, site, token);
        if (!IsPublishedFileDelivery(asset) || IsPlaylist(asset)) throw new IOException("The file site did not renew this download.");
        return await OpenKFileDelivery(file, asset, site == ThreeADisk ? (_, _) => { } : range, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedTArchive(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null || saved.Hds != null) return null;
        string site = saved.EngineHost switch { "thotporntv" => ThotPorn, "threeadiskcom" => ThreeADisk, _ => Ti1ca };
        var page = TArchiveHost(saved.Url) == site ? saved.Url : TArchiveHost(source) == site ? source : null;
        if (page == null) return null;
        var package = await DiscoverTArchivePage(page, destination, false, token);
        if (package?.Files.Any(file => file.Hls != null) == true) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null) return null;
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), (file, range, cancel) =>
            OpenTArchiveFile(file, site, range, cancel), token,
            TArchiveHost(saved.Url) != site && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedTCollection(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || !IsPublishedFileDelivery(saved.Url)) return null;
        bool thinfi = saved.EngineHost == "thinficom";
        string password = null;
        if (thinfi)
        {
            var pages = ReadQueuedStreamPages(saved, source, IsThinfiLink)
                .Concat(ReadQueuedDescriptorPages(saved, IsThinfiLink))
                .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
            if (pages.Length != 1) return null;
            source = pages[0].First();
            var passwords = new[] { Get(ReadQueuedProperties(saved), "pass"), Get(ReadProviderJsonObject(saved.EngineLink), "pass") }
                .Where(value => value is { Length: > 0 and <= 4096 }).Distinct(StringComparer.Ordinal).ToArray();
            if (passwords.Length > 1) return null;
            password = passwords.FirstOrDefault();
        }
        else
        {
            bool IsModel(Uri address) => IsPostVideoAddress(address, "thingiverse.com") && ThingPath.IsMatch(address.AbsolutePath);
            var retained = ReadQueuedStreamPages(saved, source, IsModel)
                .Concat(ReadQueuedDescriptorPages(saved, IsModel))
                .GroupBy(address =>
                {
                    var route = ThingPath.Match(address.AbsolutePath);
                    return (route.Groups["kind"].Value, route.Groups["id"].Value);
                }).Take(2).ToArray();
            if (retained.Length > 1) return null;
            if (retained.Length == 1) source = retained[0].First();
            else if (!IsPostVideoAddress(source, "thingiverse.com")) return null;
        }
        if (source == null) return null;
        var packages = thinfi ? await DiscoverThinfi(source, destination, token, allowPrompt: false, savedPassword: password) :
            await DiscoverThingiverse(source, destination, true, token);
        return await MatchQueuedSCollection(saved, source, packages, probeDirect: !thinfi, token);
    }

    private async Task<DownloadFile> ResolveQueuedThisVidCollection(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != ThisVid ||
            !IsPostVideoAddress(source, ThisVid) || !IsPublishedFileDelivery(saved.Url)) return null;
        if (IsPostVideoAddress(saved.Url, ThisVid) && IsPublicKvsMemberPath(saved.Url, ThisVid))
            return await ResolveQueuedPublicKvs(saved, source, destination, token, account);
        var packages = await DiscoverThisVidCollection(source, destination, account, token);
        return await MatchQueuedSCollection(saved, source, packages, probeDirect: true, token);
    }
}

