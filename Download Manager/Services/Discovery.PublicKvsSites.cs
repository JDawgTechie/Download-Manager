using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private sealed record PublicKvsSite(string[] Domains, Regex Path, int Chunks = 1);
    private sealed record PublicKvsStream(Uri Address, Uri Referrer, bool Playlist, int Height, bool Official);
    private sealed record PublicKvsPage(Uri Page, string Title, List<PublicKvsStream> Streams, HashSet<Uri> Embeds)
    {
        internal PublicKvsStream Pick(bool? playlist = null) => Streams
            .Where(item => playlist == null || item.Playlist == playlist.Value)
            .OrderByDescending(item => item.Official).ThenByDescending(item => item.Height)
            .ThenBy(item => item.Playlist).FirstOrDefault();
    }

    private static readonly Regex PublicKvsDefaultPath = new(
        @"\A/(?:[a-z]{2}/)?(?:embed/[0-9]+|videos?/(?:[0-9]+(?:/[\w-]+)?|[\w-]+))/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex PublicKvsNumericPath = new(@"\A/(?:embed|videos)/[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex PublicKvsBareIdPath = new(
        @"\A/(?:[a-z]{2}/)?(?:embed/[0-9]+|[0-9]+/[\w-]+)/?\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PublicKvsIdSlugPath = new(
        @"\A/(?:[a-z]{2}/)?(?:embed/[0-9]+|[0-9]+-[\w-]+)/?\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PublicKvsSlugPath = new(
        @"\A/(?:[a-z]{2}/)?(?:(?:embed/[0-9]+)|(?:videos?/)?[a-z0-9][a-z0-9_-]+)/?\z",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PublicKvsEmbed = new(@"\A/(?:[a-z]{2}/)?embed/(?<id>[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex PublicKvsQuality = new(@"(?<height>[0-9]{3,4})p\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PublicKvsPlayerField = new(
        """\b(?<key>video(?:_alt(?:_[0-9]+)?)?_url)(?:["'])?\s*:\s*(?<quote>["'])(?<address>[^"'<>]+)\k<quote>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PublicKvsPlayerTitle = new(
        """\b(?<key>video(?:_alt(?:_[0-9]+)?)?_url)_text(?:["'])?\s*:\s*["'](?<label>[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    internal const string Porntn = "porntn.com";
    internal const string Porntrex = "porntrex.com";
    private static readonly Regex PorntrexCollection = Route(@"/(?<kind>albums|playlists)/[0-9]+/[a-z0-9-]+");
    private static readonly HashSet<string> PublicKvsPageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "categories", "category", "contact", "dmca", "faq", "index", "latest", "login", "members", "popular",
        "privacy", "register", "search", "signup", "tags", "terms", "videos"
    };
    private static readonly string[] RuleVideoDomains = { "rule34video.com", "rule34video.party", "rule34gen.com" };
    private static readonly string[] PrivateRecordsDomains =
        { "privaterecords.life", "private-records.com", "webcamvau.com", "privat-zapisi.biz" };
    private static readonly Regex PrivateRecordsPage = Route(@"/videos/(?<id>[0-9]+)-[a-z0-9-]+\.html");

    private static readonly PublicKvsSite[] PublicKvsSites =
    {
        new(new[] { "vip.huyamba.mobi", "caramba.huyamba.mobi", "mobi.huyamba.mobi", "rt.huyamba.mobi", "x.huyamba.mobi",
            "lx.mambahuyamba.com", "web.mambahuyamba.com", "sx.mambahuyamba.com", "deep.mambahuyamba.com", "most.mambahuyamba.com",
            "huyamba.info", "pornogovno.me" }, PublicKvsDefaultPath),
        new(new[] { "babestube.com", "foxytube.com", "moviesand.com", "submityourflicks.com" }, PublicKvsDefaultPath),
        new(new[] { "camhub.cc", "camhub.world", "camhub.one", "camhub.tv", "zzpornozz.xyz" }, PublicKvsDefaultPath),
        new(new[] { "camstreams.tv" }, PublicKvsDefaultPath),
        new(new[] { "perfectgirls.xxx", "perfectgirls.net", "perfektdamen.co" }, PublicKvsDefaultPath),
        new(new[] { "porn00.org", "pornalin.com", "porngem.com", "porngo.com", "pornhat.com", "porntry.com" }, PublicKvsDefaultPath),
        new(new[] { Porntn }, PublicKvsDefaultPath),
        new(new[] { TheyAreHuge, "tryboobs.com" }, Route(@"/(?:v/[a-z0-9_-]+|embed/[0-9]+)")),
        new(new[] { ThisVid }, PublicKvsDefaultPath),
        new(new[] { "tktube.com" }, PublicKvsDefaultPath),
        new(new[] { "tubewolf.com" }, Route(@"/(?:movies/[a-z0-9-]+|embed/[0-9]+)")),
        new(new[] { "uiporn.com" }, PublicKvsDefaultPath),
        new(new[] { "txxx.com", "txxx.me", "tubecup.com", "videotxxx.com", "txxx.tube", "txxxporn.tube" }, PublicKvsDefaultPath),
        new(new[] { ThotHub, "thothub.to" }, PublicKvsDefaultPath),
        new(new[] { Porntrex }, Route(@"/(?:video/[0-9]+/[a-z0-9-]+|embed/[0-9]+)")),
        new(new[] { "pornzog.com" }, Route(@"/video/[0-9]+(?:/[a-z0-9-]+)?")),
        new(new[] { "porrfilmer.biz" }, Route(@"/video/[0-9]+/[^/]+")),
        new(new[] { "rasha-porno.cc", "rasha-porno.com", "rasha-porno.top" }, Route(@"/video/[0-9]+")),
        new(RuleVideoDomains, Route(@"/(?:videos?/[0-9]+(?:/[^/]+)?|embed/[0-9]+)")),
        new(PrivateRecordsDomains, PrivateRecordsPage),
        new(new[] { "pervclips.com" }, new Regex(@"\A/tube/videos/[a-z0-9-]+/?\z", RegexOptions.IgnoreCase)),
        new(new[] { "milffox.com" }, new Regex(@"\A/porn-movies/[a-z0-9-]+/?\z", RegexOptions.IgnoreCase)),
        new(new[] { "homo.xxx" }, PublicKvsNumericPath),
        new(new[] { "thepornbang.com" }, PublicKvsSlugPath),
        new(new[] { "porngrey.net" }, PublicKvsSlugPath),
        new(new[] { "abxxx.com" }, PublicKvsDefaultPath),
        new(new[] { "fapnado.xxx", "fapnado.com" }, PublicKvsDefaultPath),
        new(new[] { "hclips.com", "videohclips.com", "privatehomeclips.com" }, PublicKvsDefaultPath),
        new(new[] { "camvideos.tv" }, PublicKvsBareIdPath),
        new(new[] { "alotporn.com" }, PublicKvsBareIdPath),
        new(new[] { "pisshamster.com" }, PublicKvsIdSlugPath),
        new(new[] { "watcherotic.com" }, PublicKvsDefaultPath),
        new(new[] { "pimpbunny.com" }, PublicKvsDefaultPath),
        new(new[] { "nudeyoga.net" }, PublicKvsSlugPath),
        new(new[] { "tabootube.xxx" }, PublicKvsSlugPath),
        new(new[] { "theclassicporn.com" }, PublicKvsDefaultPath),
        new(new[] { "watchporn.to" }, PublicKvsDefaultPath, 4),
        new(new[] { "fapnow.xxx" }, PublicKvsDefaultPath),
        new(new[] { "hdzog.com", "videohdzog.com", "hdzog.tube" }, PublicKvsDefaultPath),
        new(new[] { "love4porn.com" }, PublicKvsDefaultPath),
        new(new[] { "mypornhere.com" }, PublicKvsDefaultPath),
        new(new[] { "nudogram.com" }, PublicKvsDefaultPath),
        new(new[] { "pornado.xxx", "private-shows.net", "anon-v.com", "anon-v.lol", "anon-v.net", "anon-v.org", "anon-v.ru",
            "anon-v.su", "anon-v.to", "anon-v.tube", "anon-v.vip", "anon-v.wtf", "anon-v.xyz" }, PublicKvsDefaultPath),
        new(new[] { "sexwebvideo.com", "sexwebvideo.net", "videowebcam.tv" }, PublicKvsDefaultPath),
        new(new[] { "shooshtime.com" }, PublicKvsDefaultPath),
        new(new[] { "kvs-demo.com" }, PublicKvsDefaultPath, 2),
        new(new[] { "kamababax.com", "kamababa.desi", "kamababa.com", "kamababa2.com" }, PublicKvsSlugPath)
    };

    private static bool IsPublicKvsHost(Uri address, PublicKvsSite site) =>
        site.Domains.Any(domain => IsPostVideoAddress(address, domain));

    private static PublicKvsSite PublicKvsRoute(Uri address)
    {
        if (!IsWebDestination(address) || !address.IsDefaultPort) return null;
        if (PublicKvsPageNames.Contains(Path.GetFileName(address.AbsolutePath.TrimEnd('/')))) return null;
        return PublicKvsSites.FirstOrDefault(site => IsPublicKvsHost(address, site) && site.Path.IsMatch(address.AbsolutePath));
    }

    private static bool IsPrivateRecordsLegacyPage(Uri address) =>
        IsPostVideoAddress(address, "privaterecords.com") && address.Host is ("privaterecords.com" or "www.privaterecords.com") &&
        PrivateRecordsPage.IsMatch(address.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedPrivateRecords(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        bool IsPage(Uri address) => IsPrivateRecordsLegacyPage(address) ||
            PublicKvsRoute(address)?.Domains == PrivateRecordsDomains;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var retained = ReadSavedCrawlerValues(descriptor, properties, "URL", "url", "mainlink", "URL_CONTENT",
            "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER").Select(DirectHttpAddress).Where(IsPage);
        var pages = ReadQueuedStreamPages(saved, source, IsPage).Concat(retained).ToArray();
        if (pages.Length == 0 || pages.Select(page => PrivateRecordsPage.Match(page.AbsolutePath).Groups["id"].Value)
            .Distinct(StringComparer.Ordinal).Skip(1).Any()) return null;
        var retainedAssets = ReadSavedCrawlerValues(descriptor, properties, "directurl", "directURL", "directlink")
            .Select(DirectHttpAddress).Prepend(saved.Url)
            .Where(address => IsPublishedFileDelivery(address) && !IsPage(address) &&
                (FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm" or ".flv" ||
                    address.AbsolutePath.StartsWith("/get_file/", StringComparison.OrdinalIgnoreCase)))
            .Select(address => PublicKvsSavedAsset + PublishedMediaIdentity(address));
        var selections = pages.Select(page => page.Fragment).Where(fragment => fragment.StartsWith(PublicKvsSavedAsset, StringComparison.Ordinal))
            .Concat(retainedAssets).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (selections.Length > 1) return null;
        var original = pages.FirstOrDefault(page => !IsPrivateRecordsLegacyPage(page)) ?? pages[0];
        if (saved.Hls == null && selections.Length == 0 && IsPrivateRecordsLegacyPage(saved.Url))
        {
            string path = Path.GetFileNameWithoutExtension(saved.Url.AbsolutePath.TrimEnd('/'));
            string slug = path.Substring(path.IndexOf('-') + 1).Replace('-', ' ');
            string name = Path.GetFileNameWithoutExtension(saved.Name)?.Replace('-', ' ');
            if (!string.Equals(slug, name, StringComparison.OrdinalIgnoreCase)) return null;
        }
        var canonical = new UriBuilder(JPublicAddress(original))
        {
            Host = IsPrivateRecordsLegacyPage(original) ? PrivateRecordsDomains[0] : original.Host,
            Query = "", Fragment = selections.FirstOrDefault()?.TrimStart('#') ?? ""
        }.Uri;
        return await ResolveQueuedPublicKvs(saved, source, destination, token, restoredPage: canonical);
    }

    internal static bool IsPublicKvsMemberPath(Uri source, string provider) =>
        (provider is Porntn or Porntrex or TheyAreHuge or ThisVid or ThotHub) && (PublicKvsRoute(source)?.Domains[0] == provider ||
            provider == Porntrex && IsPostVideoAddress(source, Porntrex) && PorntrexCollection.IsMatch(source.AbsolutePath) ||
            provider == ThisVid && IsPostVideoAddress(source, ThisVid) &&
            (ThisAlbum.IsMatch(source.AbsolutePath) || ThisPlaylistVideo.IsMatch(source.AbsolutePath)));

    private async Task<IReadOnlyList<Package>> DiscoverKvsPublicSite(Uri source, string destination, SavedAccount account, bool expand,
        CancellationToken token)
    {
        var site = PublicKvsRoute(source);
        if (site == null || account != null && !IsPublicKvsMemberPath(source, account.Provider)) return null;
        var media = await ReadPublicKvsMedia(source, site, token, account);
        var stream = media.Pick();
        if (stream == null)
            return expand && account == null ? await DiscoverBundleTargets(media.Embeds.Where(address => !IsPublicKvsHost(address, site)), destination, token) : null;
        Package package;
        if (stream.Playlist)
            package = await DiscoverHlsPackage(media.Page, stream.Address, media.Title, destination, token, stream.Referrer);
        else
        {
            package = new Package { Source = media.Page, Name = media.Title, Destination = destination };
            string extension = FileNames.Extension(stream.Address.AbsolutePath).ToLowerInvariant();
            if (extension is not (".mp4" or ".webm" or ".flv")) extension = ".mp4";
            AddEGalleryFile(package, media.Page, media.Title + extension);
            package.Files[0].HttpPolicy = new SavedHttpPolicy(true, site.Chunks > 1, 0, MaximumChunks: site.Chunks);
        }
        if (package == null) return null;
        package.Account = account;
        foreach (var file in package.Files) BindFileToAccount(file, account);
        return new[] { package };
    }

    private async Task<PublicKvsPage> ReadPublicKvsMedia(Uri source, PublicKvsSite site, CancellationToken token, SavedAccount account = null)
    {
        var start = JPublicAddress(source);
        if (site.Domains == PrivateRecordsDomains && IsPostVideoAddress(start, "webcamvau.com"))
            start = new UriBuilder(start) { Host = PrivateRecordsDomains[0] }.Uri;
        var memberOrigin = MemberMediaOrigin(account?.Provider);
        string cookie = null;
        if (account != null)
        {
            cookie = await OpenKvsWebsiteSession(account, token);
            if (cookie == null) throw new IOException("The video site did not accept the saved account.");
            start = new Uri(memberOrigin, start.PathAndQuery);
        }
        if (IsPostVideoAddress(start, "porngo.com"))
        {
            var query = System.Web.HttpUtility.ParseQueryString(start.Query);
            if (query["sid"] == null)
            {
                query["sid"] = "1234";
                start = new UriBuilder(start) { Query = query.ToString() }.Uri;
            }
        }
        var visited = new HashSet<Uri>();
        var pending = new Queue<(Uri Address, Uri Referrer)>();
        var external = new HashSet<Uri>();
        var streams = new List<PublicKvsStream>();
        Uri page = start;
        string title = FileNames.Safe(Uri.UnescapeDataString(start.Segments.Last().Trim('/')));
        pending.Enqueue((start, null));
        while (pending.Count > 0 && visited.Count < 10 && streams.Count == 0)
        {
            var (address, referrer) = pending.Dequeue();
            if (!visited.Add(address)) continue;
            using var response = await GetFollowing(address, token, (request, target) =>
            {
                if (target.Scheme != "https" || !IsPublicKvsHost(target, site))
                    throw new InvalidDataException("The player redirected outside its published sites.");
                if (referrer != null) request.Headers.Referrer = referrer;
                if (cookie != null && IsTakefileOrigin(memberOrigin, target))
                    request.Headers.TryAddWithoutValidation("Cookie", cookie);
            });
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") continue;
            var current = response.RequestMessage.RequestUri;
            if (referrer == null && site.Domains == PrivateRecordsDomains &&
                PrivateRecordsPage.Match(current.AbsolutePath).Groups["id"].Value != PrivateRecordsPage.Match(start.AbsolutePath).Groups["id"].Value)
                return new PublicKvsPage(start, title, streams, external);
            string html = await ReadText(response.Content, token);
            if (referrer == null && ReferenceEquals(PublicKvsRoute(current), site))
            {
                page = current;
                title = EGalleryTitle(current, html);
            }
            if (current != address) visited.Add(current);
            var labels = PublicKvsPlayerTitle.Matches(html).Cast<Match>()
                .ToLookup(match => match.Groups["key"].Value, match => match.Groups["label"].Value, StringComparer.OrdinalIgnoreCase);
            foreach (Match item in PublicKvsPlayerField.Matches(html))
                AddStream(current, item.Groups["address"].Value, labels[item.Groups["key"].Value].FirstOrDefault(), "", false);
            foreach (Match tag in HMediaTag.Matches(html))
            {
                string kind = tag.Groups["tag"].Value.ToLowerInvariant();
                string attrs = tag.Groups["attrs"].Value;
                string property = ReadHtmlAttribute(attrs, "property");
                string itemprop = ReadHtmlAttribute(attrs, "itemprop");
                if (kind is "source" or "video")
                    AddStream(current, ReadHtmlAttribute(attrs, "src"), ReadHtmlAttribute(attrs, "label") + " " +
                        ReadHtmlAttribute(attrs, "res"), ReadHtmlAttribute(attrs, "type"), false);
                if (kind == "meta" && (property.Equals("og:video:url", StringComparison.OrdinalIgnoreCase) ||
                    property.Equals("og:video", StringComparison.OrdinalIgnoreCase) || itemprop.Equals("contentURL", StringComparison.OrdinalIgnoreCase)))
                    AddStream(current, ReadHtmlAttribute(attrs, "content"), "", "", false);
                if (kind == "a" && ReadHtmlAttribute(attrs, "class").Split(' ').Contains("download-link"))
                    AddStream(current, ReadHtmlAttribute(attrs, "data-href"), ReadHtmlAttribute(attrs, "data-quality"), "", true);
                if (kind != "iframe") continue;
                var embed = ReadMediaLink(current, ReadHtmlAttribute(attrs, "src"));
                if (embed == null) continue;
                if (IsPublicKvsHost(embed, site) && PublicKvsEmbed.IsMatch(embed.AbsolutePath)) pending.Enqueue((embed, current));
                else if (!IsPublicKvsHost(embed, site)) external.Add(embed);
            }
            if (site.Domains[0] == "camhub.cc" && !PublicKvsEmbed.IsMatch(current.AbsolutePath))
            {
                var match = Regex.Match(current.AbsolutePath, @"/videos?/(?<id>[0-9]+)(?:/|$)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
                if (match.Success) pending.Enqueue((new Uri(current, "/embed/" + match.Groups["id"].Value), current));
            }
        }
        return new PublicKvsPage(page, title, streams, external);

        void AddStream(Uri current, string value, string quality, string type, bool official)
        {
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("function/", StringComparison.OrdinalIgnoreCase)) return;
            var address = ReadMediaLink(current, value.Replace(@"\/", "/"));
            if (address == null || address == current || PublicKvsEmbed.IsMatch(address.AbsolutePath)) return;
            string extension = FileNames.Extension(address.AbsolutePath).ToLowerInvariant();
            bool playlist = extension == ".m3u8" || type.IndexOf("mpegurl", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!playlist && !official && extension is not (".mp4" or ".webm" or ".flv") &&
                !type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) &&
                !(IsPublicKvsHost(address, site) && address.AbsolutePath.StartsWith("/get_file/", StringComparison.OrdinalIgnoreCase))) return;
            if (int.TryParse(PublicKvsQuality.Match(quality ?? "").Groups["height"].Value, out int height) == false)
                height = EMediaQuality(address);
            if (!streams.Any(item => item.Address == address)) streams.Add(new PublicKvsStream(address, current, playlist, height, official));
        }
    }

    private static SavedAccount PublicKvsDownloadAccount(DownloadFile file, SavedAccount account)
    {
        if (!file.RequiresAccount) return null;
        if (account is not { Enabled: true } || !IsPublicKvsMemberPath(file.Url, account.Provider) || file.FileAccount?.Matches(account) == false)
            throw new IOException("Select the saved account for this video.");
        return account;
    }

    private const string PublicKvsSavedAsset = "#kvs-asset=";

    private static string PublishedMediaIdentity(Uri address)
    {
        using var digest = SHA256.Create();
        return BitConverter.ToString(digest.ComputeHash(Encoding.UTF8.GetBytes(
            address.GetLeftPart(UriPartial.Path)))).Replace("-", "");
    }

    private async Task<DownloadFile> ResolveQueuedPublicKvs(DownloadFile saved, Uri source, string destination, CancellationToken token,
        SavedAccount account = null, Uri restoredPage = null)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account == null) return null;
        var page = restoredPage ?? (PublicKvsRoute(saved.Url) != null ? saved.Url : source);
        bool savedIsPage = PublicKvsRoute(saved.Url) != null || restoredPage != null && IsPrivateRecordsLegacyPage(saved.Url);
        var site = PublicKvsRoute(page);
        if (site == null || account != null && (!account.Enabled || !IsPublicKvsMemberPath(page, account.Provider))) return null;
        string identity = page.Fragment.StartsWith(PublicKvsSavedAsset, StringComparison.Ordinal) ? page.Fragment.Substring(PublicKvsSavedAsset.Length) :
            IsPublishedFileDelivery(saved.Url) && !savedIsPage ? PublishedMediaIdentity(saved.Url) : null;
        bool exactSize = saved.Size is > 0 && !saved.HasEstimatedSize;
        string checksum = ReadQueuedChecksum(saved);
        bool recoverSize = restoredPage != null && checksum != null && identity != null && !exactSize;
        if (saved.Hls != null || !recoverSize && (saved.Size == null || saved.HasEstimatedSize))
        {
            var packages = await DiscoverKvsPublicSite(page, destination, account, false, token);
            return MatchQueuedHlsVariant(saved, packages?.SingleOrDefault());
        }
        if ((!exactSize && !recoverSize) || string.IsNullOrWhiteSpace(saved.Name)) return null;

        var media = await ReadPublicKvsMedia(page, site, token, account);
        if (saved.Url is { IsAbsoluteUri: true } && !savedIsPage && !IsPublishedFileDelivery(saved.Url))
            return null;
        string extension = FileNames.Extension(saved.Name);
        var options = media.Streams.Where(file => !file.Playlist &&
            (identity == null || PublishedMediaIdentity(file.Address) == identity) &&
            (string.Equals(FileNames.Extension(file.Address.AbsolutePath), extension, StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
                file.Address.AbsolutePath.StartsWith("/get_file/", StringComparison.OrdinalIgnoreCase)))
            .GroupBy(file => PublishedMediaIdentity(file.Address)).Select(group => group.First()).Take(13).ToArray();
        if (options.Length > 12) return null;

        DownloadFile selected = null;
        foreach (var option in options)
        {
            using var response = await OpenKFileDelivery(saved, option.Address, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token, option.Referrer);
            var headers = response.Content.Headers;
            long? length = response.StatusCode switch
            {
                HttpStatusCode.PartialContent when headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
                HttpStatusCode.OK => headers.ContentLength,
                _ => null
            };
            if (length is not > 0 || exactSize && length != saved.Size || IsUnexpectedHtml(response, saved) ||
                headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (selected != null) return null;
            selected = new DownloadFile
            {
                Url = new UriBuilder(media.Page) { Fragment = PublicKvsSavedAsset.Substring(1) + PublishedMediaIdentity(option.Address) }.Uri,
                Name = saved.Name, Size = length, Category = FileNames.Category(saved.Name), Checksum = checksum,
                HttpPolicy = new SavedHttpPolicy(true, site.Chunks > 1, 0, MaximumChunks: site.Chunks)
            };
            selected.RelativeFolder = saved.RelativeFolder;
            BindFileToAccount(selected, account);
        }
        return selected;
    }

    private async Task<HttpResponseMessage> OpenPublicKvsVideo(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var selected = PublicKvsDownloadAccount(file, account);
        var page = await ReadPublicKvsMedia(file.Url, PublicKvsRoute(file.Url), token, selected);
        var stream = file.Url.Fragment.StartsWith(PublicKvsSavedAsset, StringComparison.Ordinal)
            ? page.Streams.FirstOrDefault(item => !item.Playlist &&
                PublishedMediaIdentity(item.Address) == file.Url.Fragment.Substring(PublicKvsSavedAsset.Length))
            : page.Pick(playlist: false);
        if (stream == null) throw new IOException("The video site did not renew the published file.");
        var origin = MemberMediaOrigin(selected?.Provider);
        string cookie = origin != null && IsTakefileOrigin(origin, stream.Address) ? await OpenKvsWebsiteSession(selected, token) : null;
        var response = await GetFollowing(stream.Address, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("The video redirected to an invalid address.");
            if (target.Host == stream.Address.Host) request.Headers.Referrer = stream.Referrer;
            if (cookie != null && IsTakefileOrigin(origin, target)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The video site returned a page instead of a file.");
        }
        return response;
    }
}
