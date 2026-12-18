using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Premiumize = "premiumize.me";
    private static readonly Uri PremiumizeOrigin = new("https://www.premiumize.me/");

    private static bool IsPremiumizeId(string id) => !string.IsNullOrEmpty(id) &&
        id.All(character => character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_');

    private async Task<Package> DiscoverPremiumize(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (account?.Provider != Premiumize || !IsWeb(source) || source.Host is not (Premiumize or "www.premiumize.me") ||
            !source.IsDefaultPort || source.UserInfo.Length != 0)
            return null;

        if (source.AbsolutePath.TrimEnd('/') == "/transfers")
            return await DiscoverPremiumizeTransfers(source, destination, account, token);

        var query = HttpUtility.ParseQueryString(source.Query);
        bool folder = source.AbsolutePath == "/files";
        string id = query[folder ? "folder_id" : "id"];
        if (folder ? id != null && !IsPremiumizeId(id) : source.AbsolutePath != "/file" || !IsPremiumizeId(id))
            return null;

        var package = new Package { Source = source, Destination = destination, Account = account };
        if (folder)
            await ReadPremiumizeFolders(package, id, account, token);
        else
        {
            var item = await ReadPremiumize("item/details?id=" + Uri.EscapeDataString(id), account, token);
            var file = PremiumizeCloudFile(item, id, null);
            package.Name = file.Name;
            package.Files.Add(file);
        }
        foreach (var file in package.Files) file.PremiumizeAccountName = account.Name;
        if (package.Files.Count > 0) package.SetAccountStatus(AccountState.Connected);
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<Package> DiscoverPremiumizeTransfers(Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        var transfers = await ReadPremiumizeTransferList(account, token);

        var package = new Package
        {
            Name = "Premiumize Transfers", Source = source, Destination = destination, Account = account
        };
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (object transfer in transfers)
        {
            token.ThrowIfCancellationRequested();
            if (transfer is not Dictionary<string, object> entry || Get(entry, "status") is not ("finished" or "seeding"))
                continue;
            string fileId = Get(entry, "file_id");
            string folderId = Get(entry, "folder_id");
            int first = package.Files.Count;
            if (IsPremiumizeId(fileId))
            {
                if (files.Contains(fileId)) continue;
                var details = await ReadPremiumize("item/details?id=" + Uri.EscapeDataString(fileId), account, token);
                package.Files.Add(PremiumizeCloudFile(details, fileId, null));
            }
            else if (IsPremiumizeId(folderId) && folders.Add(folderId))
            {
                string name = Get(entry, "name") ?? folderId;
                await ReadPremiumizeFolders(package, folderId, account, token, FileNames.Safe(name));
            }
            for (int index = first; index < package.Files.Count;)
            {
                if (files.Add(package.Files[index].PremiumizeFileId)) index++;
                else package.Files.RemoveAt(index);
            }
        }
        if (package.Files.Count == 0)
            throw new InvalidDataException("No completed transfers are available in this Premiumize account's cloud.");
        package.SetAccountStatus(AccountState.Connected);
        return package;
    }

    private async Task<IList> ReadPremiumizeTransferList(SavedAccount account, CancellationToken token)
    {
        var metadata = await ReadPremiumize("transfer/list", account, token);
        if (!metadata.TryGetValue("transfers", out object value) || value is not IList transfers)
            throw new InvalidDataException("Premiumize did not return the transfer list.");
        return transfers;
    }

    private async Task ReadPremiumizeFolders(Package package, string root, SavedAccount account, CancellationToken token,
        string rootFolder = null)
    {
        var pending = new Queue<(string Id, string RelativeFolder)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue((root, rootFolder));
        while (pending.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            var (id, relativeFolder) = pending.Dequeue();
            if (!visited.Add(id ?? "")) continue;
            string request = id == null ? "folder/list" : "folder/list?id=" + Uri.EscapeDataString(id);
            var metadata = await ReadPremiumize(request, account, token);
            package.Name ??= Get(metadata, "name") ?? "Premiumize";
            if (!metadata.TryGetValue("content", out object content) || content is not IList children)
                throw new InvalidDataException("Premiumize did not return the folder contents.");
            foreach (object child in children)
            {
                if (child is not Dictionary<string, object> entry || Get(entry, "id") is not { } childId ||
                    !IsPremiumizeId(childId) || string.IsNullOrWhiteSpace(Get(entry, "name")))
                    throw new InvalidDataException("Premiumize returned an incomplete folder entry.");
                switch (Get(entry, "type"))
                {
                    case "folder":
                        pending.Enqueue((childId, Path.Combine(relativeFolder ?? "", FileNames.Safe(Get(entry, "name")))));
                        break;
                    case "file":
                        package.Files.Add(PremiumizeCloudFile(entry, childId, relativeFolder));
                        break;
                    default:
                        throw new InvalidDataException("Premiumize returned an unrecognized folder entry.");
                }
            }
        }
    }

    private static DownloadFile PremiumizeCloudFile(Dictionary<string, object> metadata, string id, string relativeFolder)
    {
        string name = Get(metadata, "name");
        if (Get(metadata, "id") != id || string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException("Premiumize did not return the selected file.");
        return new DownloadFile
        {
            Name = name, Url = new Uri(PremiumizeOrigin, "file?id=" + Uri.EscapeDataString(id)),
            Size = Number(metadata, "size"), Category = FileNames.Category(name), RelativeFolder = relativeFolder,
            PremiumizeFileId = id, RequiresAccount = true
        };
    }

    internal async Task<DownloadFile> ResolvePremiumizeDownload(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Premiumize } || file.FileAccount?.Matches(account) == false ||
            file.PremiumizeAccountName != null && !string.Equals(file.PremiumizeAccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a saved Premiumize account to download this cloud file.");
        if (!IsPremiumizeId(file.PremiumizeFileId))
            throw new InvalidDataException("The saved Premiumize file ID is invalid.");
        var metadata = await ReadPremiumize("item/details?id=" + Uri.EscapeDataString(file.PremiumizeFileId), account, token);
        var current = PremiumizeCloudFile(metadata, file.PremiumizeFileId, file.RelativeFolder);
        if (!Uri.TryCreate(Get(metadata, "link"), UriKind.Absolute, out var link) ||
            link.Scheme != Uri.UriSchemeHttps || link.UserInfo.Length != 0)
            throw new InvalidDataException("Premiumize did not provide a secure download address.");
        if (file.Size.HasValue && current.Size.HasValue && file.Size != current.Size)
            throw new InvalidDataException("The Premiumize file size changed. Find the file again before resuming.");
        current.Url = link;
        current.Name = file.Name;
        current.Size ??= file.Size;
        current.Checksum = file.Checksum;
        return current;
    }

    private async Task<DownloadFile> ResolveQueuedPremiumizeFile(DownloadFile file, Uri source,
        SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Premiumize } || file.FileAccount?.Matches(account) == false ||
            file.PremiumizeAccountName != null && !string.Equals(file.PremiumizeAccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var keys = ReadQueuedStreamPages(file, source, address => PremiumizeQueuedFileId(address) != null)
            .Select(PremiumizeQueuedFileId).Append(file.PremiumizeFileId).Where(IsPremiumizeId)
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (keys.Length > 1) return null;
        if (file.PremiumizeExternalFile || keys.Length == 0)
        {
            if (file.EngineHost == "premiumizemezeverafolder" || !IsPremiumizeExternalSource(file.Url)) return null;
            var external = new DownloadFile
            {
                Name = file.Name, Url = new UriBuilder(file.Url) { Fragment = "" }.Uri, Category = file.Category,
                Size = file.Size, HasEstimatedSize = file.HasEstimatedSize, PremiumizeExternalFile = true, RequiresAccount = true,
                Checksum = ReadQueuedChecksum(file), RelativeFolder = file.RelativeFolder,
                PremiumizeExternalPath = file.PremiumizeExternalPath, PremiumizeAccountName = account.Name
            };
            BindFileToAccount(external, account);
            return external;
        }
        string id = keys[0];
        var metadata = await ReadPremiumize("item/details?id=" + Uri.EscapeDataString(id), account, token);
        var candidate = PremiumizeCloudFile(metadata, id, file.RelativeFolder);
        candidate.PremiumizeAccountName = account.Name;
        BindFileToAccount(candidate, account);
        return RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file));
    }

    private static string PremiumizeQueuedFileId(Uri source) =>
        IsPostVideoAddress(source, Premiumize) && source.Host is (Premiumize or "www.premiumize.me") &&
        source.AbsolutePath == "/file" && HttpUtility.ParseQueryString(source.Query)["id"] is { Length: <= 128 } id &&
        IsPremiumizeId(id) ? id : null;

    private static bool IsPremiumizeExternalSource(Uri uri) =>
        IsWeb(uri) && uri.IsDefaultPort && uri.UserInfo.Length == 0 && !IsHost(uri, Premiumize) &&
        !uri.IsLoopback && uri.HostNameType == UriHostNameType.Dns && uri.Host.Contains('.');

    internal async Task<IReadOnlyList<Package>> DiscoverViaPremiumize(Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account?.Provider != Premiumize || string.IsNullOrWhiteSpace(account.Name))
            throw new InvalidDataException("Choose a saved Premiumize account.");
        if (await DiscoverPremiumize(source, destination, account, token) is { } cloud)
        {
            foreach (var file in cloud.Files) file.PremiumizeAccountName = account.Name;
            return new[] { cloud };
        }
        if (!IsPremiumizeExternalSource(source))
            throw new InvalidDataException("Enter a public HTTP or HTTPS download link for Premiumize.");
        source = new UriBuilder(source) { Fragment = "" }.Uri;
        var entries = await ReadPremiumizeExternalFiles(source, account, token);
        var package = new Package { Name = source.Host, Source = source, Destination = destination, Account = account };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (object item in entries)
        {
            token.ThrowIfCancellationRequested();
            if (item is not Dictionary<string, object> entry)
                throw new InvalidDataException("Premiumize returned an invalid external file.");
            string path = Get(entry, "path");
            string[] parts = path?.Split('/');
            if (parts == null || parts.Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".." ||
                part.Contains('\\') || part.Any(char.IsControl)) || !seen.Add(path) ||
                !TryPremiumizeAddress(entry, out Uri target) || Number(entry, "size") is not long size)
                throw new InvalidDataException("Premiumize returned an incomplete or duplicate external file.");
            string name = parts.Last();
            package.Files.Add(new DownloadFile
            {
                Name = name, Url = source, Category = FileNames.Category(name), Size = size, RequiresAccount = true,
                RelativeFolder = parts.Length > 1 ? Path.Combine(parts.Take(parts.Length - 1).Select(FileNames.Safe).ToArray()) : null,
                PremiumizeExternalFile = true, PremiumizeExternalPath = path, PremiumizeAccountName = account.Name,
                PremiumizePreparedDownload = target
            });
        }
        if (package.Files.Count == 1) package.Name = package.Files[0].Name;
        package.SetAccountStatus(AccountState.Connected);
        return new[] { package };
    }

    internal async Task<IReadOnlyList<Package>> QueuePremiumizeTransfer(Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account?.Provider != Premiumize || string.IsNullOrWhiteSpace(account.Name))
            throw new InvalidDataException("Choose a saved Premiumize account.");
        if (!source.IsFile && !IsPremiumizeExternalSource(source) && !(source.Scheme == "magnet" &&
            source.OriginalString.StartsWith("magnet:?xt=", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Enter a public download URL or a magnet link for the Premiumize cloud.");
        if (IsWeb(source)) source = new UriBuilder(source) { Fragment = "" }.Uri;
        using var body = source.IsFile ? CreateCloudUpload(source.LocalPath, "src") : PremiumizeSourceBody(source);
        var result = await ReadPremiumize("transfer/create", account, token, body);
        if (!IsPremiumizeId(Get(result, "id")))
            throw new InvalidDataException("Premiumize did not assign an ID to this cloud transfer.");
        string name = Get(result, "name");
        if (string.IsNullOrWhiteSpace(name)) name = source.IsFile ? Path.GetFileName(source.LocalPath) : "Premiumize transfer";
        var package = new Package { Name = name, Source = source, Destination = destination, Account = account };
        package.Files.Add(new DownloadFile
        {
            Name = name, Url = source, RequiresAccount = true, PremiumizeAccountName = account.Name,
            PremiumizeTransferId = Get(result, "id")
        });
        package.SetAccountStatus(AccountState.Connected);
        return new[] { package };
    }

    private static HttpContent PremiumizeSourceBody(Uri source) =>
        new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("src", source.AbsoluteUri) });

    private static MultipartFormDataContent CreateCloudUpload(string path, string field)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".nzb" or ".torrent"))
            throw new InvalidDataException("Choose an NZB or torrent file.");
        var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var upload = new MultipartFormDataContent();
        try
        {
            if (input.Length == 0) throw new InvalidDataException("The selected transfer file is empty.");
            var file = new StreamContent(input);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            upload.Add(file, field, Path.GetFileName(path));
            return upload;
        }
        catch
        {
            upload.Dispose();
            input.Dispose();
            throw;
        }
    }

    internal async Task<CloudTransferResult[]> PollPremiumizeTransfers(string[] ids, SavedAccount account,
        CancellationToken token)
    {
        var transfers = await ReadPremiumizeTransferList(account, token);
        var entries = transfers.OfType<Dictionary<string, object>>().Where(item => IsPremiumizeId(Get(item, "id")))
            .ToLookup(item => Get(item, "id"), StringComparer.Ordinal);
        var results = new List<CloudTransferResult>();
        foreach (string id in ids.Distinct(StringComparer.Ordinal))
        {
            var entry = entries[id].FirstOrDefault();
            string state = Get(entry, "status");
            if (state is "queued" or "running" || entry == null) continue;
            if (state is not ("finished" or "seeding"))
            {
                results.Add(new CloudTransferResult(id, "Check the status of this transfer in Premiumize.", null));
                continue;
            }
            var package = new Package { Name = Get(entry, "name") };
            string file = Get(entry, "file_id");
            string folder = Get(entry, "folder_id");
            if (IsPremiumizeId(file))
            {
                var details = await ReadPremiumize("item/details?id=" + Uri.EscapeDataString(file), account, token);
                package.Files.Add(PremiumizeCloudFile(details, file, null));
            }
            else if (IsPremiumizeId(folder))
                await ReadPremiumizeFolders(package, folder, account, token);
            if (package.Files.Count == 0)
            {
                results.Add(new CloudTransferResult(id, "Premiumize completed this transfer without any local cloud files.", null));
                continue;
            }
            foreach (var item in package.Files) item.PremiumizeAccountName = account.Name;
            results.Add(new CloudTransferResult(id, null, package.Files.GroupBy(item => item.PremiumizeFileId).Select(group => group.First()).ToArray()));
        }
        return results.ToArray();
    }

    private async Task<IList> ReadPremiumizeExternalFiles(Uri source, SavedAccount account, CancellationToken token)
    {
        using var body = PremiumizeSourceBody(source);
        var metadata = await ReadPremiumize("transfer/directdl", account, token, body);
        if (!metadata.TryGetValue("content", out object value) || value is not IList content || content.Count == 0)
            throw new InvalidDataException("Premiumize did not return files for the external link.");
        return content;
    }

    private static bool TryPremiumizeAddress(Dictionary<string, object> entry, out Uri target) =>
        Uri.TryCreate(Get(entry, "link"), UriKind.Absolute, out target) &&
        target.Scheme == Uri.UriSchemeHttps && target.UserInfo.Length == 0;

    internal async Task<DownloadFile> ResolvePremiumizeExternalDownload(DownloadFile file, SavedAccount account,
        CancellationToken token)
    {
        if (account?.Provider != Premiumize || !IsPremiumizeExternalSource(file.Url) ||
            file.PremiumizeAccountName != null && !string.Equals(file.PremiumizeAccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("This external link requires a saved Premiumize account and a public web address.");

        if (file.PremiumizePreparedDownload is { Scheme: "https", UserInfo.Length: 0 } prepared && file.Size is long preparedSize)
            return PremiumizeExternalTarget(file, prepared, preparedSize);
        var content = await ReadPremiumizeExternalFiles(file.Url, account, token);
        var matches = content.OfType<Dictionary<string, object>>().Where(item =>
        {
            string path = Get(item, "path");
            return file.PremiumizeExternalPath != null ? path == file.PremiumizeExternalPath :
                content.Count == 1 || path?.Split('/').Last() == file.Name;
        }).Take(2).ToArray();
        if (matches.Length != 1 || Number(matches[0], "size") is not long size ||
            file.Size.HasValue && !file.HasEstimatedSize && file.Size != size ||
            !TryPremiumizeAddress(matches[0], out Uri target))
            throw new InvalidDataException("Premiumize did not return a matching file with a secure download address.");
        return PremiumizeExternalTarget(file, target, size);
    }

    private static DownloadFile PremiumizeExternalTarget(DownloadFile file, Uri target, long size) =>
        new()
        {
            Name = file.Name, Url = target, Category = file.Category, Size = size, Checksum = file.Checksum,
            PremiumizeExternalFile = true
        };

    private async Task<HttpResponseMessage> OpenPremiumizeExternal(Uri address, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, uri) =>
        {
            if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0)
                throw new InvalidDataException("Premiumize returned an insecure download address.");
            setRange(request, uri);
        });
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
        {
            using (response) throw new PremiumizeDownloadExpiredException((int)response.StatusCode);
        }
        return response;
    }

    private async Task CheckPremiumizeAccount(SavedAccount account, CancellationToken token)
    {
        var metadata = await ReadPremiumize("account/info", account, token);
        if (string.IsNullOrWhiteSpace(Get(metadata, "customer_id")))
            throw new InvalidDataException("Premiumize did not return an account profile.");

        string plan = Number(metadata, "premium_until") > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? "Premium" : "Free account";
        account.EngineStatus = double.TryParse(Get(metadata, "limit_used"), NumberStyles.Float, CultureInfo.InvariantCulture, out double used) &&
            used is >= 0 and <= 1 ? $"{plan} · {used:P0} fair use used" : plan;
        account.EngineTraffic = null;
        account.EngineUnlimitedTraffic = false;
    }

    private async Task<Dictionary<string, object>> ReadPremiumize(string path, SavedAccount account, CancellationToken token,
        HttpContent body = null)
    {
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidDataException("Enter the Premiumize API key in account settings.");
        var json = await ReadAccountApi(new Uri(PremiumizeOrigin, "api/" + path), secret, token, body);
        if (Get(json, "status") != "success")
            throw new InvalidDataException("Premiumize rejected the API request. Check your account access or the file link.");
        return json;
    }
}

internal sealed class PremiumizeDownloadExpiredException(int status)
    : IOException($"The Premiumize download address was rejected (HTTP {status}).");
