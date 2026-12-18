using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex SvtPublicId = new("""
        (?:\bdata-video-id\s*=\s*|["']videoSvtId["']\s*:\s*)["'](?<value>[a-z0-9_-]{2,90})["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SvtVideoPage = Route(@"/video/(?<value>[a-z0-9_-]+)(?:/[^/]+)*");
    private static readonly Regex SvtId = new(@"\A[a-z0-9_-]{2,90}\z", RegexOptions.IgnoreCase);
    private static readonly Uri SvtApi = new("https://api.svt.se/video/");
    private static readonly Regex SwrShow = new(@"\A[a-f0-9-]{8,64}\z", RegexOptions.IgnoreCase);
    private static readonly Regex SweetPost = Route(@"/(?!(?:category|tag|wp-content|wp-json|page)(?:/|$))[a-z0-9-]+(?:/[^/]+)*");
    private static readonly Regex SweetDownloadId = new("""
        \bget_download_link\s*\(\s*["'](?<value>[a-z0-9_-]{1,140})["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SxrPost = Route(@"/[0-9]+-[a-z0-9-]+\.html");
    private static readonly Regex SxyPixRoute = Route(@"/w/(?<value>[a-f0-9]{32})");
    private static readonly Regex SxyPixId = new(@"\A[a-f0-9]{32}\z", RegexOptions.IgnoreCase);
    private static readonly Regex SxyPixImage = new("""
        \bdata-src\s*=\s*["'](?<value>[^"']+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SxyPixSettings = new("""
        \bdata-(?<key>x|aid|photoid)\s*=\s*["'](?<value>[^"']{1,200})["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly string[] SweetSites = { "sweetporn.org", "sitesrip.org", "pornrips.org", "hdpornclub.biz" };
    private static readonly string[] SxrSites = { "sexuria.net", "sexuria.org" };
    private static readonly string[] PixSites = { "sxypix.com", "pics.vc" };

    private static bool IsSvtPage(Uri source) =>
        (IsPostVideoAddress(source, "svt.se") || IsPostVideoAddress(source, "svtplay.se")) &&
        (source.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase) ||
            source.AbsolutePath.StartsWith("/nyheter/", StringComparison.OrdinalIgnoreCase) ||
            source.AbsolutePath.StartsWith("/sport/", StringComparison.OrdinalIgnoreCase));

    private async Task<(Uri Page, Uri Media, string Title)> ReadSvtVideo(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), FolderDomain(source), token);
        if (html == null) return default;
        string id = FilePageValue(SvtPublicId, html.Replace("\\\"", "\""));
        if (id.Length == 0)
        {
            var query = HttpUtility.ParseQueryString(page.Query);
            id = query["modalId"] ?? query["id"] ?? "";
            if (!SvtId.IsMatch(id)) id = FilePageValue(SvtVideoPage, page.AbsolutePath);
        }
        if (SvtId.IsMatch(id))
        {
            var data = await ReadSProviderJson(new Uri(SvtApi, id), token) as Dictionary<string, object>;
            if (IsArchiveFlagSet(Get(data, "live")) || !string.IsNullOrWhiteSpace(Get(data, "blockReason"))) return default;
            var references = AlfafileRows(data, "videoReferences");
            foreach (var row in references)
            {
                if (!string.Equals(Get(row, "format"), "hls", StringComparison.OrdinalIgnoreCase) || IsArchiveFlagSet(Get(row, "drm"))) continue;
                var playlist = ReadMediaLink(page, Get(row, "url"));
                if (!IsPublishedFileDelivery(playlist)) continue;
                var labels = new[] { Get(data, "programTitle"), Get(data, "episodeTitle") }.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct();
                string title = string.Join(" - ", labels);
                return (page, playlist, title.Length == 0 ? EGalleryTitle(page, html) : FileNames.Safe(title));
            }
        }
        var fallback = SMediaCandidates(page, html, false, false).FirstOrDefault().Address;
        return fallback != null && IsPlaylist(fallback) ? (page, fallback, EGalleryTitle(page, html)) : default;
    }

    private async Task<Package> DiscoverSvt(Uri source, string destination, CancellationToken token)
    {
        if (!IsSvtPage(source)) return null;
        var (page, media, title) = await ReadSvtVideo(source, token);
        return media == null ? null : await DiscoverHlsPackage(JPublicAddress(source), media, title, destination, token, page);
    }

    private async Task<Package> DiscoverSwrLegacy(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "swrmediathek.de") || source.AbsolutePath != "/player.htm" ||
            !SwrShow.IsMatch(HttpUtility.ParseQueryString(source.Query)["show"] ?? "")) return null;
        using var redirect = await GetFollowing(JPublicAddress(source), token, (_, target) =>
        {
            if (target.Scheme != "https" || !(IsPostVideoAddress(target, "swrmediathek.de") || IsPostVideoAddress(target, "ardmediathek.de")))
                throw new IOException("The legacy SWR link redirected outside the broadcaster.");
        });
        var current = redirect.RequestMessage.RequestUri;
        return redirect.IsSuccessStatusCode && IsPostVideoAddress(current, "ardmediathek.de")
            ? await DiscoverArdMediathek(current, destination, token) : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverSweetOrSxr(Uri source, string destination, CancellationToken token)
    {
        string domain = FolderDomain(source);
        bool sweet = SweetSites.Contains(domain) && SweetPost.IsMatch(source.AbsolutePath);
        if (!sweet && (!SxrSites.Contains(domain) || !SxrPost.IsMatch(source.AbsolutePath))) return null;
        Uri origin = new("https://" + source.Host + "/");
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, JPublicAddress(source), jar, token, siteName: domain);
        if (ShareChallenge.IsMatch(html)) return null;
        var links = new HashSet<Uri>();
        foreach (var address in SPageLinks(page, html))
        {
            if (IsPublicRelayTarget(address, domain) && !SweetSites.Contains(FolderDomain(address)) &&
                !SxrSites.Contains(FolderDomain(address))) links.Add(address);
            if (sweet && IsTakefileOrigin(origin, address) && address.AbsolutePath.TrimEnd('/') == "/goto" && address.Query.Length is > 1 and < 3500)
            {
                string value = Uri.UnescapeDataString(address.Query.Substring(1));
                try
                {
                    string decoded = Encoding.UTF8.GetString(DecodeBundleBase64(value));
                    var target = ReadMediaLink(page, decoded);
                    if (IsPublicRelayTarget(target, domain)) links.Add(target);
                }
                catch (FormatException) { }
            }
        }
        if (sweet)
        {
            foreach (string id in SweetDownloadId.Matches(html).Cast<Match>().Select(match => match.Groups["value"].Value).Distinct())
            {
                var (_, payload) = await ReadScopedMemberPage(origin, new Uri(origin, "get_file.php"), jar, token,
                    new Dictionary<string, string> { ["id"] = id }, domain, request => request.Headers.Referrer = page);
                var data = ReadProviderJsonObject(payload);
                foreach (var address in SPageLinks(page, Get(data, "htmlcode") ?? ""))
                    if (IsPublicRelayTarget(address, domain)) links.Add(address);
            }
            foreach (var candidate in SMediaCandidates(page, html, true, false))
                if (IsPublicRelayTarget(candidate.Address, domain) && !IsPlaylist(candidate.Address)) links.Add(candidate.Address);
        }
        var packages = await DiscoverBundleTargets(links, destination, token);
        if (packages.Count == 1)
        {
            packages[0].Source = source;
            packages[0].Name = EGalleryTitle(page, html);
        }
        return packages;
    }

    private async Task<Package> DiscoverSxyPix(Uri source, string destination, CancellationToken token)
    {
        if (!PixSites.Any(domain => IsPostVideoAddress(source, domain))) return null;
        string gallery = source.AbsolutePath == "/watch" ? HttpUtility.ParseQueryString(source.Query)["g"] :
            FilePageValue(SxyPixRoute, source.AbsolutePath);
        if (gallery == null || !SxyPixId.IsMatch(gallery)) return null;
        using var publication = await GetFollowing(JPublicAddress(source), token, (_, target) =>
        {
            if (target.Scheme != "https" || !PixSites.Any(domain => IsPostVideoAddress(target, domain)))
                throw new IOException("The gallery redirected outside SxyPix.");
        });
        if (!publication.IsSuccessStatusCode) return null;
        var page = publication.RequestMessage.RequestUri;
        var html = await ReadText(publication.Content, token);
        var values = SxyPixSettings.Matches(html).Cast<Match>().ToLookup(match => match.Groups["key"].Value,
            match => HttpUtility.HtmlDecode(match.Groups["value"].Value), StringComparer.OrdinalIgnoreCase);
        string photo = values["photoid"].FirstOrDefault();
        string context = values["x"].FirstOrDefault();
        var markup = new List<string> { html };
        if (context != null && photo != null && SxyPixId.IsMatch(photo))
        {
            var form = new Dictionary<string, string> { ["x"] = context, ["pid"] = photo, ["ghash"] = gallery, ["width"] = "1720" };
            if (values["aid"].FirstOrDefault() is { } album) form["aid"] = album;
            Uri origin = new(page.GetLeftPart(UriPartial.Authority));
            var jar = new CookieContainer();
            if (publication.Headers.TryGetValues("Set-Cookie", out var cookies))
                foreach (string cookie in cookies)
                    try { jar.SetCookies(page, cookie); }
                    catch (CookieException) { }
            var (_, payload) = await ReadScopedMemberPage(origin, new Uri(origin, "php/gall.php"), jar, token, form, "SxyPix", request =>
            {
                request.Headers.Referrer = page;
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            });
            var data = ReadProviderJsonObject(payload);
            if (data?.TryGetValue("r", out var rows) == true && rows is IList galleryRows) markup.InsertRange(0, galleryRows.OfType<string>());
        }
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        var seen = new HashSet<Uri>();
        foreach (var part in markup)
            foreach (Match entry in SxyPixImage.Matches(part))
            {
                var address = ReadMediaLink(page, entry.Groups["value"].Value);
                if (!IsPublishedFileDelivery(address) || FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".gif") ||
                    !seen.Add(address)) continue;
                string name = $"{seen.Count:D3}_{Uri.UnescapeDataString(address.Segments.Last())}";
                AddEGalleryFile(package, address, name);
            }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedSNordic(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null || saved.Hds != null) return null;
        if (saved.EngineHost == "svtse")
        {
            var page = IsSvtPage(saved.Url) ? saved.Url : IsSvtPage(source) ? source : null;
            if (page == null) return null;
            var package = await DiscoverSvt(page, destination, token);
            var current = MatchQueuedHlsVariant(saved, package);
            if (current != null) current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
            return current;
        }
        if (source == null || !IsPublishedFileDelivery(saved.Url)) return null;
        IReadOnlyList<Package> packages = saved.EngineHost switch
        {
            "swrmediathekdedecrypter" => new[] { await DiscoverSwrLegacy(source, destination, token) },
            "sxypixcom" => new[] { await DiscoverSxyPix(source, destination, token) },
            _ => await DiscoverSweetOrSxr(source, destination, token)
        };
        return await MatchQueuedSCollection(saved, source, packages, probeDirect: saved.EngineHost == "sxypixcom", token);
    }
}

