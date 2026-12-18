using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string LinkBox = "linkbox.to";
    private static readonly Uri LinkBoxOrigin = new("https://www.linkbox.to/");
    private static readonly string[] LinkBoxHosts = { LinkBox, "linkbox.zone", "sharezweb.com", "linkbox.cloud", "linkbox.fun", "lbx.mobi" };
    private static readonly Regex LinkBoxRoute = new(@"\A/(?<kind>a/[dfis]|[dfis])/(?<share>[a-z0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LinkBoxDetail = new(@"\A/(?:file|f-detail)/(?<id>[a-z0-9_+=-]{1,240})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LinkBoxRawId = new(@"\A[a-z0-9_-]{1,180}\z", RegexOptions.IgnoreCase);
    private static readonly Regex LinkBoxCookieToken = new(@"(?:\A|;\s*)token=(?<value>[^\s;]+)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsLinkBoxHost(Uri source) => LinkBoxHosts.Any(host => IsPostVideoAddress(source, host));
    private static bool IsLinkBoxShort(Uri source) => IsPostVideoAddress(source, "lbx.to") || IsPostVideoAddress(source, "lbx.so");

    private static string LinkBoxFileId(Uri source)
    {
        if (!IsLinkBoxHost(source)) return "";
        string id = LinkBoxDetail.Match(source.AbsolutePath).Groups["id"].Value;
        if (id.Length == 0 || id.StartsWith("fp", StringComparison.OrdinalIgnoreCase)) return id;
        if (id.Length > 1 && char.IsDigit(id[id.Length - 1]))
        {
            string code = id.Substring(0, id.Length - 1).Replace('-', '+').Replace('_', '/');
            try
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(code.PadRight((code.Length + 3) / 4 * 4, '=')));
                if (decoded.StartsWith("fp", StringComparison.OrdinalIgnoreCase) && LinkBoxRawId.IsMatch(decoded)) return decoded;
            }
            catch (FormatException) { }
        }
        return LinkBoxRawId.IsMatch(id) ? id : "";
    }

    private async Task<Dictionary<string, object>> ReadLinkBoxApi(string route, Dictionary<string, string> fields, CancellationToken token)
    {
        var query = HttpUtility.ParseQueryString("");
        query["platform"] = "web";
        query["pf"] = "web";
        query["lan"] = "en";
        foreach (var pair in fields) query[pair.Key] = pair.Value;
        var address = new Uri(LinkBoxOrigin, "api/" + route + "?" + query);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = LinkBoxOrigin;
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        string text = await ReadText(response.Content, token);
        return text.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Map(Parse(text), "data") : null;
    }

    private async Task<string> OpenLinkBoxAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: LinkBox }) throw new IOException("Select an enabled LinkBox account.");
        string secret = account.Secret();
        string cookies = ReadSiteCookieHeader(secret, LinkBox, LinkBoxOrigin.Host);
        string session = secret?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true ? secret.Substring(7).Trim() :
            LinkBoxCookieToken.Match(cookies ?? "").Groups["value"].Value;
        Dictionary<string, object> profile;
        if (session.Length > 0)
            profile = await ReadLinkBoxApi("user/info", new Dictionary<string, string> { ["token"] = session }, token);
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(secret))
                throw new IOException("Enter the LinkBox credentials or an authorized browser session.");
            Dictionary<string, object> data;
            try
            {
                data = await ReadLinkBoxApi("user/login_email",
                    new Dictionary<string, string> { ["email"] = account.Name, ["pwd"] = secret }, token);
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or IOException or TimeoutException)
            {
                throw new IOException("LinkBox did not return an account session.");
            }
            session = Get(data, "token") ?? "";
            profile = Map(data, "userInfo");
        }
        if (session is not { Length: > 0 and <= 4096 } || !HttpToken68.IsMatch(session) || profile == null ||
            string.IsNullOrWhiteSpace(Get(profile, "email")) && Number(profile, "size_cap") == null)
            throw new IOException("LinkBox did not accept the saved account.");
        account.EngineStatus = Number(profile, "vip_end") > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? "Premium account" : "Signed in";
        return session;
    }

    private async Task<Dictionary<string, object>> ReadLinkBoxFile(string id, string session, CancellationToken token)
    {
        var fields = new Dictionary<string, string> { ["itemId"] = id, ["needUser"] = "1", ["needTpInfo"] = "1" };
        if (session != null) fields["token"] = session;
        return Map(await ReadLinkBoxApi("file/detail", fields, token), "itemInfo");
    }

    private async Task<DownloadFile> ResolveQueuedLinkBox(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || saved.RequiresAccount && account == null ||
            account != null && account.Provider != LinkBox || saved.FileAccount?.Matches(account) == false) return null;
        bool IsFileShare(Uri address) => (IsLinkBoxHost(address) || IsLinkBoxShort(address)) &&
            (LinkBoxFileId(address).Length > 0 || LinkBoxRoute.Match(address.AbsolutePath).Groups["kind"].Value is "f" or "a/f");
        var page = IsFileShare(saved.Url) ? saved.Url : IsFileShare(source) ? source : null;
        if (page == null) return null;
        var share = await DiscoverLinkBox(page, destination, account, false, token);
        var current = share?.Files.SingleOrDefault();
        if (current == null || !string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RequiresAccount = saved.RequiresAccount;
        current.FileAccount = account == null ? null : new DownloadAccount(account.Provider, account.Name);
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<Package> DiscoverLinkBox(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if ((!IsLinkBoxHost(source) && !IsLinkBoxShort(source)) || account != null && account.Provider != LinkBox) return null;
        var start = JPublicAddress(source);
        string fileId = LinkBoxFileId(start);
        var share = LinkBoxRoute.Match(start.AbsolutePath);
        if (fileId.Length == 0 && !share.Success) return null;
        if (IsLinkBoxShort(start))
        {
            start = new Uri(LinkBoxOrigin, "a/" + share.Groups["kind"].Value.TrimStart('a', '/') + "/" + share.Groups["share"].Value);
            share = LinkBoxRoute.Match(start.AbsolutePath);
        }
        else if (share.Success && share.Groups["kind"].Value == "f")
        {
            using var response = await GetFollowing(start, token, (_, address) =>
            {
                if (address.Scheme != "https" || !IsLinkBoxHost(address))
                    throw new InvalidDataException("The share redirected outside LinkBox.");
            });
            if (!response.IsSuccessStatusCode) return null;
            start = response.RequestMessage.RequestUri;
            fileId = LinkBoxFileId(start);
            share = LinkBoxRoute.Match(start.AbsolutePath);
        }

        string session = account == null ? null : await OpenLinkBoxAccount(account, token);
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (fileId.Length > 0)
        {
            var item = await ReadLinkBoxFile(fileId, session, token);
            if (item == null) return null;
            AddLinkBoxFile(package, fileId, item, "");
            package.Name = package.Files[0].Name;
            return package;
        }

        if (!share.Success) return null;
        string kind = share.Groups["kind"].Value.Split('/').Last().ToLowerInvariant();
        if (!expand && kind != "f") return null;
        string shareKey = share.Groups["share"].Value;
        string selected = HttpUtility.ParseQueryString(start.Query)["pid"] ?? "0";
        if (!selected.All(char.IsDigit)) return null;
        var pending = new Queue<(string Id, string Relative)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue((selected, ""));
        while (pending.Count > 0)
        {
            var (folder, relative) = pending.Dequeue();
            if (!visited.Add(folder)) continue;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int page = 1; ; page++)
            {
                var fields = new Dictionary<string, string>
                {
                    ["shareToken"] = shareKey, ["needTpInfo"] = "1", ["pid"] = folder, ["sortField"] = "name", ["sortAsc"] = "1",
                    ["pageSize"] = "50", ["pageNo"] = page.ToString(CultureInfo.InvariantCulture),
                    ["scene"] = kind == "d" ? "comList" : kind == "f" ? "singleItem" : "singleGroup"
                };
                var data = await ReadLinkBoxApi("file/share_out_list/", fields, token);
                if (data == null) break;
                string title = Get(data, "dirName");
                if (package.Name == null && title != null) package.Name = FileNames.Safe(title);
                if (string.Equals(Get(data, "shareType"), "singleItem", StringComparison.OrdinalIgnoreCase))
                {
                    string singleId = Get(data, "itemId");
                    if (singleId != null && LinkBoxRawId.IsMatch(singleId) && await ReadLinkBoxFile(singleId, session, token) is { } item)
                        AddLinkBoxFile(package, singleId, item, relative);
                    break;
                }
                var items = ArdObjects(data, "list");
                int before = seen.Count;
                foreach (var row in items)
                {
                    bool directory = Get(row, "type") == "dir";
                    string id = Get(row, directory ? "id" : "item_id");
                    if (id == null || !LinkBoxRawId.IsMatch(id) || !seen.Add(id)) continue;
                    if (directory)
                        pending.Enqueue((id, Path.Combine(relative, FileNames.Safe(Get(row, "name") ?? id))));
                    else AddLinkBoxFile(package, id, row, relative);
                }
                if (items.Length < 50 || seen.Count == before) break;
            }
        }
        if (package.Files.Count == 0) return null;
        package.Name ??= package.Files.Count == 1 ? package.Files[0].Name : shareKey;
        return package;
    }

    private static void AddLinkBoxFile(Package package, string id, Dictionary<string, object> item, string relative)
    {
        string name = (Get(item, "name") ?? id).Trim();
        string extension = (Get(item, "sub_type") ?? "").TrimStart('.');
        if (extension.Length > 0 && extension.Length <= 10 && extension.All(char.IsLetterOrDigit) &&
            !name.EndsWith("." + extension, StringComparison.OrdinalIgnoreCase))
            name += "." + extension;
        AddEGalleryFile(package, new Uri(LinkBoxOrigin, "f-detail/" + id), name, Number(item, "size"));
        var file = package.Files.Last();
        file.RelativeFolder = relative;
        file.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
    }

    private async Task<HttpResponseMessage> OpenLinkBoxFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account?.Provider != LinkBox)
            throw new IOException("Select the saved LinkBox account for this file.");
        string id = LinkBoxFileId(file.Url);
        string session = account?.Provider == LinkBox ? await OpenLinkBoxAccount(account, token) : null;
        var metadata = await ReadLinkBoxFile(id, session, token);
        Uri delivery = ReadMediaLink(file.Url, Get(metadata, "url"));
        if (delivery == null && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(file.Url, token);
            if (IsPublishedFileDelivery(selected) && selected != file.Url && LinkBoxFileId(selected).Length == 0) delivery = selected;
        }
        if (delivery == null) throw new IOException("LinkBox did not publish a direct download. Open the share in your browser to continue.");
        return await OpenKFileDelivery(file, delivery, range, token);
    }
}
