using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string SaveTvProvider = "save.tv";
    internal const string SankakuProvider = "sankakucomplex.com";
    private static readonly Uri SaveTvWeb = new("https://www.save.tv/");
    private static readonly Uri SaveTvApi = new("https://api.save.tv/v3/");
    private static readonly Uri SankakuWeb = new("https://chan.sankakucomplex.com/");
    private static readonly Uri SankakuApi = new("https://sankakuapi.com/");
    private static readonly string[] SaintDomains = { "saint.to", "saint2.su", "saint2.cr", "turbo.cr", "turbovid.cr" };
    private static readonly Regex SaintFilePath = Route(@"/d/(?<value>[a-z0-9_+%/=-]{1,512})");
    private static readonly Regex SaintVideoPath = Route(@"/(?:embed|v)/(?<value>[a-z0-9_-]+)");
    private static readonly Regex SaintAlbumPath = Route(@"/a/[a-z0-9_-]+");
    private static readonly Regex SaintAlbumData = new(@"\bFILES\s*=\s*(?<value>\[[\s\S]*?\])\s*;", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex SaintDataTag = new("""<[^>]+\bdata-id\s*=\s*["'][^>]*>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SaintFileName = new("""\bid\s*=\s*["']fileName["'][^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex SaintFileSize = new("""\bid\s*=\s*["']fileSizeBytes["'][^>]*>\s*(?<value>\d+)""", RegexOptions.IgnoreCase);
    private static readonly Regex SaintPlayerSource = new("""<source\b(?<value>[^>]*)>""", RegexOptions.IgnoreCase);
    private static readonly Regex SankakuPost = Route(@"/(?:[a-z]{2,3}/)?(?:post/show|posts)/(?<value>[a-z0-9_-]{1,80})");
    private static readonly Regex SankakuBook = Route(@"/(?:[a-z]{2,3}/)?books/(?<value>[a-z0-9_-]{1,80})");
    private static readonly Regex SankakuListing = Route(@"/(?:[a-z]{2,3}/?)?(?:posts|books)?");
    private static readonly Regex SankakuId = new(@"\A[a-zA-Z0-9_-]{1,80}\z");
    private static readonly Regex SankakuListedPost = new(
        """\bPostModeMenu\.click\s*\(\s*['"](?<id>[a-z0-9_-]{1,80})['"]\s*\)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SankakuNext = new(
        """\bnext-page-url\s*=\s*['"](?<url>[^'"]+)['"]""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SankakuNextFrame = new(
        """<turbo-frame\b(?<attributes>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SankakuOriginalLink = new("""(?:Original:\s*(?:</span>\s*)?<a\b[^>]*\bhref\s*=\s*["'](?<link>[^"']+)["']|<a\b[^>]*\bhref\s*=\s*["'](?<link>[^"']+)["'][^>]*>\s*Save this file\b)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SaveTvArchive = Route(@"/STV/M/obj/archive/(?:Horizontal)?VideoArchive\.cfm");
    private static readonly Regex SaveTvRecording = Route(@"/STV/M/obj/(?:archive/VideoArchive(?:Details|Streaming)|TC/SendungsDetails)\.cfm");
    private static readonly Regex SaveTvId = new(@"\A[0-9]{1,18}\z");
    private static readonly Regex SaveTvFormat = new(@"\A#format-(?<id>[456])(?<cut>-adfree)?\z");
    private const string SaveTvBrowserArchive = "STV/M/obj/archive/VideoArchive.cfm";
    private const string SaveTvWebsiteArchiveJson = "STV/M/obj/archive/JSON/VideoArchiveApi.cfm";
    private const string SaveTvWebsiteDetailsJson = "STV/M/obj/archive/JSON/VideoArchiveDetailsApi.cfm";
    private const string SaveTvBrowserDownload = "/STV/M/obj/cRecordOrder/croGetDownloadUrl2.cfm";
    private const string SaveTvFields = "fields=telecastid,telecast.title,telecast.subtitle,formats.recordformat.id,formats.recordstate.id,adfreeavailable,adfreelength";
    private readonly ConditionalWeakTable<SavedAccount, SaveTvWebsiteSession> saveTvWebsiteSessions = new();

    internal static bool IsSaveTvSource(Uri source) => IsPostVideoAddress(source, SaveTvProvider) &&
        (SaveTvArchive.IsMatch(source.AbsolutePath) || SaveTvRecording.IsMatch(source.AbsolutePath));

    internal static bool IsSankakuSource(Uri source) => IsPostVideoAddress(source, SankakuProvider) &&
        (SankakuPost.IsMatch(source.AbsolutePath) || SankakuBook.IsMatch(source.AbsolutePath) ||
        (SankakuListing.IsMatch(source.AbsolutePath) && !string.IsNullOrWhiteSpace(HttpUtility.ParseQueryString(source.Query)["tags"])));

    private static bool IsSaintFile(Uri source) => SaintDomains.Any(domain => IsPostVideoAddress(source, domain)) &&
        (SaintFilePath.IsMatch(source.AbsolutePath) || SaintVideoPath.IsMatch(source.AbsolutePath) ||
        (source.AbsolutePath == "/api/download.php" && !string.IsNullOrWhiteSpace(HttpUtility.ParseQueryString(source.Query)["file"])));

    private static IEnumerable<Uri> SPageLinks(Uri page, string html) =>
        AlphaEpisodeAnchors.Matches(html).Cast<Match>()
            .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attributes"].Value, "href")));

    private static object ParseSProviderBody(string body)
    {
        try { return new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 }.DeserializeObject(body); }
        catch (ArgumentException) { throw new InvalidDataException("The provider returned invalid data."); }
    }

    private static IEnumerable<Dictionary<string, object>> SProviderRows(object body) =>
        body is IList rows ? rows.OfType<Dictionary<string, object>>() : Enumerable.Empty<Dictionary<string, object>>();

    private async Task<object> ReadSProviderJson(Uri address, CancellationToken token, string bearer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new IOException($"{address.Host} returned HTTP {(int)response.StatusCode}.");
        return ParseSProviderBody(await ReadText(response.Content, token));
    }

    private async Task<(Uri Delivery, string Name, long? Size)> ResolveSaint(Uri source, string domain, CancellationToken token)
    {
        Uri canonical = JPublicAddress(source);
        if (source.AbsolutePath == "/api/download.php") return (canonical, null, null);
        var (page, html) = await ReadPublicVideoPost(canonical, domain, token);
        if (html == null || !IsSaintFile(page)) return default;

        string id = FilePageValue(SaintFilePath, page.AbsolutePath);
        if (id.Length == 0)
        {
            var video = SaintPlayerSource.Matches(html).Cast<Match>()
                .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["value"].Value, "src")))
                .Concat(SPageLinks(page, html))
                .FirstOrDefault(link => IsPublishedFileDelivery(link) && link.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
            if (video == null) return default;
            return (video, Path.ChangeExtension(EGalleryTitle(page, html), ".mp4"), null);
        }

        var signed = await ReadSProviderJson(new Uri(page, "/api/sign?v=" + Uri.EscapeDataString(Uri.UnescapeDataString(id))), token)
            as Dictionary<string, object>;
        var delivery = ReadMediaLink(page, Get(signed, "url"));
        if (!IsPublishedFileDelivery(delivery) || string.Equals(Get(signed, "success"), "false", StringComparison.OrdinalIgnoreCase)) return default;
        string name = Get(signed, "original_filename") ?? Get(signed, "filename") ??
            WebUtility.HtmlDecode(SaintFileName.Match(html).Groups["value"].Value).Trim();
        return (delivery, string.IsNullOrWhiteSpace(name) ? null : name,
            long.TryParse(SaintFileSize.Match(html).Groups["value"].Value, out long bytes) ? bytes : null);
    }

    private async Task<Package> DiscoverSaint(Uri source, string destination, bool expand, CancellationToken token)
    {
        string domain = SaintDomains.FirstOrDefault(site => IsPostVideoAddress(source, site));
        if (domain == null) return null;
        if (IsSaintFile(source))
        {
            var (delivery, name, size) = await ResolveSaint(source, domain, token);
            if (delivery == null) return null;
            name ??= source.AbsolutePath == "/api/download.php" ? HttpUtility.ParseQueryString(source.Query)["file"] : null;
            name ??= Path.GetFileName(delivery.AbsolutePath);
            var filePackage = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
            AddEGalleryFile(filePackage, source, name, size);
            return filePackage;
        }

        if (!expand || !SaintAlbumPath.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), domain, token);
        if (html == null || !SaintAlbumPath.IsMatch(page.AbsolutePath)) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        var ids = new HashSet<string>(StringComparer.Ordinal);
        void Add(string id, string name, long? size)
        {
            if (string.IsNullOrWhiteSpace(id) || !SaintFilePath.IsMatch("/d/" + id) || !ids.Add(id)) return;
            AddEGalleryFile(package, new Uri(page, "/d/" + id), string.IsNullOrWhiteSpace(name) ? id : name, size);
        }

        Match data = SaintAlbumData.Match(html);
        if (data.Success)
            foreach (var entry in SProviderRows(ParseSProviderBody(data.Groups["value"].Value)))
                Add(Get(entry, "id"), Get(entry, "name"), Number(entry, "size"));
        foreach (Match tag in SaintDataTag.Matches(html))
            Add(ReadHtmlAttribute(tag.Value, "data-id"), ReadHtmlAttribute(tag.Value, "data-name"),
                long.TryParse(ReadHtmlAttribute(tag.Value, "data-size"), out long size) ? size : null);
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenSaint(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string domain = SaintDomains.First(site => IsPostVideoAddress(file.Url, site));
        var (delivery, _, _) = await ResolveSaint(file.Url, domain, token);
        if (delivery == null) throw new IOException("The Saint file is no longer available.");
        return await OpenKFileDelivery(file, delivery, range, token, JPublicAddress(file.Url));
    }

    private async Task<DownloadFile> ResolveQueuedSaint(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia) return null;
        var page = IsSaintFile(saved.Url) ? saved.Url : IsSaintFile(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverSaint(page, destination, false, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), OpenSaint, token,
            !IsSaintFile(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private static string SaveTvToken(SavedAccount account)
    {
        string secret = account is { Enabled: true, Provider: SaveTvProvider } ? account.Secret()?.Trim() : null;
        if (secret?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true) secret = secret.Substring(7).Trim();
        if (secret?.StartsWith("{", StringComparison.Ordinal) == true) secret = Get(ReadProviderJsonObject(secret), "access_token");
        if (!ValidPortalToken(secret)) throw new IOException("Enter an authorized Save.TV access token.");
        return secret;
    }

    private async Task CheckSaveTvAccount(SavedAccount account, CancellationToken token)
    {
        if (await OpenSaveTvWebsiteSession(account, token) is { } session)
        {
            var (page, archive) = await ReadScopedMemberPage(SaveTvWeb, new Uri(SaveTvWeb, SaveTvBrowserArchive), session, token, siteName: "Save.TV");
            if (!SaveTvArchive.IsMatch(page.AbsolutePath) || ShareChallenge.IsMatch(archive) ||
                !SaveTvWebsiteSignedIn(page, archive) && !await ConfirmSaveTvWebsiteArchive(session, token))
                throw new IOException("Save.TV did not confirm access to the recording archive.");
            account.EngineStatus = "Signed in";
            return;
        }
        var profile = await ReadSProviderJson(new Uri(SaveTvApi, "user?fields=contract.isrunning,contract.packagename"), token,
            SaveTvToken(account)) as Dictionary<string, object>;
        var contract = Map(profile, "contract");
        if (!bool.TryParse(Get(contract, "isRunning") ?? Get(contract, "isrunning"), out bool running) || !running)
            throw new IOException("Save.TV did not confirm an active subscription.");
        account.EngineStatus = "Signed in";
    }

    private sealed class SaveTvWebsiteSession
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal CookieContainer Cookies;
    }

    private static bool SaveTvWebsiteSignedIn(Uri page, string html) =>
        html.IndexOf("member-nav-account", StringComparison.OrdinalIgnoreCase) >= 0 ||
        SPageLinks(page, html).Any(link => IsTakefileOrigin(SaveTvWeb, link) &&
            (SaveTvRecording.IsMatch(link.AbsolutePath) || link.AbsolutePath.IndexOf("logout", StringComparison.OrdinalIgnoreCase) >= 0));

    private async Task<CookieContainer> OpenSaveTvWebsiteSession(SavedAccount account, CancellationToken token)
    {
        string credential = account is { Enabled: true, Provider: SaveTvProvider } ? account.Secret()?.Trim() : null;
        if (string.IsNullOrEmpty(credential)) return null;
        string password = null;
        string cookie = null;
        if (credential.StartsWith("Cookies ", StringComparison.OrdinalIgnoreCase)) cookie = credential.Substring(8).Trim();
        else if (credential.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) cookie = credential.Substring(7).Trim();
        else if (credential.StartsWith("[", StringComparison.Ordinal)) cookie = credential;
        else if (credential.StartsWith("Password:", StringComparison.OrdinalIgnoreCase)) password = credential.Substring(9).TrimStart();
        else return null;

        var session = saveTvWebsiteSessions.GetValue(account, _ => new SaveTvWebsiteSession());
        await session.Gate.WaitAsync(token);
        try
        {
            if (session.Cookies != null) return session.Cookies;
            var jar = new CookieContainer();
            if (cookie != null)
            {
                ImportTakefileSession(jar, SaveTvWeb, cookie, SaveTvProvider);
                if (jar.Count == 0) throw new IOException("Enter an authorized Save.TV browser session.");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrEmpty(password))
                    throw new IOException("Enter your Save.TV account name and password.");
                var (page, html) = await ReadScopedMemberPage(SaveTvWeb, new Uri(SaveTvWeb, "STV/M/Index.cfm?sk=PREMIUM"),
                    jar, token, siteName: "Save.TV");
                var (action, fields) = ReadRegionalForm(SaveTvWeb, page, html, (address, body) =>
                    address.AbsolutePath.Equals("/STV/M/Index.cfm", StringComparison.OrdinalIgnoreCase) &&
                    HasPublishedFormField(body, "sUsername") && HasPublishedFormField(body, "sPassword"));
                if (action == null)
                    throw new IOException("Sign in to Save.TV in your browser, then save its Cookie header in this account.");
                fields["sUsername"] = account.Name;
                fields["sPassword"] = password;
                (page, html) = await ReadScopedMemberPage(SaveTvWeb, action, jar, token, fields, "Save.TV");
                if (jar.Count == 0 || ShareChallenge.IsMatch(html) ||
                    !SaveTvWebsiteSignedIn(page, html) && !await ConfirmSaveTvWebsiteArchive(jar, token))
                    throw new IOException("Complete Save.TV sign-in in your browser and save the resulting Cookie header.");
            }
            session.Cookies = jar;
            return jar;
        }
        finally { session.Gate.Release(); }
    }

    private async Task<bool> ConfirmSaveTvWebsiteArchive(CookieContainer session, CancellationToken token)
    {
        var archive = await ReadSaveTvWebsiteJson(
            new Uri(SaveTvWeb, SaveTvWebsiteArchiveJson + "?iEntriesPerPage=1&iCurrentPage=1&dStartdate=0"), session, token);
        return Number(archive, "ITOTALENTRIES") is >= 0 &&
            archive.TryGetValue("ARRVIDEOARCHIVEENTRIES", out var entries) && entries is IList;
    }

    private async Task<Dictionary<string, object>> ReadSaveTvWebsiteJson(Uri endpoint, CookieContainer session,
        CancellationToken token, Dictionary<string, string> fields = null)
    {
        var (page, body) = await ReadScopedMemberPage(SaveTvWeb, endpoint, session, token, fields, "Save.TV",
            request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"), allowMissing: true);
        string expectedId = HttpUtility.ParseQueryString(endpoint.Query)["TelecastID"];
        return page.AbsolutePath.Equals(endpoint.AbsolutePath, StringComparison.OrdinalIgnoreCase) &&
            (expectedId == null || HttpUtility.ParseQueryString(page.Query)["TelecastID"] == expectedId) &&
            body?.TrimStart().StartsWith("{", StringComparison.Ordinal) == true ? ReadProviderJsonObject(body) : null;
    }

    private async Task<Package> DiscoverSaveTvBrowser(Uri source, string destination, SavedAccount account, CookieContainer session,
        bool archive, CancellationToken token)
    {
        var (page, html) = await ReadScopedMemberPage(SaveTvWeb, new Uri(SaveTvWeb, source.PathAndQuery), session, token, siteName: "Save.TV");
        if (ShareChallenge.IsMatch(html)) return null;
        var recordings = (archive ? SPageLinks(page, html).Where(link => IsTakefileOrigin(SaveTvWeb, link) && SaveTvRecording.IsMatch(link.AbsolutePath))
            : new[] { page }).Distinct().Take(1000);
        var package = new Package { Source = source, Destination = destination, Account = account, Name = "Save.TV archive" };
        foreach (var recording in recordings)
        {
            string id = HttpUtility.ParseQueryString(recording.Query)["TelecastID"];
            if (!SaveTvId.IsMatch(id ?? "")) continue;
            var (details, markup) = archive ? await ReadScopedMemberPage(SaveTvWeb, recording, session, token, siteName: "Save.TV") : (page, html);
            if (ShareChallenge.IsMatch(markup) || HttpUtility.ParseQueryString(details.Query)["TelecastID"] != id) continue;
            var options = SPageLinks(details, markup).Where(link => IsTakefileOrigin(SaveTvWeb, link) &&
                string.Equals(link.AbsolutePath, SaveTvBrowserDownload, StringComparison.OrdinalIgnoreCase)).Select(link => HttpUtility.ParseQueryString(link.Query))
                .Where(query => query["TelecastID"] == id && query["iFormat"] is "4" or "5" or "6")
                .Select(query => $"#format-{query["iFormat"]}" + (bool.TryParse(query["bAdFree"], out bool cut) && cut ? "-adfree" : ""))
                .Distinct().OrderByDescending(value => value, StringComparer.Ordinal);
            string format = !archive && SaveTvFormat.IsMatch(source.Fragment) ?
                options.FirstOrDefault(value => value == source.Fragment) : options.FirstOrDefault();
            if (format == null) continue;
            string title = EGalleryTitle(details, markup);
            AddEGalleryFile(package, new UriBuilder(details) { Fragment = format.Substring(1) }.Uri, title + ".mp4");
            BindFileToAccount(package.Files.Last(), account);
            if (!archive) package.Name = title;
        }
        if (package.Files.Count != 0) return package;
        return await DiscoverSaveTvWebsiteJson(source, destination, account, session, archive, token);
    }

    private async Task<Package> DiscoverSaveTvWebsiteJson(Uri source, string destination, SavedAccount account,
        CookieContainer session, bool archive, CancellationToken token)
    {
        var package = new Package { Source = source, Destination = destination, Account = account,
            Name = archive ? "Save.TV archive" : "Save.TV recording" };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string id, Dictionary<string, object> detail, Dictionary<string, object> formats)
        {
            if (!SaveTvId.IsMatch(id ?? "") || seen.Contains(id)) return;
            var available = AlfafileRows(formats, "ARRALLOWDDOWNLOADFORMATS").Select(row => Number(row, "RECORDINGFORMATID") ?? 0)
                .Where(format => format is 4 or 5 or 6).Distinct().ToArray();
            if (available.Length == 0) return;
            long format = available.Max();
            bool adFree = false;
            if (!archive && source.Fragment.Length > 0)
            {
                var selected = SaveTvFormat.Match(source.Fragment);
                if (!long.TryParse(selected.Groups["id"].Value, out format) || !available.Contains(format)) return;
                adFree = selected.Groups["cut"].Success;
            }
            if (adFree && !IsArchiveFlagSet(Get(formats, "BADFREEAVAILABLE") ?? Get(detail, "BADFREEAVAILABLE"))) return;
            string title = Get(detail, "STITLE") ?? "Save.TV " + id;
            var address = new Uri(SaveTvWeb, $"STV/M/obj/archive/VideoArchiveDetails.cfm?TelecastID={id}#format-{format}" +
                (adFree ? "-adfree" : ""));
            AddEGalleryFile(package, address, title + ".mp4");
            BindFileToAccount(package.Files.Last(), account);
            if (!archive) package.Name = FileNames.Safe(title);
            seen.Add(id);
        }

        if (!archive)
        {
            string id = HttpUtility.ParseQueryString(source.Query)["TelecastID"];
            if (!SaveTvId.IsMatch(id ?? "")) return null;
            var detail = await ReadSaveTvWebsiteJson(new Uri(SaveTvWeb, SaveTvWebsiteDetailsJson + "?TelecastID=" + id),
                session, token);
            if (Map(detail, "TELECASTDETAILS") is { } metadata && Map(detail, "STRRECORDORDER") != null)
                Add(id, metadata, detail);
        }
        else
        {
            const int limit = 100;
            var now = DateTime.Today;
            var fields = new Dictionary<string, string>
            {
                ["iEntriesPerPage"] = limit.ToString(CultureInfo.InvariantCulture),
                ["dStartdate"] = now.AddMonths(-2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["dEnddate"] = now.AddMonths(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            };
            for (int number = 1; ; number++)
            {
                fields["iCurrentPage"] = number.ToString(CultureInfo.InvariantCulture);
                var archivePage = await ReadSaveTvWebsiteJson(new Uri(SaveTvWeb, SaveTvWebsiteArchiveJson), session, token, fields);
                var rows = AlfafileRows(archivePage, "ARRVIDEOARCHIVEENTRIES").ToArray();
                int before = seen.Count;
                foreach (var row in rows)
                {
                    var item = Map(row, "STRTELECASTENTRY");
                    if (!Uri.TryCreate(SaveTvWeb, Get(item, "SDETAILSURL"), out var details) ||
                        !IsTakefileOrigin(SaveTvWeb, details)) continue;
                    Add(HttpUtility.ParseQueryString(details.Query)["TelecastID"], item, item);
                }
                if (rows.Length < limit || seen.Count == before) break;
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<Package> DiscoverSaveTv(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsSaveTvSource(source)) return null;
        bool archive = SaveTvArchive.IsMatch(source.AbsolutePath);
        if (archive && !expand) return null;
        string id = HttpUtility.ParseQueryString(source.Query)["TelecastID"] ?? "";
        if (!archive && !SaveTvId.IsMatch(id)) return null;
        if (await OpenSaveTvWebsiteSession(account, token) is { } session)
            return await DiscoverSaveTvBrowser(source, destination, account, session, archive, token);

        string bearer = SaveTvToken(account);
        var package = new Package { Source = source, Destination = destination, Name = archive ? "Save.TV archive" : "Save.TV recording", Account = account };
        var ids = new HashSet<string>(StringComparer.Ordinal);
        void Add(Dictionary<string, object> record)
        {
            string recording = Get(record, "telecastId") ?? id;
            if (!SaveTvId.IsMatch(recording) || !archive && recording != id || !ids.Add(recording)) return;
            var formats = AlfafileRows(record, "formats").Select(row => Number(Map(row, "recordFormat"), "id").GetValueOrDefault())
                .Where(format => format is 4 or 5 or 6).ToArray();
            if (formats.Length == 0) return;
            string title = Get(Map(record, "telecast"), "title") ?? "Save.TV " + recording;
            long format = formats.Max();
            bool adFree = false;
            if (!archive && source.Fragment.StartsWith("#format-", StringComparison.Ordinal))
            {
                var selection = SaveTvFormat.Match(source.Fragment);
                if (!long.TryParse(selection.Groups["id"].Value, out format) || !formats.Contains(format)) return;
                adFree = selection.Groups["cut"].Success;
            }
            if (adFree && (!IsArchiveFlagSet(Get(record, "adFreeAvailable")) || Number(record, "adFreeLength") is not > 0)) return;
            string variant = adFree ? "-adfree" : "";
            var address = new Uri(SaveTvWeb, $"STV/M/obj/archive/VideoArchiveDetails.cfm?TelecastID={recording}#format-{format}{variant}");
            AddEGalleryFile(package, address, title + ".mp4");
            BindFileToAccount(package.Files.Last(), account);
            if (!archive) package.Name = FileNames.Safe(title);
        }

        if (!archive)
        {
            if (await ReadSProviderJson(new Uri(SaveTvApi, $"records/{id}?{SaveTvFields}"), token, bearer) is Dictionary<string, object> record)
                Add(record);
        }
        else
        {
            const int pageSize = 100;
            for (int offset = 0; ; offset += pageSize)
            {
                var body = await ReadSProviderJson(new Uri(SaveTvApi, $"records?{SaveTvFields}&recordstates=2&limit={pageSize}&offset={offset}"), token, bearer);
                var rows = SProviderRows(body).ToArray();
                int before = ids.Count;
                foreach (var record in rows) Add(record);
                if (rows.Length < pageSize || ids.Count == before) break;
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenSaveTv(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, SaveTvProvider);
        string id = HttpUtility.ParseQueryString(file.Url.Query)["TelecastID"] ?? "";
        var selection = SaveTvFormat.Match(file.Url.Fragment);
        if (!SaveTvId.IsMatch(id) || !selection.Success) throw new IOException("The saved Save.TV recording is invalid.");
        string format = selection.Groups["id"].Value;
        string adFree = selection.Groups["cut"].Success ? "true" : "false";
        if (await OpenSaveTvWebsiteSession(account, token) is { } session)
        {
            var endpoint = new Uri(SaveTvWeb, $"{SaveTvBrowserDownload}?TelecastId={id}&iFormat={format}&bAdFree={adFree}");
            var (page, html) = await ReadScopedMemberPage(SaveTvWeb, endpoint, session, token, siteName: "Save.TV");
            var recording = ReadProviderJsonObject(html);
            var selected = ReadMediaLink(page, Get(recording, "DOWNLOADURL") ?? Get(recording, "downloadUrl"));
            if (!IsPublishedFileDelivery(selected)) throw new IOException("Save.TV did not issue a download for the selected recording and format.");
            return RequireSavedDeliverySize(await OpenKFileDelivery(file, selected, range, token, JPublicAddress(file.Url)), file, "Save.TV");
        }
        var body = await ReadSProviderJson(new Uri(SaveTvApi, $"records/{id}/downloads/{format}?adfree={adFree}"), token, SaveTvToken(account))
            as Dictionary<string, object>;
        if (!Uri.TryCreate(Get(body, "downloadUrl"), UriKind.Absolute, out var delivery) || !IsPublishedFileDelivery(delivery))
            throw new IOException("Save.TV did not provide a download for this recording.");
        return await OpenKFileDelivery(file, delivery, range, token);
    }

    private async Task<DownloadFile> ResolveQueuedSaveTv(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: SaveTvProvider } || saved.FileAccount?.Matches(account) == false ||
            saved.HasSegmentedMedia) return null;
        bool IsRecording(Uri address) => IsSaveTvSource(address) && SaveTvRecording.IsMatch(address.AbsolutePath);
        string RecordingId(Uri address) => HttpUtility.ParseQueryString(address.Query)["TelecastID"] ?? "";
        var retained = ReadQueuedStreamPages(saved, source, address => IsRecording(address) && SaveTvId.IsMatch(RecordingId(address)));
        var recordings = retained.GroupBy(RecordingId, StringComparer.Ordinal).Take(2).ToArray();
        var page = IsRecording(saved.Url) ? saved.Url : recordings.Length == 1 ? recordings[0].First() : null;
        if (page == null) return null;
        if (page.Fragment.Length == 0)
        {
            var query = HttpUtility.ParseQueryString(page.Query);
            var properties = ReadQueuedProperties(saved);
            var sameRecording = retained.Where(address => RecordingId(address) == RecordingId(page)).ToArray();
            var selection = sameRecording.Select(address => address.Fragment).Where(fragment => SaveTvFormat.IsMatch(fragment))
                .Distinct(StringComparer.Ordinal).Take(2).ToArray();
            if (selection.Length > 1) return null;
            if (selection.Length == 1) page = new UriBuilder(page) { Fragment = selection[0].TrimStart('#') }.Uri;
            else
            {
                var descriptor = ReadProviderJsonObject(saved.EngineLink);
                string format = query["iFormat"] ?? Get(properties, "download_format_id") ?? Get(descriptor, "download_format_id");
                var cuts = sameRecording.Select(address => HttpUtility.ParseQueryString(address.Query)["bAdFree"])
                    .Where(value => bool.TryParse(value, out _)).Select(bool.Parse).Distinct().Take(2).ToArray();
                if (cuts.Length > 1 || cuts.Contains(true) && format is not ("4" or "5" or "6")) return null;
                if (format is "4" or "5" or "6")
                    page = new UriBuilder(page) { Fragment = $"format-{format}" + (cuts.Contains(true) ? "-adfree" : "") }.Uri;
            }
        }
        var package = await DiscoverSaveTv(page, destination, account, false, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancel) => OpenSaveTv(file, account, range, cancel), token,
            !IsRecording(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private static string SankakuToken(SavedAccount account)
    {
        string secret = account is { Enabled: true, Provider: SankakuProvider } ? account.Secret()?.Trim() : null;
        if (secret?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true) secret = secret.Substring(7).Trim();
        else if (secret?.StartsWith("{", StringComparison.Ordinal) == true) secret = Get(ReadProviderJsonObject(secret), "access_token");
        else return null;
        return ValidPortalToken(secret) ? secret : null;
    }

    private static string SankakuCookie(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: SankakuProvider } || SankakuToken(account) != null) return null;
        string secret = account.Secret()?.Trim();
        if (secret?.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) == true) secret = secret.Substring(7).Trim();
        return ReadSiteCookieHeader(secret, SankakuProvider, SankakuWeb.Host);
    }

    private async Task CheckSankakuAccount(SavedAccount account, CancellationToken token)
    {
        string bearer = SankakuToken(account);
        if (bearer != null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(SankakuApi, "users/me?lang=en"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) throw new IOException("Sankaku did not confirm the access token.");
        }
        else
        {
            string cookie = SankakuCookie(account);
            if (cookie == null) throw new IOException("Enter an authorized Sankaku browser session.");
            var (_, html) = await ReadScopedMemberPage(SankakuWeb, new Uri(SankakuWeb, "en/users/home"),
                new CookieContainer(), token, siteName: "Sankaku", headers: request => request.Headers.TryAddWithoutValidation("Cookie", cookie));
            if (html.IndexOf("/users/logout", StringComparison.OrdinalIgnoreCase) < 0)
                throw new IOException("Sankaku did not confirm the browser session.");
        }
        account.EngineStatus = "Signed in";
    }

    private async Task<Dictionary<string, object>> ReadSankakuPost(string id, SavedAccount account, CancellationToken token)
    {
        if (SankakuCookie(account) is { } cookie && SankakuId.IsMatch(id))
        {
            var (page, html) = await ReadScopedMemberPage(SankakuWeb, new Uri(SankakuWeb, "en/post/show/" + id),
                new CookieContainer(), token, siteName: "Sankaku", allowMissing: true,
                headers: request => request.Headers.TryAddWithoutValidation("Cookie", cookie));
            if (html == null || !string.Equals(FilePageValue(SankakuPost, page.AbsolutePath), id, StringComparison.Ordinal)) return null;
            var original = ReadMediaLink(page, SankakuOriginalLink.Match(html).Groups["link"].Value);
            if (IsPublishedFileDelivery(original) && (IsHost(original, SankakuProvider) || IsHost(original, SankakuApi.Host)))
                return new Dictionary<string, object> { ["id"] = id, ["file_url"] = original.AbsoluteUri };
            return null;
        }
        var body = await ReadSProviderJson(new Uri(SankakuApi, "v2/posts?lang=en&page=1&limit=1&tags=id_range%3A" + Uri.EscapeDataString(id)),
            token, SankakuToken(account));
        return SProviderRows(body is Dictionary<string, object> data ? (data.TryGetValue("data", out object entries) ? entries : null) : body)
            .FirstOrDefault(row => string.Equals(Get(row, "id"), id, StringComparison.Ordinal));
    }

    private async Task<Package> DiscoverSankaku(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsSankakuSource(source)) return null;
        string id = FilePageValue(SankakuPost, source.AbsolutePath);
        string book = FilePageValue(SankakuBook, source.AbsolutePath);
        string cookie = SankakuCookie(account);
        bool bookSearch = book.Length == 0 && source.AbsolutePath.TrimEnd('/').EndsWith("/books", StringComparison.OrdinalIgnoreCase);
        var selectedAccount = SankakuToken(account) != null || cookie != null && !bookSearch ? account : null;
        var package = new Package { Source = source, Destination = destination, Name = id.Length > 0 ? "Sankaku " + id : "Sankaku collection", Account = selectedAccount };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(Dictionary<string, object> row)
        {
            string post = Get(row, "id") ?? "";
            if (!SankakuId.IsMatch(post) || !seen.Add(post)) return;
            var original = ReadMediaLink(SankakuWeb, Get(row, "file_url"));
            if (!IsPublishedFileDelivery(original)) return;
            string extension = Get(row, "file_ext") ?? Path.GetExtension(original.AbsolutePath).TrimStart('.');
            string name = Regex.IsMatch(extension, @"\A[a-zA-Z0-9]{1,10}\z") ? post + "." + extension : post;
            AddEGalleryFile(package, new Uri(SankakuWeb, "en/post/show/" + post), name, Number(row, "file_size"));
            BindFileToAccount(package.Files.Last(), selectedAccount);
        }

        if (id.Length > 0)
        {
            if (await ReadSankakuPost(id, account, token) is { } post) Add(post);
        }
        else if (expand && cookie != null && !bookSearch)
        {
            string tags = HttpUtility.ParseQueryString(source.Query)["tags"];
            var posts = await ReadSankakuWebsiteCollection(source, book, tags, cookie, token);
            if (book.Length == 0 && !string.IsNullOrWhiteSpace(tags)) package.Name = FileNames.Safe(tags);
            foreach (string postId in posts)
            {
                token.ThrowIfCancellationRequested();
                if (await ReadSankakuPost(postId, account, token) is { } post) Add(post);
            }
        }
        else if (expand && book.Length > 0)
        {
            var pool = await ReadSProviderJson(new Uri(SankakuApi, $"pools/{book}?lang=en&includes[]=series&exceptStatuses[]=deleted"),
                token, SankakuToken(account)) as Dictionary<string, object>;
            if (pool != null)
            {
                package.Name = FileNames.Safe(Get(pool, "name_en") ?? Get(pool, "name_ja") ?? package.Name);
                foreach (var entry in AlfafileRows(pool, "posts")) Add(entry);
            }
        }
        else if (expand)
        {
            string tags = HttpUtility.ParseQueryString(source.Query)["tags"];
            string endpoint = "posts/keyset?lang=en&limit=40&hide_posts_in_books=in-larger-tags&tags=" + Uri.EscapeDataString(tags);
            bool books = source.AbsolutePath.TrimEnd('/').EndsWith("/books", StringComparison.OrdinalIgnoreCase);
            if (books) endpoint = "pools/keyset?lang=en&limit=40&tags=" + Uri.EscapeDataString(tags);
            string cursor = null;
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                string next = cursor != null ? "&next=" + Uri.EscapeDataString(cursor) : "";
                var listing = await ReadSProviderJson(new Uri(SankakuApi, endpoint + next), token, SankakuToken(account)) as Dictionary<string, object>;
                if (listing == null) break;
                foreach (var row in AlfafileRows(listing, "data"))
                {
                    if (!books) { Add(row); continue; }
                    string poolId = Get(row, "id") ?? "";
                    if (!SankakuId.IsMatch(poolId)) continue;
                    var pool = await ReadSProviderJson(new Uri(SankakuApi, $"pools/{poolId}?lang=en&includes[]=series&exceptStatuses[]=deleted"),
                        token, SankakuToken(account)) as Dictionary<string, object>;
                    if (pool != null) foreach (var entry in AlfafileRows(pool, "posts")) Add(entry);
                }
                cursor = Get(Map(listing, "meta"), "next");
            } while (!string.IsNullOrEmpty(cursor) && cursors.Add(cursor));
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<IReadOnlyList<string>> ReadSankakuWebsiteCollection(Uri source, string book, string tags, string cookie,
        CancellationToken token)
    {
        var first = new Uri(SankakuWeb, source.PathAndQuery);
        var posts = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<Uri>();
        bool IsCollection(Uri address) => address != null && IsTakefileOrigin(SankakuWeb, address) &&
            (book.Length > 0 ? FilePageValue(SankakuBook, address.AbsolutePath) == book :
                SankakuListing.IsMatch(address.AbsolutePath) && !address.AbsolutePath.TrimEnd('/').EndsWith("/books", StringComparison.OrdinalIgnoreCase) &&
                HttpUtility.ParseQueryString(address.Query)["tags"] == tags);
        for (var address = first; IsCollection(address) && visited.Add(address);)
        {
            var (page, html) = await ReadScopedMemberPage(SankakuWeb, address, new CookieContainer(), token,
                siteName: "Sankaku", allowMissing: true, headers: request => request.Headers.TryAddWithoutValidation("Cookie", cookie));
            if (html == null || !IsCollection(page) || ShareChallenge.IsMatch(html)) break;
            var links = SPageLinks(page, html).Where(link => link != null && IsTakefileOrigin(SankakuWeb, link))
                .Where(link => HttpUtility.ParseQueryString(link.Query)["tags"] == (book.Length > 0 ? "pool:" + book : tags))
                .Select(link => FilePageValue(SankakuPost, link.AbsolutePath));
            var ids = book.Length > 0 ? links : SankakuListedPost.Matches(html).Cast<Match>()
                .Select(match => match.Groups["id"].Value).Concat(links);
            var current = ids.Where(id => SankakuId.IsMatch(id)).Where(seen.Add).ToArray();
            if (current.Length == 0) break;
            posts.AddRange(current);
            string next = SankakuNext.Match(html).Groups["url"].Value;
            if (next.Length == 0)
                next = SankakuNextFrame.Matches(html).Cast<Match>().Select(frame => frame.Groups["attributes"].Value)
                    .Where(attributes => ReadHtmlAttribute(attributes, "id").StartsWith("post-index-", StringComparison.Ordinal))
                    .Select(attributes => ReadHtmlAttribute(attributes, "src")).FirstOrDefault(value => value.Length > 0);
            address = ReadMediaLink(page, next);
        }
        return posts;
    }

    private static readonly Regex SatdlEntry = Route(@"/(?:decrypt[^/]*(?:/[^/]+)*|download/[0-9]+)");
    private static readonly Regex SatdlDownload = Route(@"/download/[0-9]+");
    private static readonly Regex SatdlLanding = new("""\blocation\.replace\(\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex SatdlTarget = new("""\bwindow\.location\.href\s*=\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex ScnlogPage = Route(@"/[a-z0-9_-]+/[a-z0-9_.%-]+");
    private static readonly Regex ScnlogTable = new("""<div\b[^>]*\bclass=["'][^"']*\bdownload\b[^"']*["'][^>]*>(?<value>[\s\S]*?)</div>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Uri ScnlogWeb = new("https://scnlog.me/");

    private async Task<IReadOnlyList<Package>> DiscoverSatdl(Uri source, string destination, CancellationToken token)
    {
        const string domain = "satdl.com";
        if (!IsPostVideoAddress(source, domain) || !SatdlEntry.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), domain, token);
        if (html == null) return null;
        if (!SatdlDownload.IsMatch(page.AbsolutePath))
        {
            var landing = ReadMediaLink(page, SatdlLanding.Match(html).Groups["value"].Value);
            if (IsPostVideoAddress(landing, domain) && landing != page)
                (page, html) = await ReadPublicVideoPost(JPublicAddress(landing), domain, token);
            if (html == null) return null;
            var intermediate = SPageLinks(page, html).FirstOrDefault(link =>
                IsPostVideoAddress(link, domain) && SatdlDownload.IsMatch(link.AbsolutePath));
            if (intermediate == null) return null;
            var redirect = await ReadPRelayLocation(JPublicAddress(intermediate), token);
            if (redirect != null && !IsPostVideoAddress(redirect, domain))
                return await DiscoverSatdlTarget(redirect, destination, token);
            (page, html) = await ReadPublicVideoPost(redirect ?? JPublicAddress(intermediate), domain, token);
        }
        var target = html == null ? null : ReadMediaLink(page, SatdlTarget.Match(html).Groups["value"].Value);
        return await DiscoverSatdlTarget(target, destination, token);
    }

    private async Task<IReadOnlyList<Package>> DiscoverSatdlTarget(Uri target, string destination, CancellationToken token)
    {
        if (!IsPublishedFileDelivery(target) || IsPostVideoAddress(target, "satdl.com")) return null;
        return await DiscoverPRelayCollection(target, destination, token) ??
            await DiscoverBundleTargets(new[] { target }, destination, token);
    }

    private async Task<IReadOnlyList<Package>> DiscoverScnlog(Uri source, string destination, CancellationToken token)
    {
        if (!(IsPostVideoAddress(source, "scnlog.me") || IsPostVideoAddress(source, "scnlog.eu") ||
            IsPostVideoAddress(source, "scnlog.life")) || !ScnlogPage.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(new Uri(ScnlogWeb, source.PathAndQuery), "scnlog.me", token);
        if (html == null) return null;
        string markup = ScnlogTable.Matches(html).Cast<Match>().LastOrDefault()?.Groups["value"].Value;
        if (markup == null)
        {
            var posts = SPageLinks(page, html).Where(link => IsPostVideoAddress(link, "scnlog.me") &&
                link.AbsolutePath.StartsWith("/music/", StringComparison.OrdinalIgnoreCase) && ScnlogPage.IsMatch(link.AbsolutePath) &&
                link.AbsolutePath != page.AbsolutePath).Distinct().Take(100);
            var results = new List<Package>();
            foreach (var post in posts)
            {
                var (postPage, postHtml) = await ReadPublicVideoPost(JPublicAddress(post), "scnlog.me", token);
                string table = postHtml == null ? null : ScnlogTable.Matches(postHtml).Cast<Match>().LastOrDefault()?.Groups["value"].Value;
                if (table != null) results.AddRange(await DiscoverScnlogLinks(postPage, table, destination, token));
            }
            return results;
        }
        return await DiscoverScnlogLinks(page, markup, destination, token);
    }

    private Task<IReadOnlyList<Package>> DiscoverScnlogLinks(Uri page, string markup, string destination, CancellationToken token) =>
        DiscoverBundleTargets(SPageLinks(page, markup).Where(link => IsPublishedFileDelivery(link) &&
            !IsPostVideoAddress(link, "scnlog.me") && !IsPostVideoAddress(link, "scnlog.eu") && !IsPostVideoAddress(link, "scnlog.life")),
            destination, token);

    private async Task<HttpResponseMessage> OpenSankaku(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, SankakuProvider);
        string id = FilePageValue(SankakuPost, file.Url.AbsolutePath);
        var row = await ReadSankakuPost(id, account, token);
        var delivery = ReadMediaLink(SankakuWeb, Get(row, "file_url"));
        if (!IsPublishedFileDelivery(delivery)) throw new IOException("Sankaku did not provide the original file.");
        return await OpenKFileDelivery(file, delivery, range, token, JPublicAddress(file.Url));
    }

    private async Task<DownloadFile> ResolveQueuedSankaku(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && SankakuToken(account) == null && SankakuCookie(account) == null ||
            saved.HasSegmentedMedia) return null;
        bool IsPost(Uri address) => IsSankakuSource(address) && SankakuPost.IsMatch(address.AbsolutePath);
        var posts = ReadQueuedStreamPages(saved, source, IsPost)
            .GroupBy(address => FilePageValue(SankakuPost, address.AbsolutePath), StringComparer.Ordinal).Take(2).ToArray();
        var page = IsPost(saved.Url) ? saved.Url : posts.Length == 1 ? posts[0].First() : null;
        if (page == null) return null;
        var package = await DiscoverSankaku(page, destination, account, false, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancel) => OpenSankaku(file, account, range, cancel), token,
            !IsPost(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedSRelay(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || source == null || !IsPublishedFileDelivery(saved.Url)) return null;
        var packages = saved.EngineHost == "satdlcom" ? await DiscoverSatdl(source, destination, token) :
            await DiscoverScnlog(source, destination, token);
        var matches = packages?.SelectMany(package => package.Files).Where(file => !file.RequiresAccount &&
            file.Url.AbsoluteUri == saved.Url.AbsoluteUri && string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            file.Hls?.Variant == saved.Hls?.Variant && file.Dash == saved.Dash && file.Hds == saved.Hds).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        matches[0].RelativeFolder = saved.RelativeFolder ?? matches[0].RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved));
    }
}

