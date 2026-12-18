using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Recordbate = "recordbate.com";
    private const string Recu = "recu.me";
    private const string RecTube = "rec-tube.com";
    private const string RedTube = "redtube.com";
    private static readonly string[] RecuDomains = { Recu, "recurbate.me", "recurbate.com", "recurbate.xyz", "recurbate.cc" };
    private static readonly string[] RedTubeDomains = { RedTube, "redtube.cn.com", "redtube.tv", "redtube.com.br" };
    private static readonly Regex RecordbatePage = Route(@"/videos/[a-z0-9_-]+");
    private static readonly Regex RecuPage = Route(@"/(?:[a-z0-9_-]+/)?video/(?<value>[0-9]+)(?:/play)?");
    private static readonly Regex RecordingProfile = Route(@"/performer/(?<name>[a-z0-9_-]+)(?:/(?:page/)?[0-9]+)?");
    private static readonly Regex RecordingId = new(@"\A[0-9]{1,18}\z");
    private static readonly Regex RecTubePage = Route(@"/watch/(?<value>[0-9]+)");
    private static readonly Regex RecTubeFileId = new(
        """\bvar\s+id\s*=\s*["'](?<value>[0-9]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RecuSignOut = new("""\bhref\s*=\s*["'][^"']*/signout/?["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RecuPlayer = new(@"<[^>]*\bdata-video-id\s*=[^>]+>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RedTubeId = new(@"\A[0-9]{4,18}\z");
    private sealed record RecordingsPage(Uri Page, string Title, Uri Media, bool Playlist, CookieContainer Cookies);

    private static string RecordingProvider(Uri source)
    {
        if (IsPostVideoAddress(source, Recordbate) && RecordbatePage.IsMatch(source.AbsolutePath)) return Recordbate;
        if (IsPostVideoAddress(source, RecTube) && RecTubePage.IsMatch(source.AbsolutePath)) return RecTube;
        if (RecuDomains.Any(domain => IsPostVideoAddress(source, domain)) && RecordingId.IsMatch(RecuVideoId(source))) return Recu;
        return RedTubeDomains.Any(domain => IsPostVideoAddress(source, domain)) && RedTubeId.IsMatch(RedTubeVideoId(source)) ? RedTube : null;
    }

    private static string RecuVideoId(Uri source) => source.AbsolutePath.Equals("/play.php", StringComparison.OrdinalIgnoreCase)
        ? HttpUtility.ParseQueryString(source.Query)["video"] ?? "" : FilePageValue(RecuPage, source.AbsolutePath);

    private static string RedTubeVideoId(Uri source) => source.Host.StartsWith("embed.", StringComparison.OrdinalIgnoreCase)
        ? HttpUtility.ParseQueryString(source.Query)["id"] ?? "" : source.AbsolutePath.Trim('/');

    internal static bool IsRecordingForAccount(Uri source, string provider) => (provider is Recu or Recordbate) &&
        (RecordingProvider(source) == provider || RecordingProfile.IsMatch(source.AbsolutePath) &&
            (provider == Recordbate ? IsPostVideoAddress(source, Recordbate) : RecuDomains.Any(host => IsPostVideoAddress(source, host))));

    private static Uri RecordingsOrigin(string provider) => new("https://" + (provider == RedTube ? "www." : "") + provider + "/");

    private static CookieContainer RecordingCookies(SavedAccount account, Uri origin)
    {
        var jar = new CookieContainer();
        if (account == null) return jar;
        if (!account.Enabled || ReadSiteCookieHeader(account.Secret(), account.Provider, origin.Host) is not { } cookie)
            throw new IOException($"Enter valid browser session cookies for {account.Provider}.");
        ImportTakefileSession(jar, origin, cookie, account.Provider);
        return jar;
    }

    private async Task CheckRecordingAccount(SavedAccount account, CancellationToken token)
    {
        var origin = RecordingsOrigin(account.Provider);
        var jar = RecordingCookies(account, origin);
        string path = account.Provider == Recordbate ? "myaccount" : "account";
        var (_, html) = await ReadScopedMemberPage(origin, new Uri(origin, path), jar, token, siteName: account.Provider);
        if (!(account.Provider == Recordbate ? MemberLogoutLink : RecuSignOut).IsMatch(html))
            throw new IOException($"{account.Provider} did not accept the saved browser session.");
        account.EngineStatus = "Signed in";
    }

    private async Task<RecordingsPage> ReadRecording(Uri source, string provider, SavedAccount account, bool? playlist,
        CancellationToken token)
    {
        var origin = RecordingsOrigin(provider);
        var jar = RecordingCookies(account, origin);
        string path = provider == Recu ? "/video/" + RecuVideoId(source) + "/play" :
            provider == RedTube ? "/" + RedTubeVideoId(source) : source.PathAndQuery;
        var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, path), jar, token, siteName: provider);
        string title = EGalleryTitle(page, html);
        var media = new List<(Uri Address, bool Playlist, bool Official, int Height)>();
        AddSources(page, html);
        if (provider == Recu)
        {
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                string raw = ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href");
                var delivery = ReadMediaLink(page, raw);
                if (IsTakefileOrigin(origin, delivery) && delivery.AbsolutePath.TrimEnd('/') == "/video/" + RecuVideoId(source) + "/download")
                    Add(media, page, raw, "", "", true);
            }
            if (media.Count == 0)
                foreach (Match tag in RecuPlayer.Matches(html))
                {
                    string key = ReadHtmlAttribute(tag.Value, "data-token");
                    if (!ValidPortalToken(key)) continue;
                    var (_, body) = await ReadScopedMemberPage(origin, new Uri(origin,
                        "/api/video/" + RecuVideoId(source) + "?token=" + Uri.EscapeDataString(key)), jar, token, siteName: provider);
                    AddSources(page, body);
                    break;
                }
        }
        if (provider == RecTube && media.Count == 0)
        {
            var (frame, markup) = await ReadScopedMemberPage(origin,
                new Uri(origin, "/embed/" + FilePageValue(RecTubePage, source.AbsolutePath) + "/"), jar, token, siteName: provider);
            if (markup.IndexOf("daily view limit", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new IOException("RecTube reports that the daily view limit was reached.");
            AddSources(frame, markup);
            string id = FilePageValue(RecTubeFileId, markup);
            if (media.Count == 0 && id.Length > 0)
            {
                var delivery = await ReadPRelayLocation(new Uri(origin, "/file/" + id + "/"), token);
                if (delivery != null) Add(media, frame, delivery.AbsoluteUri, "", "", true);
            }
            page = frame;
        }
        if (provider == RedTube)
            foreach (Match manifest in HubManifest.Matches(html))
                foreach (var entry in PSourceRows(ReadHubArray(html, manifest.Groups["value"].Index)))
                {
                    var url = ReadMediaLink(page, Get(entry, "videoUrl"));
                    if (!IsPublishedFileDelivery(url)) continue;
                    string format = Get(entry, "format");
                    if (format == "mp4" && !url.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
                        (RedTubeDomains.Any(domain => IsPostVideoAddress(url, domain)) || IsPostVideoAddress(url, "redtubefiles.com")))
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, url);
                        request.Headers.Referrer = page;
                        using var response = await SendForHeaders(request, token);
                        if (response.IsSuccessStatusCode)
                            foreach (var variant in PSourceRows(await ReadText(response.Content, token)))
                                Add(media, page, Get(variant, "videoUrl"), "video/mp4", Get(variant, "quality"), false);
                    }
                    else Add(media, page, url.AbsoluteUri, format == "hls" ? "application/x-mpegURL" : "", Get(entry, "quality"), false);
                }
        var selected = media.Where(item => playlist == null || item.Playlist == playlist)
            .OrderByDescending(item => item.Official).ThenByDescending(item => item.Height).ThenBy(item => item.Playlist).FirstOrDefault();
        return new(page, title, selected.Address, selected.Playlist, jar);

        void AddSources(Uri parent, string markup)
        {
            foreach (Match tag in ImageAssetTag.Matches(markup))
                if (tag.Groups["tag"].Value.ToLowerInvariant() is "source" or "video")
                {
                    string attrs = tag.Groups["attrs"].Value;
                    Add(media, parent, ReadHtmlAttribute(attrs, "src"), ReadHtmlAttribute(attrs, "type"), ReadHtmlAttribute(attrs, "label"), false);
                }
            foreach (var item in HPublishedVideo(parent, markup)) Add(media, parent, item.AbsoluteUri, "", "", false);
        }

        void Add(List<(Uri Address, bool Playlist, bool Official, int Height)> items, Uri parent, string raw,
            string type, string quality, bool official)
        {
            var target = ReadMediaLink(parent, raw);
            if (!IsPublishedFileDelivery(target) || items.Any(item => item.Address == target)) return;
            bool hls = IsPlaylist(target) || type.IndexOf("mpegurl", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!hls && !official && !type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) &&
                FileNames.Category(target.AbsolutePath) != FileCategory.Video) return;
            int height = int.TryParse(FilePageValue(PHeight, quality ?? ""), out int parsed) ? parsed : EMediaQuality(target);
            items.Add((target, hls, official, height));
        }
    }

    private async Task<Package> DiscoverRecording(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string provider = RecordingProvider(source);
        if (provider == null || account != null && !IsRecordingForAccount(source, account.Provider)) return null;
        var result = await ReadRecording(source, provider, account, null, token);
        if (result.Media == null) return null;
        var package = result.Playlist ? await DiscoverHlsPackage(source, result.Media, result.Title, destination, token, result.Page) :
            new Package { Source = source, Name = result.Title, Destination = destination };
        if (package == null) return null;
        if (!result.Playlist)
        {
            string extension = FileNames.Extension(result.Media.AbsolutePath);
            if (extension.Length == 0) extension = ".mp4";
            AddEGalleryFile(package, source, result.Title.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? result.Title : result.Title + extension);
            if (provider == Recu) package.Files[0].HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumChunks: 2);
        }
        package.Account = account;
        foreach (var file in package.Files) BindFileToAccount(file, account);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedRecording(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        string provider = saved.EngineHost switch
        {
            "recordbatecomprofile" => Recordbate,
            "recurbatecomprofile" => Recu,
            "rectubecom" => RecTube,
            "redtubecom" => RedTube,
            _ => saved.EngineHost
        };
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != provider || saved.Dash != null)
            return null;
        bool IsPage(Uri address) => RecordingProvider(address) == provider;
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverRecording(page, destination, account, token);
        if (package?.Files.Any(file => file.Hls != null) == true)
        {
            var item = MatchQueuedHlsVariant(saved, package);
            if (item != null) item.RelativeFolder = saved.RelativeFolder ?? item.RelativeFolder;
            return item;
        }
        if (saved.Hls != null) return null;
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancel) => OpenRecording(file, provider, account, range, cancel), token,
            !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<Package> DiscoverRecordingProfile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var match = RecordingProfile.Match(source.AbsolutePath);
        if (!match.Success) return null;
        string provider = IsPostVideoAddress(source, Recordbate) ? Recordbate : RecuDomains.Any(host => IsPostVideoAddress(source, host)) ? Recu : null;
        if (provider == null || account != null && account.Provider != provider) return null;
        var origin = RecordingsOrigin(provider);
        var jar = RecordingCookies(account, origin);
        var page = new Uri(origin, source.PathAndQuery);
        string profile = match.Groups["name"].Value;
        var package = new Package { Source = page, Name = profile, Destination = destination, Account = account };
        var seen = new HashSet<Uri>();
        var pages = new HashSet<Uri>();
        while (page != null && pages.Add(page))
        {
            var (address, html) = await ReadScopedMemberPage(origin, page, jar, token, siteName: provider);
            Uri next = null;
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = anchor.Groups["attributes"].Value;
                var target = ReadMediaLink(address, ReadHtmlAttribute(attrs, "href"));
                if (!IsTakefileOrigin(origin, target)) continue;
                if (RecordingProvider(target) == provider && seen.Add(target))
                {
                    var child = await DiscoverRecording(target, destination, account, token);
                    if (child != null) package.Files.AddRange(child.Files);
                }
                var other = RecordingProfile.Match(target.AbsolutePath);
                if (other.Success && other.Groups["name"].Value == profile && !pages.Contains(target) &&
                    (ReadHtmlAttribute(attrs, "rel") == "next" ||
                        ReadHtmlAttribute(attrs, "class").Split(' ').Contains("page-link") ||
                        target.AbsolutePath.StartsWith("/performer/" + profile + "/page/", StringComparison.OrdinalIgnoreCase)))
                    next ??= target;
            }
            page = next;
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenRecording(DownloadFile file, string provider, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && (account is not { Enabled: true } || account.Provider != provider))
            throw new IOException("Select the saved recording account.");
        var result = await ReadRecording(file.Url, provider, file.RequiresAccount ? account : null, false, token);
        if (result.Media == null) throw new IOException("The recording provider did not renew its download link.");
        var origin = RecordingsOrigin(provider);
        return await OpenKFileDelivery(file, result.Media, (request, target) =>
        {
            if (IsTakefileOrigin(origin, target))
            {
                string cookie = result.Cookies.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range(request, target);
        }, token, result.Page);
    }
}
