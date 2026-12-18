using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Kika = "kika.de";
    private const string Katholisch = "katholisch.de";
    private const string KeepShield = "keepshield.org";
    private static readonly Uri KikaOrigin = new("https://www.kika.de/");
    private static readonly Regex KikaVideo = new(@"/videos/(?:filme/)?(?<slug>[a-z0-9-]+)/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex KikaArdId = new(@"\Aard-(?<id>[a-z0-9_-]{2,300})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex KikaTitleSuffix = new(@"\s*\(Hörfassung\)\s*|\s*\|\s*KiKA\s*\z|\A\s*Filme:\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex KatholischPath = new(@"\A/video/[0-9]+[a-z0-9-]*/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex KatholischTitleSuffix = new(@"\s*-\s*katholisch\.de\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KeepShieldPath = new(@"\A/(?:safe|katf)/(?<id>[a-f0-9]{8,})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex KeepLinksPath = new(@"\A/(?:p[0-9]*|d)/(?<id>[a-z0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex KeepShieldLinks = new("""\bvar\s+allLinks\s*=\s*(?<links>\[[^;]+\])\s*;""",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex KeepShieldDelay = new(@"\bseconds\s*=\s*(?<duration>[0-9]{1,4})\b",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex KeepCheckedLinks = new("""\bdata-check-url\s*=\s*["'](?<url>[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KeepVisibleLinks = new(
        """<(?:label|lable)\b[^>]+class\s*=\s*["'][^"']*\bnum(?:live|direct)\b[^"']*["'][^>]*>(?<body>.*?)</a>""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsKatholischVideo(Uri source) => IsPostVideoAddress(source, Katholisch) && KatholischPath.IsMatch(source.AbsolutePath);

    private async Task<(Uri Page, Uri Playlist, string Title)> ReadKatholischVideo(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Katholisch, token);
        if (html == null) return default;
        var playlist = HPublishedVideo(page, html).FirstOrDefault(address =>
            FileNames.Extension(address.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase));
        return (page, playlist, KatholischTitleSuffix.Replace(EGalleryTitle(page, html), ""));
    }

    private async Task<DownloadFile> ResolveQueuedKBroadcaster(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        bool katholisch = saved.EngineHost is "katholischde" or Katholisch;
        bool IsPage(Uri address) => katholisch ? IsKatholischVideo(address) :
            IsPostVideoAddress(address, Kika) && KikaVideo.IsMatch(address.AbsolutePath);
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverKBroadcaster(page, destination, token);
        if (katholisch || saved.Hls != null) return MatchQueuedHlsVariant(saved, package);
        var matches = package?.Files.Where(file => file.Hls == null && file.Url == saved.Url &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        return await RestorePublicListedFile(saved, matches[0], page, address => address == saved.Url, token);
    }

    private async Task<Package> DiscoverKBroadcaster(Uri source, string destination, CancellationToken token)
    {
        if (IsKatholischVideo(source))
        {
            var (page, playlist, broadcastTitle) = await ReadKatholischVideo(source, token);
            return playlist == null ? null : await DiscoverHlsPackage(page, playlist, broadcastTitle, destination, token, page);
        }
        if (!IsPostVideoAddress(source, Kika)) return null;
        string slug = KikaVideo.Match(source.AbsolutePath).Groups["slug"].Value;
        if (slug.Length == 0) return null;
        var metadata = await ReadKikaJson(slug, token);
        if (metadata == null) return null;
        string id = KikaArdId.Match(Get(metadata, "externalId") ?? "").Groups["id"].Value;
        if (id.Length > 0)
        {
            var mirror = new Uri("https://www.ardmediathek.de/video/kika/video/ard/" + id);
            if (await DiscoverArdMediathek(mirror, destination, token) is { } ard) return ard;
        }
        string titleFromApi = Get(metadata, "title") ?? Get(metadata, "name");
        if (string.IsNullOrWhiteSpace(titleFromApi))
        {
            var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Kika, token);
            titleFromApi = html == null ? slug : EGalleryTitle(page, html);
        }
        string title = FileNames.Safe(KikaTitleSuffix.Replace(WebUtility.HtmlDecode(titleFromApi), "").Trim());
        var data = await ReadKikaJson(slug + "/assets", token);
        if (data == null) return null;
        var package = new Package { Source = source, Name = title, Destination = destination };
        var added = new HashSet<Uri>();
        foreach (var asset in ArdObjects(data, "assets"))
        {
            if (!string.Equals(Get(asset, "type"), "progressive", StringComparison.OrdinalIgnoreCase) ||
                ReadMediaLink(KikaOrigin, Get(asset, "url")) is not { } address || !added.Add(address)) continue;
            long? size = Number(asset, "fileSize");
            long? height = Number(asset, "frameHeight");
            string name = Get(asset, "fileName");
            if (string.IsNullOrWhiteSpace(name) || Guid.TryParse(Path.GetFileNameWithoutExtension(name), out _))
                name = title + (height > 0 ? $"-{height}p" : "") + ".mp4";
            AddEGalleryFile(package, address, name, size > 0 ? size : null);
        }
        if (ReadMediaLink(KikaOrigin, Get(data, "webvttUrl")) is { } captions && added.Add(captions))
            AddEGalleryFile(package, captions, title + ".vtt");
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<Dictionary<string, object>> ReadKikaJson(string slug, CancellationToken token)
    {
        using var response = await GetFollowing(new Uri(KikaOrigin, "_next-api/proxy/v1/videos/" + slug), token, (request, address) =>
        {
            if (!IsTakefileOrigin(KikaOrigin, address)) throw new InvalidDataException("The catalog redirected outside KiKA.");
            request.Headers.Accept.ParseAdd("application/json");
        });
        if (!response.IsSuccessStatusCode) return null;
        string text = await ReadText(response.Content, token);
        return text.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(text) : null;
    }

    private static string KeepCollectionSite(Uri source) =>
        IsPostVideoAddress(source, KeepShield) ? KeepShield :
        IsPostVideoAddress(source, "kprotector.com") ? "kprotector.com" :
        IsPostVideoAddress(source, "keeplinks.org") || IsPostVideoAddress(source, "keeplinks.me") ||
        IsPostVideoAddress(source, "keeplinks.co") || IsPostVideoAddress(source, "keeplinks.eu") ? "keeplinks.org" : null;

    private async Task<IReadOnlyList<Package>> DiscoverKLinkCollection(Uri source, string destination, CancellationToken token)
    {
        string site = KeepCollectionSite(source);
        if (site == null) return null;
        string id = (site == KeepShield ? KeepShieldPath : KeepLinksPath).Match(source.AbsolutePath).Groups["id"].Value;
        if (id.Length == 0) return null;
        var origin = new Uri("https://" + site + "/");
        var start = new Uri(origin, source.PathAndQuery);
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, start, jar, token, siteName: site);
        var (passwordAction, passwordFields) = ReadRegionalForm(origin, page, html, (_, form) =>
            TakefileInputs.Matches(form).Cast<Match>().Any(input => ReadHtmlAttribute(input.Groups["attributes"].Value, "name") == "password"));
        if (passwordAction != null)
        {
            passwordFields["password"] = await ReadDropCollectionPassword(id, token);
            (page, html) = await ReadScopedMemberPage(origin, passwordAction, jar, token, passwordFields, site);
        }
        if (site == KeepShield && !ShareChallenge.IsMatch(html))
        {
            var timer = TakefileForms.Matches(html).Cast<Match>().FirstOrDefault(form =>
                ReadHtmlAttribute(form.Groups["attributes"].Value, "id") == "timer-form");
            if (timer != null)
            {
                var (action, fields) = ReadRegionalForm(origin, page, timer.Value, (_, _) => true);
                if (action != null && int.TryParse(KeepShieldDelay.Match(html).Groups["duration"].Value, out int seconds) && seconds <= 120)
                {
                    if (seconds > 0) await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                    (page, html) = await ReadScopedMemberPage(origin, action, jar, token, fields, site);
                }
            }
        }
        var addresses = new HashSet<Uri>();
        if (!ShareChallenge.IsMatch(html) && !ConexaoChallenge.IsMatch(html))
        {
            if (site == KeepShield)
            {
                string links = KeepShieldLinks.Match(html).Groups["links"].Value;
                if (links.Length > 0 && Parse("{\"links\":" + links + "}")?.TryGetValue("links", out var items) == true &&
                    items is System.Collections.IEnumerable entries)
                    foreach (var item in entries.OfType<string>()) Add(item);
                foreach (Match match in KeepCheckedLinks.Matches(html)) Add(match.Groups["url"].Value);
            }
            else
                foreach (Match item in KeepVisibleLinks.Matches(html))
                    foreach (Match url in LinkListAddresses.Matches(WebUtility.HtmlDecode(item.Groups["body"].Value))) Add(url.Value);
        }
        if (addresses.Count == 0 && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (selected != null) Add(selected.AbsoluteUri);
        }
        return await DiscoverBundleTargets(addresses, destination, token);

        void Add(string raw)
        {
            var url = ReadMediaLink(page, raw);
            if (url != null && KeepCollectionSite(url) == null) addresses.Add(url);
        }
    }
}
