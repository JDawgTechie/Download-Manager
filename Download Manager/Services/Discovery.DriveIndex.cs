using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string DriveIndexProvider = "workers.dev";
    private static readonly Regex DriveIndexRoute = new(@"\A/[0-9]{1,5}:(?:/[^?#]*)?\z");
    private static bool IsDriveIndexHost(Uri address) => IsDebridPublicLink(address) &&
        (IsHost(address, "workers.dev") || IsHost(address, "workers.cloudflare.com") || address.Host == "cdn.web-dl.eu.org");

    private static (Uri Origin, string Username) DriveIndexAccountScope(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: DriveIndexProvider, Name.Length: > 0 }) return default;
        int split = account.Name.LastIndexOf('@');
        string suffix = split > 0 ? NormalizeDriveIndexHost(account.Name.Substring(split + 1)) : null;
        string host = string.IsNullOrEmpty(account.DriveIndexHost) ? suffix : NormalizeDriveIndexHost(account.DriveIndexHost);
        string username = suffix == null || host != suffix ? account.Name : account.Name.Substring(0, split);
        if (host == null || username.Any(char.IsControl) || username.Contains(':')) return default;
        return (new Uri("https://" + host + "/"), username);
    }

    internal static string NormalizeDriveIndexHost(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        string address = value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? value : "https://" + value;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var origin) || !IsDriveIndexHost(origin) || origin.UserInfo.Length != 0 ||
            origin.Scheme != "https" || origin.PathAndQuery != "/" || origin.Fragment.Length != 0 ||
            origin.Host is "workers.dev" or "workers.cloudflare.com") return null;
        return origin.Host;
    }

    internal static bool DriveIndexMatchesAccount(Uri source, SavedAccount account)
    {
        var (origin, _) = DriveIndexAccountScope(account);
        return origin != null && IsDriveIndexHost(source) && source.Host == origin.Host;
    }

    private static AuthenticationHeaderValue DriveIndexAuthorization(SavedAccount account)
    {
        var (origin, username) = DriveIndexAccountScope(account);
        if (origin == null) throw new IOException("Enter the hostname for this Google Drive index account.");
        string credential = Convert.ToBase64String(Encoding.UTF8.GetBytes(username + ":" + account.Secret()));
        return new AuthenticationHeaderValue("Basic", credential);
    }

    private static void CheckDriveIndexAccount(SavedAccount account)
    {
        DriveIndexAuthorization(account);
        account.EngineStatus = "Index credentials configured";
    }

    private async Task<Package> DiscoverDriveIndex(Uri source, string destination, CancellationToken token, SavedAccount account = null)
    {
        if (!IsDriveIndexHost(source) || source.AbsolutePath == "/" ||
            !DriveIndexRoute.IsMatch(source.AbsolutePath) && !source.AbsolutePath.EndsWith("/", StringComparison.Ordinal) &&
            FileNames.Extension(source.AbsolutePath).Length == 0 || account != null && !DriveIndexMatchesAccount(source, account)) return null;
        var authorization = account == null ? null : DriveIndexAuthorization(account);
        var root = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var jar = new CookieContainer();
        using var response = await GetFollowing(root, token, (request, target) =>
        {
            if (!IsDriveIndexHost(target) || !IsTakefileOrigin(root, target))
                throw new InvalidDataException("The directory redirected outside its server.");
            request.Headers.Referrer = root;
            request.Headers.Authorization = authorization;
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        });
        if (HasAnonymousAttachment(response))
        {
            var (address, name, size) = AnonymousAttachment(response);
            var single = new Package { Source = source, Destination = destination, Name = name, Account = account };
            AddEGalleryFile(single, address, name, size);
            RememberDriveIndexAccount(single.Files[0], account);
            return single;
        }
        if (!response.IsSuccessStatusCode) return null;
        SaveDriveIndexCookies(response, root, jar);
        string html = await ReadText(response.Content, token);
        if (!DriveIndexRoute.IsMatch(root.AbsolutePath) &&
            html.IndexOf("goindex", StringComparison.OrdinalIgnoreCase) < 0 &&
            html.IndexOf("drive-index", StringComparison.OrdinalIgnoreCase) < 0) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(root, html), Account = account };
        var pending = new Queue<(Uri Address, string Relative)>();
        var visited = new HashSet<Uri>();
        var known = new HashSet<Uri>();
        pending.Enqueue((root, null));
        bool useForm = false;
        while (pending.Count > 0 && visited.Count < 250 && package.Files.Count < 20000)
        {
            var (address, relative) = pending.Dequeue();
            if (!visited.Add(address)) continue;
            var seenTokens = new HashSet<string>(StringComparer.Ordinal);
            string cursor = "";
            for (int page = 0; page < 100 && seenTokens.Add(cursor); page++)
            {
                token.ThrowIfCancellationRequested();
                var result = await ReadPage(address, page, cursor, useForm);
                if (result == null && !useForm)
                {
                    result = await ReadPage(address, page, cursor, true);
                    useForm = result != null;
                }
                if (result == null) break;
                var rows = ArdObjects(Map(result, "data"), "files");
                if (rows.Length == 0) rows = ArdObjects(result, "files");
                if (rows.Length == 0 && result.ContainsKey("name")) rows = new[] { result };
                bool folder = address.AbsolutePath.EndsWith("/", StringComparison.Ordinal);
                foreach (var row in rows)
                {
                    string name = Get(row, "name");
                    string kind = Get(row, "mimeType");
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(kind) ||
                        name.IndexOfAny(new[] { '/', '\\' }) >= 0 || name.Any(char.IsControl) || name is "." or "..") continue;
                    bool childDirectory = kind.EndsWith(".folder", StringComparison.OrdinalIgnoreCase);
                    if (!folder && childDirectory) continue;
                    var item = folder ? new Uri(address, Uri.EscapeDataString(name) + (childDirectory ? "/" : "")) : address;
                    if (!known.Add(item)) continue;
                    if (childDirectory)
                        pending.Enqueue((item, relative == null ? FileNames.Safe(name) : Path.Combine(relative, FileNames.Safe(name))));
                    else
                    {
                        AddEGalleryFile(package, item, name, Number(row, "size"));
                        package.Files.Last().RelativeFolder = relative;
                        RememberDriveIndexAccount(package.Files.Last(), account);
                        package.Files.Last().ProtectedHttpHeaders = ProtectSavedHttpRequest(item,
                            new Dictionary<string, string> { ["Referer"] = address.AbsoluteUri }, null);
                    }
                }
                cursor = Get(result, "nextPageToken") ?? Get(Map(result, "data"), "nextPageToken");
                if (string.IsNullOrWhiteSpace(cursor) || cursor.Length > 4096) break;
            }
        }
        return package.Files.Count == 0 ? null : package;

        async Task<Dictionary<string, object>> ReadPage(Uri address, int index, string cursor, bool form)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address);
            request.Headers.Referrer = root;
            request.Headers.Authorization = authorization;
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            string cookies = jar.GetCookieHeader(address);
            if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
            if (form)
                request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["password"] = "", ["page_token"] = cursor, ["page_index"] = index.ToString(CultureInfo.InvariantCulture) });
            else
                request.Content = new StringContent(new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(new
                {
                    q = "", password = (string)null, page_token = cursor, page_index = index
                }), Encoding.UTF8, "application/json");
            using var reply = await SendForHeaders(request, token);
            if (reply.StatusCode == HttpStatusCode.Unauthorized)
                throw new IOException("This Google Drive index is password protected.");
            if ((int)reply.StatusCode == 429) throw new IOException("The index is limiting requests. Try again later.");
            if (!reply.IsSuccessStatusCode) return null;
            SaveDriveIndexCookies(reply, address, jar);
            string body = (await ReadText(reply.Content, token)).Trim();
            try
            {
                if (!body.StartsWith("{", StringComparison.Ordinal) && body.Length > 44)
                    body = Encoding.UTF8.GetString(DecodeBundleBase64(new string(body.Reverse().Skip(24).Take(body.Length - 44).ToArray()))).Trim();
                return body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
            }
            catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException) { return null; }
        }
    }

    private static void RememberDriveIndexAccount(DownloadFile file, SavedAccount account)
    {
        if (account == null) return;
        file.RequiresAccount = true;
        file.FFilePage = new PublishedFilePage(DriveIndexProvider, file.Url, account.Name, null);
    }

    private async Task<DownloadFile> ResolveQueuedDriveIndex(DownloadFile saved, Uri source, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false ||
            saved.FFilePage?.AccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var address = saved.Url;
        if (!IsDriveIndexHost(address) || address.Scheme != "https" ||
            address.AbsolutePath.EndsWith("/", StringComparison.Ordinal) ||
            !DriveIndexRoute.IsMatch(address.AbsolutePath) && FileNames.Extension(address.AbsolutePath).Length == 0 ||
            IsDriveIndexHost(source) && source != address &&
                (!source.AbsolutePath.EndsWith("/", StringComparison.Ordinal) || !IsDirectoryChild(source, address)) ||
            saved.Size is not > 0 || saved.HasEstimatedSize) return null;

        string name = FileNames.Safe(Uri.UnescapeDataString(address.Segments.Last()));
        if (!string.Equals(name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var current = new DownloadFile { Url = address, Name = name, Category = FileNames.Category(name), RelativeFolder = saved.RelativeFolder };
        if (account == null)
            return await RestorePublicListedFile(saved, current, source != null && IsDriveIndexHost(source) ? source : address,
                target => target == address, token);

        if (!DriveIndexMatchesAccount(address, account)) return null;
        RememberDriveIndexAccount(current, account);
        using var response = await OpenDriveIndexFile(current, account, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        if (response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return null;
        current.Size = response.StatusCode switch
        {
            HttpStatusCode.PartialContent when response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
            HttpStatusCode.OK => response.Content.Headers.ContentLength,
            _ => null
        };
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenDriveIndexFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (!DriveIndexMatchesAccount(file.Url, account) || file.FileAccount?.Matches(account) == false ||
            !string.Equals(file.FFilePage?.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved account for this Google Drive index.");
        var authorization = DriveIndexAuthorization(account);
        var destination = file.Url;
        var response = await GetFollowing(destination, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("The index returned an invalid download address.");
            if (IsTakefileOrigin(destination, target))
            {
                request.Headers.Authorization = authorization;
                request.Headers.Referrer = destination;
            }
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
            using (response) throw new IOException("The index returned a page instead of the requested file.");
        return response;
    }

    private static void SaveDriveIndexCookies(HttpResponseMessage response, Uri address, CookieContainer jar)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values)) return;
        foreach (string value in values)
            try { jar.SetCookies(address, value); }
            catch (CookieException) { }
    }
}
