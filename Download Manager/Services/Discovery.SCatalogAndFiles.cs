using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml;
using System.Xml.Linq;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string SlideShare = "slideshare.net";
    internal const string Sketchfab = "sketchfab.com";
    private const string SlidesLive = "slideslive.com";
    private const string Softpedia = "softpedia.com";
    private const string Sledujteto = "sledujteto.cz";
    private const string Snipboard = "snipboard.io";
    private static readonly Uri SlideShareWeb = new("https://www.slideshare.net/");
    private static readonly Uri SketchfabApi = new("https://api.sketchfab.com/v3/");
    private static readonly Regex SlideSharePath = Route(@"/(?:slideshow/[a-z0-9-]+/[0-9]+|(?:[a-z0-9_-]+/)?[a-z0-9_-]+)");
    private static readonly Regex SlideShareEmbed = Route(@"/slideshow/embed_code/(?:key/)?[a-z0-9_-]+");
    private static readonly Regex SlidesLivePath = Route(@"/(?<value>[0-9]+)(?:/[a-z0-9_-]+)?");
    private static readonly Regex SlidesLiveTags = new(@"^#?EXT-SL-VOD-(?<key>[A-Z-]+):(?<value>[^\r\n]+)", RegexOptions.Multiline);
    private static readonly Regex SlideName = new(@"\A[a-zA-Z0-9_.-]{1,240}\z");
    private static readonly Regex SketchfabPath = Route(@"/(?:3d-models/[a-z0-9-]+-(?<value>[a-f0-9]{32})|models/(?<value>[a-f0-9]{32})/embed)");
    private static readonly Regex SledujtetoPath = Route(@"/file/(?<value>[0-9]+)/[a-z0-9_-]+\.html");
    private static readonly Regex SledujtetoServer = new("""\binit\(\s*(?<id>[0-9]+)\s*,\s*["'](?<value>https?://[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SledujtetoTitleSize = new(@"\s+(?<value>[0-9]+(?:[.,][0-9]+)?\s*(?:KB|MB|GB|TB))\s*$", RegexOptions.IgnoreCase);
    private static readonly Regex SnipboardImage = Route(@"/(?<value>[a-zA-Z0-9]+)\.jpg");
    private static readonly Regex EynyWatch = Route(@"/watch");
    private static readonly Regex SnotrWatch = Route(@"/video/[0-9]+");
    private static readonly Regex SoftpediaPath = Route(@"/(?:get/(?:[^/]+/)+[^/]+\.shtml|progDownload/[^/]+-download-[0-9]+\.s?html)");
    private static readonly Regex SoftpediaDataId = new(@"\bspjs_prog_id\s*=\s*(?<value>[0-9]+)\s*;");
    private static readonly Regex SoftpediaAjaxRoot = new("""\bsp_xaja_root\s*=\s*["'](?<value>[^"']+)["']""");
    private static readonly Regex SoftpediaMirror = new("""["'](?<value>[^"']*dyn-postdownload\.php[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SolarMoviePath = Route(@"/movie/[a-z0-9_-]+-[0-9]+");
    private static readonly Regex SlushePath = Route(@"/galleries/[a-z0-9-]+-[0-9]+\.html");
    private static readonly Regex SmalePath = Route(@"/pics/[0-9]+/[^/]+");
    private static readonly Regex SGalleryTag = new("""<(?<kind>img|a|button)\b(?<value>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly string[] SnrlHosts = { "snurl.com", "snipurl.com", "sn.im", "snipr.com" };
    private static readonly string[] SolarHosts = { "solarmovie.cx", "solarmovie.cr", "solarmovie.one" };
    private static readonly Dictionary<string, Regex> SimpleGalleryRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["erocurves.com"] = Route(@"/[a-z0-9_-]+"),
        ["xxxporn.pics"] = Route(@"/sex/(?![0-9]+(?:/|$))[^/]+(?:/[^/]+)*"),
        ["fapcat.com"] = Route(@"/albums/[0-9]+/[^/]+(?:/[^/]+)*"),
        ["babesource.com"] = Route(@"/galleries/[^/]+-[0-9]+\.html"),
        ["sexygirlspics.com"] = Route(@"/pics/[^/]+(?:/[^/]+)*"),
        ["pichunter.com"] = Route(@"/gallery/[^/]+(?:/[^/]+)*"),
        ["nastypornpics.com"] = Route(@"/pics/[^/]+(?:/[^/]+)*"),
        ["viewgals.com"] = Route(@"/pics/[^/]+(?:/[^/]+)*"),
        ["slushe.com"] = SlushePath,
        ["ashemaletube.com"] = SmalePath
    };

    internal static bool IsSlideShareSource(Uri source) => IsPostVideoAddress(source, SlideShare) &&
        (SlideShareEmbed.IsMatch(source.AbsolutePath) || SlideSharePath.IsMatch(source.AbsolutePath) &&
         !Regex.IsMatch(source.AbsolutePath, @"\A/(?:category|login|signup|search|account|logout)(?:/|$)", RegexOptions.IgnoreCase));

    internal static bool IsSketchfabSource(Uri source) => IsPostVideoAddress(source, Sketchfab) && SketchfabPath.IsMatch(source.AbsolutePath);
    private static bool IsSlidesLiveSource(Uri source) => IsPostVideoAddress(source, SlidesLive) && SlidesLivePath.IsMatch(source.AbsolutePath);
    private static bool IsSoftpediaSource(Uri source) => IsPostVideoAddress(source, Softpedia) && SoftpediaPath.IsMatch(source.AbsolutePath);
    private static bool IsSnipboardSource(Uri source) => (IsPostVideoAddress(source, Snipboard) || IsPostVideoAddress(source, "snag.gy")) &&
        SnipboardImage.IsMatch(source.AbsolutePath);

    private async Task<string> SketchfabToken(SavedAccount account, CancellationToken token)
    {
        string value = account is { Enabled: true, Provider: Sketchfab } ? account.Secret()?.Trim() : null;
        if (value?.StartsWith("OAuth ", StringComparison.OrdinalIgnoreCase) == true && value.Contains("|"))
            return await CloudShareToken(account, token);
        if (value?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true) value = value.Substring(7).Trim();
        if (value?.StartsWith("{", StringComparison.Ordinal) == true) value = Get(ReadProviderJsonObject(value), "access_token");
        if (!ValidPortalToken(value)) throw new IOException("Enter an authorized Sketchfab access token.");
        return value;
    }

    private async Task CheckSketchfabAccount(SavedAccount account, CancellationToken token)
    {
        var info = await ReadSProviderJson(new Uri(SketchfabApi, "me"), token, await SketchfabToken(account, token)) as Dictionary<string, object>;
        if (string.IsNullOrWhiteSpace(Get(info, "username"))) throw new IOException("Sketchfab did not confirm the authorized account.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Package> DiscoverSketchfab(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsSketchfabSource(source)) return null;
        if (account == null)
        {
            if (RequestBrowserLink == null) return null;
            var (address, _) = await RequestBrowserLink(JPublicAddress(source), token);
            if (!IsPublishedFileDelivery(address) || IsSketchfabSource(address)) return null;
            return await DiscoverHttpAttachment(source, address, destination, token, IsPublishedFileDelivery, getOnUnsupportedHead: true,
                allowInline: true);
        }

        string id = FilePageValue(SketchfabPath, source.AbsolutePath);
        string bearer = await SketchfabToken(account, token);
        var model = await ReadSProviderJson(new Uri(SketchfabApi, "models/" + id), token, bearer) as Dictionary<string, object>;
        if (model == null) return null;

        var downloads = await ReadSProviderJson(new Uri(SketchfabApi, $"models/{id}/download"), token, bearer) as Dictionary<string, object>;
        string title = FileNames.Safe(Get(model, "name") ?? id);
        string creator = Get(Map(model, "user"), "username");
        string license = Get(Map(model, "license"), "label");
        string attribution = string.Join(" · ", new[] { "Sketchfab", creator, license }.Where(value => !string.IsNullOrWhiteSpace(value)));
        var package = new Package { Source = source, Destination = destination, Name = $"{title} ({attribution})", Account = account };
        foreach (string format in new[] { "gltf", "glb", "usdz" })
        {
            var entry = Map(downloads, format);
            if (!IsPublishedFileDelivery(ReadMediaLink(SketchfabApi, Get(entry, "url")))) continue;
            string extension = format == "gltf" ? ".zip" : "." + format;
            AddEGalleryFile(package, new UriBuilder(JPublicAddress(source)) { Fragment = "format-" + format }.Uri, title + extension, Number(entry, "size"));
            BindFileToAccount(package.Files.Last(), account);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenSketchfab(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, Sketchfab);
        string id = FilePageValue(SketchfabPath, file.Url.AbsolutePath);
        string format = file.Url.Fragment;
        if (format is not ("#format-gltf" or "#format-glb" or "#format-usdz"))
            throw new IOException("The saved Sketchfab format is invalid.");
        var data = await ReadSProviderJson(new Uri(SketchfabApi, $"models/{id}/download"), token,
            await SketchfabToken(account, token)) as Dictionary<string, object>;
        var content = Map(data, format.Substring(8));
        var target = ReadMediaLink(SketchfabApi, Get(content, "url"));
        if (target == null || (file.Size.HasValue && Number(content, "size") is long bytes && file.Size != bytes))
            throw new IOException("Sketchfab did not renew the selected model version.");
        return await OpenKFileDelivery(file, target, range, token, new UriBuilder(file.Url) { Fragment = "" }.Uri);
    }

    private async Task<DownloadFile> ResolveQueuedSketchfab(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Sketchfab } || saved.FileAccount?.Matches(account) == false ||
            saved.HasSegmentedMedia) return null;
        var models = ReadQueuedStreamPages(saved, source, IsSketchfabSource)
            .GroupBy(address => FilePageValue(SketchfabPath, address.AbsolutePath), StringComparer.OrdinalIgnoreCase)
            .Take(2).ToArray();
        var page = IsSketchfabSource(saved.Url) ? saved.Url : models.Length == 1 ? models[0].First() : null;
        if (page == null) return null;
        string modelId = FilePageValue(SketchfabPath, page.AbsolutePath);
        var formats = models.Where(model => model.Key.Equals(modelId, StringComparison.OrdinalIgnoreCase)).SelectMany(model => model)
            .Select(address => address.Fragment).Where(value => value is "#format-gltf" or "#format-glb" or "#format-usdz")
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (formats.Length > 1) return null;
        var package = await DiscoverSketchfab(page, destination, account, token);
        var matches = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (formats.Length == 0 || formats[0] == file.Url.Fragment)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder;
        if (current.Size.HasValue && IsSketchfabSource(saved.Url))
            return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        return await ProbeQueuedFile(saved, current, (file, range, cancel) => OpenSketchfab(file, account, range, cancel), token,
            !IsSketchfabSource(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task CheckSlideShare(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, SlideShareWeb, SlideShare);
        if (cookies.Count == 0) throw new IOException("Enter an authorized SlideShare browser session.");
        var (_, html) = await ReadScopedMemberPage(SlideShareWeb, SlideShareWeb, cookies, token, siteName: "SlideShare");
        if (!html.Contains("/logout") && !Regex.IsMatch(html, "\"isLoggedIn\"\\s*:\\s*true", RegexOptions.IgnoreCase))
            throw new IOException("SlideShare did not confirm the browser session.");
        account.EngineStatus = "Signed in";
    }

    private static Uri SlideShareOriginal(Uri page, string html)
    {
        foreach (Match tag in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = tag.Groups["attributes"].Value;
            var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
            if (address == null) continue;
            if (IsPostVideoAddress(address, SlideShare) && address.AbsolutePath.EndsWith("/download", StringComparison.OrdinalIgnoreCase))
                return new Uri(SlideShareWeb, address.PathAndQuery);
            string label = SendspaceText(tag.Groups["label"].Value);
            if (label.StartsWith("Download", StringComparison.OrdinalIgnoreCase) &&
                (ReadHtmlAttribute(attrs, "download").Length != 0 || FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".pdf" or ".ppt" or ".pptx" or ".zip"))
                return address;
        }
        return null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverSlideShare(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsSlideShareSource(source) || account != null && account.Provider != SlideShare) return null;
        var cookies = SCookies(account, SlideShareWeb, SlideShare);
        var (page, html) = await ReadScopedMemberPage(SlideShareWeb, new Uri(SlideShareWeb, source.PathAndQuery), cookies, token, siteName: "SlideShare");
        if (ShareChallenge.IsMatch(html)) return null;
        if (expand && html.IndexOf("profileHeader", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            var packages = new List<Package>();
            var pages = new HashSet<Uri> { page };
            var documents = new HashSet<Uri>();
            for (;;)
            {
                Uri next = null;
                foreach (Match tag in AlphaEpisodeAnchors.Matches(html))
                {
                    string attrs = tag.Groups["attributes"].Value;
                    var target = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                    if (target == null || !IsTakefileOrigin(SlideShareWeb, target)) continue;
                    if (ReadHtmlAttribute(attrs, "rel") == "next" && target.AbsolutePath == page.AbsolutePath) next = target;
                    if (!ReadHtmlAttribute(attrs, "class").Split(' ').Contains("notranslate") || !IsSlideShareSource(target) || !documents.Add(target)) continue;
                    var found = await DiscoverSlideShare(target, destination, account, false, token);
                    if (found != null) packages.AddRange(found);
                }
                if (next == null || !pages.Add(next)) break;
                (page, html) = await ReadScopedMemberPage(SlideShareWeb, next, cookies, token, siteName: "SlideShare");
            }
            return packages;
        }

        string title = EGalleryTitle(page, html);
        var package = new Package { Source = source, Destination = destination, Name = title, Account = account };
        var original = account != null ? SlideShareOriginal(page, html) : null;
        if (original != null)
        {
            string extension = FileNames.Extension(original.AbsolutePath);
            var saved = new UriBuilder(page) { Fragment = "slideshare-original" }.Uri;
            AddEGalleryFile(package, saved, title + (extension.Length == 0 ? ".pdf" : extension));
            BindFileToAccount(package.Files.Last(), account);
        }
        var video = SMediaCandidates(page, html, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
        if (video == null)
        {
            var frame = SMediaTag.Matches(html).Cast<Match>().Where(tag => tag.Groups["kind"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase))
                .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["value"].Value, "src")))
                .FirstOrDefault(address => IsSlideShareSource(address) && SlideShareEmbed.IsMatch(address.AbsolutePath));
            if (frame != null)
            {
                var embed = await ReadScopedMemberPage(SlideShareWeb, new Uri(SlideShareWeb, frame.PathAndQuery), cookies, token, siteName: "SlideShare");
                video = SMediaCandidates(embed.Page, embed.Html, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
                if (video != null) page = embed.Page;
            }
        }
        if (video != null && !IsPlaylist(video))
            AddEGalleryFile(package, new UriBuilder(page) { Fragment = "slideshare-video" }.Uri, title + FileNames.Extension(video.AbsolutePath));

        var seen = new HashSet<Uri>();
        foreach (Match tag in SMediaTag.Matches(html))
        {
            string attrs = tag.Groups["value"].Value;
            if (ReadHtmlAttribute(attrs, "data-testid") != "vertical-slide-image") continue;
            var best = ReadHtmlAttribute(attrs, "srcset").Split(',').Select(value => value.Trim().Split(' '))
                .Select(fields => (Address: ReadMediaLink(page, fields[0]), Width: fields.Length > 1 && int.TryParse(fields.Last().TrimEnd('w'), out int width) ? width : 0))
                .Where(item => IsSDocumentImage(item.Address)).OrderByDescending(item => item.Width).FirstOrDefault().Address;
            best ??= ReadMediaLink(page, ReadHtmlAttribute(attrs, "src"));
            if (!IsSDocumentImage(best) || !seen.Add(best)) continue;
            AddEGalleryFile(package, best, $"{title} - {seen.Count:D3}{FileNames.Extension(best.AbsolutePath)}");
        }
        return package.Files.Count > 0 ? new[] { package } : null;
    }

    private async Task<HttpResponseMessage> OpenSlideShare(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, SlideShare);
        var cookies = SCookies(account, SlideShareWeb, SlideShare);
        bool original = file.Url.Fragment == "#slideshare-original";
        if (original && cookies.Count == 0) throw new IOException("Select the SlideShare account used to add this presentation.");
        var (page, html) = await ReadScopedMemberPage(SlideShareWeb, new Uri(SlideShareWeb, file.Url.PathAndQuery), cookies, token, siteName: "SlideShare");
        var target = original ? SlideShareOriginal(page, html) :
            SMediaCandidates(page, html, false, false).OrderByDescending(asset => asset.Height)
                .FirstOrDefault(asset => !IsPlaylist(asset.Address)).Address;
        if (target == null || ShareChallenge.IsMatch(html)) throw new IOException("SlideShare did not renew the selected item.");
        if (!IsTakefileOrigin(SlideShareWeb, target)) return await OpenKFileDelivery(file, target, range, token, page);

        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        string cookie = cookies.GetCookieHeader(target);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.Referrer = page;
        range(request, target);
        var response = await SendForHeaders(request, token);
        if (response.IsSuccessStatusCode && !IsUnexpectedHtml(response, file)) return response;
        using (response)
        {
            var next = response.Headers.Location is { } location ? ReadMediaLink(target, location.OriginalString) : null;
            if (next == null && response.IsSuccessStatusCode)
                next = SlideShareOriginal(target, await ReadText(response.Content, token));
            if (next == null || next == target) throw new IOException("SlideShare requires another download step in the browser.");
            return await OpenSScopedDelivery(file, SlideShareWeb, next, cookies, range, token);
        }
    }

    private async Task<(Uri Page, Uri SlidesHost, Dictionary<string, string> Player)> ReadSlidesLive(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), SlidesLive, token);
        if (html == null || ShareChallenge.IsMatch(html)) return default;
        string id = FilePageValue(SlidesLivePath, source.AbsolutePath);
        string playerToken = FilePageValue(new Regex("""\bdata-player-token=["'](?<value>[^"']+)["']"""), html);
        string host = FilePageValue(new Regex("""["']slideslive_on_the_fly_resized_slides_host["']\s*:\s*["'](?<value>[^"']+)["']"""), html);
        if (playerToken.Length == 0) return default;
        var origin = new Uri(page.GetLeftPart(UriPartial.Authority));
        var endpoint = new Uri(origin, $"player/{id}?player_token={Uri.EscapeDataString(playerToken)}");
        var (_, manifest) = await ReadScopedMemberPage(origin, endpoint, new CookieContainer(), token, siteName: "SlidesLive");
        var player = SlidesLiveTags.Matches(manifest).Cast<Match>().GroupBy(match => match.Groups["key"].Value, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Groups["value"].Value.Trim(), StringComparer.Ordinal);
        return (page, ReadMediaLink(page, host.Length == 0 ? null : "https://" + host.TrimEnd('/') + "/"), player);
    }

    private static Uri SlidesLivePlaylist(Uri page, Dictionary<string, string> player)
    {
        if (player == null || !player.TryGetValue("VIDEO-SERVICE-NAME", out string service) || !service.Equals("yoda", StringComparison.OrdinalIgnoreCase) ||
            !player.TryGetValue("VIDEO-ID", out string id) || !SlideName.IsMatch(id) || id is "." or ".." ||
            !player.TryGetValue("VIDEO-SERVERS", out string servers) || ParseSProviderBody(servers) is not System.Collections.IList hosts)
            return null;
        return hosts.OfType<string>().Select(host => ReadMediaLink(page, $"https://{host.TrimEnd('/')}/{id}/master.m3u8"))
            .FirstOrDefault(IsPublishedFileDelivery);
    }

    private async Task<IReadOnlyList<Package>> DiscoverSlidesLive(Uri source, string destination, CancellationToken token)
    {
        if (!IsSlidesLiveSource(source)) return null;
        var (page, slidesHost, player) = await ReadSlidesLive(source, token);
        if (player == null) return null;
        string title = FileNames.Safe(page.Segments.Last().Trim('/').Replace('-', ' '));
        var packages = new List<Package>();
        var playlist = SlidesLivePlaylist(page, player);
        if (playlist != null && await DiscoverHlsPackage(JPublicAddress(source), playlist, title, destination, token, page) is { } media)
            packages.Add(media);
        if (player.TryGetValue("VIDEO-SERVICE-NAME", out string service) && service.Equals("youtube", StringComparison.OrdinalIgnoreCase) &&
            player.TryGetValue("VIDEO-ID", out string video) && Regex.IsMatch(video, @"\A[a-zA-Z0-9_-]{11}\z"))
            packages.AddRange(await DiscoverBundleTargets(new[] { new Uri("https://www.youtube.com/watch?v=" + video) }, destination, token));

        if (slidesHost == null) return packages;
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (player.TryGetValue("SLIDES-XML-URL", out string xml) && ReadMediaLink(page, xml) is { } xmlAddress)
        {
            using var response = await GetFollowing(xmlAddress, token, (request, address) =>
            {
                if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("SlidesLive redirected to an invalid slide index.");
                request.Headers.Referrer = page;
            });
            if (response.IsSuccessStatusCode)
            {
                using var raw = new StringReader(await ReadText(response.Content, token));
                using var reader = XmlReader.Create(raw, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 8 * 1024 * 1024 });
                foreach (var node in XDocument.Load(reader).Descendants().Where(element => element.Name.LocalName == "slideName"))
                    if (SlideName.IsMatch(node.Value) && node.Value is not ("." or "..")) names.Add(node.Value);
            }
        }
        if (names.Count == 0 && player.TryGetValue("SLIDES-JSON-URL", out string json) && ReadMediaLink(page, json) is { } jsonAddress &&
            await ReadSProviderJson(jsonAddress, token) is Dictionary<string, object> data)
            foreach (var item in AlfafileRows(data, "slides"))
            {
                string name = Get(Map(item, "image"), "name");
                if (name != null && SlideName.IsMatch(name) && name is not ("." or "..")) names.Add(name);
            }
        string id = FilePageValue(SlidesLivePath, page.AbsolutePath);
        var package = new Package { Source = source, Destination = destination, Name = title + " slides" };
        foreach (string name in names)
        {
            string fileName = name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? name : name + ".png";
            var target = new Uri(slidesHost, $"{id}/slides/original/{Uri.EscapeDataString(fileName)}?class=432");
            AddEGalleryFile(package, target, fileName);
        }
        if (package.Files.Count > 0) packages.Add(package);
        return packages;
    }

    private static bool IsSDocumentImage(Uri address) => IsPublishedFileDelivery(address) && FileNames.Category(address.AbsolutePath) == FileCategory.Images;

    private async Task<Package> DiscoverSimpleSGallery(Uri source, string destination, CancellationToken token)
    {
        if (source is not { IsAbsoluteUri: true }) return null;
        string domain = FolderDomain(source);
        if (!IsPostVideoAddress(source, domain) || !SimpleGalleryRoutes.TryGetValue(domain, out var route)) return null;
        bool listed = domain switch
        {
            "babesource.com" => source.AbsolutePath.StartsWith("/pornstars/", StringComparison.OrdinalIgnoreCase),
            "pichunter.com" => source.AbsolutePath.StartsWith("/models/", StringComparison.OrdinalIgnoreCase),
            "sexygirlspics.com" or "nastypornpics.com" or "viewgals.com" => source.AbsolutePath == "/" &&
                HttpUtility.ParseQueryString(source.Query)["log-model"] == "1",
            _ => false
        };
        if (!listed && !route.IsMatch(source.AbsolutePath)) return null;

        var result = new Package { Source = source, Destination = destination, Name = domain };
        var seen = new HashSet<Uri>();
        var initial = await ReadPublicVideoPost(JPublicAddress(source), domain, token);
        if (initial.Html == null) return null;
        result.Name = EGalleryTitle(initial.Page, initial.Html);
        if (!listed) AddGallery(initial.Page, initial.Html, null);
        else
            foreach (var gallery in SPageLinks(initial.Page, initial.Html)
                .Where(address => IsPostVideoAddress(address, domain) && route.IsMatch(address.AbsolutePath)).Distinct())
            {
                var (page, html) = await ReadPublicVideoPost(JPublicAddress(gallery), domain, token);
                if (html != null) AddGallery(page, html, EGalleryTitle(page, html));
            }
        return result.Files.Count == 0 ? null : result;

        void AddGallery(Uri page, string html, string folder)
        {
            if (ShareChallenge.IsMatch(html)) return;
            var pictures = new List<Uri>();
            var fallback = new List<Uri>();
            foreach (Match match in SGalleryTag.Matches(html))
            {
                string attrs = match.Groups["value"].Value;
                string css = ReadHtmlAttribute(attrs, "class");
                string type = match.Groups["kind"].Value.ToLowerInvariant();
                string raw = domain == "slushe.com" && css.Split(' ').Contains("download-img-btn") ? ReadHtmlAttribute(attrs, "data-url") :
                    type == "a" ? ReadHtmlAttribute(attrs, "href") : type == "img" ? ReadHtmlAttribute(attrs, "data-src") : "";
                if (string.IsNullOrWhiteSpace(raw) && type == "img") raw = ReadHtmlAttribute(attrs, "src");
                var asset = ReadMediaLink(page, raw);
                if (!IsSDocumentImage(asset)) continue;
                if (domain == "ashemaletube.com" && asset.AbsolutePath.StartsWith("/images/", StringComparison.Ordinal) &&
                    Regex.IsMatch(asset.AbsolutePath, @"-320-[0-9]+\.jpg\z"))
                {
                    var original = new UriBuilder(asset) { Path = Regex.Replace(asset.AbsolutePath, @"-320-(?=[0-9]+\.jpg$)", "-full-") };
                    pictures.Add(original.Uri);
                }
                else if (type == "a" || css.Split(' ').Contains("download-img-btn")) pictures.Add(asset);
                else if (!Regex.IsMatch(asset.AbsolutePath, @"(?:logo|avatar|icon|placeholder|banner)", RegexOptions.IgnoreCase))
                    fallback.Add(asset);
            }
            foreach (var asset in pictures.Count > 0 ? pictures : fallback)
                if (seen.Add(asset))
                {
                    AddEGalleryFile(result, asset);
                    result.Files.Last().RelativeFolder = folder;
                }
        }
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadSledujteto(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Sledujteto, token);
        if (html == null || ShareChallenge.IsMatch(html)) return default;
        var direct = SMediaCandidates(page, html, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
        string title = Regex.Replace(EGalleryTitle(page, html), SledujtetoTitleSize.ToString(), "").Trim();
        if (direct != null) return (page, direct, title);
        Match published = SledujtetoServer.Match(html);
        var player = ReadMediaLink(page, published.Groups["value"].Value);
        string id = published.Groups["id"].Value;
        if (!IsPostVideoAddress(player, Sledujteto) || id.Length == 0) return default;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(player, "/services/add-file-link"));
        request.Headers.Referrer = page;
        request.Content = new StringContent($"{{\"params\":{{\"id\":{id}}}}}", Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return default;
        string hash = Get(ReadProviderJsonObject(await ReadText(response.Content, token)), "hash");
        if (hash == null || !Regex.IsMatch(hash, @"\A[a-zA-Z0-9_-]{1,300}\z")) return default;
        return (page, new Uri(player, "/player/index/sledujteto/" + hash), title);
    }

    private async Task<Package> DiscoverSnipboard(Uri source, string destination, CancellationToken token)
    {
        if (!IsSnipboardSource(source)) return null;
        var asset = new Uri("https://i.snipboard.io" + source.AbsolutePath);
        return await DiscoverHttpAttachment(source, asset, destination, token,
            address => IsPostVideoAddress(address, Snipboard) && IsSDocumentImage(address), getOnUnsupportedHead: true, allowInline: true);
    }

    private async Task<Uri> ResolveSoftpedia(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Softpedia, token);
        if (html == null || ShareChallenge.IsMatch(html)) return null;
        string id = FilePageValue(SoftpediaDataId, html);
        string root = FilePageValue(SoftpediaAjaxRoot, html);
        string mirror = FilePageValue(SoftpediaMirror, html);
        if (mirror.Length == 0 && id.Length > 0)
        {
            var endpoint = ReadMediaLink(page, root + "_xaja/dlinfo.php");
            if (!IsPostVideoAddress(endpoint, Softpedia) || endpoint.Host != page.Host) return null;
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Referrer = page;
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["t"] = "15", ["id"] = id });
            using var response = await SendForHeaders(request, token);
            if (response.IsSuccessStatusCode)
                mirror = FilePageValue(SoftpediaMirror, await ReadText(response.Content, token));
        }
        var address = ReadMediaLink(page, mirror);
        if (!IsPostVideoAddress(address, Softpedia) || !IsPublishedFileDelivery(address)) return null;
        using var start = new HttpRequestMessage(HttpMethod.Get, address);
        start.Headers.Referrer = page;
        using var reply = await SendForHeaders(start, token);
        if ((int)reply.StatusCode is 301 or 302 or 303 or 307 or 308 && reply.Headers.Location is { } location)
            return ReadMediaLink(address, location.OriginalString);
        if (!reply.IsSuccessStatusCode) return null;
        if (HasAnonymousAttachment(reply)) return address;
        string markup = await ReadText(reply.Content, token);
        return ReadPublishedShortLink(address, markup) ??
            SPageLinks(address, markup).FirstOrDefault(target => IsPublishedFileDelivery(target) &&
                (target.AbsolutePath.StartsWith("/dl/", StringComparison.OrdinalIgnoreCase) || target.Host == "softpedia-secure-download.com"));
    }

    private async Task<Package> DiscoverSoftpedia(Uri source, string destination, CancellationToken token)
    {
        if (!IsSoftpediaSource(source)) return null;
        var delivery = await ResolveSoftpedia(source, token);
        if (delivery == null) return null;
        var package = await DiscoverHttpAttachment(source, delivery, destination, token, IsPublishedFileDelivery, getOnUnsupportedHead: true,
            allowInline: true);
        if (package != null) package.Files.Single().Url = JPublicAddress(source);
        return package;
    }

    private async Task<HttpResponseMessage> OpenSoftpedia(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var delivery = await ResolveSoftpedia(file.Url, token);
        if (delivery == null) throw new IOException("Softpedia did not renew the selected download.");
        return await OpenKFileDelivery(file, delivery, range, token, JPublicAddress(file.Url));
    }

    private async Task<IReadOnlyList<Package>> DiscoverSnrl(Uri source, string destination, CancellationToken token, bool allowBrowser = true)
    {
        if (!SnrlHosts.Any(host => IsPostVideoAddress(source, host)) ||
            !Regex.IsMatch(source.AbsolutePath, @"\A/\w+/?\z")) return null;
        var target = await ReadPRelayLocation(JPublicAddress(source), token);
        if (!IsPublishedFileDelivery(target) || SnrlHosts.Any(host => IsPostVideoAddress(target, host)))
        {
            if (!allowBrowser || RequestBrowserLink == null) return null;
            var (chosen, _) = await RequestBrowserLink(JPublicAddress(source), token);
            target = chosen;
        }
        return IsPublishedFileDelivery(target) && !SnrlHosts.Any(host => IsPostVideoAddress(target, host)) ?
            await DiscoverBundleTargets(new[] { target }, destination, token) : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverSolarMovie(Uri source, string destination, CancellationToken token)
    {
        string domain = SolarHosts.FirstOrDefault(host => IsPostVideoAddress(source, host));
        if (domain == null || !SolarMoviePath.IsMatch(source.AbsolutePath)) return null;
        var start = new Uri(JPublicAddress(source).AbsoluteUri.TrimEnd('/') + "/watching");
        var (page, html) = await ReadPublicVideoPost(start, domain, token);
        if (html == null || ShareChallenge.IsMatch(html)) return null;
        var frames = SMediaTag.Matches(html).Cast<Match>().Select(tag => tag.Groups["value"].Value)
            .Where(attrs => ReadHtmlAttribute(attrs, "id") == "iframe-embed").Select(attrs => ReadMediaLink(page, ReadHtmlAttribute(attrs, "src")));
        var links = AlphaEpisodeAnchors.Matches(html).Cast<Match>().Select(tag =>
            ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attributes"].Value, "data-file")));
        return await DiscoverBundleTargets(frames.Concat(links).Where(link => IsPublicRelayTarget(link, domain)), destination, token);
    }

    private async Task<DownloadFile> ResolveQueuedSlideShare(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != SlideShare ||
            saved.HasSegmentedMedia) return null;
        var page = IsSlideShareSource(saved.Url) ? saved.Url : IsSlideShareSource(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverSlideShare(page, destination, account, false, token);
        var options = packages?.SelectMany(package => package.Files).Where(file =>
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (IsSlideShareSource(file.Url)
                ? (page.Fragment.Length == 0 || file.Url.Fragment == page.Fragment) && (!saved.RequiresAccount || file.RequiresAccount)
                : file.Url.AbsoluteUri == saved.Url?.AbsoluteUri)).Take(2).ToArray();
        if (options?.Length != 1) return null;
        var selected = options[0];
        return await ProbeQueuedFile(saved, selected, (file, range, cancel) => IsSlideShareSource(file.Url)
            ? OpenSlideShare(file, account, range, cancel) : OpenKFileDelivery(file, file.Url, range, cancel, page), token,
            !IsSlideShareSource(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedSCatalog(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || source == null || !IsPublishedFileDelivery(saved.Url)) return null;
        IReadOnlyList<Package> packages = saved.EngineHost switch
        {
            "slideslivecom" => await DiscoverSlidesLive(IsSlidesLiveSource(saved.Url) ? saved.Url : source, destination, token),
            "snrlcm" => await DiscoverSnrl(source, destination, token, allowBrowser: false),
            "solarmoviecr" => await DiscoverSolarMovie(source, destination, token),
            _ => new[] { await DiscoverSimpleSGallery(source, destination, token) }
        };
        bool relay = saved.EngineHost is "snrlcm" or "solarmoviecr";
        return await MatchQueuedSCollection(saved, source, packages, probeDirect: !relay, token);
    }

    private async Task<DownloadFile> MatchQueuedSCollection(DownloadFile saved, Uri source, IReadOnlyList<Package> packages,
        bool probeDirect, CancellationToken token)
    {
        var matches = packages?.Where(package => package != null).SelectMany(package => package.Files)
            .Where(file => !file.RequiresAccount && file.Url.AbsoluteUri == saved.Url.AbsoluteUri &&
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
                file.Hls?.Variant == saved.Hls?.Variant && file.Dash == saved.Dash && file.Hds == saved.Hds).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.HasSegmentedMedia)
        {
            current.Checksum = ReadQueuedChecksum(saved);
            return current;
        }
        if (!probeDirect) return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        return await ProbeQueuedFile(saved, current, (file, range, cancel) =>
            OpenKFileDelivery(file, file.Url, range, cancel, source), token, saved.Url);
    }
}
