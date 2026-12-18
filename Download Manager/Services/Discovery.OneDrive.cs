using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string OneDrive = "onedrive.live.com";
    private static readonly Uri OneDriveOrigin = new("https://onedrive.live.com/");
    private static readonly Uri OneDriveApi = new("https://api.onedrive.com/");
    private static readonly Regex OneDriveId = new(@"\A[a-z0-9_-]{1,160}![a-z0-9_-]{1,160}\z", RegexOptions.IgnoreCase);
    private static readonly Regex OneDriveDrive = new(@"\A[a-z0-9_-]{1,160}\z", RegexOptions.IgnoreCase);

    private static bool IsOneDriveShare(Uri address) => IsPostVideoAddress(address, OneDrive) ||
        IsPostVideoAddress(address, "skydrive.live.com") || IsPostVideoAddress(address, "1drv.ms") ||
        IsPostVideoAddress(address, "sdrv.ms");

    private static (string Drive, string Item, string AuthKey) OneDriveIdentity(Uri address)
    {
        if (address == null || !IsOneDriveShare(address)) return default;
        var query = HttpUtility.ParseQueryString(address.Query);
        string item = query["resid"] ?? query["id"];
        if (item == null || !OneDriveId.IsMatch(item)) return default;
        string drive = query["cid"] ?? item.Split('!')[0];
        return OneDriveItemOnDrive(drive, item) ? (drive.ToLowerInvariant(), item, query["authkey"]) : default;
    }

    private static bool OneDriveItemOnDrive(string drive, string item) =>
        OneDriveDrive.IsMatch(drive ?? "") && OneDriveId.IsMatch(item ?? "") &&
        item.StartsWith(drive + "!", StringComparison.OrdinalIgnoreCase);

    private static Uri OneDrivePage(string drive, string item) =>
        new(OneDriveOrigin, "?cid=" + Uri.EscapeDataString(drive) + "&id=" + Uri.EscapeDataString(item));

    private static Uri OneDriveEndpoint(string drive, string item, string key = null, bool children = false)
    {
        var query = HttpUtility.ParseQueryString("");
        query["ump"] = "1";
        if (children) query["$top"] = "100";
        if (!string.IsNullOrWhiteSpace(key)) query["authKey"] = key;
        return new Uri(OneDriveApi, $"v1.0/drives/{Uri.EscapeDataString(drive)}/items/{Uri.EscapeDataString(item)}" +
            (children ? "/children?" : "?") + query);
    }

    private async Task<Uri> ResolveOneDrivePage(Uri source, CancellationToken token)
    {
        var address = JPublicAddress(source);
        for (int hop = 0; hop < 6 && IsOneDriveShare(address); hop++)
        {
            if (OneDriveIdentity(address).Item != null) return address;
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location == null) return null;
            address = new Uri(address, response.Headers.Location);
            if (address.Scheme != "https") return null;
        }
        return null;
    }

    private async Task<Dictionary<string, object>> ReadOneDrive(Uri endpoint, CancellationToken token)
    {
        if (!IsTakefileOrigin(OneDriveApi, endpoint)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Referrer = OneDriveOrigin;
        request.Headers.TryAddWithoutValidation("Origin", OneDriveOrigin.GetLeftPart(UriPartial.Authority));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("OneDrive is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) return null;
        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
        return Map(data, "error") == null ? data : null;
    }

    private static DownloadFile OneDriveFileFromItem(Dictionary<string, object> item, string drive,
        string protectedKey, string relativeFolder, string savedChecksum = null)
    {
        string id = Get(item, "id");
        string name = Get(item, "name");
        var fileDetails = Map(item, "file");
        if (!OneDriveItemOnDrive(drive, id) || string.IsNullOrWhiteSpace(name) || fileDetails == null) return null;
        name = FileNames.Safe(name);
        var hashes = Map(fileDetails, "hashes");
        return new DownloadFile
        {
            Url = OneDrivePage(drive, id), Name = name, Category = FileNames.Category(name), Size = Number(item, "size"),
            Checksum = PreferredQueuedDigest(savedChecksum,
                ReadHexDigest(hashes, "sha256Hash", 64), ReadHexDigest(hashes, "sha1Hash", 40)),
            RelativeFolder = relativeFolder, OneDriveEntry = new OneDriveDownload(drive, id, protectedKey),
            HttpPolicy = new SavedHttpPolicy(true, true, 0)
        };
    }

    private async Task<Package> DiscoverOneDrive(Uri source, string destination, CancellationToken token)
    {
        if (!IsOneDriveShare(source)) return null;
        var page = await ResolveOneDrivePage(source, token);
        if (page == null) return null;
        var (drive, rootId, key) = OneDriveIdentity(page);
        var root = await ReadOneDrive(OneDriveEndpoint(drive, rootId, key), token);
        if (!string.Equals(Get(root, "id"), rootId, StringComparison.OrdinalIgnoreCase)) return null;

        string protectedKey = string.IsNullOrEmpty(key) ? null : SavedAccount.ProtectValue(key);
        var package = new Package
        {
            Source = OneDrivePage(drive, rootId), Destination = destination, Name = FileNames.Safe(Get(root, "name") ?? rootId)
        };
        if (OneDriveFileFromItem(root, drive, protectedKey, null) is { } single)
        {
            package.Files.Add(single);
            return package;
        }

        if (Map(root, "folder") == null) return null;
        var folders = new Queue<(string Id, string Relative)>();
        folders.Enqueue((rootId, null));
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootId };
        var fileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (folders.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var folder = folders.Dequeue();
            var endpoint = OneDriveEndpoint(drive, folder.Id, key, children: true);
            var pages = new HashSet<Uri>();
            string childrenPath = Uri.UnescapeDataString(endpoint.AbsolutePath);
            while (endpoint != null && pages.Add(endpoint))
            {
                token.ThrowIfCancellationRequested();
                var listing = await ReadOneDrive(endpoint, token);
                foreach (var item in ArdObjects(listing, "value"))
                {
                    string id = Get(item, "id");
                    if (!OneDriveItemOnDrive(drive, id)) continue;
                    if (Map(item, "folder") != null && visited.Add(id))
                        folders.Enqueue((id, Path.Combine(folder.Relative ?? "", FileNames.Safe(Get(item, "name") ?? id))));
                    else if (OneDriveFileFromItem(item, drive, protectedKey, folder.Relative) is { } file && fileIds.Add(id))
                        package.Files.Add(file);
                }
                var next = ReadMediaLink(OneDriveApi, Get(listing, "@odata.nextLink"));
                endpoint = IsTakefileOrigin(OneDriveApi, next) &&
                    Uri.UnescapeDataString(next.AbsolutePath).Equals(childrenPath, StringComparison.OrdinalIgnoreCase)
                    ? next : null;
                if (endpoint != null && !string.IsNullOrEmpty(key))
                {
                    var query = HttpUtility.ParseQueryString(endpoint.Query);
                    if (query["authKey"] == null)
                    {
                        query["authKey"] = key;
                        endpoint = new UriBuilder(endpoint) { Query = query.ToString() }.Uri;
                    }
                }
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<HttpResponseMessage> OpenOneDrive(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var saved = file.OneDriveEntry;
        if (saved == null || !OneDriveItemOnDrive(saved.Drive, saved.Item))
            throw new IOException("The saved OneDrive file has no valid share identity.");
        var item = await ReadOneDrive(OneDriveEndpoint(saved.Drive, saved.Item, SavedAccount.ReadProtectedValue(saved.ProtectedAuthKey)), token);
        var delivery = ReadMediaLink(OneDriveApi, Get(item, "@content.downloadUrl") ?? Get(item, "@microsoft.graph.downloadUrl"));
        if (delivery == null || !string.Equals(Get(item, "id"), saved.Item, StringComparison.OrdinalIgnoreCase) ||
            Map(item, "file") == null || file.Size is long size && Number(item, "size") is long actual && size != actual)
            throw new IOException("OneDrive did not return a matching download for this file.");
        return await OpenKFileDelivery(file, delivery, range, token, OneDriveOrigin);
    }

    private sealed record SavedPublicOneDrive(string Drive, string Item, string Folder, string Parent);

    private static SavedPublicOneDrive ReadSavedPublicOneDrive(DownloadFile file, Dictionary<string, object> descriptor,
        Dictionary<string, object> properties, bool account = false)
    {
        if (!account && (file.RequiresAccount || IsArchiveFlagSet(Get(properties, "account_only")) ||
            IsArchiveFlagSet(Get(descriptor, "account_only")))) return null;
        var references = ReadSavedCrawlerValues(descriptor, properties, "URL", "url", "view_in_browser_url")
            .Select(DirectHttpAddress).Prepend(file.Url).Select(OneDriveIdentity).Where(reference => reference.Item != null).ToArray();
        var drives = new[] { Get(properties, "plain_cid"), Get(descriptor, "plain_cid"), file.OneDriveEntry?.Drive }
            .Concat(references.Select(reference => reference.Drive))
            .Where(value => value != null).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        var items = new[] { Get(properties, "plain_item_id"), Get(descriptor, "plain_item_id"), file.OneDriveEntry?.Item }
            .Where(value => value != null).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (drives.Length != 1 || items.Length > 1) return null;
        string drive = drives[0];
        var referencedItems = references.Select(reference => reference.Item).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        string id = items.SingleOrDefault() ?? (referencedItems.Length == 1 ? referencedItems[0] : null);
        if (!OneDriveItemOnDrive(drive, id)) return null;
        var folders = ReadSavedCrawlerValues(descriptor, properties, "plain_id")
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        var parents = ReadSavedCrawlerValues(descriptor, properties, "parent_folder_id")
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (folders.Length > 1 || parents.Length > 1 || folders.Concat(parents).Any(value => !OneDriveItemOnDrive(drive, value)))
            return null;
        string folder = folders.SingleOrDefault();
        string parent = parents.SingleOrDefault();
        var selection = new SavedPublicOneDrive(drive, id, folder, parent);
        return references.All(share => MatchesSavedOneDriveShare(selection, share)) ? selection : null;
    }

    private static bool MatchesSavedOneDriveShare(SavedPublicOneDrive selection, (string Drive, string Item, string AuthKey) share) =>
        string.Equals(share.Drive, selection.Drive, StringComparison.OrdinalIgnoreCase) &&
        (string.Equals(share.Item, selection.Item, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(share.Item, selection.Folder, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(share.Item, selection.Parent, StringComparison.OrdinalIgnoreCase));

    internal static Uri ReadSavedOneDriveJobAddress(DownloadFile file)
    {
        if (file.Offline || file.DisabledByCrawler || file.FileAccount != null ||
            file.EngineHost is not (OneDrive or "onedrivelivecom" or "onedrivelivecomcrawler") && file.OneDriveEntry == null) return null;
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var selected = ReadSavedPublicOneDrive(file, descriptor, Map(descriptor, "properties"));
        return selected == null ? null : OneDrivePage(selected.Drive, selected.Item);
    }

    private async Task<DownloadFile> ResolveQueuedOneDrive(DownloadFile file, Uri source, CancellationToken token)
    {
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        var selection = ReadSavedPublicOneDrive(file, descriptor, properties);
        if (selection == null) return null;
        var (drive, id, _, _) = selection;
        var shares = ReadRetainedOneDrivePages(file, source, descriptor, properties, IsOneDriveShare);
        var keys = new[] { Get(properties, "plain_authkey"), Get(descriptor, "plain_authkey"),
            SavedAccount.ReadProtectedValue(file.OneDriveEntry?.ProtectedAuthKey) }
            .Concat(shares.Select(OneDriveIdentity).Where(share => MatchesSavedOneDriveShare(selection, share)).Select(share => share.AuthKey))
            .Where(value => !string.IsNullOrEmpty(value)).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (keys.Length > 1) return null;
        string key = keys.SingleOrDefault();
        if (key == null)
        {
            var shortLinks = shares.Where(link => link.Host is "1drv.ms" or "sdrv.ms").Take(2).ToArray();
            if (shortLinks.Length == 1)
            {
                var resolved = OneDriveIdentity(await ResolveOneDrivePage(shortLinks[0], token));
                if (MatchesSavedOneDriveShare(selection, resolved)) key = resolved.AuthKey;
            }
        }
        var item = await ReadOneDrive(OneDriveEndpoint(drive, id, key), token);
        if (!string.Equals(Get(item, "id"), id, StringComparison.OrdinalIgnoreCase)) return null;
        string checksum = QueuedChecksum(file, properties);
        var replacement = OneDriveFileFromItem(item, drive, string.IsNullOrEmpty(key) ? null : SavedAccount.ProtectValue(key),
            file.RelativeFolder, checksum);
        if (replacement != null && !string.IsNullOrWhiteSpace(file.Name))
        {
            replacement.Name = file.Name;
            replacement.Category = file.Category;
        }
        return RestoreIdentifiedQueuedFile(file, replacement, checksum);
    }

    private static Uri[] ReadRetainedOneDrivePages(DownloadFile file, Uri source, Dictionary<string, object> descriptor,
        Dictionary<string, object> properties, Func<Uri, bool> accepts) =>
        ReadSavedCrawlerValues(descriptor, properties, "URL", "url", "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER",
            "URL_CONTAINER", "view_in_browser_url", "mainlink")
            .Select(DirectHttpAddress).Prepend(source).Prepend(file.Url).Where(accepts).Distinct().ToArray();
}
