using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string TurboBit = "turbobit.net";
    private const string HitFileFolderSite = "hitfile.net";
    private static readonly Uri TurboBitOrigin = new("https://app.turbobit.net/");
    private static readonly Uri TurboBitPublic = new("https://turbobit.net/");
    private static readonly HashSet<string> TurboBitDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        TurboBit, "ifolder.com.ua", "turo-bit.net", "depositfiles.com.ua", "dlbit.net", "hotshare.biz",
        "sibit.net", "turbobit.ru", "xrfiles.ru", "turbabit.net", "filedeluxe.com", "filemaster.ru",
        "xn--80acmmcjdjkaga7e.xn--p1ai", "turboot.ru", "kilofile.com", "twobit.ru", "forum.flacmania.ru",
        "filhost.ru", "fayloobmennik.com", "rapidfile.tk", "turbo.to", "cccy.su", "turbo-bit.net",
        "turbobit.cc", "turbobit.pw", "turb.to", "turbo-bit.pw", "turbobit.cloud", "turbobit.online",
        "turbobit.live", "wayupload.com", "turb.cc", "turbobit5.net", "turbobith.net", "turbobi.pw",
        "turbobbit.com", "turbobyt.com", "trubobit.com", "turboget.net", "turbobiyt.net", "turbobif.com",
        "turbobite.net", "tourbobit.com", "turbobitn.com", "turbobeet.net", "turbobita.net", "turboobit.com",
        "turbobitt.net", "turbobyte.net", "trbt.cc", "torbobit.net"
    };
    private static readonly Regex TurboBitFile = Route(@"/(?:(?:download/free/)?(?<value>[a-z0-9]{1,64})(?:/[^/]+)?\.html|download/free/(?<value>[a-z0-9]{1,64}))");
    private static readonly Regex TurboBitRedirect = Route(@"/download/redirect/[a-z0-9]+/(?<value>[a-z0-9]{1,64})");
    private static readonly Regex TurboBitFolder = Route(@"/download/folder/(?<value>[0-9]{1,20})");
    private static readonly Regex TurboBitFileId = new(@"\A[a-z0-9]{1,64}\z", RegexOptions.IgnoreCase);
    private static readonly Regex TurboBitFolderId = new(@"\A[0-9]{1,20}\z");
    private static readonly SavedHttpPolicy TurboBitPremiumPolicy = new(true, true, 0);
    private static readonly SavedHttpPolicy TurboBitFreePolicy = new(false, false, 0, MaximumActiveFiles: 1, ProbeRanges: false, MaximumChunks: 1);

    private static string TurboBitDomain(Uri source)
    {
        if (source is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } || !IsWeb(source)) return null;
        string host = source.IdnHost;
        if (host is "app.turbobit.net" or "new.turbobit.net") return TurboBit;
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) host = host.Substring(4);
        return TurboBitDomains.Contains(host) ? TurboBit : host == HitFileFolderSite ? HitFileFolderSite : null;
    }

    internal static bool IsTurboBitSource(Uri source) => TurboBitDomain(source) == TurboBit &&
        (TurboBitFile.IsMatch(source.AbsolutePath) || TurboBitRedirect.IsMatch(source.AbsolutePath) || TurboBitFolder.IsMatch(source.AbsolutePath));

    private static bool IsTurboBitDelivery(Uri target) => IsPublishedFileDelivery(target) && IsHost(target, TurboBit);

    private static Uri TurboBitPage(Uri source, string id)
    {
        if (!TurboBitRedirect.IsMatch(source.AbsolutePath)) return new Uri(TurboBitPublic, id + ".html");
        string host = IsHost(source, TurboBit) ? source.Host : TurboBit;
        return new UriBuilder(JPublicAddress(source)) { Host = host }.Uri;
    }

    private async Task<Dictionary<string, object>> ReadTurboBitJson(Uri address, CookieContainer cookies, CancellationToken token,
        object payload = null, Uri referrer = null)
    {
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, address);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.Referrer = referrer;
        if (cookies != null)
        {
            if (!IsTakefileOrigin(TurboBitOrigin, address))
                throw new InvalidDataException("Turbobit account credentials require the main account site.");
            string cookie = cookies.GetCookieHeader(address);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }
        if (payload != null)
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (cookies != null && response.Headers.TryGetValues("Set-Cookie", out var updates))
            foreach (string update in updates)
                try { cookies.SetCookies(address, update); }
                catch (CookieException) { }
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<CookieContainer> OpenTurboBitSession(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, TurboBitOrigin, TurboBit);
        if (cookies.Count == 0)
        {
            string password = account.Secret();
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrEmpty(password))
                throw new IOException("Enter a Turbobit account password or browser session.");
            var login = await ReadTurboBitJson(new Uri(TurboBitOrigin, "api/auth/login"), cookies, token,
                new { email = account.Name, password }, new Uri(TurboBitOrigin, "login"));
            if (string.Equals(Get(login, "needCaptcha"), "true", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Sign in on Turbobit and save the authorized browser session.");
            if (cookies.Count == 0) throw new IOException("Turbobit did not return a signed-in session.");
        }
        var profile = await ReadTurboBitJson(new Uri(TurboBitOrigin, "api/user/info"), cookies, token);
        var user = Map(profile, "user") ?? profile;
        if (string.IsNullOrWhiteSpace(Get(user, "login") ?? Get(user, "email")))
            throw new IOException("Turbobit did not confirm the account session.");
        string status = Get(Map(user, "premium"), "status");
        if (string.Equals(status, "banned", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Turbobit reports that this account has reached its download limit.");
        account.EngineStatus = string.Equals(status, "active", StringComparison.OrdinalIgnoreCase)
            ? "Signed in (Premium)" : "Signed in";
        return cookies;
    }

    private Task<Dictionary<string, object>> ReadTurboBitFile(string id, CookieContainer cookies, CancellationToken token) =>
        ReadTurboBitJson(new Uri(TurboBitOrigin, "api/download/info"), cookies, token, new { fileId = id }, new Uri(TurboBitPublic, id + ".html"));

    private static void SetTurboBitFilePolicy(DownloadFile file, bool premium)
    {
        file.HttpPolicy = premium ? TurboBitPremiumPolicy : TurboBitFreePolicy;
    }

    private async Task<Package> DiscoverTurboBit(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        string domain = TurboBitDomain(source);
        if (domain == null || account != null && account.Provider != TurboBit) return null;
        if (TurboBitFolder.IsMatch(source.AbsolutePath))
            return expand ? await DiscoverTurboBitFolder(source, domain, destination, account, token) : null;
        if (domain != TurboBit) return null;
        string redirectId = FilePageValue(TurboBitRedirect, source.AbsolutePath);
        string id = redirectId.Length > 0 ? redirectId : FilePageValue(TurboBitFile, source.AbsolutePath);
        if (id.Length == 0) return null;
        bool direct = redirectId.Length > 0;
        var page = TurboBitPage(source, id);
        var session = account == null || direct ? null : await OpenTurboBitSession(account, token);
        var info = await ReadTurboBitFile(id, session, token);
        var metadata = Map(info, "file");
        string name = Get(metadata, "name");
        if (string.IsNullOrWhiteSpace(name) && !direct) return null;
        name = FileNames.Safe(string.IsNullOrWhiteSpace(name) ? id : name);
        var package = new Package { Source = source, Name = name, Destination = destination, Account = account };
        AddEGalleryFile(package, page, name, Number(metadata, "size"));
        var file = package.Files[0];
        file.RequiresAccount = !direct && (account?.EngineStatus == "Signed in (Premium)" ||
            string.Equals(Get(info, "premiumOnlyDownload"), "true", StringComparison.OrdinalIgnoreCase));
        SetTurboBitFilePolicy(file, direct || file.RequiresAccount);
        return package;
    }

    private async Task<Package> DiscoverTurboBitFolder(Uri source, string domain, string destination, SavedAccount account, CancellationToken token)
    {
        var origin = new Uri("https://" + domain + "/");
        if (domain == TurboBit && account != null) await OpenTurboBitSession(account, token);
        bool premium = domain == TurboBit && account?.EngineStatus == "Signed in (Premium)";
        string id = FilePageValue(TurboBitFolder, source.AbsolutePath);
        var package = new Package { Source = source, Name = id, Destination = destination, Account = domain == TurboBit ? account : null };
        var pending = new Queue<(string Id, string Parent)>();
        var seenFolders = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue((id, ""));
        while (pending.Count > 0)
        {
            var (folder, parent) = pending.Dequeue();
            if (!seenFolders.Add(folder)) continue;
            string folderPath = null;
            var pageIds = new HashSet<string>(StringComparer.Ordinal);
            for (int number = 1; ; number++)
            {
                token.ThrowIfCancellationRequested();
                var address = new Uri(origin, $"downloadfolder/gridFile?rootId={folder}&currentId={folder}&rows=100&page={number}&sidx=name&sord=asc");
                var data = await ReadTurboBitJson(address, null, token, referrer: new Uri(origin, "download/folder/" + folder));
                var rows = ArdObjects(data, "rows");
                if (rows.Length == 0) break;
                if (folderPath == null)
                {
                    string title = FileNames.Safe(Get(ArdObjects(Map(data, "userdata"), "path").FirstOrDefault(), "name") ?? folder);
                    folderPath = parent.Length == 0 ? title : Path.Combine(parent, title);
                    if (folder == id) package.Name = title;
                }
                int previousCount = pageIds.Count;
                foreach (var row in rows)
                {
                    string key = Get(row, "id") ?? "";
                    if (!TurboBitFileId.IsMatch(key) || !pageIds.Add(key) ||
                        !row.TryGetValue("cell", out var rawCells) || rawCells is not IList cells || cells.Count < 4) continue;
                    string markup = Convert.ToString(cells[2]) ?? "";
                    var link = SPageLinks(origin, markup).FirstOrDefault(target => IsTakefileOrigin(origin, target) &&
                        (TurboBitFolder.IsMatch(target.AbsolutePath) || TurboBitFile.IsMatch(target.AbsolutePath)));
                    if (TurboBitFolderId.IsMatch(key) && (link == null || TurboBitFolder.IsMatch(link.AbsolutePath)))
                    {
                        pending.Enqueue((key, folderPath));
                        continue;
                    }

                    string name = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(markup, "")).Trim();
                    if (name.Length == 0) name = key;
                    AddEGalleryFile(package, new Uri(origin, key + ".html"), name, ReadPublishedSize(Convert.ToString(cells[3]) ?? ""));
                    var file = package.Files[package.Files.Count - 1];
                    file.RelativeFolder = folderPath;
                    if (domain == TurboBit)
                    {
                        file.RequiresAccount = premium;
                        SetTurboBitFilePolicy(file, premium);
                    }
                }
                if (pageIds.Count == previousCount || number >= (Number(data, "total") ?? number)) break;
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenTurboBit(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: TurboBit }) account = null;
        bool direct = TurboBitRedirect.IsMatch(file.Url.AbsolutePath);
        string id = FilePageValue(direct ? TurboBitRedirect : TurboBitFile, file.Url.AbsolutePath);
        Uri page = TurboBitPage(file.Url, id);
        var session = account == null || direct ? null : await OpenTurboBitSession(account, token);
        bool premium = direct || account?.EngineStatus == "Signed in (Premium)";
        SetTurboBitFilePolicy(file, premium);
        if (file.RequiresAccount && !premium) throw new IOException("This file requires an active Turbobit Premium account.");
        var candidates = new List<Uri>();
        if (direct) candidates.Add(page);
        else if (premium)
        {
            var info = await ReadTurboBitFile(id, session, token);
            if (info != null && info.TryGetValue("downloadUrls", out var raw) && raw is IList urls)
                candidates.AddRange(urls.OfType<string>().Select(url => ReadMediaLink(page, url)).Where(IsTurboBitDelivery).Distinct());
        }
        else if (RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(new Uri(TurboBitPublic, "download/free/" + id), token);
            if (IsTurboBitDelivery(selected) && selected != page) candidates.Add(selected);
        }
        if (candidates.Count == 0) throw new IOException("Turbobit did not provide a download link. Open the file in your browser to complete any required steps.");
        HttpResponseMessage failure = null;
        try
        {
            foreach (var delivery in candidates)
            {
                failure?.Dispose();
                failure = await GetFollowing(delivery, token, (request, next) =>
                {
                    if (!IsTurboBitDelivery(next)) throw new InvalidDataException("The file redirected outside the Turbobit download service.");
                    request.Headers.Referrer = page;
                    if (premium) range(request, next);
                });
                if (failure.IsSuccessStatusCode && !IsUnexpectedHtml(failure, file))
                {
                    var response = failure;
                    failure = null;
                    return response;
                }
            }
            if (failure.IsSuccessStatusCode) throw new IOException("Turbobit returned a web page instead of the requested file.");
            var failed = failure;
            failure = null;
            return failed;
        }
        finally { failure?.Dispose(); }
    }

    private async Task<DownloadFile> ResolveQueuedTurboBit(DownloadFile file, string destination, SavedAccount account, CancellationToken token)
    {
        try
        {
            var package = await DiscoverTurboBit(file.Url, destination, account, false, token);
            var candidate = package?.Files.SingleOrDefault();
            if (candidate == null || !string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) ||
                !MatchesQueuedMetadata(file, candidate, null)) return null;
            candidate.Checksum = QueuedChecksum(file, ReadQueuedProperties(file));
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }
}
