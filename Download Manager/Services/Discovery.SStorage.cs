using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string StoragePortal = "storage-portal.com";
    private const string StackStorage = "stackstorage.com";
    private static readonly Uri StoragePortalApi = new("https://www.storage-portal.com/api/external/v1/");
    private static readonly Regex StackShare = Route(@"/s/(?<value>[a-z0-9_-]+)");
    private static readonly Regex StackTenant = new(@"\A[a-z0-9][a-z0-9-]*\.stackstorage\.com\z", RegexOptions.IgnoreCase);
    private static readonly Regex StackToken = new(@"\A[a-zA-Z0-9+/_=.-]{1,4096}\z");
    internal Func<string, CancellationToken, Task<string>> RequestStackPassword { get; set; }

    private sealed record StackShareSession(Uri Origin, string Share, string Token, string Csrf, string Password);

    private static bool IsStackShare(Uri source) => IsPostVideoAddress(source, StackStorage) &&
        StackTenant.IsMatch(source.Host) && StackShare.IsMatch(source.AbsolutePath);

    private async Task<(Dictionary<string, object> Data, long? Status)> ReadStoragePortal(SavedAccount account, string path,
        CancellationToken token, Dictionary<string, string> fields = null)
    {
        string secret = account is { Enabled: true, Provider: StoragePortal } ? account.Secret()?.Trim() : null;
        if (secret?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true) secret = secret.Substring(7).Trim();
        if (!ValidPortalToken(secret)) throw new IOException("Enter an approved Storage Portal API key.");
        using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, new Uri(StoragePortalApi, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        request.Headers.Accept.ParseAdd("application/json");
        if (fields != null)
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(fields), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        var body = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (!response.IsSuccessStatusCode || !IsArchiveFlagSet(Get(body, "success")))
            return (null, Number(body, "status") ?? (int)response.StatusCode);
        return (Map(body, "data"), null);
    }

    private async Task CheckStoragePortal(SavedAccount account, CancellationToken token)
    {
        var (profile, status) = await ReadStoragePortal(account, "account", token);
        string type = Get(profile, "accountType");
        if (type == null) throw new IOException($"Storage Portal did not authorize the API key (status {status}).");
        account.EngineStatus = type.Equals("premium", StringComparison.OrdinalIgnoreCase) ? "Signed in (Premium)" : "Signed in";
        account.EngineTraffic = Number(profile, "trafficleft");
        account.EngineUnlimitedTraffic = false;
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateStoragePortal(SavedAccount account, Uri source,
        string password, bool allowPrompt, CancellationToken token)
    {
        if (!IsDebridPublicLink(source)) throw new InvalidDataException("Enter a public file URL for Storage Portal.");
        var fields = new Dictionary<string, string> { ["url"] = source.AbsoluteUri };
        if (!string.IsNullOrEmpty(password)) fields["password"] = password;
        var (data, status) = await ReadStoragePortal(account, "unrestrict", token, fields);
        if (status is 109 or 110 && allowPrompt && RequestAllDebridPassword != null)
        {
            password = await RequestAllDebridPassword(StoragePortal, token);
            if (!string.IsNullOrEmpty(password))
            {
                fields["password"] = password;
                (data, status) = await ReadStoragePortal(account, "unrestrict", token, fields);
            }
        }
        if (data == null) throw new IOException($"Storage Portal could not generate the file (status {status}).");
        string id = Get(data, "linkId");
        if (id == null || !Regex.IsMatch(id, @"\A[a-zA-Z0-9_-]{1,180}\z")) throw new IOException("Storage Portal did not return a transfer identifier.");
        var deadline = DateTimeOffset.UtcNow.AddMinutes(2);
        var initial = data;
        while (!IsArchiveFlagSet(Get(data, "download_ready")))
        {
            if (string.Equals(Get(data, "remote_status"), "error", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Storage Portal reported that the remote download failed.");
            long seconds = Math.Min(60, Math.Max(1, Number(data, "poll_after_seconds") ?? 2));
            if (DateTimeOffset.UtcNow.AddSeconds(seconds) >= deadline)
                throw new IOException("Storage Portal is still preparing the file. Try again after it finishes.");
            await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            (data, status) = await ReadStoragePortal(account, "link/" + id, token);
            if (data == null) throw new IOException($"Storage Portal could not check the transfer (status {status}).");
        }
        var delivery = ReadMediaLink(StoragePortalApi, Get(data, "link"));
        if (!IsGeneratedFile(delivery, StoragePortal) || delivery == source)
            throw new IOException("Storage Portal did not provide a download address.");
        bool resume = IsArchiveFlagSet(Get(data, "resumable") ?? Get(initial, "resumable"));
        int chunks = (int)Math.Min(AppSettings.MaximumChunksPerDownload, Math.Max(1, Number(data, "maxchunks") ?? Number(initial, "maxchunks") ?? 1));
        return (delivery, new SavedHttpPolicy(resume, resume && chunks > 1, 0, ProbeRanges: resume, MaximumChunks: chunks), password);
    }

    private async Task<StackShareSession> OpenStackShare(Uri source, string password, bool allowPrompt, CancellationToken token)
    {
        string share = FilePageValue(StackShare, source.AbsolutePath);
        var origin = new Uri($"https://{source.Host}/");
        var address = new Uri(origin, "api/v2/share/" + share);
        var session = await Request();
        if (session is { Code: HttpStatusCode.Unauthorized } && allowPrompt && RequestStackPassword != null)
        {
            password = await RequestStackPassword(share, token);
            if (string.IsNullOrEmpty(password)) return null;
            session = await Request();
        }
        if (session.Code == HttpStatusCode.NotFound) return null;
        if (session.Code == HttpStatusCode.Unauthorized)
            throw new IOException("Stackstorage requires the correct share password.");
        if (session.Code == HttpStatusCode.PreconditionFailed)
            throw new IOException("Stackstorage requires a signed-in browser for this share.");
        if (!StackToken.IsMatch(session.Token ?? "") || !StackToken.IsMatch(session.Csrf ?? ""))
            throw new IOException($"Stackstorage did not start a share session (HTTP {(int)session.Code}).");
        return new StackShareSession(origin, share, session.Token, session.Csrf, password);

        async Task<(HttpStatusCode Code, string Token, string Csrf)> Request()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address);
            request.Headers.Referrer = JPublicAddress(source);
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(new { password = password ?? "" }), Encoding.UTF8, "application/json");
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) return (response.StatusCode, null, null);
            string Header(string key) => response.Headers.TryGetValues(key, out var values) ? values.FirstOrDefault() : null;
            return (response.StatusCode, Header("X-Sharetoken"), Header("X-Csrf-Token"));
        }
    }

    private static void StackHeaders(HttpRequestMessage request, StackShareSession session)
    {
        request.Headers.TryAddWithoutValidation("Cookie", "ShareSession=" + session.Token);
        request.Headers.TryAddWithoutValidation("X-Sharetoken", session.Token);
        request.Headers.Referrer = new Uri(session.Origin, "s/" + session.Share);
    }

    private async Task<Dictionary<string, object>> ReadStackShare(StackShareSession session, string suffix, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(session.Origin, "api/v2/share/" + session.Share + suffix));
        StackHeaders(request, session);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"Stackstorage returned HTTP {(int)response.StatusCode}.");
        return ReadProviderJsonObject(await ReadText(response.Content, token));
    }

    private async Task<Package> DiscoverStackStorage(Uri source, string destination, bool expand, CancellationToken token,
        bool allowPrompt = true, string protectedPassword = null)
    {
        if (!IsStackShare(source)) return null;
        var session = await OpenStackShare(source, SavedAccount.ReadProtectedValue(protectedPassword), allowPrompt, token);
        if (session == null) return null;
        var root = await ReadStackShare(session, "", token);
        string rootId = Get(root, "id");
        if (rootId == null || !SaveTvId.IsMatch(rootId)) return null;
        var query = HttpUtility.ParseQueryString(source.Query);
        string selected = query["node-id"];
        if (selected != null && !SaveTvId.IsMatch(selected)) return null;
        string requestedFolder = query["dir"]?.Trim('/');
        if (!string.IsNullOrEmpty(requestedFolder) && selected == null)
            throw new IOException("This Stackstorage folder link is missing its node identifier.");
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(Get(root, "name") ?? session.Share) };
        var added = new HashSet<string>(StringComparer.Ordinal);
        string savedPassword = session.Password == null ? null : SavedAccount.ProtectValue(session.Password);
        if (!IsArchiveFlagSet(Get(root, "dir")))
        {
            if (selected == null || selected == rootId) Add(root, null);
            return package.Files.Count > 0 ? package : null;
        }
        if (!expand && selected == null) return null;
        var pending = new Queue<(string Id, string Relative, bool Selected)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue((rootId, null, selected == null || selected == rootId));
        while (pending.Count > 0)
        {
            var (id, folder, include) = pending.Dequeue();
            if (!seen.Add(id)) continue;
            var children = new HashSet<string>(StringComparer.Ordinal);
            for (int offset = 0; ;)
            {
                var page = await ReadStackShare(session, $"/nodes?limit=100&orderBy=default&reverse=false&namePrefixExclude=&parentID={id}&search=&mediaType=all&offset={offset}", token);
                var nodes = AlfafileRows(page, "nodes").ToArray();
                bool advanced = false;
                foreach (var node in nodes)
                {
                    string childId = Get(node, "id");
                    if (childId == null || !SaveTvId.IsMatch(childId) || !children.Add(childId)) continue;
                    advanced = true;
                    if (IsArchiveFlagSet(Get(node, "dir")))
                    {
                        string name = FileNames.Safe(Get(node, "name") ?? childId);
                        if (include || selected == childId)
                            pending.Enqueue((childId, include ? Path.Combine(folder ?? "", name) : null, true));
                        else
                            pending.Enqueue((childId, null, false));
                    }
                    else if (include || selected == childId) Add(node, folder);
                }
                offset += nodes.Length;
                if (!advanced || offset >= (Number(page, "total") ?? offset)) break;
            }
        }
        return package.Files.Count > 0 ? package : null;

        void Add(Dictionary<string, object> node, string relative)
        {
            string nodeId = Get(node, "id");
            string name = Get(node, "name");
            if (nodeId == null || string.IsNullOrWhiteSpace(name) || !added.Add(nodeId)) return;
            var stable = new UriBuilder(session.Origin) { Path = "/s/" + session.Share, Query = "node-id=" + nodeId }.Uri;
            AddEGalleryFile(package, stable, name, Number(node, "size") ?? Number(node, "byteSize"));
            var file = package.Files.Last();
            file.RelativeFolder = relative;
            file.ProtectedStackPassword = savedPassword;
            file.StackRemoteName = name;
            file.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        }
    }

    private async Task<HttpResponseMessage> OpenStackStorage(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var session = await OpenStackShare(file.Url, SavedAccount.ReadProtectedValue(file.ProtectedStackPassword), false, token);
        string id = HttpUtility.ParseQueryString(file.Url.Query)["node-id"];
        if (session == null || id == null || !SaveTvId.IsMatch(id) || string.IsNullOrWhiteSpace(file.StackRemoteName))
            throw new IOException("The saved Stackstorage file or share is unavailable.");
        string name = Uri.EscapeDataString(file.StackRemoteName);
        string csrf = Uri.EscapeDataString(session.Csrf);
        var download = new Uri(session.Origin, $"api/v2/share/{session.Share}/files/{id}/download/{name}?contentDisposition=1&CSRF-Token={csrf}");
        var response = await GetFollowing(download, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("Stackstorage returned an invalid download address.");
            if (IsTakefileOrigin(session.Origin, target)) StackHeaders(request, session);
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Stackstorage returned a page instead of a file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedStack(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia) return null;
        var page = IsStackShare(saved.Url) ? saved.Url : IsStackShare(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverStackStorage(page, destination, false, token, allowPrompt: false,
            protectedPassword: saved.ProtectedStackPassword);
        var matches = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Size.HasValue && IsStackShare(saved.Url)) return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        return await ProbeQueuedFile(saved, current, OpenStackStorage, token,
            !IsStackShare(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}
