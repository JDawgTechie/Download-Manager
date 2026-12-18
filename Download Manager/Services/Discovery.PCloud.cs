using System.Collections;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string PCloud = "pcloud.com";
    internal Func<string, CancellationToken, Task<string>> RequestPCloudPassword { get; set; }

    private static bool IsPCloudCode(string value) => !string.IsNullOrEmpty(value) &&
        value.All(character => character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9');

    private static bool TryPCloudShare(Uri source, out PCloudSharedFile share, out long? folderId)
    {
        share = null;
        folderId = null;
        if (source is not { IsAbsoluteUri: true } || !IsWeb(source) || !source.IsDefaultPort || source.UserInfo.Length != 0 ||
            (!IsHost(source, PCloud) && !IsHost(source, "pcloud.link") && !IsHost(source, "pc.cd")))
            return false;

        var query = HttpUtility.ParseQueryString(source.Query);
        var fragment = HttpUtility.ParseQueryString(source.Fragment.TrimStart('#'));
        string code;
        if (source.AbsolutePath == "/publink/show")
            code = query["code"];
        else if (source.AbsolutePath == "/" && fragment["page"] == "publink")
            code = fragment["code"];
        else if (IsHost(source, "pc.cd") || IsHost(source, "pcloud.link"))
            code = source.AbsolutePath.Trim('/');
        else
            return false;
        if (!IsPCloudCode(code)) return false;

        string selected = fragment["folder"] ?? query["folder"];
        if (selected != null)
        {
            if (!long.TryParse(selected, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed)) return false;
            folderId = parsed;
        }
        bool europe = source.Host.StartsWith("e.", StringComparison.Ordinal) || query["locationid"] == "2";
        share = new PCloudSharedFile(code, europe, null);
        return true;
    }

    private async Task<Package> DiscoverPCloudShare(Uri source, string destination, CancellationToken token,
        long? requiredFileId = null, bool folderArchive = false, string protectedPassword = null, bool allowPrompt = true)
    {
        if (!TryPCloudShare(source, out var share, out long? folderId)) return null;

        share = share with { ProtectedPassword = protectedPassword };
        var response = await ReadPCloudShare("showpublink", share, token);
        if (Number(response, "result") == 7001)
        {
            share = share with { Europe = !share.Europe };
            response = await ReadPCloudShare("showpublink", share, token);
        }
        (response, share) = await UnlockPCloudShare("showpublink", source.Host, share, response, token, allowPrompt);
        var root = Map(response, "metadata");
        if (Number(response, "result") != 0 || root == null) return null;
        bool folderShare = root.TryGetValue("isfolder", out object isFolder) && isFolder is true;
        if (folderId.HasValue)
        {
            root = FindPCloudFolder(root, folderId.Value);
            if (root == null) return null;
        }

        var package = new Package { Source = source, Destination = destination, Name = Get(root, "name") ?? "pCloud" };
        if (folderArchive)
        {
            if (!folderShare || folderId.HasValue) return null;
            package.Files.Add(new DownloadFile
            {
                Name = package.Name + ".zip", Url = source, Category = FileCategory.Archives,
                PCloudShare = share with { FolderArchive = true }
            });
            return package;
        }

        var pending = new Stack<(Dictionary<string, object> Node, string Folder, bool Root)>();
        pending.Push((root, null, true));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (node, folder, isRoot) = pending.Pop();
            string name = Get(node, "name");
            if (string.IsNullOrWhiteSpace(name) && !isRoot) return null;
            if (!node.TryGetValue("isfolder", out object kind) || kind is not bool) return null;
            if (kind is true)
            {
                if (!node.TryGetValue("contents", out object content) || content is not IList children) return null;
                string childFolder = isRoot ? folder : Path.Combine(folder ?? "", FileNames.Safe(name));
                for (int index = children.Count - 1; index >= 0; index--)
                {
                    if (children[index] is not Dictionary<string, object> child) return null;
                    pending.Push((child, childFolder, false));
                }
                continue;
            }

            if (string.IsNullOrWhiteSpace(name)) return null;
            long? id = Number(node, "fileid");
            if (requiredFileId.HasValue && id != requiredFileId) continue;
            long? fileId = folderShare ? id : null;
            if (folderShare && fileId == null) return null;
            package.Files.Add(new DownloadFile
            {
                Name = name, Url = source, RelativeFolder = folder, Size = Number(node, "size"),
                Category = FileNames.Category(name), PCloudShare = share with { FileId = fileId }
            });
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static Dictionary<string, object> FindPCloudFolder(Dictionary<string, object> root, long folderId)
    {
        var folders = new Stack<Dictionary<string, object>>();
        folders.Push(root);
        while (folders.Count > 0)
        {
            var node = folders.Pop();
            if (!node.TryGetValue("isfolder", out object kind) || kind is not true) continue;
            if (Number(node, "folderid") == folderId) return node;
            if (node.TryGetValue("contents", out object content) && content is IList children)
                foreach (var child in children.OfType<Dictionary<string, object>>()) folders.Push(child);
        }
        return null;
    }

    internal async Task<DownloadFile> ResolvePCloudDownload(DownloadFile file, CancellationToken token)
    {
        var share = file.PCloudShare;
        if (share == null || !IsPCloudCode(share.Code) || share.FileId is < 0 ||
            share.FolderArchive && share.FileId.HasValue)
            throw new InvalidDataException("The saved pCloud share is invalid.");
        string method = share.FolderArchive ? "getpubziplink" : "getpublinkdownload";
        var response = await ReadPCloudShare(method, share, token);
        (response, share) = await UnlockPCloudShare(method, file.Name, share, response, token);
        string path = Get(response, "path");
        if (Number(response, "result") != 0 || path == null || !path.StartsWith("/", StringComparison.Ordinal) ||
            !response.TryGetValue("hosts", out object value) || value is not IList hosts)
            throw new InvalidDataException("pCloud did not provide an active download link.");

        foreach (string host in hosts.OfType<string>())
        {
            if (Uri.CheckHostName(host) != UriHostNameType.Dns || !host.EndsWith(".pcloud.com", StringComparison.OrdinalIgnoreCase))
                continue;
            var origin = new UriBuilder(Uri.UriSchemeHttps, host).Uri;
            if (!Uri.TryCreate(origin, path, out var address) || address.Host != origin.Host ||
                address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort || address.UserInfo.Length != 0)
                continue;
            file.PCloudShare = share;
            return new DownloadFile { Name = file.Name, Url = address, Size = file.Size, Checksum = file.Checksum };
        }
        throw new InvalidDataException("pCloud did not provide a secure download server.");
    }

    private async Task<(Dictionary<string, object> Response, PCloudSharedFile Share)> UnlockPCloudShare(
        string method, string name, PCloudSharedFile share, Dictionary<string, object> response, CancellationToken token,
        bool allowPrompt = true)
    {
        if (Number(response, "result") is not (1125 or 2258)) return (response, share);

        string password = !allowPrompt || RequestPCloudPassword == null ? null : await RequestPCloudPassword(name, token);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(password))
            throw new InvalidDataException("The pCloud share requires its password.");

        var unlocked = share with { ProtectedPassword = SavedAccount.ProtectValue(password) };
        response = await ReadPCloudShare(method, unlocked, token);
        if (Number(response, "result") is 1125 or 2258)
            throw new InvalidDataException("pCloud did not accept the share password.");
        return (response, unlocked);
    }

    private async Task<Dictionary<string, object>> ReadPCloudShare(string method, PCloudSharedFile share, CancellationToken token)
    {
        string fileId = share.FileId?.ToString(CultureInfo.InvariantCulture);
        if (string.IsNullOrEmpty(share.ProtectedPassword))
        {
            string selection = fileId == null ? "" : "&fileid=" + fileId;
            return await GetJson(PCloudEndpoint(share.Europe, $"{method}?code={Uri.EscapeDataString(share.Code)}{selection}"), token);
        }

        var fields = new Dictionary<string, string>
        {
            ["code"] = share.Code,
            ["linkpassword"] = SavedAccount.ReadProtectedValue(share.ProtectedPassword)
        };
        if (fileId != null) fields["fileid"] = fileId;
        using var request = new HttpRequestMessage(HttpMethod.Post, PCloudEndpoint(share.Europe, method))
        {
            Content = new FormUrlEncodedContent(fields)
        };
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidDataException($"pCloud returned HTTP {(int)response.StatusCode} while opening the share.");
        return Parse(await ReadText(response.Content, token));
    }

    private async Task CheckPCloudAccount(SavedAccount account, CancellationToken token)
    {
        string password = account.Secret();
        string credential = password.TrimStart();
        Dictionary<string, object> profile;
        if (credential.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            string bearer = credential.Substring(7).Trim();
            if (!ValidPortalToken(bearer)) throw new InvalidDataException("Enter a valid pCloud OAuth access token.");
            profile = await ReadPCloudAccount(new Dictionary<string, string>(), false, token, bearer);
            if (Number(profile, "result") is 1000 or 2000 or 2321)
                profile = await ReadPCloudAccount(new Dictionary<string, string>(), true, token, bearer);
        }
        else if (credential.StartsWith("[", StringComparison.Ordinal) || credential.StartsWith("{", StringComparison.Ordinal))
        {
            if (!TryPCloudCookieAccount(credential, out string auth, out bool europe))
                throw new InvalidDataException("Enter a pCloud browser session that contains an auth cookie.");
            profile = await ReadPCloudAccount(new Dictionary<string, string> { ["auth"] = auth }, europe, token);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrEmpty(password))
                throw new InvalidDataException("Enter your pCloud email address and password.");
            var values = new Dictionary<string, string> { ["username"] = account.Name, ["password"] = password };
            profile = await ReadPCloudAccount(values, false, token);
            if (Number(profile, "result") is 2000 or 2321)
                profile = await ReadPCloudAccount(values, true, token);
        }
        if (Number(profile, "result") != 0 || Number(profile, "userid") == null)
            throw new InvalidDataException("pCloud could not verify this account. Check your sign-in details.");

        account.EngineStatus = profile.TryGetValue("premium", out object premium) && premium is true ? "Premium" : "Free account";
        account.EngineTraffic = null;
        account.EngineUnlimitedTraffic = false;
    }

    private static bool TryPCloudCookieAccount(string credential, out string auth, out bool europe)
    {
        auth = null;
        europe = false;
        object saved;
        try { saved = new JavaScriptSerializer().DeserializeObject(credential); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
        if (saved is Dictionary<string, object> wrapper && wrapper.TryGetValue("cookies", out object cookies))
            saved = cookies;
        if (saved is not IList entries) return false;
        string location = null;
        foreach (var entry in entries.OfType<Dictionary<string, object>>())
        {
            string domain = Get(entry, "domain")?.TrimStart('.');
            if (domain == null || (domain != PCloud && !domain.EndsWith("." + PCloud, StringComparison.OrdinalIgnoreCase)))
                continue;
            string value = Get(entry, "value");
            switch (Get(entry, "name"))
            {
                case "pcauth" when auth == null || auth == value:
                    auth = value;
                    break;
                case "locationid" when location == null || location == value:
                    location = value;
                    break;
                case "pcauth" or "locationid":
                    return false;
            }
        }
        europe = location == "2";
        return !string.IsNullOrWhiteSpace(auth) && location is "1" or "2";
    }

    private async Task<Dictionary<string, object>> ReadPCloudAccount(Dictionary<string, string> values, bool europe,
        CancellationToken token, string bearer = null)
    {
        if (bearer == null) values["logout"] = "1";
        using var request = new HttpRequestMessage(HttpMethod.Post, PCloudEndpoint(europe, "userinfo"))
        {
            Content = new FormUrlEncodedContent(values)
        };
        request.Headers.ConnectionClose = true;
        if (bearer != null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        using var response = await SendForHeaders(request, token);
        if (bearer != null && response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            return new Dictionary<string, object> { ["result"] = 1000 };
        response.EnsureSuccessStatusCode();
        return Parse(await ReadText(response.Content, token));
    }

    private static Uri PCloudEndpoint(bool europe, string resource)
    {
        string host = europe ? "eapi.pcloud.com" : "api.pcloud.com";
        return new Uri($"https://{host}/{resource}");
    }
}
