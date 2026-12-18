using System.Collections;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Pixeldrain = "pixeldrain.com";
    private static readonly Uri PixeldrainOrigin = new("https://pixeldrain.com/api/");

    private static bool IsPixeldrainId(string id) =>
        id.Length >= 2 && id.All(character => character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_');

    internal static bool IsPixeldrainLink(Uri source) =>
        source != null && IsWeb(source) && source.IsDefaultPort && source.UserInfo.Length == 0 && source.Fragment.Length == 0 &&
        source.Host is Pixeldrain or "www.pixeldrain.com" or "pixeldra.in" or "www.pixeldra.in";

    private static bool IsPixeldrainDownload(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps && url.Host == Pixeldrain && url.IsDefaultPort &&
        (url.AbsolutePath.StartsWith("/api/file/", StringComparison.Ordinal) &&
         IsPixeldrainId(url.AbsolutePath.Substring("/api/file/".Length)) ||
         url.Query == "?attach" && url.AbsolutePath.StartsWith("/api/filesystem/", StringComparison.Ordinal));

    private async Task<Package> DiscoverPixeldrain(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPixeldrainLink(source)) return null;

        string filesystem = PixeldrainFilesystemPath(source);
        if (filesystem != null)
        {
            if (IsPersonalPixeldrainPath(filesystem) && account?.Provider != Pixeldrain) return null;
            return await DiscoverPixeldrainFilesystem(source, destination, account, filesystem, token);
        }
        if (source.Query is not ("" or "?download")) return null;

        string[] segments = source.AbsolutePath.Trim('/').Split('/');
        string id = segments.Last();
        if (!IsPixeldrainId(id)) return null;
        string route = string.Join("/", segments.Take(segments.Length - 1));
        string resource = route switch
        {
            "" or "u" or "api/file" => "file/" + id + "/info",
            "l" or "api/list" => "list/" + id,
            _ => null
        };
        if (resource == null) return null;

        var metadata = await GetPixeldrainJson(resource, account, token);
        bool list = resource.StartsWith("list/", StringComparison.Ordinal);
        IList files = new[] { metadata };
        if (list)
        {
            if (!metadata.TryGetValue("files", out object entries) || entries is not IList items ||
                Number(metadata, "file_count") is long count && count != items.Count)
                return null;
            files = items;
        }
        var package = new Package
        {
            Source = source, Destination = destination, Account = account,
            Name = Get(metadata, list ? "title" : "name") ?? id
        };
        foreach (object item in files)
        {
            if (item is not Dictionary<string, object> entry) continue;
            string fileId = Get(entry, "id") ?? "";
            string name = Get(entry, "name");
            if (!IsPixeldrainId(fileId) || (!list && fileId != id) || string.IsNullOrWhiteSpace(name) ||
                !string.IsNullOrEmpty(Get(entry, "availability")) ||
                entry.TryGetValue("can_download", out object allowed) && allowed is false)
                continue;

            string hash = Get(entry, "hash_sha256");
            package.Files.Add(new DownloadFile
            {
                Name = name, Url = new Uri(PixeldrainOrigin, "file/" + fileId + "?download"),
                Category = FileNames.Category(name), Size = Number(entry, "size"),
                Checksum = hash?.Length == 64 && hash.All(Uri.IsHexDigit) ? hash : null,
                PixeldrainAccountName = account?.Provider == Pixeldrain ? account.Name : null
            });
        }
        return package.Files.Count > 0 ? package : null;
    }

    internal async Task<DownloadFile> ResolveQueuedPixeldrainFile(DownloadFile queued, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (queued.EngineLink == null || queued.EngineHost != Pixeldrain || !IsPixeldrainLink(queued.Url) ||
            !CanUsePixeldrainAccount(queued, account))
            return null;

        string checksum = ReadQueuedChecksum(queued);
        if (PixeldrainFilesystemPath(queued.Url) is { } filesystem)
            return await ResolveQueuedPixeldrainNode(queued, destination, account, filesystem, checksum, token);

        string[] path = queued.Url.AbsolutePath.Trim('/').Split('/');
        if (!IsPixeldrainId(path.Last())) return null;
        bool listPage = path.Length == 2 && path[0] == "l";
        bool listApi = path.Length == 3 && path[0] == "api" && path[1] == "list";
        if (listPage || listApi)
            return await ResolveQueuedPixeldrainListFile(queued, destination, account, checksum, token);

        bool filePage = path.Length == 1 || path.Length == 2 && path[0] == "u";
        bool fileApi = path.Length == 3 && path[0] == "api" && path[1] == "file";
        if (!filePage && !fileApi) return null;

        var package = await DiscoverPixeldrain(queued.Url, destination, account, token);
        if (package?.Files.Count != 1) return null;
        var candidate = package.Files[0];
        if (!IsPixeldrainDownload(candidate.Url) || candidate.Url.AbsolutePath != "/api/file/" + path.Last())
            return null;

        candidate.RequiresAccount = queued.RequiresAccount;
        return RestoreIdentifiedQueuedFile(queued, candidate, checksum);
    }

    private async Task<DownloadFile> ResolveQueuedPixeldrainListFile(DownloadFile queued, string destination,
        SavedAccount account, string checksum, CancellationToken token)
    {
        if (queued.HasEstimatedSize || !queued.Size.HasValue || checksum?.Length != 64 || !checksum.All(Uri.IsHexDigit))
            return null;

        var list = await DiscoverPixeldrain(queued.Url, destination, account, token);
        if (list == null) return null;
        var checkedIds = new HashSet<Uri>();
        DownloadFile matched = null;
        foreach (var listed in list.Files)
        {
            if ((listed.Size.HasValue && listed.Size != queued.Size) || !checkedIds.Add(listed.Url))
                continue;
            var candidate = listed;
            if (candidate.Checksum == null || !candidate.Size.HasValue)
            {
                var details = await DiscoverPixeldrain(listed.Url, destination, account, token);
                candidate = details?.Files.SingleOrDefault();
            }
            if (!MatchesQueuedMetadata(queued, candidate, checksum)) continue;
            if (matched != null) return null;
            matched = candidate;
        }
        if (matched != null) matched.RequiresAccount = queued.RequiresAccount;
        return matched;
    }

    private async Task CheckPixeldrainAccount(SavedAccount account, CancellationToken token)
    {
        var profile = await GetPixeldrainJson("user", account, token);
        if (string.IsNullOrWhiteSpace(Get(profile, "username")))
            throw new InvalidDataException("Pixeldrain did not return an account profile.");

        var subscription = Map(profile, "subscription");
        long? customCap = Number(profile, "monthly_transfer_cap");
        long? cap = customCap is > 0 ? customCap : Number(subscription, "monthly_transfer_cap");
        long? used = Number(profile, "monthly_transfer_used");
        account.EngineStatus = Get(subscription, "name");
        account.EngineTraffic = cap is > 0 && used is >= 0 ? Math.Max(0, cap.Value - used.Value) : null;
        account.EngineUnlimitedTraffic = false;
    }

    private async Task<Dictionary<string, object>> GetPixeldrainJson(string path, SavedAccount account, CancellationToken token)
    {
        string secret = account?.Provider == Pixeldrain ? account.Secret() : null;
        using var response = await GetFollowing(new Uri(PixeldrainOrigin, path), token,
            (request, uri) => SetPixeldrainAuthorization(request, uri, secret));
        response.EnsureSuccessStatusCode();
        return Parse(await ReadText(response.Content, token)) ??
            throw new InvalidDataException("Pixeldrain did not return metadata.");
    }

    private static bool CanUsePixeldrainAccount(DownloadFile file, SavedAccount account)
    {
        if (account?.Provider != Pixeldrain)
            return !file.RequiresAccount && (account == null || file.PixeldrainAccountName == null);
        return account.Enabled && (file.PixeldrainAccountName == null ||
            string.Equals(file.PixeldrainAccountName, account.Name, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<HttpResponseMessage> OpenPixeldrain(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> setRange, Func<HttpResponseMessage, HttpResponseMessage> observe,
        Action<AccountTransferStatus> status, CancellationToken token)
    {
        if (!CanUsePixeldrainAccount(file, account))
            throw new IOException("Select the saved Pixeldrain account for this file.");
        string secret = account?.Provider == Pixeldrain ? account.Secret() : null;
        var response = observe(await GetFollowing(file.Url, token, (request, uri) =>
        {
            setRange(request, uri);
            SetPixeldrainAuthorization(request, uri, secret);
        }));
        if (!string.IsNullOrEmpty(secret))
            status(response.IsSuccessStatusCode ? new AccountTransferStatus(AccountState.Connected) :
                new AccountTransferStatus(AccountState.Attention, DescribeAccountResponse(response)));
        return response;
    }

    private static void SetPixeldrainAuthorization(HttpRequestMessage request, Uri uri, string secret)
    {
        if (!string.IsNullOrEmpty(secret) && uri.Scheme == Uri.UriSchemeHttps && uri.Host == Pixeldrain && uri.IsDefaultPort)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
    }
}
