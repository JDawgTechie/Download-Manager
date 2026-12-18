using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri OneDriveGraph = new("https://graph.microsoft.com/v1.0/");
    private static readonly Regex OneDriveGraphId = new(@"\A[A-Za-z0-9_!-]{1,400}\z", RegexOptions.CultureInvariant);
    private static readonly Regex SharePointLinkPath = new(@"\A/:[A-Za-z]:/", RegexOptions.CultureInvariant);
    private sealed class OneDriveGraphException(HttpStatusCode status) : IOException($"Microsoft Graph returned HTTP {(int)status} for OneDrive.")
    {
        public HttpStatusCode Status { get; } = status;
    }

    internal static bool IsOneDriveAccountSource(Uri source) => IsOneDriveShare(source) ||
        IsPostVideoAddress(source, "sharepoint.com") && SharePointLinkPath.IsMatch(source.AbsolutePath);

    private static string OneDriveGraphToken(SavedAccount account)
    {
        string value = account.Secret()?.Trim();
        if (value?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
            value = value.Substring(7).Trim();
        if (!ValidPortalToken(value)) throw new IOException("Enter an authorized Microsoft Graph access token for OneDrive.");
        return value;
    }

    private async Task<Dictionary<string, object>> ReadOneDriveGraph(Uri address, string bearer, CancellationToken token,
        bool shared = false)
    {
        if (!IsTakefileOrigin(OneDriveGraph, address) || !address.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal))
            throw new InvalidDataException("OneDrive returned an invalid Microsoft Graph address.");
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Accept.ParseAdd("application/json");
        if (shared) request.Headers.TryAddWithoutValidation("Prefer", "redeemSharingLinkIfNecessary");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new OneDriveGraphException(response.StatusCode);
        return ReadProviderJsonObject(await ReadText(response.Content, token));
    }

    private async Task CheckOneDriveAccount(SavedAccount account, CancellationToken token)
    {
        var drive = await ReadOneDriveGraph(new Uri(OneDriveGraph, "me/drive?$select=id"), OneDriveGraphToken(account), token);
        if (!OneDriveGraphId.IsMatch(Get(drive, "id") ?? "")) throw new IOException("Microsoft Graph did not confirm the OneDrive account.");
        account.EngineStatus = "Signed in";
    }

    private static Uri OneDriveSharedItem(Uri link)
    {
        var web = new UriBuilder(link) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        string share = Convert.ToBase64String(Encoding.UTF8.GetBytes(web.AbsoluteUri)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return new Uri(OneDriveGraph, "shares/u!" + share + "/driveItem");
    }

    private static string OneDriveGraphDrive(Dictionary<string, object> item) => Get(Map(item, "parentReference"), "driveId");
    private static string OneDriveGraphVersion(Dictionary<string, object> item) => Get(item, "cTag") ?? Get(item, "eTag");
    private static bool MatchesOneDriveGraphItem(Dictionary<string, object> item, string drive, string id)
    {
        var comparison = OneDriveItemOnDrive(drive, id) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(OneDriveGraphDrive(item), drive, comparison) && string.Equals(Get(item, "id"), id, comparison);
    }

    private static Uri OneDriveGraphItem(string drive, string id, string suffix = "") =>
        new(OneDriveGraph, $"drives/{Uri.EscapeDataString(drive)}/items/{Uri.EscapeDataString(id)}" + suffix);

    private static DownloadFile OneDriveGraphFile(Dictionary<string, object> item, SavedAccount account, string folder,
        string protectedShare = null, string savedChecksum = null, string shareFolder = null, string sharePath = null)
    {
        string drive = OneDriveGraphDrive(item);
        string id = Get(item, "id");
        string originalName = Get(item, "name");
        var metadata = Map(item, "file");
        if (!OneDriveGraphId.IsMatch(drive ?? "") || !OneDriveGraphId.IsMatch(id ?? "") ||
            metadata == null || string.IsNullOrWhiteSpace(originalName) || Number(item, "size") is not long size) return null;
        string name = FileNames.Safe(originalName);
        var hashes = Map(metadata, "hashes");
        return new DownloadFile
        {
            Url = OneDrivePage(drive, id), Name = name, Size = size, Category = FileNames.Category(name),
            RelativeFolder = folder, RequiresAccount = true, HttpPolicy = new SavedHttpPolicy(true, true, 0),
            Checksum = PreferredQueuedDigest(savedChecksum, ReadHexDigest(hashes, "sha256Hash", 64), ReadHexDigest(hashes, "sha1Hash", 40)),
            CloudShareFile = new CloudShareDownload(OneDrive, account.Name, id)
            {
                OneDriveGraphDrive = drive, OneDriveVersion = OneDriveGraphVersion(item),
                OneDriveProtectedShare = protectedShare, OneDriveShareFolder = shareFolder, OneDriveSharePath = sharePath
            }
        };
    }

    private async Task<Package> DiscoverOneDriveAccount(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: OneDrive } || !IsOneDriveAccountSource(source)) return null;
        string bearer = OneDriveGraphToken(account);
        var shareEndpoint = OneDriveSharedItem(source);
        var found = await ReadOneDriveGraph(shareEndpoint, bearer, token, shared: true);
        var root = Map(found, "remoteItem") ?? found;
        string drive = OneDriveGraphDrive(root);
        string id = Get(root, "id");
        if (!OneDriveGraphId.IsMatch(drive ?? "") || !OneDriveGraphId.IsMatch(id ?? "")) return null;
        var legacy = OneDriveIdentity(source);
        if (legacy.Item != null && !MatchesOneDriveGraphItem(root, legacy.Drive, legacy.Item)) return null;
        var package = new Package
        {
            Source = OneDrivePage(drive, id), Name = FileNames.Safe(Get(root, "name") ?? id), Destination = destination, Account = account
        };
        if (Map(root, "file") != null && OneDriveGraphFile(root, account, null, SavedAccount.ProtectValue(source.AbsoluteUri)) is { } file)
        {
            package.Files.Add(file);
            return package;
        }
        if (Map(root, "folder") == null) return null;

        string protectedShare = SavedAccount.ProtectValue(source.AbsoluteUri);
        var children = await ReadOneDriveSharedFolder(shareEndpoint, drive, id, bearer, token);
        foreach (var child in children)
            if (OneDriveGraphFile(child.Item, account, child.Relative, protectedShare, shareFolder: id, sharePath: child.SharePath) is { } sharedFile)
                package.Files.Add(sharedFile);
        return package.Files.Count > 0 ? package : null;
    }

    private static string OneDriveShareSegment(string name) => string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
        name.Contains('/') || name.Contains('\\') || name.Contains(':') || name.Any(char.IsControl) ? null : Uri.EscapeDataString(name);

    private static Uri OneDriveSharedPath(Uri shareEndpoint, string path, string suffix = "") =>
        path.Length == 0 ? new Uri(shareEndpoint.AbsoluteUri + suffix) :
            new Uri(shareEndpoint.AbsoluteUri + ":/" + path + (suffix.Length == 0 ? "" : ":" + suffix));

    private async Task<List<(Dictionary<string, object> Item, string Relative, string SharePath)>> ReadOneDriveSharedFolder(
        Uri shareEndpoint, string drive, string folderId,
        string bearer, CancellationToken token, string selectedFile = null)
    {
        var files = new List<(Dictionary<string, object> Item, string Relative, string SharePath)>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { folderId };
        var folders = new Queue<(string Id, string Relative, string SharePath)>();
        folders.Enqueue((folderId, null, ""));
        while (folders.Count > 0)
        {
            var current = folders.Dequeue();
            var address = OneDriveGraphItem(drive, current.Id, "/children");
            var sharedChildren = OneDriveSharedPath(shareEndpoint, current.SharePath, "/children");
            var page = address;
            bool shared = false;
            string collection = "value";
            string continuationField = "@odata.nextLink";
            Dictionary<string, object> children;
            try { children = await ReadOneDriveGraph(address, bearer, token); }
            catch (OneDriveGraphException error) when (error.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                shared = true;
                var sharedFolder = OneDriveSharedPath(shareEndpoint, current.SharePath);
                page = new Uri(sharedFolder.AbsoluteUri + "?$expand=children");
                var listing = await ReadOneDriveGraph(page, bearer, token, shared: true);
                var folder = Map(listing, "remoteItem") ?? listing;
                if (!MatchesOneDriveGraphItem(folder, drive, current.Id) || Map(folder, "folder") == null)
                    throw new IOException("The OneDrive sharing link no longer points to the saved folder.");
                children = folder.ContainsKey("children") ? folder : listing;
                if (children.ContainsKey("children"))
                {
                    collection = "children";
                    continuationField = "children@odata.nextLink";
                }
                else
                {
                    page = sharedChildren;
                    children = await ReadOneDriveGraph(page, bearer, token, shared: true);
                }
            }
            var pages = new HashSet<Uri> { page };
            while (true)
            {
                foreach (var row in ArdObjects(children, collection))
                {
                    var child = Map(row, "remoteItem") ?? row;
                    string id = Get(child, "id");
                    string name = Get(child, "name");
                    string segment = OneDriveShareSegment(name);
                    if (segment == null || !OneDriveGraphId.IsMatch(id ?? "") || !MatchesOneDriveGraphItem(child, drive, id) || !seen.Add(id))
                        continue;
                    string path = current.SharePath.Length == 0 ? segment : current.SharePath + "/" + segment;
                    if (Map(child, "folder") != null)
                        folders.Enqueue((id, Path.Combine(current.Relative ?? "", FileNames.Safe(name)), path));
                    else if (Map(child, "file") != null && (selectedFile == null || MatchesOneDriveGraphItem(child, drive, selectedFile)))
                    {
                        files.Add((child, current.Relative, path));
                        if (selectedFile != null) return files;
                    }
                }
                string continuation = Get(children, continuationField);
                if (string.IsNullOrEmpty(continuation)) break;
                if (!Uri.TryCreate(page, continuation, out var next) ||
                    !IsTakefileOrigin(OneDriveGraph, next) || !pages.Add(next))
                    throw new InvalidDataException("Microsoft Graph returned an invalid shared OneDrive folder continuation.");
                string nextPath = Uri.UnescapeDataString(next.AbsolutePath);
                if (nextPath != Uri.UnescapeDataString(address.AbsolutePath) &&
                    !(shared && nextPath == Uri.UnescapeDataString(sharedChildren.AbsolutePath)))
                    throw new InvalidDataException("Microsoft Graph returned an invalid shared OneDrive folder continuation.");
                page = next;
                children = await ReadOneDriveGraph(page, bearer, token, shared);
                collection = "value";
                continuationField = "@odata.nextLink";
            }
        }
        return files;
    }

    private async Task<DownloadFile> ResolveQueuedOneDriveAccount(DownloadFile file, SavedAccount account, Uri source, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: OneDrive } || file.FileAccount?.Matches(account) == false ||
            file.CloudShareFile is { Provider: OneDrive, AccountName: { } name } &&
            !string.Equals(name, account.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        var selection = ReadSavedPublicOneDrive(file, descriptor, properties, account: true);
        if (selection == null) return null;
        var (drive, id, rootId, parentId) = selection;
        string bearer = OneDriveGraphToken(account);
        Dictionary<string, object> item;
        string protectedShare = null;
        string shareFolder = null;
        string sharePath = null;
        try { item = await ReadOneDriveGraph(OneDriveGraphItem(drive, id), bearer, token); }
        catch (OneDriveGraphException error) when (error.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            bool IsSavedFolderLink(Uri link)
            {
                if (!IsOneDriveAccountSource(link)) return false;
                var candidate = OneDriveIdentity(link);
                return candidate.Item == null ||
                    string.Equals(candidate.Drive, drive, StringComparison.OrdinalIgnoreCase) &&
                    new[] { rootId, parentId }.Contains(candidate.Item, StringComparer.OrdinalIgnoreCase);
            }
            var share = IsSavedFolderLink(source) ? source : null;
            if (share == null)
            {
                var shareLinks = ReadRetainedOneDrivePages(file, source, descriptor, properties, IsSavedFolderLink)
                    .Select(JPublicAddress).Distinct().Take(2).ToArray();
                if (shareLinks.Length != 1) return null;
                share = shareLinks[0];
            }
            var identity = OneDriveIdentity(share);
            shareFolder = identity.Item ?? rootId ?? parentId;
            if (!OneDriveItemOnDrive(drive, shareFolder) ||
                !new[] { rootId, parentId }.Contains(shareFolder, StringComparer.OrdinalIgnoreCase)) return null;
            var shareEndpoint = OneDriveSharedItem(share);
            await ValidateOneDriveShareFolder(shareEndpoint, drive, shareFolder, bearer, token);
            var children = await ReadOneDriveSharedFolder(shareEndpoint, drive, shareFolder, bearer, token, id);
            var selected = children.SingleOrDefault();
            item = selected.Item;
            if (item == null) return null;
            sharePath = selected.SharePath;
            protectedShare = SavedAccount.ProtectValue(share.AbsoluteUri);
        }
        if (!MatchesOneDriveGraphItem(item, drive, id)) return null;
        string checksum = QueuedChecksum(file, properties);
        return RestoreIdentifiedQueuedFile(file,
            OneDriveGraphFile(item, account, file.RelativeFolder, protectedShare, checksum, shareFolder, sharePath), checksum);
    }

    private static bool IsOneDriveGraphDelivery(Uri address) => address is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        (IsHost(address, "1drv.com") || IsHost(address, "sharepoint.com") || IsHost(address, "storage.live.com") || IsHost(address, "onedrive.com"));

    private async Task ValidateOneDriveShareFolder(Uri endpoint, string drive, string folderId, string bearer, CancellationToken token)
    {
        var found = await ReadOneDriveGraph(endpoint, bearer, token, shared: true);
        var item = Map(found, "remoteItem") ?? found;
        if (!MatchesOneDriveGraphItem(item, drive, folderId) || Map(item, "folder") == null)
            throw new IOException("The OneDrive sharing link no longer points to the saved folder.");
    }

    private async Task<Uri> ResolveOneDriveGraphDelivery(Uri content, string bearer, bool shared, CancellationToken token)
    {
        if (!IsTakefileOrigin(OneDriveGraph, content) || !content.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal))
            throw new InvalidDataException("OneDrive returned an invalid Microsoft Graph file address.");
        using var request = new HttpRequestMessage(HttpMethod.Get, content);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (shared) request.Headers.TryAddWithoutValidation("Prefer", "redeemSharingLinkIfNecessary");
        using var response = await SendForHeaders(request, token);
        return (int)response.StatusCode is 301 or 302 or 303 or 307 or 308 ? response.Headers.Location : null;
    }

    private async Task<HttpResponseMessage> OpenOneDriveAccountFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var grant = file.CloudShareFile;
        string drive = grant.OneDriveGraphDrive;
        string id = grant.Identity;
        if (!OneDriveGraphId.IsMatch(drive ?? "") || !OneDriveGraphId.IsMatch(id ?? ""))
            throw new IOException("The saved OneDrive file identity is invalid.");
        string bearer = OneDriveGraphToken(account);
        string share = SavedAccount.ReadProtectedValue(grant.OneDriveProtectedShare);
        bool shared = !string.IsNullOrEmpty(share);
        var endpoint = OneDriveGraphItem(drive, id);
        if (shared)
        {
            if (!Uri.TryCreate(share, UriKind.Absolute, out var link) || !IsOneDriveAccountSource(link))
                throw new IOException("The saved OneDrive sharing link is invalid.");
            endpoint = OneDriveSharedItem(link);
        }
        Uri content = new(endpoint.AbsoluteUri + "/content");
        Dictionary<string, object> found;
        Uri sharedItemEndpoint = null;
        if (grant.OneDriveShareFolder is { } folderId && shared && OneDriveGraphId.IsMatch(folderId))
        {
            var direct = OneDriveGraphItem(drive, id);
            content = new Uri(direct.AbsoluteUri + "/content");
            string sharePath = grant.OneDriveSharePath;
            if (!string.IsNullOrEmpty(sharePath) && sharePath.Split('/').All(segment =>
                string.Equals(OneDriveShareSegment(Uri.UnescapeDataString(segment)), segment, StringComparison.Ordinal)))
                sharedItemEndpoint = OneDriveSharedPath(endpoint, sharePath);
            try { found = await ReadOneDriveGraph(direct, bearer, token); }
            catch (OneDriveGraphException error) when (error.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                await ValidateOneDriveShareFolder(endpoint, drive, folderId, bearer, token);
                var selected = (await ReadOneDriveSharedFolder(endpoint, drive, folderId, bearer, token, id)).SingleOrDefault();
                found = selected.Item;
                if (selected.SharePath != null) sharedItemEndpoint = OneDriveSharedPath(endpoint, selected.SharePath);
            }
        }
        else found = await ReadOneDriveGraph(endpoint, bearer, token, shared);
        var item = Map(found, "remoteItem") ?? found;
        if (!MatchesOneDriveGraphItem(item, drive, id) || Map(item, "file") == null ||
            file.Size != Number(item, "size") || grant.OneDriveVersion != null && grant.OneDriveVersion != OneDriveGraphVersion(item))
            throw new IOException("The OneDrive file changed. Add the current file again to download it.");
        if (!Uri.TryCreate(Get(item, "@microsoft.graph.downloadUrl") ?? Get(found, "@microsoft.graph.downloadUrl"), UriKind.Absolute, out var delivery))
        {
            delivery = await ResolveOneDriveGraphDelivery(content, bearer, shared && grant.OneDriveShareFolder == null, token);
            if (delivery == null && shared && grant.OneDriveShareFolder is { } contentFolder)
            {
                await ValidateOneDriveShareFolder(endpoint, drive, contentFolder, bearer, token);
                if (sharedItemEndpoint == null)
                {
                    var selected = (await ReadOneDriveSharedFolder(endpoint, drive, contentFolder, bearer, token, id)).SingleOrDefault();
                    if (selected.SharePath != null) sharedItemEndpoint = OneDriveSharedPath(endpoint, selected.SharePath);
                }
                if (sharedItemEndpoint != null)
                {
                    var sharedItem = await ReadOneDriveGraph(sharedItemEndpoint, bearer, token, shared: true);
                    sharedItem = Map(sharedItem, "remoteItem") ?? sharedItem;
                    if (MatchesOneDriveGraphItem(sharedItem, drive, id) && Number(sharedItem, "size") == file.Size &&
                        (grant.OneDriveVersion == null || grant.OneDriveVersion == OneDriveGraphVersion(sharedItem)))
                        delivery = await ResolveOneDriveGraphDelivery(new Uri(sharedItemEndpoint.AbsoluteUri + ":/content"), bearer, shared: true, token);
                }
            }
        }
        if (!IsOneDriveGraphDelivery(delivery))
            throw new IOException("Microsoft Graph did not return an authorized OneDrive download link.");
        var response = await GetFollowing(delivery, token, (request, address) =>
        {
            if (!IsOneDriveGraphDelivery(address)) throw new InvalidDataException("OneDrive redirected outside its file service.");
            range(request, address);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("OneDrive returned a page instead of the file.");
        }
        return response;
    }
}
