using System.IO;
using System.Collections;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string CtFile = "ctfile.com";
    private static readonly Uri CtDavRoot = new("https://dav.ctfile.com/");
    private static readonly Uri CtWebApi = new("https://webapi.ctfile.com/");
    private static readonly string[] CtShareHosts =
    {
        CtFile, "ctdisk.com", "400gb.com", "pipipan.com", "t00y.com", "bego.cc", "72k.us", "tc5.us",
        "545c.com", "sn9.us", "089u.com", "u062.com", "474b.com", "590m.com", "n802.com"
    };
    private static readonly Regex CtSharePath = new(
        @"\A/(?:(?:d|dir|f|fs|file)/[0-9]+-[0-9]+(?:-[a-zA-Z0-9]+)?|ft/[a-zA-Z0-9-]+)/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CtFolderPath = new(
        @"\A/(?:d|dir)/(?<user>[0-9]+)-[0-9]+(?:-[a-zA-Z0-9]+)?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CtItemId = new(
        """\bvalue\s*=\s*["'](?<kind>[df])(?<id>[0-9]{1,20})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex CtSubfolder = new(
        """\bload_subdir\(\s*(?<id>[0-9]{1,20})(?:\s*,\s*['"](?<key>[a-zA-Z0-9]{1,100})['"])?\s*\)""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsCtDav(Uri address) => address is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        address.Host == CtDavRoot.Host && address.Query.Length == 0 && address.Fragment.Length == 0 &&
        !address.AbsolutePath.Split('/').Select(Uri.UnescapeDataString).Any(segment =>
            segment is "." or ".." || segment.Contains('/') || segment.Contains('\\') || segment.Any(char.IsControl));
    private static bool IsCtShare(Uri address) => address is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(address) && CtSharePath.IsMatch(address.AbsolutePath) && CtShareHosts.Any(site => IsHost(address, site));

    private static string CtDavCredential(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: CtFile } || string.IsNullOrWhiteSpace(account.Name) ||
            account.Name.Contains(':') || string.IsNullOrEmpty(account.Secret()))
            throw new IOException("Enter your CTFile WebDAV username and password.");
        if (CtWebsiteSession(account).Cookie != null)
            throw new IOException("Use CTFile WebDAV credentials for a WebDAV location.");
        return DavBasic(account.Name, account.Secret());
    }

    private static (Uri Origin, string Cookie) CtWebsiteSession(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: CtFile }) return default;
        string secret = ReadAbbyWintersCookieHeader(account.Secret());
        if (string.IsNullOrWhiteSpace(secret)) return default;
        bool export = secret.TrimStart().StartsWith("[", StringComparison.Ordinal);
        foreach (string host in export ? new[] { CtFile, "400gb.com" } : new[] { CtFile })
        {
            var origin = new Uri("https://home." + host + "/");
            string imported = ReadSiteCookieHeader(secret, host, origin.Host);
            if (imported == null) continue;
            var credential = imported.Split(';').Select(part => part.Trim())
                .Where(part => part.StartsWith("pubcookie=", StringComparison.Ordinal) || part.StartsWith("ct_uid=", StringComparison.Ordinal))
                .ToArray();
            if (credential.Any(part => part.StartsWith("pubcookie=", StringComparison.Ordinal) && part.Length > 10 && part != "pubcookie=deleted"))
                return (origin, string.Join("; ", credential));
        }
        return default;
    }

    private async Task<DavEntry[]> ReadCtDav(Uri address, string credential, string depth, CancellationToken token)
    {
        var (status, entries) = await ReadDavListing(address, credential, depth, IsCtDav, token);
        if ((int)status != 207) throw new IOException($"CTFile WebDAV returned HTTP {(int)status}.");
        return entries;
    }

    private async Task CheckCtFileAccount(SavedAccount account, CancellationToken token)
    {
        var (origin, cookie) = CtWebsiteSession(account);
        if (cookie != null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "iajax.php?item=profile&action=account_info"));
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var response = await SendForHeaders(request, token);
            var profile = response.IsSuccessStatusCode ? ReadProviderJsonObject(await ReadText(response.Content, token)) : null;
            if (string.IsNullOrWhiteSpace(Get(profile, "user_info")) && string.IsNullOrWhiteSpace(Get(profile, "username")))
                throw new IOException("CTFile did not accept the saved website session.");
            account.EngineStatus = "Website session verified";
            return;
        }
        await ReadCtDav(CtDavRoot, CtDavCredential(account), "0", token);
        account.EngineStatus = "WebDAV account verified";
    }

    private async Task<Package> DiscoverCtFile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (IsCtDav(source))
        {
            var credential = CtDavCredential(account);
            var package = new Package { Source = source, Destination = destination, Account = account, Name = CtDavName(source) };
            var pending = new Queue<(Uri Address, string RelativeFolder)>();
            var seen = new HashSet<Uri>();
            pending.Enqueue((source, null));
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var (current, relativeFolder) = pending.Dequeue();
                if (!seen.Add(current)) continue;
                if (seen.Count > 10000) throw new IOException("This CTFile selection contains too many folders.");
                foreach (var entry in await ReadCtDav(current, credential, "1", token))
                {
                    bool isCurrent = entry.Address.AbsolutePath.TrimEnd('/') == current.AbsolutePath.TrimEnd('/');
                    if (entry.Directory)
                    {
                        if (!isCurrent)
                            pending.Enqueue((entry.Address, relativeFolder == null ? entry.Name : Path.Combine(relativeFolder, entry.Name)));
                        continue;
                    }
                    if (!isCurrent && !seen.Add(entry.Address)) continue;
                    package.Files.Add(new DownloadFile
                    {
                        Url = entry.Address, Name = entry.Name, Category = FileNames.Category(entry.Name), RelativeFolder = relativeFolder,
                        Size = entry.Size, RequiresAccount = true, CtDavAccountName = account.Name,
                        HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, MaximumActiveFiles: 1)
                    });
                }
            }
            if (package.Files.Count == 0) throw new IOException("The selected CTFile WebDAV location has no downloadable files.");
            return package;
        }

        if (!IsCtShare(source)) return null;
        if (account != null && account.Provider != CtFile) return null;
        if (CtFolderPath.IsMatch(source.AbsolutePath) && await DiscoverCtShareFolder(source, destination, account, token) is { } listing)
            return listing;
        if (RequestBrowserLink == null) throw new IOException("Open the CTFile share in your browser and use its download action.");
        var (selected, _) = await RequestBrowserLink(source, token);
        token.ThrowIfCancellationRequested();
        if (IsCtDav(selected)) return await DiscoverCtFile(selected, destination, account, token);
        if (selected is not { Scheme: "https" } || !IsDebridPublicLink(selected) || IsCtShare(selected))
            throw new IOException("Select a download link from the CTFile share.");
        var packageFromBrowser = await DiscoverHttpAttachment(source, selected, destination, token,
            next => next.Scheme == "https" && IsDebridPublicLink(next), getOnUnsupportedHead: true, allowInline: true)
            ?? throw new IOException("CTFile did not return a direct attachment. Use its browser download action.");
        if (packageFromBrowser.Files.SingleOrDefault() is { } file)
            BindCtShareFile(file, new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri, file.Url, account);
        packageFromBrowser.Account = account;
        return packageFromBrowser;
    }

    private async Task<Package> DiscoverCtShareFolder(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var root = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        string user = CtFolderPath.Match(root.AbsolutePath).Groups["user"].Value;
        string share = root.AbsolutePath.Trim('/').Split('/').Last();
        var package = new Package { Source = root, Destination = destination, Account = account };
        var folders = new Queue<(string Id, string Key, string RelativePath)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        var original = HttpUtility.ParseQueryString(root.Query);
        string firstId = original["d"] ?? "undefined";
        string firstKey = original["fk"] ?? "";
        if (!Regex.IsMatch(firstId, @"\A(?:undefined|[0-9]{1,20})\z") ||
            !Regex.IsMatch(firstKey, @"\A[a-zA-Z0-9]{0,100}\z")) return null;
        string passcode = "";
        bool askedForPasscode = false;
        folders.Enqueue((firstId, firstKey, null));
        while (folders.Count > 0 && seen.Count < 10000)
        {
            token.ThrowIfCancellationRequested();
            var folder = folders.Dequeue();
            if (!seen.Add(folder.Id)) continue;
            var query = HttpUtility.ParseQueryString("");
            query["path"] = root.AbsolutePath;
            query["d"] = share;
            query["folder_id"] = folder.Id;
            query["fk"] = folder.Key;
            query["token"] = "0";
            query["url"] = root.AbsoluteUri;
            query["ref"] = "";
            query["passcode"] = passcode;
            var endpoint = new Uri(CtWebApi, "getdir.php?" + query);
            var result = await ReadCtDirectory(endpoint, root, token);
            if (Number(result, "code") is 401 or 423 && !askedForPasscode && RequestAllsyncPassword != null)
            {
                askedForPasscode = true;
                passcode = await RequestAllsyncPassword("CTFile folder", token);
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(passcode)) return null;
                query["passcode"] = passcode;
                result = await ReadCtDirectory(new Uri(CtWebApi, "getdir.php?" + query), root, token);
            }
            var listing = Map(result, "file");
            if (Number(result, "code") != 200 || !Uri.TryCreate(CtWebApi, Get(listing, "url"), out var listingUrl) ||
                !IsTakefileOrigin(CtWebApi, listingUrl)) continue;
            package.Name ??= FileNames.Safe(Get(listing, "folder_name") ?? "CTFile folder");
            const int pageSize = 100;
            for (int offset = 0; offset < 1000000; offset += pageSize)
            {
                var listingQuery = HttpUtility.ParseQueryString(listingUrl.Query);
                listingQuery["iDisplayStart"] = offset.ToString(CultureInfo.InvariantCulture);
                listingQuery["iDisplayLength"] = pageSize.ToString(CultureInfo.InvariantCulture);
                var data = await ReadCtDirectory(new UriBuilder(listingUrl) { Query = listingQuery.ToString() }.Uri, root, token);
                if (data?.TryGetValue("aaData", out var rows) != true || rows is not IList entries || entries.Count == 0) break;
                int previous = files.Count + folders.Count;
                foreach (var item in entries)
                {
                    if (item is not IList row || row.Count < 2 || row[0] is not string checkbox || row[1] is not string label) continue;
                    var identity = CtItemId.Match(checkbox);
                    if (!identity.Success) continue;
                    string id = identity.Groups["id"].Value;
                    string name = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(label, "")).Trim();
                    if (identity.Groups["kind"].Value.Equals("d", StringComparison.OrdinalIgnoreCase))
                    {
                        var child = CtSubfolder.Match(label);
                        if (child.Success && child.Groups["id"].Value != id) continue;
                        if (!seen.Contains(id)) folders.Enqueue((id, child.Groups["key"].Value,
                            Path.Combine(folder.RelativePath ?? "", FileNames.Safe(name.Length == 0 ? id : name))));
                        continue;
                    }
                    if (name.Length == 0 || !files.Add(id)) continue;
                    var shareFile = new Uri(root, "/fs/" + user + "-" + id);
                    string displayName = FileNames.Safe(name);
                    long? size = row.Count > 2 && row[2] is string sizeHtml ? ReadPublishedSize(AlphaMarkupTags.Replace(sizeHtml, "")) : null;
                    var file = new DownloadFile
                    {
                        Url = shareFile, Name = displayName, Category = FileNames.Category(displayName),
                        RelativeFolder = folder.RelativePath, Size = size, HasEstimatedSize = size.HasValue
                    };
                    BindCtShareFile(file, shareFile, null, account);
                    package.Files.Add(file);
                }
                if (entries.Count < pageSize || files.Count + folders.Count == previous ||
                    Number(data, "iTotalRecords") is long count && offset + entries.Count >= count) break;
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<Dictionary<string, object>> ReadCtDirectory(Uri address, Uri referrer, CancellationToken token)
    {
        using var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsTakefileOrigin(CtWebApi, target)) throw new InvalidDataException("CTFile redirected outside its directory service.");
            request.Headers.Referrer = referrer;
            request.Headers.Accept.ParseAdd("application/json");
        });
        return response.IsSuccessStatusCode ? ReadProviderJsonObject(await ReadText(response.Content, token)) : null;
    }

    private static void BindCtShareFile(DownloadFile file, Uri share, Uri delivery, SavedAccount account)
    {
        file.Url = share;
        file.FFilePage = new PublishedFilePage(CtFile, share, account?.Name, null);
        file.RequiresAccount = account != null;
        if (delivery != null) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
    }

    private async Task<HttpResponseMessage> OpenCtShareFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var share = file.FFilePage;
        if (!IsCtShare(share.Page) || share.Page != file.Url || share.AccountName != null &&
            (account is not { Enabled: true, Provider: CtFile } || !string.Equals(account.Name, share.AccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved CTFile share and account.");
        bool Eligible(Uri target) => target is { Scheme: "https" } && IsDebridPublicLink(target) && !IsCtShare(target);
        Task<HttpResponseMessage> Open(Uri address) => GetFollowing(address, token, (request, target) =>
        {
            if (!Eligible(target)) throw new InvalidDataException("CTFile returned an invalid delivery address.");
            range(request, target);
        });
        if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var cached) && Eligible(cached))
        {
            try
            {
                var existing = await Open(cached);
                if (existing.IsSuccessStatusCode && !IsUnexpectedHtml(existing, file))
                    return RequireSavedDeliverySize(existing, file, "CTFile");
                existing.Dispose();
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or InvalidDataException or HttpRequestException or TimeoutException)
            { }
            file.GeneratedLinkProtectedDelivery = null;
        }
        if (RequestBrowserLink == null) throw new IOException("Open the saved CTFile page in your browser to download the file.");
        var (selected, _) = await RequestBrowserLink(share.Page, token);
        token.ThrowIfCancellationRequested();
        var delivery = Eligible(selected) ? await DiscoverHttpAttachment(share.Page, selected, "", token, Eligible,
            getOnUnsupportedHead: true, allowInline: true) : null;
        var attachment = delivery?.Files.SingleOrDefault();
        if (attachment == null || !string.Equals(attachment.Name, file.Name, StringComparison.OrdinalIgnoreCase) ||
            file.Size is long size && !file.HasEstimatedSize && attachment.Size != size)
            throw new IOException("Select the original CTFile file to continue the download.");
        var response = await Open(selected);
        if (response.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(selected.AbsoluteUri);
        return RequireSavedDeliverySize(response, file, "CTFile");
    }
    private static string CtDavName(Uri address) => address.AbsolutePath == "/" ? "CTFile" :
        FileNames.Safe(Uri.UnescapeDataString(address.Segments.Last().Trim('/')));

    private async Task<HttpResponseMessage> OpenCtDav(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (!IsCtDav(file.Url) || !string.Equals(account?.Name, file.CtDavAccountName, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved CTFile WebDAV account for this file.");
        var credential = CtDavCredential(account);
        var response = await GetFollowing(file.Url, token, (request, address) =>
        {
            if (!IsCtDav(address)) throw new InvalidDataException("CTFile WebDAV redirected outside its server.");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credential);
            range(request, address);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("CTFile returned a page instead of the requested file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedCtFile(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || saved.FileAccount?.Matches(account) == false ||
            saved.RequiresAccount && account == null ||
            saved.CtDavAccountName != null && !string.Equals(saved.CtDavAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        string checksum = ReadQueuedChecksum(saved);
        if (IsCtDav(saved.Url))
        {
            if (account is not { Enabled: true, Provider: CtFile }) return null;
            var entries = await ReadCtDav(saved.Url, CtDavCredential(account), "0", token);
            var matches = entries.Where(entry => !entry.Directory && entry.Address == saved.Url && entry.Size == saved.Size).Take(2).ToArray();
            if (matches.Length != 1) return null;
            return new DownloadFile
            {
                Url = matches[0].Address, Name = saved.Name, Category = saved.Category, Size = matches[0].Size, Checksum = checksum,
                RelativeFolder = saved.RelativeFolder, RequiresAccount = true, CtDavAccountName = account.Name,
                HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 1)
            };
        }
        var share = saved.FFilePage?.Provider == CtFile ? saved.FFilePage.Page : IsCtShare(saved.Url) ? saved.Url :
            IsCtShare(source) ? source : (ReadQueuedStreamPages(saved, source, IsCtShare)
                .Concat(ReadQueuedDescriptorPages(saved, IsCtShare)).Distinct().Take(2).ToArray() is
                { Length: 1 } originals ? originals[0] : null);
        if (!IsCtShare(share) || account != null && (account.Provider != CtFile || !account.Enabled)) return null;
        var canonical = JPublicAddress(share);
        bool IsDelivery(Uri target) => target?.Scheme == "https" && IsDebridPublicLink(target) && !IsCtShare(target) &&
            (saved.FFilePage?.Provider == CtFile || CtShareHosts.Any(site => IsPostVideoAddress(target, site)));
        var properties = ReadQueuedProperties(saved);
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var deliveries = new[] { SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery),
            Get(properties, "directurl"), Get(descriptor, "directurl"), saved.Url?.OriginalString }
            .Select(DirectHttpAddress).Where(IsDelivery).Distinct();
        foreach (var address in deliveries)
        {
            try
            {
                var package = await DiscoverHttpAttachment(share, address, destination, token, IsDelivery,
                    getOnUnsupportedHead: true, allowInline: true);
                var candidate = package?.Files.SingleOrDefault();
                if (candidate != null && string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase))
                {
                    candidate.RelativeFolder = saved.RelativeFolder;
                    BindCtShareFile(candidate, canonical, address, account);
                    BindFileToAccount(candidate, account);
                    if (RestoreIdentifiedQueuedFile(saved, candidate, checksum) is { } restored) return restored;
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or InvalidDataException or HttpRequestException or TimeoutException)
            { }
        }
        if (CtFolderPath.IsMatch(share.AbsolutePath) ||
            saved.FFilePage?.Provider != CtFile && !IsCtShare(saved.Url)) return null;
        var pending = new DownloadFile
        {
            Name = saved.Name, Size = saved.Size, Checksum = checksum, Category = saved.Category, RelativeFolder = saved.RelativeFolder
        };
        BindCtShareFile(pending, canonical, null, account);
        BindFileToAccount(pending, account);
        return pending;
    }
}
