using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string TeraBox = "terabox.com";
    private static readonly Uri TeraOrigin = new("https://www.terabox.com/");
    private static readonly string[] TeraDomains =
    {
        TeraBox, "teraearn.com", "1024tera.com", "teraboxapp.com", "dubox.com", "4funbox.com", "mirrobox.com",
        "1024terabox.com", "terabox.app", "gibibox.com", "goaibox.com"
    };
    private static readonly Regex TeraCode = new(@"\A[a-zA-Z0-9_-]{3,160}\z");
    private static readonly Regex TeraShort = Route(@"/sl/[a-z0-9]{8,}");
    private static readonly Regex TeraJsToken = new("""
        (?:\bjsToken\b|\bjstoken\b)["']?\s*[:=]\s*["'](?<value>[a-zA-Z0-9_.%=-]{4,2048})["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool TeraSite(Uri url) => TeraDomains.Any(host => IsPostVideoAddress(url, host));

    internal static bool IsTeraBoxLink(Uri address)
    {
        if (!TeraSite(address)) return false;
        string path = address.AbsolutePath.TrimEnd('/');
        return path.StartsWith("/s/", StringComparison.OrdinalIgnoreCase) && TeraCode.IsMatch(path.Substring(3)) ||
            (path.EndsWith("/sharing/link", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/share/link", StringComparison.OrdinalIgnoreCase) ||
             path.EndsWith("/sharing/videoPlay", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/share/videoPlay", StringComparison.OrdinalIgnoreCase)) &&
            TeraCode.IsMatch(HttpUtility.ParseQueryString(address.Query)["surl"] ?? "");
    }

    private static string TeraShareId(Uri address)
    {
        var query = HttpUtility.ParseQueryString(address.Query);
        if (query["surl"] is { } share) return share;
        if (!address.AbsolutePath.StartsWith("/s/", StringComparison.OrdinalIgnoreCase)) return null;
        string code = address.AbsolutePath.Substring(3).TrimEnd('/');
        return code.Length > 1 && code[0] == '1' ? code.Substring(1) : code;
    }

    private async Task CheckTeraBox(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, TeraOrigin, TeraBox);
        if (cookies.Count == 0) throw new IOException("Enter a signed-in TeraBox browser session.");
        var (_, payload) = await ReadScopedMemberPage(TeraOrigin,
            new Uri(TeraOrigin, "api/check/login?app_id=250528&web=1&channel=dubox&clienttype=0"), cookies, token, siteName: "TeraBox");
        var status = ReadProviderJsonObject(payload);
        if (Number(status, "errno") != 0 || !(IsArchiveFlagSet(Get(status, "login") ?? Get(status, "isLogin")) || Number(status, "uk") > 0))
            throw new IOException("TeraBox did not confirm the signed-in session.");
        account.EngineStatus = "Signed in";
    }

    private async Task<(Uri Origin, Uri Page, CookieContainer Cookies, string Share, string Js)> OpenTeraShare(Uri source, SavedAccount account,
        CancellationToken token)
    {
        var first = JPublicAddress(source);
        Uri canonical = TeraSite(first) && (first.Host == TeraBox || first.Host == TeraOrigin.Host) ? new Uri(TeraOrigin, first.PathAndQuery) : first;
        var cookies = SCookies(account, TeraOrigin, TeraBox);
        using var response = await GetFollowing(canonical, token, (request, target) =>
        {
            if (target.Scheme != "https" || !TeraSite(target)) throw new IOException("TeraBox redirected outside its share service.");
            if (IsTakefileOrigin(TeraOrigin, target) && cookies.GetCookieHeader(target) is { Length: > 0 } cookie)
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
        });
        var page = response.RequestMessage.RequestUri;
        if (!response.IsSuccessStatusCode) throw new IOException($"TeraBox returned HTTP {(int)response.StatusCode}.");
        var origin = new Uri(page.GetLeftPart(UriPartial.Authority));
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            foreach (var cookie in setCookies)
                try { cookies.SetCookies(page, cookie); }
                catch (CookieException) { }
        string html = response.Content.Headers.ContentType?.MediaType == "text/html" ? await ReadText(response.Content, token) : "";
        string share = TeraShareId(page) ?? TeraShareId(source);
        if (!TeraCode.IsMatch(share ?? "")) throw new IOException("TeraBox did not identify this share.");
        return (origin, page, cookies, share, FilePageValue(TeraJsToken, html));
    }

    private static string TeraDirectoryQuery(string share, string js, string path, int page)
    {
        var query = HttpUtility.ParseQueryString("");
        query["app_id"] = "250528";
        query["web"] = "1";
        query["channel"] = "dubox";
        query["clienttype"] = "0";
        query["shorturl"] = share;
        if (!string.IsNullOrWhiteSpace(js)) query["jsToken"] = js;
        query["by"] = "name";
        query["order"] = "asc";
        query["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture);
        query["num"] = "20";
        if (string.IsNullOrEmpty(path)) query["root"] = "1";
        else query["dir"] = path;
        return query.ToString();
    }

    private async Task<Dictionary<string, object>> ReadTeraFolder(Uri origin, Uri page, CookieContainer cookies, string share, string js,
        string path, int index, CancellationToken token)
    {
        var query = TeraDirectoryQuery(share, js, path, index);
        var endpoint = new Uri(origin, "share/list?" + query);
        var (_, payload) = await ReadScopedMemberPage(origin, endpoint, cookies, token, siteName: "TeraBox", headers: request =>
        {
            request.Headers.Referrer = page;
            request.Headers.Accept.ParseAdd("application/json");
        });
        return ReadProviderJsonObject(payload);
    }

    private async Task<Package> DiscoverTeraBox(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token,
        bool allowPrompt = true, string protectedPassword = null)
    {
        if (!IsTeraBoxLink(source) || account != null && account.Provider != TeraBox) return null;
        var (origin, page, cookies, share, js) = await OpenTeraShare(source, account, token);
        if (!allowPrompt && !string.Equals(share, TeraShareId(source), StringComparison.Ordinal)) return null;
        var query = HttpUtility.ParseQueryString(source.Query);
        string requested = query["fsid"] ?? query["fid"];
        string password = SavedAccount.ReadProtectedValue(protectedPassword);
        string folder = query["dir"] ?? query["path"];
        var package = new Package { Source = source, Destination = destination, Account = account, Name = FileNames.Safe(folder ?? "TeraBox " + share) };
        var pending = new Queue<(string Path, string Relative)>();
        var known = new HashSet<string>(StringComparer.Ordinal);
        var dirs = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue((folder, null));
        while (pending.Count > 0)
        {
            var directory = pending.Dequeue();
            if (!dirs.Add(directory.Path ?? "")) continue;
            for (int index = 1; ; index++)
            {
                var data = await ReadTeraFolder(origin, page, cookies, share, js, directory.Path, index, token);
                if (Get(data, "errno") is "-9" or "-62")
                {
                    password ??= allowPrompt && RequestPastePassword != null ? await RequestPastePassword("TeraBox share", token) : null;
                    if (string.IsNullOrWhiteSpace(password) && !allowPrompt) return null;
                    await VerifyTeraShare(origin, page, cookies, share, js, password, token);
                    data = await ReadTeraFolder(origin, page, cookies, share, js, directory.Path, index, token);
                }
                if (Number(data, "errno") != 0) throw new IOException("TeraBox did not open this share.");
                var rows = AlfafileRows(data, "list").ToArray();
                bool added = false;
                foreach (var row in rows)
                {
                    string id = Get(row, "fs_id");
                    string name = Get(row, "server_filename");
                    string path = Get(row, "path");
                    if (id == null || !SaveTvId.IsMatch(id) || !known.Add(id) || string.IsNullOrEmpty(name)) continue;
                    added = true;
                    if (IsArchiveFlagSet(Get(row, "isdir")))
                    {
                        if (expand && !string.IsNullOrEmpty(path))
                            pending.Enqueue((path, Path.Combine(directory.Relative ?? "", FileNames.Safe(name))));
                        continue;
                    }
                    if (requested != null && requested != id) continue;
                    var stable = HttpUtility.ParseQueryString("");
                    stable["surl"] = share;
                    stable["fsid"] = id;
                    if (!string.IsNullOrEmpty(directory.Path)) stable["dir"] = directory.Path;
                    var address = new UriBuilder(new Uri(origin, "sharing/link")) { Query = stable.ToString() }.Uri;
                    AddEGalleryFile(package, address, name, Number(row, "size"));
                    package.Files.Last().RelativeFolder = directory.Relative;
                    BindFileToAccount(package.Files.Last(), account);
                    if (password != null)
                        package.Files.Last().FFilePage = new PublishedFilePage(TeraBox, address, account?.Name, SavedAccount.ProtectValue(password));
                }
                if (!added || rows.Length < 20 || requested != null && package.Files.Count > 0) break;
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task VerifyTeraShare(Uri origin, Uri page, CookieContainer cookies, string share, string js, string password,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(password)) throw new IOException("This TeraBox share requires its password.");
        var verify = new Uri(origin, "share/verify?" + TeraDirectoryQuery(share, js, null, 1) + "&surl=" + Uri.EscapeDataString(share));
        var (_, result) = await ReadScopedMemberPage(origin, verify, cookies, token,
            new Dictionary<string, string> { ["pwd"] = password }, "TeraBox", request => request.Headers.Referrer = page);
        var response = ReadProviderJsonObject(result);
        if (Number(response, "errno") != 0) throw new IOException("TeraBox did not accept the share password.");
        string ticket = Get(response, "randsk");
        if (ticket != null && Regex.IsMatch(ticket, @"\A[a-zA-Z0-9%/+=_.-]{1,2048}\z"))
            cookies.Add(origin, new Cookie("BOXCLND", ticket, "/"));
    }

    private async Task<HttpResponseMessage> OpenTeraFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, TeraBox);
        var (origin, page, cookies, share, js) = await OpenTeraShare(file.Url, account, token);
        var query = HttpUtility.ParseQueryString(file.Url.Query);
        string id = query["fsid"] ?? query["fid"];
        Uri delivery = null;
        string password = SavedAccount.ReadProtectedValue(file.FFilePage?.ProtectedPassword);
        bool verified = false;
        for (int index = 1; ; index++)
        {
            var data = await ReadTeraFolder(origin, page, cookies, share, js, query["dir"] ?? query["path"], index, token);
            if (!verified && (Get(data, "errno") is "-9" or "-62") && password != null)
            {
                await VerifyTeraShare(origin, page, cookies, share, js, password, token);
                verified = true;
                data = await ReadTeraFolder(origin, page, cookies, share, js, query["dir"] ?? query["path"], index, token);
            }
            if (Number(data, "errno") != 0) break;
            var rows = AlfafileRows(data, "list").ToArray();
            var match = rows.FirstOrDefault(item => Get(item, "fs_id") == id && !IsArchiveFlagSet(Get(item, "isdir")));
            if (match != null)
            {
                delivery = ReadMediaLink(page, Get(match, "dlink") ?? Get(match, "download_url"));
                break;
            }
            if (rows.Length < 20 || index >= 300) break;
        }
        if (!IsPublishedFileDelivery(delivery) && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(file.Url, token);
            if (IsPublishedFileDelivery(selected) && !IsTeraBoxLink(selected))
            {
                var package = await DiscoverHttpAttachment(file.Url, selected, null, token, target =>
                    IsPublishedFileDelivery(target) && target.Host == selected.Host && !IsTeraBoxLink(target), getOnUnsupportedHead: true);
                if (MatchesBrowserRelayFile(file, package?.Files.SingleOrDefault())) delivery = selected;
            }
        }
        if (!IsPublishedFileDelivery(delivery)) throw new IOException("TeraBox did not provide a direct link. Open the shared file in your browser to continue.");
        var response = await OpenKFileDelivery(file, delivery, (request, target) =>
        {
            if (IsTakefileOrigin(origin, target) && cookies.GetCookieHeader(target) is { Length: > 0 } cookie)
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            range?.Invoke(request, target);
        }, token, page);
        return RequireSavedDeliverySize(response, file, "TeraBox");
    }

    private async Task<Package> DiscoverTeraShort(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!(IsPostVideoAddress(source, "terabox.fun") || IsPostVideoAddress(source, "terastream.fun")) || !TeraShort.IsMatch(source.AbsolutePath)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, JPublicAddress(source));
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location == null) return null;
        var address = new Uri(source, response.Headers.Location);
        return IsTeraBoxLink(address) ? await DiscoverTeraBox(address, destination, account, true, token) : null;
    }

    private async Task<DownloadFile> ResolveQueuedTera(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != TeraBox ||
            saved.FFilePage is { Provider: TeraBox, AccountName: { } owner } &&
            !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase) ||
            saved.HasSegmentedMedia || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        string FileId(Uri address)
        {
            var query = HttpUtility.ParseQueryString(address.Query);
            return query["fsid"] ?? query["fid"] ?? "";
        }
        bool IsFile(Uri address) => IsTeraBoxLink(address) && SaveTvId.IsMatch(FileId(address));
        var storedPage = saved.FFilePage?.Page;
        var pages = ReadQueuedStreamPages(saved, source, IsFile)
            .Concat(ReadQueuedDescriptorPages(saved, IsFile))
            .Concat(IsFile(storedPage) ? new[] { storedPage } : Array.Empty<Uri>())
            .GroupBy(address => (TeraShareId(address), FileId(address))).Take(2).ToArray();
        if (pages.Length != 1) return null;
        var page = IsFile(storedPage) && saved.FFilePage.ProtectedPassword != null ? storedPage : pages[0].First();
        string password = IsFile(storedPage) && storedPage == page ?
            saved.FFilePage.ProtectedPassword : null;
        string legacy = Get(ReadQueuedProperties(saved), "pass") ?? Get(ReadProviderJsonObject(saved.EngineLink), "pass");
        if (password == null && legacy is { Length: > 0 and <= 4096 } oldPassword)
            password = SavedAccount.ProtectValue(oldPassword);
        var package = await DiscoverTeraBox(page, destination, account, false, token, allowPrompt: false,
            protectedPassword: password);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Size.HasValue && IsFile(saved.Url)) return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        return await ProbeQueuedFile(saved, current, (file, range, cancel) => OpenTeraFile(file, account, range, cancel), token,
            !IsFile(saved.Url) && IsPublishedFileDelivery(saved.Url) && !IsTeraBoxLink(saved.Url) ? saved.Url : null);
    }
}

