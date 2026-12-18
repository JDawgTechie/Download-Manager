using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string StreamA2z = "streama2z.com";
    internal const string StreamHb = "streamhb.net";
    private const string StayOnline = "stayonline.pro";
    private const string Streamable = "streamable.com";
    private const string Streamcash = "streamcash.to";
    private const string StreamCl = "streamcl.click";
    private const string StreamFlash = "streamflash.sx";
    private const string StreamMdh = "stream-mdh.co";
    private const string Stern = "stern.de";
    private static readonly Uri SrgApi = new("https://il.srgssr.ch/integrationlayer/2.0/mediaComposition/byUrn/");
    private static readonly Regex SrBoxHost = new(@"\A(?:[a-z0-9-]+\.)*(?:isr[ao]?bo?x(?:-music)?\.[a-z]+|isbox\.net|isrbx\.me|biq\.to)\z",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SrBoxPage = Route(@"/[0-9]+-[^/]+\.html");
    private static readonly Regex SrBoxRelay = Route(@"/go/[a-f0-9]{100,2048}");
    private static readonly Regex SrgUrn = new(@"\Aurn:(?:srf|rts|rsi|rtr|swi):(?:video|audio):[a-z0-9-]{1,100}\z",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SrgPageUrn = new("""\burn:(?:srf|rts|rsi|rtr|swi):(?:video|audio):[a-z0-9-]{1,100}\b""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SrgSelection = new(@"\A#srg-(?<value>podcast-hd|podcast-sd|audio|sd|hd|hls)\z");
    private static readonly Regex StashPath = Route(@"/(?:zip/)?[a-z0-9]+");
    private static readonly Regex StayOnlinePath = Route(@"/l/(?<value>[a-z0-9]+)");
    private static readonly Regex SternPath = Route(@"/(?:[^/]+/)*[^/]+\.html");
    private static readonly Regex SternEmbed = Route(@"/action/[0-9]+/videoembed");
    private static readonly Regex SternPlayer = new("""<(?:iframe|video|video-js)\b(?<attributes>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex StilePath = Route(@"/(?:embed/[0-9]+|video/[a-z0-9_-]+-[0-9]+\.html|videos/[0-9]+/[a-z0-9_-]+)");
    private static readonly Regex StreamablePath = Route(@"/(?:e/|s/)?(?<value>[a-z0-9]{4,16})");
    private static readonly Regex StreamcashPath = Route(@"/(?:watch|embed)/(?<value>[a-z0-9]{10})");
    private static readonly Regex StreamClPath = Route(@"/play/(?<value>[a-z0-9]+)\.html");
    private static readonly Regex StreamMdhPath = Route(@"/(?:view|video|embed)(?:/[^/]+){1,3}");
    private static readonly Regex StreamableData = new("""\bself\.__next_f\.push\((?<value>\[[^\r\n]*?\])\)\s*</script>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex StreamFlashId = new(@"\bconst\s+videoId\s*=\s*(?<value>[0-9]+)\b");
    private static readonly string[] SrgSites = { "srf.ch", "rts.ch", "rsi.ch", "rtr.ch", "swissinfo.ch" };

    private static bool IsSrBox(Uri address) => address is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(address) && SrBoxHost.IsMatch(address.Host) &&
        (SrBoxPage.IsMatch(address.AbsolutePath) || SrBoxRelay.IsMatch(address.AbsolutePath));

    private async Task<IReadOnlyList<Package>> DiscoverSrBox(Uri source, string destination, CancellationToken token, bool allowBrowser = true)
    {
        if (!IsSrBox(source)) return null;
        var start = JPublicAddress(source);
        var found = new HashSet<Uri>();
        if (SrBoxPage.IsMatch(start.AbsolutePath))
        {
            var (page, html) = await ReadPublicVideoPost(start, FolderDomain(start), token);
            if (html == null) return null;
            foreach (Match tag in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = tag.Groups["attributes"].Value;
                var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                if (address == null) continue;
                string label = SendspaceText(tag.Groups["label"].Value);
                if (IsSrBox(address) && SrBoxRelay.IsMatch(address.AbsolutePath))
                {
                    var target = await ReadPRelayLocation(JPublicAddress(address), token);
                    if (IsPublishedFileDelivery(target) && !IsSrBox(target)) found.Add(target);
                }
                else if (!IsSrBox(address) && (label.StartsWith("Download", StringComparison.OrdinalIgnoreCase) ||
                    FileNames.Category(address.AbsolutePath) is FileCategory.Archives or FileCategory.Audio)) found.Add(address);
            }
        }
        else
        {
            var target = await ReadPRelayLocation(start, token);
            if (IsPublishedFileDelivery(target) && !IsSrBox(target)) found.Add(target);
        }
        if (found.Count == 0 && allowBrowser && RequestBrowserLink != null)
        {
            var (address, _) = await RequestBrowserLink(start, token);
            if (IsPublishedFileDelivery(address) && !IsSrBox(address)) found.Add(address);
        }
        return found.Count == 0 ? null : await DiscoverBundleTargets(found, destination, token);
    }

    private static bool IsSrgSource(Uri source) => SrgSites.Any(site => IsPostVideoAddress(source, site)) &&
        (SrgUrn.IsMatch(HttpUtility.ParseQueryString(source.Query)["urn"] ?? "") ||
         source.AbsolutePath.StartsWith("/play/", StringComparison.OrdinalIgnoreCase) ||
         source.AbsolutePath.StartsWith("/news/", StringComparison.OrdinalIgnoreCase) ||
         source.AbsolutePath.StartsWith("/eng/", StringComparison.OrdinalIgnoreCase) ||
         source.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase));

    private async Task<IEnumerable<Dictionary<string, object>>> ReadSrgChapters(string urn, CancellationToken token)
    {
        var address = new Uri(SrgApi, "./" + urn + ".json?onlyChapters=false&vector=portalplay");
        var metadata = await ReadSProviderJson(address, token) as Dictionary<string, object>;
        if (metadata == null || !string.IsNullOrWhiteSpace(Get(metadata, "blockReason"))) return Enumerable.Empty<Dictionary<string, object>>();
        return AlfafileRows(metadata, "chapterList").Where(chapter => string.IsNullOrWhiteSpace(Get(chapter, "blockReason")));
    }

    private static IEnumerable<(string Key, Uri Asset)> SrgAssets(Uri page, Dictionary<string, object> chapter)
    {
        bool audio = string.Equals(Get(chapter, "mediaType"), "AUDIO", StringComparison.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string key, string field) in new[] { ("podcast-hd", "podcastHdUrl"), ("podcast-sd", "podcastSdUrl") })
        {
            var address = ReadMediaLink(page, Get(chapter, field));
            if (address != null && !IsPlaylist(address) && seen.Add(key)) yield return (key, address);
        }
        foreach (var entry in AlfafileRows(chapter, "resourceList"))
        {
            var asset = ReadMediaLink(page, Get(entry, "url"));
            if (asset == null || Get(entry, "drm") is { Length: > 0 } drm && !Regex.IsMatch(drm, "^(false|0|none)$", RegexOptions.IgnoreCase) || IsArchiveFlagSet(Get(entry, "drmProtected"))) continue;
            string protocol = Get(entry, "protocol")?.ToUpperInvariant();
            string key = protocol == "HLS" || IsPlaylist(asset) ? "hls" : audio ? "audio" :
                string.Equals(Get(entry, "quality"), "HD", StringComparison.OrdinalIgnoreCase) ? "hd" : "sd";
            if ((protocol is "HTTP" or "HTTPS" or "HLS") && seen.Add(key)) yield return (key, asset);
        }
    }

    private async Task<IReadOnlyList<Package>> DiscoverSrg(Uri source, string destination, CancellationToken token)
    {
        if (!IsSrgSource(source)) return null;
        string explicitUrn = HttpUtility.ParseQueryString(source.Query)["urn"];
        var page = JPublicAddress(source);
        string[] urns;
        if (explicitUrn != null && SrgUrn.IsMatch(explicitUrn)) urns = new[] { explicitUrn };
        else
        {
            string domain = SrgSites.First(site => IsPostVideoAddress(source, site));
            var publication = await ReadPublicVideoPost(page, domain, token);
            if (publication.Html == null) return null;
            page = publication.Page;
            urns = SrgPageUrn.Matches(publication.Html).Cast<Match>().Select(match => match.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (urns.Length == 0)
            {
                var publicMedia = SMediaCandidates(page, publication.Html, false, true).FirstOrDefault().Address;
                if (publicMedia == null) return null;
                string title = EGalleryTitle(page, publication.Html);
                if (IsPlaylist(publicMedia))
                {
                    var stream = await DiscoverHlsPackage(page, publicMedia, title, destination, token, page);
                    return stream == null ? null : new[] { stream };
                }
                var package = new Package { Source = source, Destination = destination, Name = title };
                AddEGalleryFile(package, publicMedia, title + FileNames.Extension(publicMedia.AbsolutePath));
                return new[] { package };
            }
        }
        var packages = new List<Package>();
        var seen = new HashSet<Uri>();
        foreach (string urn in urns)
            foreach (var chapter in await ReadSrgChapters(urn, token))
            {
                string identity = Get(chapter, "urn") ?? urn;
                if (!SrgUrn.IsMatch(identity)) continue;
                string title = FileNames.Safe(Get(chapter, "title") ?? "SRG media");
                var package = new Package { Source = source, Destination = destination, Name = title };
                foreach (var (key, asset) in SrgAssets(page, chapter))
                {
                    if (!seen.Add(asset)) continue;
                    var query = HttpUtility.ParseQueryString(page.Query);
                    query["urn"] = identity;
                    var stable = new UriBuilder(page) { Query = query.ToString(), Fragment = "srg-" + key }.Uri;
                    if (key == "hls")
                    {
                        var playlist = await DiscoverHlsPackage(stable, asset, title, destination, token, page);
                        if (playlist != null) package.Files.AddRange(playlist.Files);
                    }
                    else
                    {
                        string extension = FileNames.Extension(asset.AbsolutePath);
                        if (extension.Length == 0) extension = identity.Contains(":audio:") ? ".mp3" : ".mp4";
                        AddEGalleryFile(package, stable, title + " - " + key + extension);
                    }
                }
                if (package.Files.Count > 0) packages.Add(package);
            }
        return packages;
    }

    private async Task<Uri> RenewSrg(DownloadFile file, CancellationToken token)
    {
        string urn = HttpUtility.ParseQueryString(file.Url.Query)["urn"];
        string selection = FilePageValue(SrgSelection, file.Url.Fragment);
        if (urn == null || !SrgUrn.IsMatch(urn) || selection.Length == 0) throw new IOException("The saved SRG chapter is invalid.");
        var chapter = (await ReadSrgChapters(urn, token)).FirstOrDefault(row =>
            string.Equals(Get(row, "urn") ?? urn, urn, StringComparison.OrdinalIgnoreCase));
        if (chapter == null) throw new IOException("The Swiss broadcaster did not authorize this chapter.");
        return SrgAssets(file.Url, chapter).FirstOrDefault(asset => asset.Key == selection).Asset ??
            throw new IOException("The Swiss broadcaster did not renew the saved media format.");
    }

    private async Task<IReadOnlyList<Package>> DiscoverStash(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "sta.sh") || !StashPath.IsMatch(source.AbsolutePath)) return null;
        var address = JPublicAddress(source);
        var target = await ReadPRelayLocation(address, token);
        if (target != null && (IsPostVideoAddress(target, DeviantArt) || IsDeviantShort(target)))
        {
            var collection = await DiscoverDeviantArt(target, destination, account, true, token);
            return collection == null ? null : new[] { collection };
        }
        if (target == null)
        {
            var direct = await DiscoverHttpAttachment(source, address, destination, token,
                candidate => IsPostVideoAddress(candidate, "sta.sh") || IsDeviantDelivery(candidate), getOnUnsupportedHead: true);
            if (direct != null) return new[] { direct };
            var (page, html) = await ReadPublicVideoPost(address, "sta.sh", token);
            if (html == null || ShareChallenge.IsMatch(html)) return null;
            var output = new List<Package>();
            foreach (var link in SPageLinks(page, html).Where(IsDeviantArtwork).Distinct())
            {
                var artwork = await DiscoverDeviantArt(link, destination, account, false, token);
                if (artwork != null) output.Add(artwork);
            }
            return output;
        }
        var attachment = await DiscoverHttpAttachment(source, target, destination, token,
            candidate => IsPostVideoAddress(candidate, "sta.sh") || IsDeviantDelivery(candidate), getOnUnsupportedHead: true);
        return attachment == null ? null : new[] { attachment };
    }

    private async Task<DownloadFile> ResolveQueuedStash(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.HasSegmentedMedia || saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account == null ||
            account != null && account is not { Enabled: true, Provider: DeviantArt }) return null;
        if (IsDeviantArtwork(saved.Url)) return await ResolveQueuedDeviantArt(saved, source, destination, account, token);
        bool IsStashItem(Uri address) => IsPostVideoAddress(address, "sta.sh") && StashPath.IsMatch(address.AbsolutePath);
        var pages = ReadQueuedStreamPages(saved, source, IsStashItem)
            .GroupBy(address => address.PathAndQuery.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        var page = IsStashItem(saved.Url) ? saved.Url : pages.Length == 1 ? pages[0].First() : null;
        if (page == null) return null;
        var packages = await DiscoverStash(page, destination, account, token);
        var candidates = packages?.SelectMany(package => package.Files).Where(candidate =>
            candidate.Url.AbsoluteUri == saved.Url.AbsoluteUri &&
            string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            candidate.Size is > 0 && candidate.Size == saved.Size).Take(2).ToArray();
        if (candidates?.Length != 1) return null;
        var selected = RestoreIdentifiedQueuedFile(saved, candidates[0], ReadQueuedChecksum(saved));
        if (selected != null) selected.RelativeFolder = saved.RelativeFolder ?? selected.RelativeFolder;
        return selected;
    }

    private async Task<IReadOnlyList<Package>> DiscoverStayOnline(Uri source, string destination, CancellationToken token,
        bool allowBrowser = true)
    {
        if (!IsPostVideoAddress(source, StayOnline) || !StayOnlinePath.IsMatch(source.AbsolutePath)) return null;
        var origin = new Uri("https://" + source.Host + "/");
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), StayOnline, token);
        if (html == null) return null;
        Uri target = ReadPublishedShortLink(page, html);
        if (target == null && !ShareChallenge.IsMatch(html))
        {
            var (_, body) = await ReadScopedMemberPage(origin, new Uri(origin, "ajax/linkView.php"), new CookieContainer(), token,
                new Dictionary<string, string> { ["id"] = FilePageValue(StayOnlinePath, source.AbsolutePath), ["ref"] = "" }, StayOnline,
                request =>
                {
                    request.Headers.Referrer = page;
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                });
            var row = ReadProviderJsonObject(body);
            if (!string.Equals(Get(row, "status"), "error", StringComparison.OrdinalIgnoreCase))
                target = ReadMediaLink(page, Get(row, "value"));
        }
        if (target == null && allowBrowser && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            target = selected;
        }
        return IsPublicRelayTarget(target, StayOnline) ? await DiscoverBundleTargets(new[] { target }, destination, token) : null;
    }

    private async Task<DownloadFile> ResolveQueuedSRegionalCollection(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.EngineHost == "sternde") return await ResolveQueuedStern(saved, source, destination, token);
        if (saved.RequiresAccount || source == null || !IsPublishedFileDelivery(saved.Url)) return null;
        IReadOnlyList<Package> packages = saved.EngineHost switch
        {
            "srbox" => await DiscoverSrBox(source, destination, token, allowBrowser: false),
            "stayonlinepro" => await DiscoverStayOnline(source, destination, token, allowBrowser: false),
            "streammdh" => await DiscoverStreamMdh(source, destination, token),
            _ => await DiscoverStile(source, destination, token)
        };
        return await MatchQueuedSCollection(saved, source, packages, probeDirect: false, token);
    }

    private static bool IsSternVideo(Uri source) => IsPostVideoAddress(source, Stern) &&
        (SternPath.IsMatch(source.AbsolutePath) || SternEmbed.IsMatch(source.AbsolutePath));

    private async Task<DownloadFile> ResolveQueuedStern(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Hds != null) return null;
        var pages = ReadQueuedStreamPages(saved, source, IsSternVideo)
            .GroupBy(address => address.PathAndQuery.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        var page = IsSternVideo(saved.Url) ? saved.Url : pages.Length == 1 ? pages[0].First() : null;
        if (page == null) return null;
        var package = await DiscoverStern(page, destination, token);
        if (package == null) return null;
        var players = package.Files.Select(file => file.Url).Where(address => TryBrightcovePlayer(address, out _)).Distinct().Take(2).ToArray();
        if (players.Length == 1 && saved.HasSegmentedMedia)
            return await ResolveQueuedBrightcove(saved, players[0], token);
        var matches = package.Files.Where(candidate => candidate.BrightcoveRendition != null && saved.Size is > 0 &&
            !saved.HasEstimatedSize && candidate.Size == saved.Size &&
            string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (saved.BrightcoveRendition == null || saved.BrightcoveRendition == candidate.BrightcoveRendition)).Take(2).ToArray();
        if (matches.Length == 1 && !saved.HasSegmentedMedia)
        {
            matches[0].RelativeFolder = saved.RelativeFolder;
            return RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved));
        }
        return await MatchQueuedSCollection(saved, page, new[] { package }, probeDirect: false, token);
    }

    private async Task<DownloadFile> ResolveQueuedSrg(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null || saved.Hds != null) return null;
        var page = IsSrgSource(saved.Url) ? saved.Url : IsSrgSource(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverSrg(page, destination, token);
        string urn = HttpUtility.ParseQueryString(page.Query)["urn"];
        var matches = packages?.SelectMany(package => package.Files).Where(file =>
            (!SrgUrn.IsMatch(urn ?? "") || HttpUtility.ParseQueryString(file.Url.Query)["urn"] == urn) &&
            (!SrgSelection.IsMatch(page.Fragment) || file.Url.Fragment == page.Fragment) &&
            (saved.Hls?.Variant is { } variant ? file.Hls?.Variant == variant :
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var selected = matches[0];
        selected.RelativeFolder = saved.RelativeFolder ?? selected.RelativeFolder;
        if (selected.Hls != null)
        {
            selected.Checksum = ReadQueuedChecksum(saved);
            return selected;
        }
        return await ProbeQueuedFile(saved, selected, async (file, range, cancel) =>
            await OpenKFileDelivery(file, await RenewSrg(file, cancel), range, cancel, file.Url), token,
            !IsSrgSource(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<Package> DiscoverStern(Uri source, string destination, CancellationToken token)
    {
        if (!IsSternVideo(source)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Stern, token);
        if (html == null) return null;
        foreach (Match tag in SternPlayer.Matches(html))
        {
            var player = ReadBrightcoveEmbed(page, tag.Groups["attributes"].Value);
            if (!TryBrightcovePlayer(player, out var settings)) continue;
            var package = await DiscoverBrightcove(player, settings, destination, token);
            if (package?.Files.Count > 0)
            {
                package.Source = source;
                return package;
            }
        }

        var asset = SMediaCandidates(page, html, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
        if (asset == null) return null;
        string title = EGalleryTitle(page, html);
        if (IsPlaylist(asset)) return await DiscoverHlsPackage(page, asset, title, destination, token, page);
        var result = new Package { Source = source, Destination = destination, Name = title };
        AddEGalleryFile(result, asset, title + FileNames.Extension(asset.AbsolutePath));
        return result;
    }

    private static bool IsStile(Uri source) => (IsPostVideoAddress(source, "stileproject.com") || IsPostVideoAddress(source, "pornrabbit.com")) &&
        StilePath.IsMatch(source.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverStile(Uri source, string destination, CancellationToken token)
    {
        if (!IsStile(source)) return null;
        string domain = FolderDomain(source);
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), domain, token);
        if (html == null || ShareChallenge.IsMatch(html)) return null;
        var targets = SMediaTag.Matches(html).Cast<Match>()
            .Where(tag => tag.Groups["kind"].Value.ToLowerInvariant() is "iframe" or "embed")
            .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["value"].Value, "src")))
            .Where(address => IsPublicRelayTarget(address, domain) && !IsStile(address)).Distinct();
        var media = await DiscoverSMedia(source, destination, token);
        var packages = new List<Package>();
        if (media != null) packages.Add(media);
        packages.AddRange(await DiscoverBundleTargets(targets, destination, token));
        return packages;
    }

    private static bool IsStreamFlash(Uri source)
    {
        if (!IsPostVideoAddress(source, StreamFlash) && !IsPostVideoAddress(source, "turbostream.tv")) return false;
        var query = HttpUtility.ParseQueryString(source.Query);
        string id = query["id"] ?? query["v"] ?? query["video_id"] ?? "";
        return source.AbsolutePath is "/watch.php" or "/download_page.php" && Regex.IsMatch(id, @"\A[a-zA-Z0-9]{1,80}\z");
    }

    private static bool IsStreamable(Uri source) => IsPostVideoAddress(source, Streamable) && StreamablePath.IsMatch(source.AbsolutePath) &&
        source.AbsolutePath.Trim('/').ToLowerInvariant() is not ("login" or "signup" or "pricing" or "upload" or "about" or "terms" or "privacy");

    private async Task<(Uri Page, Uri Media, string Title)> ReadStreamWord(Uri source, string provider, CancellationToken token)
    {
        Uri watch = JPublicAddress(source);
        if (provider == Streamcash) watch = new Uri(watch, "/watch/" + FilePageValue(StreamcashPath, source.AbsolutePath));
        if (provider == StreamFlash)
        {
            var query = HttpUtility.ParseQueryString(source.Query);
            string id = query["id"] ?? query["v"] ?? query["video_id"];
            watch = new Uri($"https://{StreamFlash}/watch.php?id={Uri.EscapeDataString(id)}");
        }
        var (page, html) = await ReadPublicVideoPost(watch, provider, token);
        if (html == null || ShareChallenge.IsMatch(html)) return default;
        string title = EGalleryTitle(page, html);
        var published = SMediaCandidates(page, html, false, false).OrderByDescending(asset => asset.Height).FirstOrDefault().Address;
        if (published != null) return (page, published, title);

        if (provider == Streamable)
            foreach (Match script in StreamableData.Matches(html))
            {
                object scriptPayload;
                try { scriptPayload = ParseSProviderBody(script.Groups["value"].Value); }
                catch (InvalidDataException) { continue; }
                if (scriptPayload is not System.Collections.IList rows) continue;
                foreach (string row in rows.OfType<string>())
                {
                    int colon = row.IndexOf(':');
                    if (colon < 0 || colon + 1 == row.Length) continue;
                    string value = row.Substring(colon + 1);
                    if (!value.StartsWith("{", StringComparison.Ordinal) && !value.StartsWith("[", StringComparison.Ordinal)) continue;
                    object payload;
                    try { payload = ParseSProviderBody(value); }
                    catch (InvalidDataException) { continue; }
                    foreach (var map in IJsonObjects(payload))
                    {
                        var item = Map(Map(map, "files"), "mp4");
                        var media = ReadMediaLink(page, Get(item, "url") ?? Get(map, "contentUrl"));
                        if (IsSMediaDelivery(media, false, false)) return (page, media, FileNames.Safe(Get(map, "title") ?? title));
                    }
                }
            }
        else if (provider == StreamCl)
        {
            var origin = new Uri(page.GetLeftPart(UriPartial.Authority));
            var (_, result) = await ReadScopedMemberPage(origin, new Uri(origin, "stream/play"), new CookieContainer(), token,
                new Dictionary<string, string> { ["slug"] = FilePageValue(StreamClPath, page.AbsolutePath) }, StreamCl,
                request =>
                {
                    request.Headers.Referrer = page;
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                });
            var data = ReadProviderJsonObject(result);
            var asset = ReadMediaLink(page, Get(data, "url") ?? Get(data, "stream") ?? Get(data, "data"));
            if (IsSMediaDelivery(asset, false, false)) return (page, asset, FileNames.Safe(Get(data, "name") ?? title));
        }
        else if (provider == StreamFlash)
        {
            string id = FilePageValue(StreamFlashId, html);
            if (id.Length > 0 && !html.Contains("Downloads are not allowed")) return (page, new Uri(page, $"/stream.php?id={id}&type=video"), title);
        }
        return default;
    }

    private async Task<IReadOnlyList<Package>> DiscoverStreamMdh(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, StreamMdh) || !StreamMdhPath.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), StreamMdh, token);
        if (html == null) return null;
        var targets = SMediaTag.Matches(html).Cast<Match>().Where(tag => tag.Groups["kind"].Value.ToLowerInvariant() is "iframe" or "source")
            .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["value"].Value, "src")))
            .Where(target => IsPublicRelayTarget(target, StreamMdh)).Distinct().ToList();
        if (targets.Count == 0 && RequestBrowserLink != null)
        {
            var (address, _) = await RequestBrowserLink(page, token);
            if (IsPublicRelayTarget(address, StreamMdh)) targets.Add(address);
        }
        return targets.Count == 0 ? null : await DiscoverBundleTargets(targets, destination, token);
    }
}
