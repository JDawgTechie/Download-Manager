using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string BoxAccount = "box.com";
    private static readonly Uri BoxApi = new("https://api.box.com/2.0/");
    private static readonly Regex BoxItemId = new(@"\A[0-9]{1,24}\z", RegexOptions.CultureInvariant);
    private static readonly Regex BoxAccountPath = new(@"\A/(?<type>file|folder)s?/(?<id>[0-9]{1,24})/?\z", RegexOptions.CultureInvariant);
    private const string BoxItemFields = "id,type,name,size,sha1,file_version,permissions,shared_link";
    internal Func<string, CancellationToken, Task<string>> RequestBoxPassword { get; set; }

    private static string BoxAccessToken(SavedAccount account)
    {
        string token = account.Secret()?.Trim();
        if (token?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
            token = token.Substring(7).Trim();
        if (!ValidPortalToken(token)) throw new IOException("Enter an authorized Box access token.");
        return token;
    }

    private static Uri BoxShareRoot(Uri source)
    {
        if (!IsBoxSharePage(source)) return null;
        string[] parts = source.AbsolutePath.Trim('/').Split('/');
        return new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "", Query = "", Path = $"/{parts[0]}/{parts[1]}" }.Uri;
    }

    private static Match BoxAccountItem(Uri address) => address != null && IsWeb(address) && address.IsDefaultPort &&
        address.UserInfo.Length == 0 && IsHost(address, "app.box.com") ? BoxAccountPath.Match(address.AbsolutePath) : Match.Empty;

    internal static bool IsBoxAccountSource(Uri address) => IsBoxSharePage(address) || BoxAccountItem(address).Success;

    private static void ApplyBoxApiHeaders(HttpRequestMessage request, string bearer, Uri share, string password)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (share == null) return;
        string value = "shared_link=" + share.AbsoluteUri;
        if (!string.IsNullOrEmpty(password))
        {
            if (password.Any(character => character < ' ' || character > '~' || character == '&'))
                throw new IOException("This box.com share password requires a browser.");
            value += "&shared_link_password=" + password;
        }
        request.Headers.TryAddWithoutValidation("BoxApi", value);
    }

    private static async Task<bool> BoxPasswordRequired(HttpResponseMessage response, CancellationToken token)
    {
        if (response.StatusCode != HttpStatusCode.Forbidden || response.Content?.Headers.ContentType?.MediaType != "application/json")
            return false;
        try { return Get(Parse(await ReadText(response.Content, token)), "code") == "incorrect_shared_item_password"; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private sealed class BoxPasswordException() : IOException("Box.com requires the correct password for this share.");

    private async Task<Dictionary<string, object>> ReadBoxApi(string route, string bearer, Uri share, CancellationToken token,
        string password = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BoxApi, route));
        ApplyBoxApiHeaders(request, bearer, share, password);
        using var response = await SendForHeaders(request, token);
        if (share != null && await BoxPasswordRequired(response, token)) throw new BoxPasswordException();
        if (!response.IsSuccessStatusCode) throw new IOException($"Box returned HTTP {(int)response.StatusCode}.");
        return Parse(await ReadText(response.Content, token));
    }

    private async Task CheckBoxAccount(SavedAccount account, CancellationToken token)
    {
        var profile = await ReadBoxApi("users/me?fields=id", BoxAccessToken(account), null, token);
        if (!BoxItemId.IsMatch(Get(profile, "id") ?? "")) throw new IOException("Box did not confirm the account.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Package> DiscoverBoxAccount(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: BoxAccount } || !IsBoxAccountSource(source)) return null;
        var share = BoxShareRoot(source);
        var accountItem = BoxAccountItem(source);
        string accountId = accountItem.Groups["id"].Value;
        string accountType = accountItem.Groups["type"].Value;
        string bearer = BoxAccessToken(account);
        string[] segments = source.AbsolutePath.Trim('/').Split('/');
        string selectedId = segments.Length == 4 ? segments[3] : null;
        string rootRoute = (share == null ? $"{accountType}s/{accountId}" : "shared_items") + "?fields=" + BoxItemFields;
        Dictionary<string, object> root;
        string password = null;
        string protectedPassword = null;
        try { root = await ReadBoxApi(rootRoute, bearer, share, token); }
        catch (BoxPasswordException) when (RequestBoxPassword != null)
        {
            password = await RequestBoxPassword(BoxAccount, token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(password)) throw new IOException("Box.com share password entry was canceled.");
            root = await ReadBoxApi(rootRoute, bearer, share, token, password);
            protectedPassword = SavedAccount.ProtectValue(password);
        }
        string id = Get(root, "id");
        if (!BoxItemId.IsMatch(id ?? "")) return null;
        if (share == null && (accountId != id || Get(root, "type") != accountType)) return null;
        if (BoxDownloadDenied(root, share != null)) throw new IOException("The Box link owner restricted downloads.");
        if (selectedId != null && segments[2] == "folder")
        {
            if (Get(root, "type") != "folder") return null;
            if (selectedId != id)
            {
                var child = await ReadBoxApi($"folders/{selectedId}?fields={BoxItemFields},path_collection", bearer, share, token, password);
                var ancestors = ArdObjects(Map(child, "path_collection"), "entries");
                if (Get(child, "id") != selectedId || Get(child, "type") != "folder" ||
                    !ancestors.Any(ancestor => Get(ancestor, "type") == "folder" && Get(ancestor, "id") == id) ||
                    BoxDownloadDenied(child, true)) return null;
                root = child;
                id = selectedId;
            }
            selectedId = null;
        }
        var package = new Package { Source = source, Destination = destination, Account = account, Name = FileNames.Safe(Get(root, "name")) };
        if (Get(root, "type") == "file" && (selectedId == null || selectedId == id))
            AddBoxAccountFile(package, root, share, null, protectedPassword);
        if (Get(root, "type") == "folder")
        {
            var folders = new Queue<(string Id, string Path)>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            folders.Enqueue((id, null));
            while (folders.Count > 0 && (selectedId == null || package.Files.Count == 0))
            {
                var folder = folders.Dequeue();
                if (!visited.Add(folder.Id)) continue;
                var markers = new HashSet<string>(StringComparer.Ordinal);
                string marker = null;
                do
                {
                    if (marker != null && !markers.Add(marker)) throw new InvalidDataException("Box repeated a folder page.");
                    string route = $"folders/{folder.Id}/items?usemarker=true&limit=100&fields={BoxItemFields}";
                    if (marker != null) route += "&marker=" + Uri.EscapeDataString(marker);
                    var result = await ReadBoxApi(route, bearer, share, token, password);
                    foreach (var item in ArdObjects(result, "entries"))
                    {
                        string child = Get(item, "id");
                        if (!BoxItemId.IsMatch(child ?? "")) continue;
                        string kind = Get(item, "type");
                        if (kind == "folder" && !BoxDownloadDenied(item, share != null))
                            folders.Enqueue((child, Path.Combine(folder.Path ?? "", FileNames.Safe(Get(item, "name") ?? child))));
                        else if (kind == "file" && (selectedId == null || selectedId == child))
                            AddBoxAccountFile(package, item, share, folder.Path, protectedPassword);
                    }
                    marker = Get(result, "next_marker");
                } while (!string.IsNullOrEmpty(marker) && (selectedId == null || package.Files.Count == 0));
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static bool BoxDownloadDenied(Dictionary<string, object> item, bool sharedItem) =>
        Map(item, "permissions")?.TryGetValue("can_download", out var allowed) == true && allowed is false ||
        sharedItem && Map(Map(item, "shared_link"), "permissions")?.TryGetValue("can_download", out var shared) == true && shared is false;

    private async Task<DownloadFile> ResolveQueuedBoxAccount(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        var address = DirectHttpAddress(saved.Url?.OriginalString);
        if (IsBoxDirectFile(address) && await ResolveQueuedBoxDirectFile(saved, destination, token) is { } direct)
            return direct;
        if (!IsBoxAccountSource(address) && IsBoxBrowserDelivery(address)) address = source;
        if (!saved.Size.HasValue) return null;
        var package = await DiscoverBoxAccount(address, destination, account, token);
        var properties = ReadQueuedProperties(saved);
        string name = Get(properties, "name") ?? saved.Name;
        var matches = package?.Files.Where(file => file.Size == saved.Size && file.Name == name &&
            (string.IsNullOrWhiteSpace(saved.RelativeFolder) || string.Equals(
                file.RelativeFolder?.Replace('\\', '/'), saved.RelativeFolder.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)))
            .Take(2).ToArray();
        return matches?.Length == 1 ? RestoreIdentifiedQueuedFile(saved, matches[0], QueuedChecksum(saved, properties)) : null;
    }

    private static void AddBoxAccountFile(Package package, Dictionary<string, object> item, Uri share, string folder, string protectedPassword)
    {
        if (BoxDownloadDenied(item, share != null) || string.IsNullOrWhiteSpace(Get(item, "name"))) return;
        string id = Get(item, "id");
        string name = FileNames.Safe(Get(item, "name"));
        string version = Get(Map(item, "file_version"), "id");
        package.Files.Add(new DownloadFile
        {
            Url = share != null ? new Uri(share.AbsoluteUri + "/file/" + id) :
                new UriBuilder("https", package.Source.Host) { Path = "/file/" + id }.Uri,
            Name = name, Category = FileNames.Category(name),
            Size = Number(item, "size"), RelativeFolder = folder, RequiresAccount = true, Checksum = ReadHexDigest(item, "sha1", 40),
            CloudShareFile = new CloudShareDownload(BoxAccount, package.Account.Name, id)
            { BoxVersion = BoxItemId.IsMatch(version ?? "") ? version : null, BoxProtectedPassword = protectedPassword },
            HttpPolicy = new SavedHttpPolicy(true, false, 0)
        });
    }

    private async Task<HttpResponseMessage> OpenBoxAccountFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var item = file.CloudShareFile;
        var share = BoxShareRoot(file.Url);
        var accountItem = BoxAccountItem(file.Url);
        bool matchingFile = share == null ? accountItem.Groups["type"].Value == "file" && accountItem.Groups["id"].Value == item.Identity :
            file.Url.AbsolutePath.TrimEnd('/') == share.AbsolutePath + "/file/" + item.Identity;
        if (!matchingFile || !BoxItemId.IsMatch(item.Identity ?? "") ||
            item.BoxVersion != null && !BoxItemId.IsMatch(item.BoxVersion))
            throw new IOException("The saved Box file is invalid.");
        string bearer = BoxAccessToken(account);
        var address = new Uri(BoxApi, $"files/{item.Identity}/content" + (item.BoxVersion == null ? "" : "?version=" + item.BoxVersion));
        Task<HttpResponseMessage> Open(string password) => GetFollowing(address, token, (request, target) =>
        {
            if (target == address) ApplyBoxApiHeaders(request, bearer, share, password);
            else if (!IsBoxFileServer(target) || !IsHost(target, "boxcloud.com"))
                throw new IOException("Box redirected outside its download service.");
            range(request, target);
        });
        var response = await Open(SavedAccount.ReadProtectedValue(item.BoxProtectedPassword));
        string renewedPassword = null;
        if (share != null && response.RequestMessage?.RequestUri == address && response.StatusCode == HttpStatusCode.Forbidden)
        {
            bool passwordRequired;
            try { passwordRequired = await BoxPasswordRequired(response, token); }
            catch { response.Dispose(); throw; }
            if (passwordRequired)
            {
                response.Dispose();
                if (RequestBoxPassword == null) throw new BoxPasswordException();
                renewedPassword = await RequestBoxPassword(file.Name, token);
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(renewedPassword)) throw new IOException("Box.com share password entry was canceled.");
                response = await Open(renewedPassword);
            }
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Box returned a page instead of the file.");
        }
        if (renewedPassword != null && response.IsSuccessStatusCode)
            file.CloudShareFile = item with { BoxProtectedPassword = SavedAccount.ProtectValue(renewedPassword) };
        return response;
    }
}
