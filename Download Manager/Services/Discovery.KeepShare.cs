using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string KeepShare = "k2s.cc";
    private const string FileBoomApiHost = "fboom.me";
    internal const string TezFiles = "tezfiles.com";
    private static readonly string[] KeepShareHosts = { KeepShare, "keep2share.cc", "k2share.cc", "keep2s.cc", "keep2.cc" };
    private static readonly Regex KeepShareFile = new(@"\A/(?:f|file|preview)/(?:info/)?(?<id>[a-z0-9_-]{13,})(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex KeepShareFolder = new(@"\A/folder/(?:info/)?(?<id>[a-z0-9]{13,})(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex KeepShareItemId = new(@"\A[a-z0-9_-]{8,120}\z", RegexOptions.IgnoreCase);
    private static readonly Regex KeepShareToken = new(@"(?:\A|;\s*)(?:auth_token|accessToken)=(?<token>[^\s;]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex KApiChallenge = new(@"\b(?:captcha|recaptcha|turnstile|challenge)\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string KeepShareAccountHost(string provider) => provider switch
    {
        KeepShare or "keep2share.cc" or "k2share.cc" or "keep2s.cc" or "keep2.cc" => KeepShare,
        FileBoom or FileBoomApiHost => FileBoomApiHost,
        TezFiles or "publish2.me" => TezFiles,
        _ => null
    };

    private static string KeepShareSite(Uri source) => KeepShareHosts.Any(host => IsPostVideoAddress(source, host)) ? KeepShare :
        IsPostVideoAddress(source, FileBoom) || IsPostVideoAddress(source, FileBoomApiHost) ? FileBoomApiHost :
        IsPostVideoAddress(source, TezFiles) || IsPostVideoAddress(source, "publish2.me") ? TezFiles : null;

    private async Task<Dictionary<string, object>> PostKFileJson(Uri origin, string route, Dictionary<string, object> fields,
        CancellationToken token, string bearer = null, Uri referrer = null, bool includeOrigin = false)
    {
        var address = new Uri(origin, route);
        if (!IsTakefileOrigin(origin, address)) throw new InvalidDataException("Invalid file-service endpoint.");
        using var request = new HttpRequestMessage(HttpMethod.Post, address)
        {
            Content = new StringContent(new JavaScriptSerializer().Serialize(fields), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        if (bearer != null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Referrer = referrer;
        if (includeOrigin && referrer != null) request.Headers.TryAddWithoutValidation("Origin", referrer.GetLeftPart(UriPartial.Authority));
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode is >= 300 and < 400) return null;
        string payload = await ReadText(response.Content, token);
        return payload.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(payload) : null;
    }

    private static bool KFileTrue(Dictionary<string, object> data, string key) =>
        string.Equals(Get(data, key), "true", StringComparison.OrdinalIgnoreCase);

    private static bool KFileNeedsBrowser(Dictionary<string, object> data) =>
        !string.IsNullOrEmpty(Get(data, "captcha_url")) || !string.IsNullOrEmpty(Get(data, "challenge")) ||
        KApiChallenge.IsMatch((Get(data, "message") ?? "") + " " + (Get(data, "reason") ?? ""));

    private async Task<string> OpenKeepShareAccount(SavedAccount account, CancellationToken token)
    {
        if (account?.Provider == FileBoom) return await OpenFileBoomAccount(account, token);
        string site = KeepShareAccountHost(account?.Provider);
        if (account is not { Enabled: true } || site == null) throw new IOException("Select an enabled file-service account.");
        var origin = new Uri("https://" + site + "/");
        string secret = account.Secret();
        string cookies = ReadSiteCookieHeader(secret, account.Provider, origin.Host);
        string auth = secret?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true
            ? secret.Substring(7).Trim() : KeepShareToken.Match(cookies ?? "").Groups["token"].Value;
        if (auth.Length == 0)
        {
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(secret))
                throw new IOException("Enter the file-service credentials or save an authorized browser session.");
            var login = await PostKFileJson(origin, "api/v2/login",
                new Dictionary<string, object> { ["username"] = account.Name, ["password"] = secret }, token);
            auth = Get(login, "auth_token");
            if (string.IsNullOrWhiteSpace(auth))
                throw new IOException(KFileNeedsBrowser(login)
                    ? $"Complete sign-in on {site} in your browser and save the resulting session."
                    : $"{site} did not accept the saved login.");
        }
        if (auth is not { Length: > 0 and <= 4096 } || !HttpToken68.IsMatch(auth)) throw new IOException("The saved session token is invalid.");
        var profile = await PostKFileJson(origin, "api/v2/accountinfo", new Dictionary<string, object> { ["auth_token"] = auth }, token);
        if (!string.Equals(Get(profile, "status"), "success", StringComparison.OrdinalIgnoreCase))
            throw new IOException($"{site} did not accept the saved account.");
        account.EngineTraffic = Number(profile, "available_traffic");
        account.EngineStatus = Number(profile, "account_expires") > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
            KFileTrue(profile, "is_premium") ? "Signed in (Premium)" : "Signed in";
        return auth;
    }

    private async Task<Package> DiscoverKeepShare(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        string site = KeepShareSite(source);
        if (site == null || account != null && KeepShareAccountHost(account.Provider) != site) return null;
        var fileRoute = KeepShareFile.Match(source.AbsolutePath);
        var folderRoute = KeepShareFolder.Match(source.AbsolutePath);
        if (!fileRoute.Success && (!expand || !folderRoute.Success) || site == FileBoomApiHost && fileRoute.Success) return null;
        var origin = new Uri("https://" + site + "/");
        string id = (fileRoute.Success ? fileRoute : folderRoute).Groups["id"].Value;
        string auth = account == null ? null : await OpenKeepShareAccount(account, token);
        var package = new Package { Source = source, Destination = destination, Account = account, Name = id };
        if (fileRoute.Success)
        {
            var lookup = Fields("ids", new[] { id });
            var result = await PostKFileJson(origin, "api/v2/getfilesinfo", lookup, token);
            var items = ArdObjects(result, "files");
            foreach (var item in items.Where(item => !KeepShareIsFolder(item)))
                AddFile(item, items.Length == 1 ? id : Get(item, "id"), "");
            if (package.Files.Count > 0)
            {
                if (package.Files.Count == 1) package.Name = package.Files[0].Name;
                return package;
            }
        }
        if (!expand) return null;
        var pending = new Queue<(string Id, string Relative)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Enqueue((id, ""));
        while (pending.Count > 0)
        {
            var (folder, relative) = pending.Dequeue();
            if (!visited.Add(folder)) continue;
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            const int pageSize = 50;
            for (int offset = 0; ; offset += pageSize)
            {
                var fields = Fields("id", folder);
                fields["limit"] = pageSize;
                fields["offset"] = offset;
                var page = await PostKFileJson(origin, "api/v2/getfilestatus", fields, token);
                if (page == null) break;
                if (folder == id && Get(page, "name") is { Length: > 0 } title) package.Name = FileNames.Safe(title);
                var items = ArdObjects(page, "files");
                if (items.Length == 0 && !KeepShareIsFolder(page) && KFileTrue(page, "is_available"))
                {
                    AddFile(page, folder, relative);
                    break;
                }
                int before = found.Count;
                foreach (var item in items)
                {
                    string child = Get(item, "id");
                    if (child == null || !KeepShareItemId.IsMatch(child) || !found.Add(child)) continue;
                    if (KeepShareIsFolder(item))
                        pending.Enqueue((child, Path.Combine(relative, FileNames.Safe(Get(item, "name") ?? child))));
                    else AddFile(item, child, relative);
                }
                if (items.Length < pageSize || found.Count == before) break;
            }
        }
        return package.Files.Count == 0 ? null : package;

        Dictionary<string, object> Fields(string key, object value)
        {
            var fields = new Dictionary<string, object> { [key] = value };
            if (auth != null) fields["auth_token"] = auth;
            return fields;
        }

        void AddFile(Dictionary<string, object> item, string fallbackId, string relative)
        {
            string fileId = Get(item, "id") ?? fallbackId;
            string name = Get(item, "name");
            if (string.IsNullOrWhiteSpace(fileId) || !KeepShareItemId.IsMatch(fileId) || string.IsNullOrWhiteSpace(name) ||
                KFileTrue(item, "isDeleted") || string.Equals(Get(item, "is_available"), "false", StringComparison.OrdinalIgnoreCase)) return;
            var address = new Uri(origin, "file/" + fileId);
            if (!KeepShareFile.IsMatch(address.AbsolutePath) || package.Files.Any(file => file.Url == address && file.RelativeFolder == relative)) return;
            AddEGalleryFile(package, address, name, Number(item, "size"));
            var saved = package.Files.Last();
            saved.RelativeFolder = relative;
            saved.Checksum = ReadHexDigest(item, "md5", 32);
            saved.RequiresAccount = Get(item, "access") is "private" or "premium" || site == FileBoomApiHost && account != null;
            if (site == FileBoomApiHost) saved.FFilePage = new PublishedFilePage(FileBoom, address, account?.Name, null);
            bool premium = account?.EngineStatus == "Signed in (Premium)";
            saved.HttpPolicy = new SavedHttpPolicy(true, premium, 0, MaximumActiveFiles: premium ? 0 : 1, MaximumChunks: premium ? 10 : 1);
        }
    }

    private static bool KeepShareIsFolder(Dictionary<string, object> data) =>
        KFileTrue(data, "is_folder") || string.Equals(Get(data, "type"), "folder", StringComparison.OrdinalIgnoreCase);

    private async Task<HttpResponseMessage> OpenKeepShare(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowBrowser = true)
    {
        if (file.FileAccount?.Matches(account) == false) throw new IOException("Select the saved file-service account.");
        string site = KeepShareSite(file.Url);
        string id = KeepShareFile.Match(file.Url.AbsolutePath).Groups["id"].Value;
        var origin = new Uri("https://" + site + "/");
        var fields = new Dictionary<string, object> { ["file_id"] = id };
        if (KeepShareAccountHost(account?.Provider) == site) fields["auth_token"] = await OpenKeepShareAccount(account, token);
        if (file.RequiresAccount && !fields.ContainsKey("auth_token")) throw new IOException($"Select the authorized {site} account.");
        Uri delivery = null;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var response = await PostKFileJson(origin, "api/v2/geturl", fields, token);
            delivery = ReadMediaLink(file.Url, Get(response, "url"));
            if (delivery != null || KFileNeedsBrowser(response)) break;
            string key = Get(response, "free_download_key");
            if (key == null || Number(response, "time_wait") is not { } wait || wait > 180) break;
            fields["free_download_key"] = key;
            if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait), token);
        }
        if (delivery == null && allowBrowser && RequestBrowserLink != null)
        {
            var (chosen, _) = await RequestBrowserLink(file.Url, token);
            if (IsPublishedFileDelivery(chosen) && chosen != file.Url && !KeepShareFile.IsMatch(chosen.AbsolutePath)) delivery = chosen;
        }
        if (delivery == null) throw new IOException($"{site} did not provide a file. Complete any required verification in your browser.");
        return await OpenKFileDelivery(file, delivery, range, token);
    }

    private async Task<DownloadFile> ResolveQueuedTezFiles(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && KeepShareAccountHost(account?.Provider) != TezFiles ||
            saved.HasSegmentedMedia) return null;
        bool IsFile(Uri address) => KeepShareSite(address) == TezFiles && KeepShareFile.IsMatch(address.AbsolutePath);
        var page = IsFile(saved.Url) ? saved.Url : IsFile(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverKeepShare(page, destination, account, false, token);
        var matches = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            KeepShareFile.Match(file.Url.AbsolutePath).Groups["id"].Value == KeepShareFile.Match(page.AbsolutePath).Groups["id"].Value)
            .Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Size.HasValue && IsFile(saved.Url)) return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        return await ProbeQueuedFile(saved, current, (file, range, cancel) => OpenKeepShare(file, account, range, cancel, allowBrowser: false),
            token, !IsFile(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenKFileDelivery(DownloadFile file, Uri delivery, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, Uri referrer = null)
    {
        var response = await GetFollowing(delivery, token, (request, address) =>
        {
            if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("The file redirected to an invalid address.");
            if (address.Host == delivery.Host) request.Headers.Referrer = referrer ?? file.Url;
            range?.Invoke(request, address);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The service returned a page instead of the requested file.");
        }
        return response;
    }
}
