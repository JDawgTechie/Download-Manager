using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string PanBaidu = "pan.baidu.com";
    private static readonly Uri PanBaiduOrigin = new("https://pan.baidu.com/");
    private static readonly Regex BaiduSharePath = new(@"\A/(?:s|e)/[a-z0-9_-]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex BaiduIdentity = new(@"\A[0-9]{1,32}\z");
    private static readonly Regex BaiduState = new(
        @"(?:setData\s*\(|locals\.mset\s*\(|(?:window\.)?yunData\s*=\s*)(?<json>\{.*?\})\s*\)?\s*;",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex BaiduLogin = new(@"""(?:isLogin|loginstate)""\s*:\s*(?:true|1)\b", RegexOptions.IgnoreCase);
    internal Func<string, CancellationToken, Task<string>> RequestBaiduPassword { get; set; }

    internal static bool IsBaiduShare(Uri address)
    {
        if (!IsPostVideoAddress(address, PanBaidu)) return false;
        if (BaiduSharePath.IsMatch(address.AbsolutePath)) return true;
        if (address.AbsolutePath is not ("/share/link" or "/share/init")) return false;
        var query = HttpUtility.ParseQueryString(address.Query);
        return BaiduIdentity.IsMatch(query["shareid"] ?? "") && BaiduIdentity.IsMatch(query["uk"] ?? "") ||
            BaiduSharePath.IsMatch("/s/" + query["surl"]);
    }

    private static CookieContainer BaiduSession(SavedAccount account)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true, Provider: PanBaidu }) return jar;
        var secret = account.Secret() ?? "";
        if (!IsAbbyWintersCookie(secret) && !secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            throw new IOException("Sign in to Baidu Netdisk in your browser and save its session cookies.");
        ImportTakefileSession(jar, PanBaiduOrigin, secret, "baidu.com");
        return jar;
    }

    private async Task CheckPanBaidu(SavedAccount account, CancellationToken token)
    {
        var jar = BaiduSession(account);
        if (!jar.GetCookies(PanBaiduOrigin).Cast<Cookie>().Any(cookie => cookie.Name is "BDUSS" or "BDUSS_BFESS"))
            throw new IOException("The saved Baidu Netdisk session is missing its sign-in cookie.");
        var (page, html) = await ReadScopedMemberPage(PanBaiduOrigin, new Uri(PanBaiduOrigin, "disk/main"),
            jar, token, siteName: "Baidu Netdisk");
        if (!page.AbsolutePath.StartsWith("/disk/", StringComparison.Ordinal) ||
            !BaiduLogin.IsMatch(html) && html.IndexOf("\"uk\"", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("Baidu Netdisk did not accept the saved session.");
        account.EngineStatus = "Signed in";
    }

    private static IEnumerable<Dictionary<string, object>> BaiduFiles(Dictionary<string, object> data)
    {
        if (data == null) return Enumerable.Empty<Dictionary<string, object>>();
        var value = Map(data, "file_list");
        if ((value ?? data).TryGetValue("list", out var list) ||
            data.TryGetValue("file_list", out list))
            return (list as System.Collections.IEnumerable)?.Cast<object>().OfType<Dictionary<string, object>>() ??
                Enumerable.Empty<Dictionary<string, object>>();
        return Enumerable.Empty<Dictionary<string, object>>();
    }

    private static Uri BaiduItemLink(Uri share, string path, string fileId)
    {
        var fields = HttpUtility.ParseQueryString("");
        if (path != null) fields["list/path"] = path;
        if (fileId != null) fields["file"] = fileId;
        string fragment = fields.ToString();
        return new UriBuilder(BaiduShareWithoutCode(share)) { Fragment = fragment }.Uri;
    }

    private static Uri BaiduShareWithoutCode(Uri source)
    {
        var query = HttpUtility.ParseQueryString(source.Query);
        if (query["pwd"] == null) return source;
        query.Remove("pwd");
        return new UriBuilder(source) { Query = query.ToString() }.Uri;
    }

    private async Task<(Uri Page, List<Dictionary<string, object>> Files, Dictionary<string, object> State, CookieContainer Session, string Password)>
        ReadBaiduFiles(Uri source, SavedAccount account, CancellationToken token, string password = null, bool allowPrompt = true)
    {
        var jar = BaiduSession(account);
        var path = HttpUtility.ParseQueryString(source.Fragment.TrimStart('#'))["list/path"] ??
            HttpUtility.ParseQueryString(source.Query)["dir"];
        password ??= HttpUtility.ParseQueryString(source.Query)["pwd"];
        var request = new Uri(PanBaiduOrigin, BaiduShareWithoutCode(source).PathAndQuery);
        var (page, html) = await ReadScopedMemberPage(PanBaiduOrigin, request, jar, token, siteName: "Baidu Netdisk");
        if (page.AbsolutePath == "/share/init")
        {
            if (string.IsNullOrWhiteSpace(password) && allowPrompt && RequestBaiduPassword != null)
                password = await RequestBaiduPassword(PanBaidu, token);
            if (string.IsNullOrWhiteSpace(password)) throw new IOException("This Baidu Netdisk share requires its access code.");
            var verify = new Uri(PanBaiduOrigin, "share/verify" + page.Query);
            var (_, answer) = await ReadScopedMemberPage(PanBaiduOrigin, verify, jar, token,
                new() { ["pwd"] = password, ["vcode"] = "", ["vcode_str"] = "" }, "Baidu Netdisk",
                outgoing => outgoing.Headers.Referrer = page);
            if (Get(ReadProviderJsonObject(answer), "errno") != "0")
                throw new IOException("Baidu Netdisk did not accept the access code or requires verification in the browser.");
            var query = HttpUtility.ParseQueryString(page.Query);
            string shortId = query["surl"];
            var unlocked = BaiduSharePath.IsMatch("/s/" + shortId)
                ? new Uri(PanBaiduOrigin, "s/" + (shortId.StartsWith("1", StringComparison.Ordinal) ? shortId : "1" + shortId))
                : new Uri(PanBaiduOrigin, "share/link" + page.Query);
            (page, html) = await ReadScopedMemberPage(PanBaiduOrigin, unlocked, jar, token, siteName: "Baidu Netdisk");
        }
        var data = BaiduState.Matches(html).Cast<Match>()
            .Select(match => ReadProviderJsonObject(match.Groups["json"].Value))
            .Select(value => Map(value, "saasShareInfo") ?? value)
            .FirstOrDefault(value => BaiduFiles(value).Any() || Get(value, "shareid") != null);
        if (data == null) return (page, new(), null, jar, password);
        var files = path == null ? BaiduFiles(data).ToList() : new List<Dictionary<string, object>>();
        string owner = Get(data, "share_uk") ?? Get(data, "uk");
        string shareId = Get(data, "shareid");
        if (!BaiduIdentity.IsMatch(owner ?? "") || !BaiduIdentity.IsMatch(shareId ?? "")) return (page, files, data, jar, password);
        if (path == null && files.Count < 100) return (page, files, data, jar, password);

        var seen = new HashSet<string>(files.Select(item => Get(item, "path") ?? Get(item, "fs_id")));
        for (int index = path == null ? 2 : 1; index <= 100; index++)
        {
            string query = $"share/list?uk={owner}&shareid={shareId}&dir={Uri.EscapeDataString(path ?? "/")}&page={index}&num=100&web=1&order=other&desc=1&app_id=250528";
            var (_, json) = await ReadScopedMemberPage(PanBaiduOrigin, new Uri(PanBaiduOrigin, query), jar, token,
                siteName: "Baidu Netdisk", headers: outgoing => outgoing.Headers.Referrer = page);
            var response = ReadProviderJsonObject(json);
            if (Get(response, "errno") is string error && error != "0")
                throw new IOException($"Baidu Netdisk could not list this folder ({error}).");
            var entries = BaiduFiles(response).ToArray();
            var additions = entries.Where(item => seen.Add(Get(item, "path") ?? Get(item, "fs_id"))).ToArray();
            files.AddRange(additions);
            if (additions.Length == 0 || entries.Length < 100) break;
        }
        return (page, files, data, jar, password);
    }

    private async Task<Package> DiscoverBaiduShare(Uri source, string destination, SavedAccount account, CancellationToken token,
        string storedPassword = null, bool allowPrompt = true)
    {
        if (!IsBaiduShare(source) || account != null && account.Provider != PanBaidu) return null;
        var package = new Package { Source = BaiduShareWithoutCode(source), Destination = destination, Account = account, Name = "Baidu Netdisk" };
        string id = HttpUtility.ParseQueryString(source.Fragment.TrimStart('#'))["file"];
        var pending = new Queue<(Uri Url, string Relative)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue((source, ""));
        string password = storedPassword;
        var fileIds = new HashSet<string>();
        while (pending.Count > 0 && visited.Count < 500 && package.Files.Count < 10000)
        {
            var (url, relative) = pending.Dequeue();
            if (!visited.Add(url.AbsoluteUri)) continue;
            var (page, files, _, _, acceptedPassword) = await ReadBaiduFiles(url, account, token, password, allowPrompt);
            password = acceptedPassword;
            string protectedPassword = string.IsNullOrEmpty(password) ? null : SavedAccount.ProtectValue(password);
            string folder = HttpUtility.ParseQueryString(url.Fragment.TrimStart('#'))["list/path"];
            foreach (var item in files)
            {
                string name = Get(item, "server_filename");
                string itemId = Get(item, "fs_id");
                string path = Get(item, "path");
                if (string.IsNullOrWhiteSpace(name) || !BaiduIdentity.IsMatch(itemId ?? "") || id != null && itemId != id) continue;
                if (Get(item, "isdir") == "1")
                {
                    if (!string.IsNullOrWhiteSpace(path) && pending.Count < 500)
                        pending.Enqueue((BaiduItemLink(page, path, null), Path.Combine(relative, FileNames.Safe(name))));
                    continue;
                }
                if (!fileIds.Add(itemId)) continue;
                AddEGalleryFile(package, BaiduItemLink(page, folder, itemId), FileNames.Safe(name), Number(item, "size"));
                var file = package.Files.Last();
                file.RelativeFolder = relative;
                BindFileToAccount(file, account);
                file.ProtectedBaiduPassword = protectedPassword;
                string md5 = Get(item, "md5");
                if (md5?.Length == 32 && md5.All(Uri.IsHexDigit)) file.Checksum = md5;
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<DownloadFile> ResolveQueuedBaidu(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != PanBaidu ||
            saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = IsBaiduShare(saved.Url) ? saved.Url : IsBaiduShare(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverBaiduShare(page, destination, account, token,
            SavedAccount.ReadProtectedValue(saved.ProtectedBaiduPassword), allowPrompt: false);
        var matches = package?.Files.Where(file => file.Size == saved.Size &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (saved.RelativeFolder == null || string.IsNullOrEmpty(file.RelativeFolder) ||
                string.Equals(file.RelativeFolder, saved.RelativeFolder, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        matches[0].RelativeFolder = saved.RelativeFolder ?? matches[0].RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenBaiduFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, PanBaidu);
        var id = HttpUtility.ParseQueryString(file.Url.Fragment.TrimStart('#'))["file"];
        var (page, files, state, jar, password) = await ReadBaiduFiles(file.Url, account, token,
            SavedAccount.ReadProtectedValue(file.ProtectedBaiduPassword));
        var item = files.FirstOrDefault(candidate => Get(candidate, "fs_id") == id);
        if (item == null || file.Size.HasValue && Number(item, "size") is { } size && size != file.Size)
            throw new IOException("Baidu Netdisk did not return the selected file.");
        if (!string.IsNullOrEmpty(password)) file.ProtectedBaiduPassword = SavedAccount.ProtectValue(password);
        var delivery = ReadMediaLink(page, Get(item, "dlink"));
        string signature = Get(state, "sign");
        string timestamp = Get(state, "timestamp");
        string owner = Get(state, "share_uk") ?? Get(state, "uk");
        string shareId = Get(state, "shareid");
        if (delivery == null && item != null && !string.IsNullOrWhiteSpace(signature) &&
            BaiduIdentity.IsMatch(timestamp ?? "") && BaiduIdentity.IsMatch(owner ?? "") && BaiduIdentity.IsMatch(shareId ?? ""))
        {
            var endpoint = new Uri(PanBaiduOrigin, "api/sharedownload?sign=" + Uri.EscapeDataString(signature) +
                "&timestamp=" + timestamp + "&web=1&app_id=250528&channel=chunlei&clienttype=0&bdstoken=");
            var fields = new Dictionary<string, string>
            {
                ["encrypt"] = "0", ["product"] = "share", ["uk"] = owner, ["primaryid"] = shareId, ["fid_list"] = "[" + id + "]"
            };
            if (jar.GetCookies(PanBaiduOrigin)["BDCLND"] is { } access)
                fields["extra"] = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(new { sekey = access.Value });
            var (_, response) = await ReadScopedMemberPage(PanBaiduOrigin, endpoint, jar, token, fields,
                "Baidu Netdisk", outgoing => outgoing.Headers.Referrer = page);
            var result = ReadProviderJsonObject(response);
            delivery = ReadMediaLink(page, Get(result, "dlink") ??
                Get(BaiduFiles(result).FirstOrDefault(entry => Get(entry, "fs_id") is not string returnedId || returnedId == id), "dlink"));
        }
        if (delivery == null && RequestBrowserLink != null)
            (delivery, _) = await RequestBrowserLink(page, token);
        if (!IsPublishedFileDelivery(delivery) || !IsHost(delivery, "baidu.com") && !IsHost(delivery, "baidupcs.com"))
            throw new IOException("Baidu Netdisk did not provide a downloadable link for this file.");
        return await OpenKFileDelivery(file, delivery, range, token, page);
    }
}
