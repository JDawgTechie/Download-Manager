using System.Collections;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string YandexDisk = "disk.yandex.net";
    private static readonly Uri YandexOrigin = new("https://disk.yandex.com/");
    private static readonly Uri YandexApi = new("https://cloud-api.yandex.net/v1/disk");
    private sealed class YandexDownloadAuthorizationRequired() : IOException("Yandex Disk requires authorization for this file.");

    internal static bool IsYandexDiskHost(Uri source) =>
        source is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } && IsWeb(source) &&
        source.Host is ("disk.yandex.com" or "disk.yandex.ru" or "disk.yandex.net" or "yadi.sk");

    private static bool IsYandexDiskPublicHash(string hash) =>
        hash != null && Regex.IsMatch(hash, @"\A[A-Za-z0-9+/_=-]{16,512}\z", RegexOptions.CultureInvariant);

    private static bool TryYandexDiskShare(Uri source, out YandexDiskSharedFile share)
    {
        share = null;
        if (!IsYandexDiskHost(source)) return false;
        var query = HttpUtility.ParseQueryString(source.Query);
        string path = query["path"];
        string key;
        if (Regex.IsMatch(source.AbsolutePath, @"\A/(?:d|i)/[A-Za-z0-9_-]+/?\z", RegexOptions.CultureInvariant))
            key = source.GetLeftPart(UriPartial.Path).TrimEnd('/');
        else if (source.AbsolutePath is ("/public" or "/public/") && query["hash"] is { } hash)
        {
            int separator = hash.IndexOf(":/", StringComparison.Ordinal);
            key = separator < 0 ? hash : hash.Substring(0, separator);
            if (!IsYandexDiskPublicHash(key)) return false;
            if (separator >= 0)
            {
                if (path != null) return false;
                path = hash.Substring(separator + 1);
            }
        }
        else return false;

        if (path == "/") path = null;
        if (!IsYandexDiskPath(path)) return false;
        share = new YandexDiskSharedFile(key, path);
        return true;
    }

    private static bool IsYandexDiskName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") &&
        !name.Contains('/') && !name.Contains('\\') && !name.Any(char.IsControl);

    private static bool IsYandexDiskPath(string path) =>
        path == null || path.Length > 1 && path[0] == '/' && path.Substring(1).Split('/').All(IsYandexDiskName);

    private static bool TryYandexPrivatePath(Uri source, out string path)
    {
        path = null;
        const string root = "/client/disk";
        if (!IsYandexDiskHost(source) ||
            !(source.AbsolutePath == root || source.AbsolutePath.StartsWith(root + "/", StringComparison.Ordinal))) return false;
        string value = Uri.UnescapeDataString(source.AbsolutePath.Substring(root.Length)).TrimEnd('/');
        path = value.Length == 0 ? null : value;
        return IsYandexDiskPath(path);
    }

    private static Uri YandexDiskApi(YandexDiskSharedFile share, long? offset = null)
    {
        string route = offset.HasValue ? "" : "/download";
        string page = offset.HasValue ? "&limit=100&offset=" + offset.Value.ToString(CultureInfo.InvariantCulture) : "";
        if (share.PublicKey == null)
            return new Uri(YandexApi.AbsoluteUri + "/resources" + route + "?path=" + Uri.EscapeDataString(share.Path ?? "/") + page);
        string path = share.Path == null ? "" : "&path=" + Uri.EscapeDataString(share.Path);
        return new Uri(YandexApi.AbsoluteUri + "/public/resources" + route + "?public_key=" + Uri.EscapeDataString(share.PublicKey) + path + page);
    }

    private static string YandexToken(SavedAccount account)
    {
        string secret = account?.Secret()?.Trim();
        if (secret?.StartsWith("OAuth ", StringComparison.OrdinalIgnoreCase) == true) secret = secret.Substring(6).Trim();
        return secret is { Length: >= 20 } && ValidPortalToken(secret) ? secret : null;
    }

    private async Task<Dictionary<string, object>> ReadYandexDiskApi(Uri address, string oauth, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (oauth != null) request.Headers.Authorization = new AuthenticationHeaderValue("OAuth", oauth);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new YandexDownloadAuthorizationRequired();
        response.EnsureSuccessStatusCode();
        return Parse(await ReadText(response.Content, token));
    }

    private async Task CheckYandexDiskAccount(SavedAccount account, CancellationToken token)
    {
        if (YandexToken(account) is { } oauth)
        {
            var profile = await ReadYandexDiskApi(YandexApi, oauth, token);
            if (Number(profile, "total_space") is not long total || total < 0)
                throw new IOException("Yandex Disk did not return the account quota.");
            account.EngineStatus = "Signed in";
            if (Number(profile, "used_space") is long used && used >= 0 && total >= used) account.EngineTraffic = total - used;
            return;
        }
        string secret = account.Secret()?.TrimStart();
        if (string.IsNullOrWhiteSpace(secret) || !IsAbbyWintersCookie(secret) && !secret.StartsWith("[", StringComparison.Ordinal))
            throw new IOException("Enter a Yandex Disk OAuth token or browser session cookies.");
        var jar = new CookieContainer();
        ImportTakefileSession(jar, YandexOrigin, secret, "yandex.com");
        var (_, html) = await ReadScopedMemberPage(YandexOrigin, new Uri(YandexOrigin, "client/disk"), jar, token, siteName: "Yandex Disk");
        if (!Regex.IsMatch(html, @"""uid""\s*:\s*""?[1-9][0-9]+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            throw new IOException("Yandex Disk did not confirm the browser session.");
        account.EngineStatus = "Browser session";
    }

    private static bool IsYandexBrowserDelivery(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (address.Host.StartsWith("downloader.", StringComparison.Ordinal) &&
            (IsHost(address, "disk.yandex.net") || IsHost(address, "disk.yandex.ru") || IsHost(address, "disk.yandex.com")) ||
            address.Host.StartsWith("downloader-", StringComparison.Ordinal) && IsHost(address, "disk.yandex.net"));

    private async Task<(DownloadFile File, Uri Delivery)> ReadYandexBrowserDownload(Uri page, string destination, CancellationToken token)
    {
        if (RequestBrowserLink == null) throw new IOException("Open Yandex Disk and use its download action.");
        var (delivery, _) = await RequestBrowserLink(page, token);
        token.ThrowIfCancellationRequested();
        if (!IsYandexBrowserDelivery(delivery)) throw new IOException("Paste the download link supplied by Yandex Disk.");
        var package = await DiscoverHttpAttachment(page, delivery, destination, token, IsYandexBrowserDelivery,
            getOnUnsupportedHead: true);
        if (package?.Files.SingleOrDefault() is not { } file || file.Size is not > 0)
            throw new IOException("Yandex Disk did not return an attachment with a known size.");
        return (file, delivery);
    }

    private static DownloadFile BindYandexBrowserDownload(DownloadFile file, Uri page, Uri delivery,
        YandexDiskSharedFile share)
    {
        file.Url = page;
        file.RequiresAccount = share.AccountName != null;
        file.YandexDiskShare = share with { UseBrowser = true, ProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri) };
        file.HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0);
        return file;
    }

    private async Task<Package> DiscoverYandexBrowserDownload(Uri page, string destination, YandexDiskSharedFile share,
        SavedAccount account, CancellationToken token)
    {
        if (RequestBrowserLink == null) return null;
        var (file, delivery) = await ReadYandexBrowserDownload(page, destination, token);
        var package = new Package { Source = page, Destination = destination, Name = file.Name, Account = account };
        package.Files.Add(BindYandexBrowserDownload(file, page, delivery, share));
        return package;
    }

    private async Task<Package> DiscoverYandexDisk(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsYandexDiskHost(source) || account != null && account is not { Enabled: true, Provider: YandexDisk }) return null;
        string oauth = YandexToken(account);
        if (!TryYandexDiskShare(source, out var share))
        {
            if (account == null || !TryYandexPrivatePath(source, out string path)) return null;
            share = new YandexDiskSharedFile(null, path, account.Name);
            if (oauth == null)
                return await DiscoverYandexBrowserDownload(source, destination, share, account, token);
        }
        else if (oauth != null) share = share with { AccountName = account.Name };
        Dictionary<string, object> root;
        try { root = await ReadYandexDiskApi(YandexDiskApi(share, 0), oauth, token); }
        catch (YandexDownloadAuthorizationRequired) when (RequestBrowserLink != null)
        {
            return await DiscoverYandexBrowserDownload(source, destination,
                share with { AccountName = account?.Name }, account, token);
        }
        string name = Get(root, "name");
        if (name == "disk" && share.PublicKey == null && share.Path == null) name = "Yandex Disk";
        if (!IsYandexDiskName(name)) throw new InvalidDataException("Yandex Disk returned an invalid share name.");
        var package = new Package { Source = source, Destination = destination, Name = name, Account = account };
        switch (Get(root, "type"))
        {
            case "file":
                package.Files.Add(CreateYandexDiskFile(source, share, root, name, null));
                break;
            case "dir":
                var folders = new Queue<(YandexDiskSharedFile Share, string RelativeFolder)>();
                await ReadYandexDiskFolder(package, share, null, root, folders, oauth, token);
                while (folders.Count > 0)
                {
                    var folder = folders.Dequeue();
                    var directory = await ReadYandexDiskApi(YandexDiskApi(folder.Share, 0), oauth, token);
                    await ReadYandexDiskFolder(package, folder.Share, folder.RelativeFolder, directory, folders, oauth, token);
                }
                break;
            default:
                throw new InvalidDataException("Yandex Disk did not return a public file or folder.");
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedYandexDiskFile(DownloadFile file, Uri packageSource,
        SavedAccount account, CancellationToken token)
    {
        var properties = ReadQueuedProperties(file);
        if (account != null && account is not { Enabled: true, Provider: YandexDisk } || file.FileAccount?.Matches(account) == false)
            return null;
        string oauth = YandexToken(account);
        if (file.RequiresAccount && account == null || file.YandexDiskShare?.AccountName is { } bound &&
            !string.Equals(bound, account?.Name, StringComparison.OrdinalIgnoreCase)) return null;

        string legacyHash = Get(properties, "hash_main");
        var hashPage = legacyHash is { Length: > 0 and <= 8192 }
            ? new Uri(YandexOrigin, "public?hash=" + Uri.EscapeDataString(legacyHash)) : null;
        bool IsDiskSource(Uri address) => TryYandexDiskShare(address, out _) ||
            account != null && TryYandexPrivatePath(address, out string privatePath) && privatePath != null;
        var sources = ReadQueuedStreamPages(file, packageSource, IsDiskSource)
            .Append(DirectHttpAddress(Get(properties, "mainlink"))).Append(hashPage).Where(IsDiskSource);
        Uri source = null;
        var share = file.YandexDiskShare;
        foreach (var original in sources)
        {
            if (TryYandexDiskShare(original, out var publicShare))
            {
                if (share != null && (share.PublicKey != publicShare.PublicKey ||
                    share.Path != null && publicShare.Path != null && share.Path != publicShare.Path))
                {
                    if (file.YandexDiskShare == null) return null;
                    continue;
                }
                if (source != null && publicShare.Path == null) continue;
                source = original;
                share ??= publicShare;
                if (share.PublicKey != null && share.Path == null && publicShare.Path != null)
                    share = share with { Path = publicShare.Path };
            }
            else if (TryYandexPrivatePath(original, out string path) && path != null)
            {
                if (share != null && (share.PublicKey != null || share.Path != path))
                {
                    if (file.YandexDiskShare == null) return null;
                    continue;
                }
                source = original;
                share ??= new YandexDiskSharedFile(null, path, account.Name);
            }
        }
        if (source == null || share == null || share.PublicKey == null && account == null) return null;
        if (share.PublicKey != null && oauth != null) share = share with { AccountName = account.Name };
        bool useBrowser = share.UseBrowser || share.PublicKey == null && oauth == null ||
            properties?.ContainsKey("password_token") == true || SavedHttpFlag(properties, "meta_read_only");
        if (useBrowser)
        {
            if (RequestBrowserLink == null || file.Size is not > 0 || file.HasEstimatedSize) return null;
            var candidateFile = new DownloadFile
            {
                Url = source, Name = file.Name, Size = file.Size, Category = file.Category,
                RelativeFolder = file.RelativeFolder, Checksum = QueuedChecksum(file, properties),
                RequiresAccount = account != null, YandexDiskShare = share with
                {
                    AccountName = account?.Name, UseBrowser = true, ProtectedDelivery = share.ProtectedDelivery
                },
                HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0)
            };
            return candidateFile;
        }
        var resource = await ReadYandexDiskApi(YandexDiskApi(share, 0), oauth, token);
        string name = Get(resource, "name");
        string savedName = Get(properties, "plain_filename") ?? file.Name;
        if (Get(resource, "type") != "file" || !IsYandexDiskName(name) ||
            !string.Equals(FileNames.Safe(savedName ?? ""), FileNames.Safe(name), StringComparison.OrdinalIgnoreCase))
            return null;
        var candidate = CreateYandexDiskFile(source, share, resource, name, file.RelativeFolder);
        string checksum = QueuedChecksum(file, properties);
        if (checksum?.Length == 32 && QueuedHexDigest(Get(resource, "md5"), 32) is { } md5)
            candidate.Checksum = md5;
        return RestoreIdentifiedQueuedFile(file, candidate, checksum);
    }

    private async Task ReadYandexDiskFolder(Package package, YandexDiskSharedFile share, string folder,
        Dictionary<string, object> directory, Queue<(YandexDiskSharedFile Share, string RelativeFolder)> folders,
        string oauth, CancellationToken token)
    {
        long offset = 0;
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var page = Map(directory, "_embedded");
            if (Get(directory, "type") != "dir" || Number(page, "offset") != offset ||
                Number(page, "total") is not long total ||
                !page.TryGetValue("items", out object value) || value is not IList entries ||
                entries.Count > total - offset || entries.Count == 0 && offset != total)
                throw new InvalidDataException("Yandex Disk returned an incomplete folder listing.");

            foreach (object entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var child = entry as Dictionary<string, object>;
                string name = Get(child, "name");
                if (!IsYandexDiskName(name) || !names.Add(name))
                    throw new InvalidDataException("Yandex Disk returned an invalid or duplicate folder entry.");
                var item = share with { Path = share.Path + "/" + name };
                switch (Get(child, "type"))
                {
                    case "dir":
                        folders.Enqueue((item, Path.Combine(folder ?? "", FileNames.Safe(name))));
                        break;
                    case "file":
                        package.Files.Add(CreateYandexDiskFile(package.Source, item, child, name, folder));
                        break;
                    default:
                        throw new InvalidDataException("Yandex Disk returned an unsupported folder entry.");
                }
            }

            offset += entries.Count;
            if (offset == total) return;
            directory = await ReadYandexDiskApi(YandexDiskApi(share, offset), oauth, token);
        }
    }

    private static DownloadFile CreateYandexDiskFile(Uri source, YandexDiskSharedFile share,
        Dictionary<string, object> node, string name, string folder)
    {
        string sha256 = Get(node, "sha256");
        string md5 = Get(node, "md5");
        return new DownloadFile
        {
            Name = name, Url = source, RelativeFolder = folder, Size = Number(node, "size"),
            Category = FileNames.Category(name), YandexDiskShare = share, RequiresAccount = share.AccountName != null,
            Checksum = sha256?.Length == 64 && sha256.All(Uri.IsHexDigit) ? sha256 :
                md5?.Length == 32 && md5.All(Uri.IsHexDigit) ? md5 : null
        };
    }

    internal async Task<DownloadFile> ResolveYandexAccountDownload(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var share = file.YandexDiskShare;
        if (share == null || !IsYandexDiskPath(share.Path) ||
            share.PublicKey != null && !IsYandexDiskPublicHash(share.PublicKey) &&
            (!Uri.TryCreate(share.PublicKey, UriKind.Absolute, out var publicLink) ||
             !TryYandexDiskShare(publicLink, out var normalized) || normalized.PublicKey != share.PublicKey))
            throw new InvalidDataException("The saved Yandex Disk share is invalid.");

        string oauth = share.AccountName != null && account is { Enabled: true, Provider: YandexDisk } &&
            string.Equals(account.Name, share.AccountName, StringComparison.OrdinalIgnoreCase) ? YandexToken(account) : null;
        if (share.UseBrowser)
        {
            if (share.AccountName != null && (account is not { Enabled: true, Provider: YandexDisk } ||
                !string.Equals(account.Name, share.AccountName, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Select the Yandex Disk account used to add this file.");
            if (!TryYandexDiskShare(file.Url, out _) && !TryYandexPrivatePath(file.Url, out _))
                throw new IOException("The saved Yandex Disk page is invalid.");
            var cached = DirectHttpAddress(SavedAccount.ReadProtectedValue(share.ProtectedDelivery));
            DownloadFile selectedFile = null;
            if (IsYandexBrowserDelivery(cached))
            {
                var package = await DiscoverHttpAttachment(file.Url, cached, "", token, IsYandexBrowserDelivery,
                    getOnUnsupportedHead: true);
                selectedFile = package?.Files.SingleOrDefault();
            }
            if (selectedFile == null)
                (selectedFile, cached) = await ReadYandexBrowserDownload(file.Url, "", token);
            if (!string.Equals(selectedFile.Name, file.Name, StringComparison.OrdinalIgnoreCase) ||
                file.Size is not > 0 || selectedFile.Size != file.Size)
                throw new IOException("Select the original Yandex Disk file to continue the download.");
            share.ProtectedDelivery = SavedAccount.ProtectValue(cached.AbsoluteUri);
            return new DownloadFile
            {
                Url = cached, Name = file.Name, Size = file.Size, Checksum = file.Checksum,
                HttpPolicy = file.HttpPolicy
            };
        }
        if (oauth == null && (share.AccountName != null || share.PublicKey == null))
            throw new IOException("Select the Yandex Disk account used to add this file.");
        var result = await ReadYandexDiskApi(YandexDiskApi(share), oauth, token);
        if (Get(result, "method") != "GET" || result.TryGetValue("templated", out object templated) && templated is true ||
            !Uri.TryCreate(Get(result, "href"), UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttps || !IsDebridPublicLink(url))
            throw new InvalidDataException("Yandex Disk did not provide a secure download link.");
        return new DownloadFile { Url = url, Name = file.Name, Size = file.Size, Checksum = file.Checksum };
    }
}
