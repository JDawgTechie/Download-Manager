using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Vdisk = "vdisk.weibo.com";
    private const string Vexfile = "vexfile.com";
    private const string Vidble = "vidble.com";
    private const string Vidbasic = "vidbasic.top";
    private const string Videa = "videacesky.cz";
    private const string VeryFreePorn = "veryfreeporn.com";
    private const string Vidara = "vidara.to";
    private static readonly string[] VidaraDomains =
        { Vidara, "vidara.so", "vidaraa.cc", "streamix.so", "stmix.io", "oisauh.co", "vabiou.com", "czzbgnw.com", "gasobni.com" };
    private static readonly string[] VidcloudDomains = { "streameeeeee.site", "rapid-cloud.co" };

    private static readonly Regex VdiskPath = Route(@"/s/[a-zA-Z0-9]+");
    private static readonly Regex VdiskData = new(@"\bfileDown\.init\(\s*(?<value>\{.*?\})\s*\)\s*;",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VexfilePath = Route(@"/download/[a-zA-Z0-9]+");
    private static readonly Regex VexfileName = new("""\bclass\s*=\s*["'][^"']*\bcard-dt\b[^"']*["'][^>]*>\s*<h4\b[^>]*>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex VexfileSize = new("""\bclass\s*=\s*["'][^"']*\bfile-size\b[^"']*["'][^>]*>\s*(?:<i\b[^>]*>\s*</i>\s*)?(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex VidblePath = Route(@"/(?:show|explore)/[a-zA-Z0-9]+");
    private static readonly Regex VidbasicPath = Route(@"/embed/[a-zA-Z0-9]{8,}");
    private static readonly Regex VideaPath = Route(@"/video/[a-zA-Z0-9-]+");
    private static readonly Regex VeryFreePornPath = Route(@"/(?:embed/[0-9]+|videos?/(?:[0-9]+/)?[a-zA-Z0-9-]+)");
    private static readonly Regex VidaraPath = Route(@"/(?:e|v)/(?<value>[a-zA-Z0-9]{12,})");
    private static readonly Regex VidcloudPath = Route(@"/(?<route>embed-1/v3|embed-2/v2)/e-1/(?<id>[a-zA-Z0-9]{1,100})");
    private static readonly Regex VidcloudConfig = new(@"\b(?:playerConfig|PLAYER_CONFIG)\s*=\s*(?<start>\{)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VideaSubtitles = new("""\bfile\s*:\s*["'](?<value>[^"']+\.(?:srt|vtt)(?:\?[^"']*)?)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string VPublicProvider(Uri source)
    {
        if (source is not { IsAbsoluteUri: true }) return null;
        if (IsPostVideoAddress(source, Vdisk) && VdiskPath.IsMatch(source.AbsolutePath)) return Vdisk;
        if (IsPostVideoAddress(source, VeryFreePorn) && VeryFreePornPath.IsMatch(source.AbsolutePath)) return VeryFreePorn;
        if (IsPostVideoAddress(source, Vexfile) && VexfilePath.IsMatch(source.AbsolutePath)) return Vexfile;
        if (VidaraDomains.Any(domain => IsPostVideoAddress(source, domain)) && VidaraPath.IsMatch(source.AbsolutePath)) return Vidara;
        if (IsPostVideoAddress(source, Vidbasic) && VidbasicPath.IsMatch(source.AbsolutePath)) return Vidbasic;
        if (IsPostVideoAddress(source, Vidble) && VidblePath.IsMatch(source.AbsolutePath)) return Vidble;
        if (IsPostVideoAddress(source, Videa) && VideaPath.IsMatch(source.AbsolutePath)) return Videa;
        if (VidcloudPath.IsMatch(source.AbsolutePath) && VidcloudDomains.FirstOrDefault(domain =>
            IsPostVideoAddress(source, domain)) is { } vidcloud) return vidcloud;
        return IsVidyardSource(source) ? Vidyard : VExtraMediaProvider(source) ?? VStandardVideoProvider(source);
    }

    private static readonly Regex VexfileDownloadAttribute = new(@"\sdownload(?:\s|=|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static Uri ReadVexfileAsset(Uri page, string html)
    {
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = anchor.Groups["attributes"].Value;
            string[] styles = ReadHtmlAttribute(attrs, "class").Split(' ');
            if (styles.Contains("blocked", StringComparer.OrdinalIgnoreCase) ||
                !styles.Contains("generate-link", StringComparer.OrdinalIgnoreCase) && !VexfileDownloadAttribute.IsMatch(attrs))
                continue;
            var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
            if (address != null && IsHost(address, Vexfile) && VPublicProvider(address) == null) return address;
        }
        return null;
    }

    private static bool IsVdiskDelivery(Uri asset) => asset is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(asset) && (IsHost(asset, "weibo.com") || IsHost(asset, "sina.com.cn") || IsHost(asset, "sinaimg.cn")) &&
        VPublicProvider(asset) == null;

    private async Task<(Uri Page, Uri Asset, string Name, long? Size, string Checksum, Uri[] Subtitles)> ReadVPublicAsset(
        Uri source, string provider, CancellationToken token, Uri vidcloudReferrer = null)
    {
        if (VExtraMediaProvider(source) != null)
        {
            var extra = await ReadVExtraMedia(source, provider, token);
            return (extra.Page, extra.Asset, extra.Name, extra.Size, extra.Checksum, null);
        }
        if (provider == Vidyard)
        {
            var download = await ReadVidyardDownload(source, token);
            return (download.Page, download.Asset, download.Title, null, null, null);
        }
        if (VidcloudDomains.Contains(provider))
        {
            var video = await ReadVidcloudSources(source, provider, token, vidcloudReferrer);
            return (video.Page, video.Media, video.Title, null, null, video.Subtitles);
        }
        if (provider == Vidara)
        {
            var origin = new Uri("https://" + Vidara + "/");
            string id = FilePageValue(VidaraPath, source.AbsolutePath);
            var publication = new Uri(origin, source.PathAndQuery);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "api/stream"));
            request.Headers.Referrer = publication;
            request.Headers.Accept.ParseAdd("application/json");
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(new { device = "web", filecode = id }),
                Encoding.UTF8, "application/json");
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) return default;
            var data = ReadProviderJsonObject(await ReadText(response.Content, token));
            var stream = ReadMediaLink(publication, Get(data, "streaming_url"));
            string title = Get(data, "title");
            return (publication, stream, title?.Any(char.IsLetterOrDigit) == true ? FileNames.Safe(title) : id, null, null, null);
        }
        if (provider == Vdisk)
        {
            using var response = await GetFollowing(source, token, (_, target) =>
            {
                if (VPublicProvider(target) != Vdisk || source.Scheme == "https" && target.Scheme != "https")
                    throw new InvalidDataException("The public file page redirected outside Vdisk.");
            });
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return default;
            string html = await ReadText(response.Content, token);
            var publication = response.RequestMessage.RequestUri;
            var data = ReadProviderJsonObject(VdiskData.Match(html).Groups["value"].Value);
            var links = data != null && data.TryGetValue("download_list", out var items) && items is System.Collections.IList list
                ? list.Cast<object>().OfType<string>() : Enumerable.Empty<string>();
            var asset = links.Select(raw => Uri.TryCreate(publication, raw, out var found) ? found : null)
                .Where(IsVdiskDelivery).OrderByDescending(found => found.Scheme == "https").FirstOrDefault();
            string hash = Get(data, "sha1") ?? Get(data, "md5");
            if (hash?.Length is not (32 or 40) || !hash.All(Uri.IsHexDigit)) hash = null;
            return asset == null ? default : (publication, asset, Get(data, "name") ?? publication.Segments.Last(),
                Number(data, "size") ?? ReadPublishedSize(Get(data, "size")), hash, null);
        }
        if (VStandardVideoProvider(source) != null)
        {
            var standard = await ReadVStandardVideo(source, provider, token);
            return (standard.Page, standard.Asset, standard.Title, standard.Size, null, null);
        }
        var (page, markup) = await ReadPublicVideoPost(JPublicAddress(source), provider, token);
        if (markup == null || VPublicProvider(page) != provider) return default;
        if (provider == Vexfile)
        {
            string title = FilePageValue(VexfileName, markup);
            var asset = ShareChallenge.IsMatch(markup) ? null : ReadVexfileAsset(page, markup);
            return title.Length == 0 ? default : (page, asset, title,
                ReadPublishedSize(FilePageValue(VexfileSize, markup)), null, null);
        }
        if (ShareChallenge.IsMatch(markup)) return default;
        var media = SMediaCandidates(page, markup, provider == Vidble, false)
            .Where(item => provider != Vidble || FileNames.Extension(item.Address.AbsolutePath).ToLowerInvariant() is
                ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".avif")
            .OrderByDescending(item => item.Height).Select(item => item.Address).FirstOrDefault();
        if (media == null && provider == Vidbasic)
        {
            var frame = UVideoFrames(page, markup).FirstOrDefault(link => IsPostVideoAddress(link, Vidbasic) && link != page);
            if (frame != null)
            {
                var (player, html) = await ReadUVideoEmbed(frame, page, token);
                if (html != null && !ShareChallenge.IsMatch(html))
                    media = SMediaCandidates(player, html, false, false).OrderByDescending(item => item.Height)
                        .Select(item => item.Address).FirstOrDefault();
                if (media != null) page = player;
            }
        }
        Uri[] subtitles = provider == Videa ? VideaSubtitles.Matches(markup).Cast<Match>()
            .Select(match => ReadMediaLink(page, match.Groups["value"].Value)).Where(IsPublishedFileDelivery).Distinct().ToArray() : null;
        return (page, media, EGalleryTitle(page, markup), null, null, subtitles);
    }

    private async Task<(Uri Page, Uri Media, string Title, Uri[] Subtitles)> ReadVidcloudSources(Uri source, string provider,
        CancellationToken token, Uri referrer = null)
    {
        var route = VidcloudPath.Match(source.AbsolutePath);
        string id = route.Groups["id"].Value;
        var address = JPublicAddress(source);
        using var response = await GetFollowing(address, token, (request, target) =>
        {
            if (target.Scheme != "https" || VPublicProvider(target) != provider || VidcloudPath.Match(target.AbsolutePath).Groups["id"].Value != id)
                throw new InvalidDataException("Vidcloud redirected outside the selected player.");
            if (referrer != null && target.Host == address.Host) request.Headers.Referrer = referrer;
        });
        if (!response.IsSuccessStatusCode) return default;
        var page = response.RequestMessage.RequestUri;
        string html = await ReadText(response.Content, token);
        if (ShareChallenge.IsMatch(html)) return default;
        var config = ReadScriptObject(html, VidcloudConfig) ?? ReadProviderJsonObject(html);
        string routePrefix = "/" + VidcloudPath.Match(page.AbsolutePath).Groups["route"].Value + "/e-1/getSources";
        var endpoint = ReadMediaLink(page, Get(config, "sourcesUrl") ?? Get(config, "sources_url"));
        if (endpoint == null && route.Groups["route"].Value == "embed-2/v2" && config == null)
            endpoint = new Uri(page, routePrefix + "?id=" + Uri.EscapeDataString(id));
        if (endpoint != null && IsTakefileOrigin(page, endpoint) && endpoint.AbsolutePath == routePrefix &&
            System.Web.HttpUtility.ParseQueryString(endpoint.Query)["id"] == id)
        {
            using var metadata = new HttpRequestMessage(HttpMethod.Get, endpoint);
            metadata.Headers.Referrer = page;
            metadata.Headers.Accept.ParseAdd("application/json");
            metadata.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            using var result = await SendForHeaders(metadata, token);
            if (result.IsSuccessStatusCode) config = ReadProviderJsonObject(await ReadText(result.Content, token)) ?? config;
        }
        Uri media = null;
        if (!IsArchiveFlagSet(Get(config, "encrypted")))
        {
            media = AlfafileRows(config, "sources").Select(row => ReadMediaLink(page, Get(row, "file") ?? Get(row, "src")))
                .FirstOrDefault(asset => IsSMediaDelivery(asset, false, false));
            media ??= SMediaCandidates(page, html, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
        }
        var subtitles = AlfafileRows(config, "tracks").Where(row => Get(row, "kind") is "captions" or "subtitles")
            .Select(row => ReadMediaLink(page, Get(row, "file") ?? Get(row, "src")))
            .Where(asset => IsPublishedFileDelivery(asset) && FileNames.Extension(asset.AbsolutePath).ToLowerInvariant() is ".vtt" or ".srt")
            .Distinct().ToArray();
        return (page, media, FileNames.Safe(Get(config, "title") ?? EGalleryTitle(page, html)), subtitles);
    }

    private async Task<IReadOnlyList<Package>> DiscoverVidbasicMirrors(Uri source, string destination, CancellationToken token)
    {
        if (VPublicProvider(source) != Vidbasic) return null;
        var page = new Uri("https://" + Vidbasic + source.AbsolutePath + "?json");
        var data = await ReadSProviderJson(page, token) as Dictionary<string, object>;
        if (data == null || data.Count == 0) return null;
        var mirrors = data.Values.OfType<string>().Select(value => ReadMediaLink(page, value))
            .Where(address => IsPublishedFileDelivery(address) && VPublicProvider(address) != Vidbasic)
            .Distinct().Take(20).ToList();
        if (mirrors.Count == 0) return null;
        var result = await DiscoverBundleTargets(mirrors, destination, token);
        return result.Count == 0 ? null : result;
    }

    private async Task<Package> DiscoverVPublicAsset(Uri source, string destination, CancellationToken token, Uri vidcloudReferrer = null)
    {
        string provider = VPublicProvider(source);
        if (provider == null) return null;
        var (page, asset, title, size, checksum, subtitles) = await ReadVPublicAsset(source, provider, token, vidcloudReferrer);
        if (page == null || asset == null && provider != Vexfile && subtitles is not { Length: > 0 }) return null;
        Package package;
        if (asset != null && IsPlaylist(asset))
            package = await DiscoverHlsPackage(source, asset, title, destination, token, page);
        else
        {
            package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title) };
            if (asset != null || provider == Vexfile)
            {
                string extension = provider is Vexfile or Vdisk ? "" : FileNames.Extension(asset.AbsolutePath);
                AddEGalleryFile(package, source, extension.Length > 0 && !title.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                    ? title + extension : title, size);
                package.Files[0].Checksum = checksum;
                if (provider == Vdisk) package.Files[0].HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: 20);
                if (provider == Vocaroo) package.Files[0].HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
            }
        }
        if (package != null && subtitles != null)
            foreach (var link in subtitles) AddEGalleryFile(package, link);
        if (package != null && vidcloudReferrer != null && VidcloudDomains.Contains(provider))
            foreach (var file in package.Files.Where(file => file.Url == source))
                file.SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = vidcloudReferrer.AbsoluteUri };
        return package;
    }

    private static Uri ReadVidcloudReferrer(DownloadFile file)
    {
        if (file.SavedHttpHeaders?.TryGetValue("Referer", out string saved) == true &&
            Uri.TryCreate(saved, UriKind.Absolute, out var referrer) && IsPublishedFileDelivery(referrer)) return referrer;
        var properties = ReadQueuedProperties(file);
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var address = new[] { Get(properties, "URL_REFERRER"), Get(descriptor, "URL_REFERRER"),
            Get(properties, "URL_CONTAINER"), Get(descriptor, "URL_CONTAINER") }
            .Select(DirectHttpAddress).FirstOrDefault(IsPublishedFileDelivery);
        return address == null ? null : new UriBuilder(address) { Query = "", Fragment = "" }.Uri;
    }

    private async Task<DownloadFile> ResolveQueuedVPublicAsset(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || file.Dash != null || file.Hds != null) return null;
        string expected = file.EngineHost switch
        {
            "vdiskweibocom" => Vdisk,
            "veryfreeporncom" => VeryFreePorn,
            "vexfilecom" => Vexfile,
            "vidarato" => Vidara,
            "vidbasictop" => Vidbasic,
            "vidblecom" => Vidble,
            "videacesky" => Videa,
            "videocelebsnet" => VideoCelebs,
            "videogoogle" => GoogleVideoFile,
            "videohaberturkcom" => HaberturkVideo,
            "videopresscom" => VideoPress,
            "videosectioncom" => VideoSection,
            "videqcom" => Videq,
            "vidsmyspacecom" => MyspaceVideo,
            "vidsonicnet" => Vidsonic,
            "vidsst" => VidsSt,
            "vidyardcom" => Vidyard,
            "vixeoio" => Vixeo,
            "vizeyco" => Vizey,
            "vjavcom" => Vjav,
            "vocaroocom" => Vocaroo,
            "vpornotv" => VPorno,
            "vxxxcom" => Vxxx,
            _ => null
        };
        bool IsItem(Uri address)
        {
            string provider = VPublicProvider(address);
            return provider != null && file.EngineHost switch
            {
                "vidcloudstreameeeeee" => VidcloudDomains.Contains(provider),
                "videossapo" => SapoDomains.Contains(provider),
                _ => expected == null || provider == expected
            };
        }
        var page = IsItem(file.Url) ? file.Url : IsItem(source) ? source : null;
        bool vidcloud = file.EngineHost == "vidcloudstreameeeeee";
        if (vidcloud || file.EngineHost == "videogoogle" && !IsItem(file.Url))
        {
            var pages = ReadQueuedStreamPages(file, source, IsItem)
                .Concat(ReadQueuedDescriptorPages(file, IsItem)).GroupBy(address =>
                file.EngineHost == "videogoogle" ? address.AbsoluteUri :
                    VidcloudPath.Match(address.AbsolutePath).Groups["id"].Value, StringComparer.Ordinal).Take(2).ToArray();
            if (pages.Length != 1) return null;
            page = pages[0].First();
        }
        if (page == null) return null;
        try
        {
            var referrer = VidcloudDomains.Contains(VPublicProvider(page)) ? ReadVidcloudReferrer(file) : null;
            var package = await DiscoverVPublicAsset(page, destination, token, referrer);
            if (package == null) return null;
            if (vidcloud && !file.HasSegmentedMedia &&
                IsPublishedFileDelivery(file.Url) && FileNames.Extension(file.Url.AbsolutePath).ToLowerInvariant() is ".srt" or ".vtt")
            {
                var subtitles = package.Files.Where(candidate => candidate.Url.AbsoluteUri == file.Url.AbsoluteUri &&
                    !candidate.HasSegmentedMedia).Take(2).ToArray();
                if (subtitles.Length != 1) return null;
                var subtitle = subtitles[0];
                subtitle.Name = file.Name;
                subtitle.RelativeFolder = file.RelativeFolder;
                if (file.Size is > 0 && !file.HasEstimatedSize)
                    return await ProbeQueuedFile(file, subtitle, (item, range, cancel) =>
                        OpenKFileDelivery(item, item.Url, range, cancel, page), token, file.Url);
                return RestoreIdentifiedQueuedFile(file, subtitle, ReadQueuedChecksum(file));
            }
            if (file.EngineHost == "videogoogle" && !file.HasSegmentedMedia &&
                package.Files.SingleOrDefault() is { Size: > 0 } googleFile &&
                googleFile.Url.AbsoluteUri == page.AbsoluteUri &&
                (string.Equals(googleFile.Name, file.Name, StringComparison.OrdinalIgnoreCase) ||
                    googleFile.Name == "Video.mp4" && file.Size == googleFile.Size && !file.HasEstimatedSize))
            {
                googleFile.Name = file.Name;
                googleFile.RelativeFolder = file.RelativeFolder;
                return RestoreIdentifiedQueuedFile(file, googleFile, ReadQueuedChecksum(file));
            }
            if (vidcloud && file.Hls == null && TryRestoreRetainedHls(file, package, out var retained)) return retained;
            if (file.Hls != null || file.Size is not > 0 && package.Files.Any(candidate => candidate.Hls != null))
                return MatchQueuedHlsVariant(file, package);
            if (page != file.Url && package.Files.Any(candidate => candidate.Url == file.Url))
                return await MatchQueuedSCollection(file, page, [package], probeDirect: true, token);
            var matches = package.Files.Where(candidate => !candidate.HasSegmentedMedia && candidate.Url == page &&
                string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length != 1) return null;
            var candidate = matches[0];
            candidate.RelativeFolder = file.RelativeFolder;
            if (page == file.Url &&
                RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file)) is { } restored) return restored;
            return await ProbeQueuedFile(file, candidate,
                (item, range, cancel) => OpenVPublicAsset(item, range, cancel, allowBrowser: false), token,
                page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> OpenVPublicAsset(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        string provider = VPublicProvider(file.Url);
        var (page, asset, _, size, checksum, _) = await ReadVPublicAsset(file.Url, provider, token,
            VidcloudDomains.Contains(provider) ? ReadVidcloudReferrer(file) : null);
        if (page == null || file.Size.HasValue && size.HasValue && file.Size != size ||
            file.Checksum != null && checksum?.Length == file.Checksum.Length &&
            !string.Equals(file.Checksum, checksum, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The file service did not return the matching published file.");
        if (provider == Vdisk && IsVdiskDelivery(asset))
            return await OpenAdditionalUFile(file, page, asset, address =>
                IsVdiskDelivery(address) && (asset.Scheme == "http" || address.Scheme == "https"), range, token);
        if (asset == null && provider == Vexfile && allowBrowser && RequestBrowserLink != null)
            (asset, _) = await RequestBrowserLink(page, token);
        if (!IsPublishedFileDelivery(asset) || IsPlaylist(asset) || provider == Vexfile && (!IsHost(asset, Vexfile) || VPublicProvider(asset) == Vexfile))
            throw new IOException("The service did not provide a downloadable file. Complete any required steps in your browser.");
        if (provider == Vocaroo)
            return await OpenAdditionalUFile(file, page, asset, IsVocarooAudio, range, token);
        if (provider == GoogleVideoFile)
            return await OpenAdditionalUFile(file, page, asset, IsGoogleVideoDelivery, range, token);
        return await OpenKFileDelivery(file, asset, range, token, page);
    }
}
