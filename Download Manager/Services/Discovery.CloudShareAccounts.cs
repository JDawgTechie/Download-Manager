using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Dropbox = "dropbox.com";
    private static readonly Uri GoogleDriveApi = new("https://www.googleapis.com/drive/v3/");
    private static readonly Uri DropboxApi = new("https://api.dropboxapi.com/2/");
    private static readonly Uri DropboxContent = new("https://content.dropboxapi.com/2/");
    private readonly ConditionalWeakTable<SavedAccount, CloudShareAuthorization> cloudShareAuthorizations = new();
    internal Action<SavedAccount> AccountCredentialChanged { get; set; }

    private sealed class CloudShareAuthorization
    {
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal string ProtectedSecret { get; set; }
        internal string AccessToken { get; set; }
        internal DateTimeOffset Expires { get; set; }
    }

    internal static bool IsGoogleCloudShare(Uri source) => GoogleDriveDownloadAddress(source) != null ||
        GoogleWorkspaceExport(source) != null || GoogleDriveFolderIdentity(source).Id != null;

    private async Task<string> CloudShareToken(SavedAccount account, CancellationToken token)
    {
        string stored = account.ProtectedSecret;
        string secret = SavedAccount.ReadProtectedValue(stored).Trim();
        if (secret?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
        {
            string value = secret.Substring(7).Trim();
            if (!ValidPortalToken(value)) throw new IOException($"Enter a valid {account.Provider} access token.");
            return value;
        }
        if (secret?.StartsWith("OAuth ", StringComparison.OrdinalIgnoreCase) != true) return null;
        var address = account.Provider switch
        {
            GoogleDrive => new Uri("https://oauth2.googleapis.com/token"),
            Dropbox => new Uri("https://api.dropboxapi.com/oauth2/token"),
            Imgur => new Uri("https://api.imgur.com/oauth2/token"),
            SoundCloud => new Uri("https://secure.soundcloud.com/oauth/token"),
            Sketchfab => new Uri("https://sketchfab.com/oauth2/token/"),
            _ => throw new IOException("This provider does not support OAuth refresh credentials.")
        };
        var state = cloudShareAuthorizations.GetValue(account, _ => new CloudShareAuthorization());
        await state.Gate.WaitAsync(token);
        try
        {
            stored = account.ProtectedSecret;
            if (state.ProtectedSecret == stored && state.Expires > DateTimeOffset.UtcNow) return state.AccessToken;
            secret = SavedAccount.ReadProtectedValue(stored).Trim();
            if (!secret.StartsWith("OAuth ", StringComparison.OrdinalIgnoreCase))
                throw new IOException("The authorization changed. Retry with the saved credential.");
            var credentials = secret.Substring(6).Split('|').Select(value => value.Trim()).ToArray();
            if (credentials.Length != 3 || !ValidPortalToken(credentials[0]) ||
                (account.Provider is Imgur or SoundCloud or Sketchfab || credentials[1].Length != 0) && !ValidPortalToken(credentials[1]) ||
                !ValidPortalToken(credentials[2]))
                throw new IOException("Enter OAuth client ID | client secret | refresh token.");
            var fields = new Dictionary<string, string>
            {
                ["client_id"] = credentials[0], ["refresh_token"] = credentials[2], ["grant_type"] = "refresh_token"
            };
            if (credentials[1].Length > 0) fields["client_secret"] = credentials[1];
            using var request = new HttpRequestMessage(HttpMethod.Post, address)
            {
                Content = new FormUrlEncodedContent(fields)
            };
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode)
                throw new IOException($"{account.Provider} could not renew the saved authorization (HTTP {(int)response.StatusCode}).");
            var reply = ReadProviderJsonObject(await ReadText(response.Content, token));
            string bearer = Get(reply, "access_token");
            if (!ValidPortalToken(bearer) || Number(reply, "expires_in") is not long lifetime || lifetime <= 0)
                throw new IOException($"{account.Provider} did not return a usable access token.");
            if (account.Provider == SoundCloud && !ValidPortalToken(Get(reply, "refresh_token")))
                throw new IOException("SoundCloud did not return a replacement refresh token.");
            if (account.Provider == Imgur)
            {
                string name = Get(reply, "account_username");
                if (!string.IsNullOrWhiteSpace(name) && !string.Equals(name, account.Name, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The Imgur authorization belongs to a different account.");
            }
            if (account.Provider is Imgur or SoundCloud or Sketchfab)
            {
                if (stored != account.ProtectedSecret)
                    throw new IOException("The authorization changed. Retry with the saved credential.");
                string replacement = Get(reply, "refresh_token");
                if (ValidPortalToken(replacement) && replacement != credentials[2])
                {
                    account.SaveSecret("OAuth " + credentials[0] + " | " + credentials[1] + " | " + replacement);
                    stored = account.ProtectedSecret;
                    AccountCredentialChanged?.Invoke(account);
                }
            }
            state.ProtectedSecret = stored;
            state.AccessToken = bearer;
            state.Expires = DateTimeOffset.UtcNow.AddSeconds(Math.Min(86400, Math.Max(0, lifetime - 60)));
            return bearer;
        }
        finally { state.Gate.Release(); }
    }

    private static string CloudShareCookie(SavedAccount account, Uri target)
    {
        if (target.Scheme != "https" || !target.IsDefaultPort || target.UserInfo.Length != 0) return null;
        string secret = account.Secret();
        if (account.Provider == GoogleDrive && target.Host is (GoogleDrive or "drive.usercontent.google.com" or "docs.google.com" or "myaccount.google.com"))
        {
            if (IsAbbyWintersCookie(secret) && target.Host is not (GoogleDrive or "myaccount.google.com")) return null;
            return ReadSiteCookieHeader(secret, "google.com", target.Host);
        }
        return account.Provider == Dropbox && target.Host is ("www.dropbox.com" or Dropbox) ?
            ReadSiteCookieHeader(secret, Dropbox, target.Host) : null;
    }

    private async Task CheckCloudShareAccount(SavedAccount account, CancellationToken token)
    {
        if (await CloudShareToken(account, token) is { } bearer)
        {
            if (account.Provider == Dropbox)
            {
                var data = await ReadDropboxApi("users/get_current_account", bearer, null, token);
                if (string.IsNullOrEmpty(Get(data, "account_id"))) throw new IOException("Dropbox did not confirm the account.");
                account.EngineStatus = Get(Map(data, "account_type"), ".tag") ?? "Signed in";
                return;
            }
            var profile = await ReadGoogleDriveApi("about?fields=user,storageQuota", bearer, null, null, token);
            if (string.IsNullOrEmpty(Get(Map(profile, "user"), "permissionId")) &&
                string.IsNullOrEmpty(Get(Map(profile, "user"), "emailAddress")))
                throw new IOException("Google Drive did not confirm the account.");
            var quota = Map(profile, "storageQuota");
            if (Number(quota, "limit") is long limit && Number(quota, "usage") is long used && limit >= used)
                account.EngineTraffic = limit - used;
        }
        else
        {
            var address = account.Provider == Dropbox ? new Uri("https://www.dropbox.com/account") :
                new Uri("https://myaccount.google.com/");
            string cookie = CloudShareCookie(account, address);
            if (string.IsNullOrWhiteSpace(cookie)) throw new IOException($"Enter {account.Provider} browser cookies or a Bearer access token.");
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var response = await SendForHeaders(request, token);
            string markup = response.IsSuccessStatusCode ? await ReadText(response.Content, token) : "";
            bool confirmed = account.Provider == Dropbox ?
                cookie.Split(';').Any(part => part.TrimStart().StartsWith("jar=", StringComparison.Ordinal)) && markup.Length > 0 &&
                    !ShareChallenge.IsMatch(markup) :
                markup.IndexOf("accounts.google.com/Logout", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    markup.IndexOf("Sign out", StringComparison.OrdinalIgnoreCase) >= 0 && !ShareChallenge.IsMatch(markup);
            if (!confirmed) throw new IOException($"{account.Provider} did not accept the browser session.");
        }
        account.EngineStatus = "Signed in";
    }

    private static void ApplyGoogleDriveApiHeaders(HttpRequestMessage request, string bearer, string id, string key)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (GoogleDriveToken(id) && GoogleDriveToken(key))
            request.Headers.TryAddWithoutValidation("X-Goog-Drive-Resource-Keys", id + "/" + key);
    }

    private async Task<Dictionary<string, object>> ReadGoogleDriveApi(string route, string bearer, string id, string key, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(GoogleDriveApi, route));
        ApplyGoogleDriveApiHeaders(request, bearer, id, key);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"Google Drive returned HTTP {(int)response.StatusCode}.");
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<Package> DiscoverGoogleDriveAccount(Uri source, string destination, SavedAccount account,
        CancellationToken token, string savedChecksum = null)
    {
        if (account is not { Enabled: true, Provider: GoogleDrive }) return null;
        var workspace = GoogleWorkspaceExport(source);
        var address = workspace?.Address ?? GoogleDriveDownloadAddress(source);
        var (folderId, folderKey) = GoogleDriveFolderIdentity(source);
        if (address == null && folderId == null) return null;
        string bearer = await CloudShareToken(account, token);
        if (bearer == null)
        {
            if (address == null) return await DiscoverGoogleDriveFolder(source, destination, token);
            if (workspace == null) address = new Uri("https://drive.google.com/uc" + address.Query);
            return await DiscoverCookieShare(source, address, destination, account, token);
        }

        var package = new Package { Source = source, Destination = destination, Account = account };
        var query = address == null ? null : HttpUtility.ParseQueryString(address.Query);
        string id = workspace?.Id ?? query?["id"] ?? folderId;
        string key = query?["resourcekey"] ?? folderKey;
        const string fields = "id,name,size,mimeType,md5Checksum,sha1Checksum,sha256Checksum,resourceKey,capabilities(canDownload),trashed";
        var item = await ReadGoogleDriveApi($"files/{id}?supportsAllDrives=true&fields={fields}", bearer, id, key, token);
        if (Get(item, "id") != id || ArdFlag(item, "trashed")) return null;
        package.Name = FileNames.Safe(Get(item, "name") ?? id);
        if (folderId == null)
        {
            AddGoogleDriveAccountFile(package, item, id, key ?? Get(item, "resourceKey"), workspace, null, account.Name, savedChecksum);
            if (package.Files.Count > 0) package.Name = package.Files[0].Name;
        }
        else
        {
            var queue = new Queue<(string Id, string Key, string Folder)>();
            var folders = new HashSet<string>(StringComparer.Ordinal);
            queue.Enqueue((id, key, null));
            while (queue.Count > 0)
            {
                var folder = queue.Dequeue();
                if (!folders.Add(folder.Id)) continue;
                string pageToken = null;
                var tokens = new HashSet<string>(StringComparer.Ordinal);
                do
                {
                    if (pageToken != null && !tokens.Add(pageToken)) throw new InvalidDataException("Google Drive repeated a folder page.");
                    string pagination = pageToken == null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken);
                    var result = await ReadGoogleDriveApi("files?supportsAllDrives=true&includeItemsFromAllDrives=true&pageSize=100&fields=nextPageToken,files(" +
                        fields + ")&q=" + Uri.EscapeDataString($"'{folder.Id}' in parents and trashed = false") + pagination,
                        bearer, folder.Id, folder.Key, token);
                    foreach (var child in ArdObjects(result, "files"))
                    {
                        string childId = Get(child, "id");
                        if (!GoogleDriveToken(childId)) continue;
                        string resource = Get(child, "resourceKey");
                        if (Get(child, "mimeType") == "application/vnd.google-apps.folder")
                            queue.Enqueue((childId, resource, Path.Combine(folder.Folder ?? "", FileNames.Safe(Get(child, "name") ?? childId))));
                        else
                            AddGoogleDriveAccountFile(package, child, childId, resource, null, folder.Folder, account.Name);
                    }
                    pageToken = Get(result, "nextPageToken");
                } while (!string.IsNullOrEmpty(pageToken));
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddGoogleDriveAccountFile(Package package, Dictionary<string, object> item, string id, string key,
        WorkspaceExport workspace, string relativeFolder, string accountName, string savedChecksum = null)
    {
        string type = Get(item, "mimeType");
        if (string.IsNullOrEmpty(type) || ArdFlag(item, "trashed") || !ArdFlag(Map(item, "capabilities"), "canDownload")) return;
        if (workspace == null && type.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal))
        {
            string kind = type switch
            {
                "application/vnd.google-apps.document" => "document",
                "application/vnd.google-apps.spreadsheet" => "spreadsheets",
                "application/vnd.google-apps.presentation" => "presentation",
                "application/vnd.google-apps.drawing" => "drawings",
                _ => null
            };
            if (kind == null) return;
            workspace = GoogleWorkspaceExport(new Uri($"https://docs.google.com/{kind}/d/{id}/edit"));
        }
        string name = FileNames.Safe(Get(item, "name") ?? id);
        if (workspace != null && !name.EndsWith("." + workspace.Format, StringComparison.OrdinalIgnoreCase))
            name += "." + workspace.Format;
        string checksum = workspace != null ? null : PreferredQueuedDigest(savedChecksum,
            ReadHexDigest(item, "sha256Checksum", 64), ReadHexDigest(item, "sha1Checksum", 40), ReadHexDigest(item, "md5Checksum", 32));
        package.Files.Add(new DownloadFile
        {
            Url = workspace?.Address ?? new Uri("https://drive.google.com/file/d/" + id + "/view"),
            Name = name, Size = workspace == null ? Number(item, "size") : null, Category = FileNames.Category(name),
            RelativeFolder = relativeFolder, RequiresAccount = true,
            CloudShareFile = new CloudShareDownload(GoogleDrive, accountName, id, GoogleDriveToken(key) ? key : null, workspace?.MediaType),
            Checksum = checksum,
            HttpPolicy = workspace == null ? new SavedHttpPolicy(true, true, 0) : new SavedHttpPolicy(false, false, 0)
        });
    }

    private async Task<Dictionary<string, object>> ReadDropboxApi(string route, string bearer, object arguments, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(DropboxApi, route));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (arguments != null)
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(arguments), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (route == "sharing/get_shared_link_metadata" && response.StatusCode == HttpStatusCode.Conflict &&
            await DropboxShareAccessDenied(response, token)) throw new DropboxShareAccessException();
        if (!response.IsSuccessStatusCode) throw new IOException($"Dropbox returned HTTP {(int)response.StatusCode}.");
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<Package> DiscoverDropboxAccount(Uri source, string destination, SavedAccount account, CancellationToken token,
        Uri folderRoot = null, string relativePath = null)
    {
        if (account is not { Enabled: true, Provider: Dropbox } || !IsDropboxDownloadAddress(source, allowHttp: true)) return null;
        var download = DropboxDownloadAddress(source);
        var folder = DropboxFolderShare(source);
        if (folderRoot == null && folder == null && DropboxFolderChild(source) is { Root: { } root, Path: { } path })
        {
            folderRoot = root;
            relativePath = path;
        }
        if (download == null && folder == null && folderRoot == null) return null;
        string bearer = await CloudShareToken(account, token);
        if (bearer == null) return download == null ? null : await DiscoverCookieShare(source, download, destination, account, token);
        if (download != null && folder != null && HttpUtility.ParseQueryString(source.Query)["dl"] == "1")
            return await DiscoverDropboxFile(source, destination, token);
        var share = new UriBuilder(folderRoot ?? folder ?? download) { Scheme = Uri.UriSchemeHttps, Port = -1, Fragment = "" };
        var query = HttpUtility.ParseQueryString(share.Query);
        query.Remove("dl");
        query.Remove("raw");
        share.Query = query.ToString();
        const string route = "sharing/get_shared_link_metadata";
        string password = null;
        Dictionary<string, object> details;
        try { details = await ReadDropboxApi(route, bearer, DropboxShareArguments(share.Uri, relativePath), token); }
        catch (DropboxShareAccessException) when (RequestDropboxPassword != null)
        {
            password = await RequestDropboxPassword("Enter a password if this share is password-protected.", token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(password)) throw;
            details = await ReadDropboxApi(route, bearer, DropboxShareArguments(share.Uri, relativePath, password), token);
        }
        if (DropboxDownloadDenied(details)) throw new IOException("The Dropbox link owner restricted downloads.");
        string originalName = Get(details, "name");
        if (string.IsNullOrEmpty(originalName)) return null;
        if (relativePath != null && !string.Equals(originalName, relativePath.Split('/').Last(), StringComparison.OrdinalIgnoreCase))
            return null;
        string name = FileNames.Safe(originalName);
        var package = new Package { Source = source, Destination = destination, Name = name, Account = account };
        string protectedPassword = password == null ? null : SavedAccount.ProtectValue(password);
        if (Get(details, ".tag") == "file")
        {
            var fileAddress = download ?? DropboxSavedChild(share.Uri, relativePath, out _);
            if (fileAddress != null) AddDropboxSharedFile(package, details, fileAddress, share.Uri, relativePath, null, protectedPassword);
        }
        if (Get(details, ".tag") == "folder" && (folder != null || folderRoot != null))
            await ListDropboxSharedFolder(package, share.Uri, bearer, password, protectedPassword, relativePath, token);
        return package.Files.Count > 0 ? package : null;
    }

    private static Dictionary<string, string> DropboxShareArguments(Uri share, string relativePath, string password = null)
    {
        var arguments = new Dictionary<string, string> { ["url"] = share.AbsoluteUri };
        if (!string.IsNullOrEmpty(password)) arguments["link_password"] = password;
        if (relativePath == null) return arguments;
        if (DropboxRelativePath(relativePath) == null)
            throw new InvalidDataException("The saved Dropbox folder path is invalid.");
        arguments["path"] = relativePath;
        return arguments;
    }

    private async Task<Package> DiscoverCookieShare(Uri source, Uri address, string destination, SavedAccount account, CancellationToken token)
    {
        string cookie = CloudShareCookie(account, address);
        if (string.IsNullOrEmpty(cookie)) throw new IOException($"Enter browser cookies for {address.Host} or a Bearer access token.");
        Predicate<Uri> scope = account.Provider == GoogleDrive ?
            target => IsGoogleDriveFileServer(target) || target.Host == "docs.google.com" && target.Scheme == "https" && IsDebridPublicLink(target) :
            target => IsDropboxDownloadAddress(target);
        var package = await DiscoverHttpAttachment(source, address, destination, token, scope, getOnUnsupportedHead: true,
            savedHeaders: new Dictionary<string, string> { ["Cookie"] = cookie }, allowCredentials: true, allowInline: true);
        if (package == null) return null;
        package.Account = account;
        package.Files[0].RequiresAccount = true;
        package.Files[0].CloudShareFile = new CloudShareDownload(account.Provider, account.Name);
        return package;
    }

    private async Task<HttpResponseMessage> OpenCloudShareFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var grant = file.CloudShareFile;
        if (account?.Enabled != true || grant.Provider != account.Provider ||
            !string.Equals(grant.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the account used to add this cloud file.");
        if (grant.Provider == BoxAccount) return await OpenBoxAccountFile(file, account, range, token);
        if (grant.Provider == OneDrive) return await OpenOneDriveAccountFile(file, account, range, token);
        if (grant.Provider == Dropbox && grant.Identity != null) return await OpenDropboxSharedFile(file, account, range, token);
        HttpResponseMessage response;
        if (grant.Identity == null)
        {
            response = await GetFollowing(file.Url, token, (request, target) =>
            {
                if (grant.Provider == Dropbox ? !IsDropboxDownloadAddress(target) : !IsGoogleDriveFileServer(target) &&
                    !(target.Host == "docs.google.com" && target.Scheme == "https" && IsDebridPublicLink(target)))
                    throw new InvalidDataException("The cloud file redirected outside its download service.");
                if (target.Host == file.Url.Host && CloudShareCookie(account, target) is { } cookie)
                    request.Headers.TryAddWithoutValidation("Cookie", cookie);
                range(request, target);
            });
        }
        else
        {
            string bearer = await CloudShareToken(account, token) ?? throw new IOException("Enter the authorized access token for this cloud file.");
            if (grant.Provider == GoogleDrive)
            {
                if (!GoogleDriveToken(grant.Identity)) throw new InvalidDataException("The saved Drive file ID is invalid.");
                string route = "files/" + grant.Identity + (grant.ExportMediaType == null ? "?alt=media&supportsAllDrives=true" :
                    "/export?mimeType=" + Uri.EscapeDataString(grant.ExportMediaType));
                var api = new Uri(GoogleDriveApi, route);
                response = await GetFollowing(api, token, (request, target) =>
                {
                    if (target == api) ApplyGoogleDriveApiHeaders(request, bearer, grant.Identity, grant.ResourceKey);
                    else if (!IsGoogleDriveFileServer(target)) throw new InvalidDataException("Google Drive redirected outside its file service.");
                    range(request, target);
                });
            }
            else throw new InvalidDataException("The saved cloud file provider is invalid.");
        }
        if (response.IsSuccessStatusCode && grant.ExportMediaType != null &&
            !string.Equals(response.Content?.Headers.ContentType?.MediaType, grant.ExportMediaType, StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new IOException("Google Workspace did not return the requested export format.");
        }
        if (response.IsSuccessStatusCode && grant.ExportMediaType != "text/html" && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The cloud service returned a page instead of the file.");
        }
        return response;
    }
}
