using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Alfafile = "alfafile.net";
    private static readonly Uri AlfafileApi = new("https://alfafile.net/api/v1/");
    private static readonly Regex AlfafilePath = new(
        @"\A/(?<kind>file|folder)/(?<id>[A-Za-z0-9]{1,64})(?:/[^/]+)?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex AlfafileId = new(@"\A[A-Za-z0-9]{1,64}\z", RegexOptions.CultureInvariant);
    private readonly ConditionalWeakTable<SavedAccount, AlfafileSession> alfafileSessions = new();

    private sealed class AlfafileSession
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal string Username;
        internal string ProtectedPassword;
        internal string Token;
    }

    private sealed class AlfafileUnauthorized : IOException
    {
        internal AlfafileUnauthorized() : base("Alfafile rejected the account or session.") { }
    }

    private static bool IsAlfafileAccount(SavedAccount account) => account?.Provider == Alfafile && account.Enabled &&
        !string.IsNullOrWhiteSpace(account.Name) && !string.IsNullOrWhiteSpace(account.ProtectedSecret);

    private static (string Kind, string Id) AlfafileSelection(Uri source)
    {
        if (source is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } ||
            !IsWeb(source) || source.Host is not (Alfafile or "www.alfafile.net")) return default;
        var path = AlfafilePath.Match(source.AbsolutePath);
        return path.Success ? (path.Groups["kind"].Value, path.Groups["id"].Value) : default;
    }

    private async Task<Dictionary<string, object>> ReadAlfafileApi(string method, CancellationToken token,
        params (string Key, string Value)[] fields)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(AlfafileApi, method));
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = new FormUrlEncodedContent(fields.Select(field => new KeyValuePair<string, string>(field.Key, field.Value)));
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new AlfafileUnauthorized();
        if (response.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException("Alfafile could not find this item.");
        if (!response.IsSuccessStatusCode) throw new IOException($"Alfafile returned HTTP {(int)response.StatusCode}.");
        var result = Parse(await ReadText(response.Content, token));
        long? status = Number(result, "status");
        if (status == 401) throw new AlfafileUnauthorized();
        if (status == 404) throw new FileNotFoundException("Alfafile could not find this item.");
        if (status != 200) throw new IOException($"Alfafile did not complete the request (status {status?.ToString() ?? "unknown"}).");
        return Map(result, "response") ?? throw new InvalidDataException("Alfafile returned an empty response.");
    }

    private async Task<(string Token, Dictionary<string, object> User)> AlfafileLogin(SavedAccount account,
        CancellationToken token, string rejectedToken = null, bool check = false)
    {
        var session = alfafileSessions.GetValue(account, _ => new AlfafileSession());
        await session.Gate.WaitAsync(token);
        try
        {
            string name = account.Name;
            string protectedPassword = account.ProtectedSecret;
            if (session.Username == name && session.ProtectedPassword == protectedPassword &&
                session.Token is { } current && current != rejectedToken)
            {
                if (!check) return (current, null);
                try
                {
                    var info = await ReadAlfafileApi("user/info", token, ("token", current));
                    return (current, Map(info, "user"));
                }
                catch (AlfafileUnauthorized) { }
            }

            session.Token = null;
            var reply = await ReadAlfafileApi("user/login", token,
                ("login", name), ("password", SavedAccount.ReadProtectedValue(protectedPassword)));
            string accessToken = Get(reply, "token");
            if (accessToken is not { Length: > 0 and <= 512 } || !HttpToken68.IsMatch(accessToken))
                throw new InvalidDataException("Alfafile did not return a valid session token.");
            session.Username = name;
            session.ProtectedPassword = protectedPassword;
            session.Token = accessToken;
            return (accessToken, Map(reply, "user"));
        }
        finally { session.Gate.Release(); }
    }

    private async Task<Dictionary<string, object>> ReadAlfafile(SavedAccount account, string method,
        CancellationToken token, params (string Key, string Value)[] fields)
    {
        var (accessToken, _) = await AlfafileLogin(account, token);
        try { return await ReadAlfafileApi(method, token, fields.Append(("token", accessToken)).ToArray()); }
        catch (AlfafileUnauthorized)
        {
            var (renewed, _) = await AlfafileLogin(account, token, rejectedToken: accessToken);
            return await ReadAlfafileApi(method, token, fields.Append(("token", renewed)).ToArray());
        }
    }

    private async Task CheckAlfafileAccount(SavedAccount account, CancellationToken token)
    {
        var (_, user) = await AlfafileLogin(account, token, check: true);
        if (string.IsNullOrWhiteSpace(Get(user, "email"))) throw new IOException("Alfafile did not identify the signed-in account.");
        account.EngineStatus = SavedHttpFlag(user, "is_premium") ? "Premium account" : "Free account";
        account.EngineTraffic = Number(Map(user, "traffic"), "left");
        account.EngineUnlimitedTraffic = false;
    }

    private static DownloadFile AlfafileEntry(Dictionary<string, object> record, string account, string relative = null)
    {
        string id = Get(record, "file_id");
        string name = Get(record, "name");
        if (id == null || !AlfafileId.IsMatch(id) || string.IsNullOrWhiteSpace(name)) return null;
        name = FileNames.Safe(name);
        string digest = Get(record, "hash");
        return new DownloadFile
        {
            Url = new Uri("https://alfafile.net/file/" + id), Name = name, Category = FileNames.Category(name),
            Size = Number(record, "size") is long size && size >= 0 ? size : null, RelativeFolder = relative,
            Checksum = digest is { Length: 32 } && digest.All(Uri.IsHexDigit) ? digest : null,
            RequiresAccount = true, AlfafileAccountName = account,
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
        };
    }

    private async Task<DownloadFile> ReadAlfafileEntry(SavedAccount account, string id, CancellationToken token)
    {
        var value = Map(await ReadAlfafile(account, "file/info", token, ("file_id", id)), "file");
        return Get(value, "file_id") == id ? AlfafileEntry(value, account.Name) : null;
    }

    private static IEnumerable<Dictionary<string, object>> AlfafileRows(Dictionary<string, object> folder, string key) =>
        folder.TryGetValue(key, out var data) && data is IList values ? values.OfType<Dictionary<string, object>>() :
            Enumerable.Empty<Dictionary<string, object>>();

    private async Task<Package> DiscoverAlfafile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var (kind, id) = AlfafileSelection(source);
        if (id == null || !IsAlfafileAccount(account)) return null;
        var package = new Package
        {
            Source = new Uri("https://alfafile.net/" + kind + "/" + id), Destination = destination,
            Name = "Alfafile", Account = account, UseSubfolder = kind == "folder"
        };
        if (kind == "file")
        {
            if (await ReadAlfafileEntry(account, id, token) is not { } file) return null;
            package.Name = file.Name;
            package.Files.Add(file);
            return package;
        }

        var folders = new Queue<(string Id, string Relative)>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { id };
        folders.Enqueue((id, ""));
        while (folders.Count > 0)
        {
            var (folderId, relative) = folders.Dequeue();
            var listed = new HashSet<string>(StringComparer.Ordinal);
            long? totalFiles = null;
            const int pageSize = 500;
            for (int pageNumber = 1; ; pageNumber++)
            {
                var reply = await ReadAlfafile(account, "folder/content", token, ("folder_id", folderId),
                    ("page", pageNumber.ToString(CultureInfo.InvariantCulture)), ("per_page", pageSize.ToString(CultureInfo.InvariantCulture)));
                var folder = Map(reply, "folder");
                if (Get(folder, "folder_id") != folderId) throw new InvalidDataException("Alfafile returned a different folder.");
                if (folderId == id && pageNumber == 1 && Get(folder, "name") is { Length: > 0 } folderName)
                    package.Name = FileNames.Safe(folderName);
                foreach (var child in AlfafileRows(folder, "folders"))
                {
                    string childId = Get(child, "folder_id");
                    if (childId != null && AlfafileId.IsMatch(childId) && visited.Add(childId))
                        folders.Enqueue((childId, Path.Combine(relative, FileNames.Safe(Get(child, "name") ?? childId))));
                }
                var rows = AlfafileRows(folder, "files").ToArray();
                int before = listed.Count;
                foreach (var row in rows)
                    if (AlfafileEntry(row, account.Name, relative) is { } file && listed.Add(AlfafileSelection(file.Url).Id))
                        package.Files.Add(file);
                if (Number(folder, "nb_files") is long count && count >= 0) totalFiles = count;
                if (rows.Length == 0 || (totalFiles.HasValue ? listed.Count >= totalFiles.Value : rows.Length < pageSize)) break;
                if (listed.Count == before) throw new InvalidDataException("Alfafile repeated a folder listing page.");
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenAlfafile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var (kind, id) = AlfafileSelection(file.Url);
        if (kind != "file" || !IsAlfafileAccount(account) ||
            !string.Equals(file.AlfafileAccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved Alfafile account to download this file.");
        var result = await ReadAlfafile(account, "file/download", token, ("file_id", id));
        if (!Uri.TryCreate(Get(result, "download_url"), UriKind.Absolute, out var delivery) || !IsWeb(delivery) ||
            !delivery.IsDefaultPort || delivery.UserInfo.Length != 0 || !IsHost(delivery, Alfafile))
            throw new InvalidDataException("Alfafile did not provide a download from its file service.");
        if (delivery.Scheme == "http") delivery = new UriBuilder(delivery) { Scheme = "https", Port = -1 }.Uri;
        var response = await GetFollowing(delivery, token, (request, uri) =>
        {
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !IsHost(uri, Alfafile))
                throw new InvalidDataException("Alfafile redirected outside its file service.");
            setRange(request, uri);
        });
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json") &&
            !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new IOException("Alfafile returned a page instead of the requested file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedAlfafile(DownloadFile file, Uri source, SavedAccount account, CancellationToken token)
    {
        var (kind, id) = AlfafileSelection(ReadQueuedAlfafileShare(file, source));
        if (kind != "file" || !IsAlfafileAccount(account) || file.FileAccount?.Matches(account) == false ||
            file.AlfafileAccountName is { } saved && !string.Equals(saved, account.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var candidate = await ReadAlfafileEntry(account, id, token);
            if (AlfafileSelection(file.Url).Kind != "file" &&
                !string.Equals(candidate?.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
            if (candidate != null)
            {
                candidate.RelativeFolder = file.RelativeFolder;
                BindFileToAccount(candidate, account);
            }
            return RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file));
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or ArgumentException)
        {
            return null;
        }
    }
}
