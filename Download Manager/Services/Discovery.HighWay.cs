using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string HighWay = "high-way.me";
    private static readonly Uri HighWaySite = new("https://high-way.me/");
    private static readonly Uri SimplyPremiumSite = new("https://www.simply-premium.com/");
    private static Uri HighWayAccountSite(SavedAccount account) => account.Provider == SimplyPremium ? SimplyPremiumSite : HighWaySite;
    private static readonly Regex HighWayDirectory = new(@"\A/(?:dl(?:u|t|[0-9]+)/[a-z0-9]+(?:/.*)?|dav/.+)\z", RegexOptions.IgnoreCase);
    private static readonly Regex HighWayQueue = new(@"\A/(?:pages/(?:center|torrent|usenet)/?|download\.php)\z", RegexOptions.IgnoreCase);

    private static bool IsHighWayCloud(Uri address) => IsPostVideoAddress(address, HighWay) &&
        address.Host == "cloud.high-way.me" &&
        (address.AbsolutePath == "/cloud" || address.AbsolutePath.StartsWith("/cloud/", StringComparison.Ordinal) ||
         address.AbsolutePath.StartsWith("/dav/", StringComparison.Ordinal));

    internal static bool IsHighWayOwnedLink(Uri address) => IsHighWayCloud(address) ||
        (IsPostVideoAddress(address, HighWay) || IsPostVideoAddress(address, "dwld.link")) &&
        (HighWayDirectory.IsMatch(address.AbsolutePath) || IsHost(address, HighWay) && HighWayQueue.IsMatch(address.AbsolutePath));

    private static AuthenticationHeaderValue HighWayAuthorization(string user, string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password)));

    private async Task<(CookieContainer Cookies, AuthenticationHeaderValue Authorization)> OpenHighWaySession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: HighWay or SimplyPremium } || string.IsNullOrWhiteSpace(account.Name) || account.Name.IndexOf(':') >= 0)
            throw new IOException("Select an enabled High-Way account and enter its API username.");
        string password = account.Secret();
        if (string.IsNullOrEmpty(password)) throw new IOException("Enter the High-Way API password.");
        var authorization = HighWayAuthorization(account.Name, password);
        var cookies = new CookieContainer();
        var credentials = account.Provider == SimplyPremium
            ? new Dictionary<string, string> { ["apikey"] = password }
            : new Dictionary<string, string> { ["user"] = account.Name, ["pass"] = password };
        var login = await ReadHighWay(new Uri(HighWayAccountSite(account), "apiV2.php?login"), authorization, cookies, token, credentials);
        if (Get(login, "error") != null || Number(login, "code") is long code && code is not (0 or 200))
            throw new IOException("High-Way did not accept the saved API credentials.");
        return (cookies, authorization);
    }

    private async Task<Dictionary<string, object>> ReadHighWay(Uri address, AuthenticationHeaderValue auth, CookieContainer cookies,
        CancellationToken token, Dictionary<string, string> form = null)
    {
        if (!IsPublishedFileDelivery(address) || !(address.Host == HighWaySite.Host || address.Host == SimplyPremiumSite.Host || IsHighWayCloud(address)))
            throw new InvalidDataException("The High-Way API request pointed outside the service.");
        using var request = new HttpRequestMessage(form == null ? HttpMethod.Get : HttpMethod.Post, address);
        request.Headers.Accept.ParseAdd("application/json");
        if (auth != null) request.Headers.Authorization = auth;
        if (form != null) request.Content = new FormUrlEncodedContent(form);
        string cookie = cookies?.GetCookieHeader(address);
        if (!string.IsNullOrEmpty(cookie)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var reply = await SendForHeaders(request, token);
        if (reply.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new IOException("High-Way did not authorize the request.");
        reply.EnsureSuccessStatusCode();
        if (cookies != null && reply.Headers.TryGetValues("Set-Cookie", out var updates))
            foreach (string value in updates)
                try { cookies.SetCookies(address, value); }
                catch (CookieException) { }
        return Parse(await ReadText(reply.Content, token));
    }

    private async Task<Dictionary<string, object>> CheckHighWayAccount(SavedAccount account, CancellationToken token)
    {
        var (jar, authorization) = await OpenHighWaySession(account, token);
        var profile = await ReadHighWay(new Uri(HighWayAccountSite(account), "apiV2.php?hoster&user"), authorization, jar, token);
        var user = Map(profile, "user");
        if (user == null || user.Count == 0) throw new IOException("High-Way returned no account information.");
        bool premium = ArdFlag(profile, "premium");
        account.EngineStatus = premium ? "Signed in (Premium)" : "Signed in";
        account.EngineTraffic = Number(user, premium ? "premium_traffic" : "remain_free_traffic") ?? Number(user, "traffic_remain_today");
        return user;
    }

    private async Task<(string User, string Password)> HighWayNewsCredentials(SavedAccount account, CancellationToken token)
    {
        var user = await CheckHighWayAccount(account, token);
        var news = Map(user, "usenet");
        var credentials = (User: Get(news, "username"), Password: Get(news, "pass"));
        if (string.IsNullOrWhiteSpace(credentials.User) || string.IsNullOrEmpty(credentials.Password))
            throw new IOException("The High-Way account did not provide cloud and Usenet credentials.");
        return credentials;
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateHighWay(SavedAccount account, Uri source,
        string password, bool allowPrompt, CancellationToken token)
    {
        if (!IsDebridPublicLink(source)) throw new InvalidDataException("Enter a public download URL for High-Way.");
        var (jar, auth) = await OpenHighWaySession(account, token);
        var data = await Generate(password);
        if (Number(data, "code") == 13 && allowPrompt && RequestAllDebridPassword != null)
        {
            password = await RequestAllDebridPassword(HighWay, token);
            if (!string.IsNullOrEmpty(password)) data = await Generate(password);
        }
        if (Number(data, "code") == 13) throw new IOException("The High-Way file requires a valid password.");
        var origin = HighWayAccountSite(account);
        var cache = ReadMediaLink(origin, Get(data, "cache"));
        if (cache != null)
        {
            if (cache.Host != origin.Host) throw new InvalidDataException("High-Way returned an invalid transfer status address.");
            var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
            do
            {
                data = await ReadHighWay(cache, auth, jar, token);
                if (Get(data, "cacheStatus") is "i" or "s") break;
                int delay = (int)Math.Min(30, Math.Max(2, Number(data, "retry_in_seconds") ?? 10));
                if (DateTimeOffset.UtcNow.AddSeconds(delay) >= deadline)
                    throw new IOException("High-Way is still preparing the download. Try again shortly.");
                await Task.Delay(TimeSpan.FromSeconds(delay), token);
            } while (true);
        }
        var file = ReadMediaLink(origin, Get(data, "download"));
        if (file == null) throw new IOException("High-Way did not return a downloadable file.");
        bool resume = Get(data, "resume") == null || ArdFlag(data, "resume") || Number(data, "resume") == 1;
        int chunks = (int)Math.Max(1, Math.Min(AppSettings.MaximumChunksPerDownload, Number(data, "chunks") ?? 1));
        return (file, new SavedHttpPolicy(resume, resume && chunks > 1, 0, MaximumChunks: chunks), password);

        Task<Dictionary<string, object>> Generate(string pass) => ReadHighWay(new Uri(HighWayAccountSite(account), "load.php?json=1&link=" +
            Uri.EscapeDataString(source.AbsoluteUri) + (string.IsNullOrEmpty(pass) ? "" : "&pass=" + Uri.EscapeDataString(pass))), auth, jar, token);
    }

    private static bool HighWayReady(Dictionary<string, object> item) =>
        item.TryGetValue("partial", out var state) && state is bool partial ? !partial :
        Get(item, "status") is not { } status || status.Equals("Completed", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("Archiviert", StringComparison.OrdinalIgnoreCase) || status.Equals("Seeden", StringComparison.OrdinalIgnoreCase);

    private async Task<DownloadFile> ResolveQueuedHighWay(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        var address = saved.Url;
        if (!IsHighWayOwnedLink(address))
            return saved.EngineHost == HighWay ? await ResolveQueuedGeneratedLink(saved, source, destination, account, token) : null;
        if (address.AbsolutePath.EndsWith("/", StringComparison.Ordinal) || HighWayQueue.IsMatch(address.AbsolutePath) ||
            saved.Size is not > 0 || saved.HasEstimatedSize || account != null && account.Provider != HighWay ||
            saved.FFilePage?.AccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        if (!IsHighWayCloud(address) && saved.RequiresAccount) return null;
        var packages = await DiscoverHighWay(address, destination, account, false, token);
        var current = packages?.SingleOrDefault()?.Files.SingleOrDefault();
        if (current == null || !string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase)) return null;
        if (!IsHighWayCloud(address) && !IsHighWayOwnedLink(current.Url)) return null;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<IReadOnlyList<Package>> DiscoverHighWay(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsHighWayOwnedLink(source)) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (IsHighWayCloud(page))
        {
            if (account?.Provider != HighWay) return null;
            var (user, password) = await HighWayNewsCredentials(account, token);
            var auth = HighWayAuthorization(user, password);
            var result = new Package { Source = source, Destination = destination, Name = FileNames.Safe(page.Segments.Last().Trim('/')), Account = account };
            var pending = new Queue<(Uri Address, string Folder)>();
            var seen = new HashSet<Uri>();
            pending.Enqueue((page, null));
            while (pending.Count != 0 && seen.Count < 1500)
            {
                var (current, folder) = pending.Dequeue();
                if (!seen.Add(current)) continue;
                var catalog = await ReadHighWay(current, auth, null, token);
                if (Get(catalog, "type") == "file")
                {
                    AddCloudFile(current, catalog, folder);
                    continue;
                }
                if (!expand) continue;
                foreach (var item in ArdObjects(catalog, "entries"))
                {
                    string path = Get(item, "path");
                    if (string.IsNullOrEmpty(path) || !path.StartsWith("/", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) continue;
                    var address = new UriBuilder(current) { Path = path, Query = "", Fragment = "" }.Uri;
                    if (!IsHighWayCloud(address) || !address.AbsolutePath.StartsWith(current.AbsolutePath.TrimEnd('/') + "/", StringComparison.Ordinal)) continue;
                    if (Get(item, "type") is "folder" or "dir" or "directory")
                    {
                        string name = FileNames.Safe(Get(item, "name") ?? address.Segments.Last().Trim('/'));
                        pending.Enqueue((new UriBuilder(address) { Path = address.AbsolutePath.TrimEnd('/') + "/" }.Uri,
                            Path.Combine(folder ?? "", name)));
                    }
                    else if (Get(item, "type") == "file") AddCloudFile(address, item, folder);
                }
            }
            return result.Files.Count == 0 ? null : new[] { result };

            void AddCloudFile(Uri address, Dictionary<string, object> attributes, string folder)
            {
                if (!HighWayReady(attributes)) return;
                AddEGalleryFile(result, address, Get(attributes, "name"), Number(attributes, "size"));
                var file = result.Files.Last();
                file.RelativeFolder = folder;
                file.RequiresAccount = true;
                file.FFilePage = new PublishedFilePage(HighWay, address, account.Name, null);
                file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
            }
        }
        if (IsHost(page, HighWay) && HighWayQueue.IsMatch(page.AbsolutePath))
        {
            if (!expand || account?.Provider != HighWay) return null;
            var (jar, authorization) = await OpenHighWaySession(account, token);
            var results = new List<Package>();
            string mode = (source.AbsolutePath + source.Fragment).ToLowerInvariant();
            foreach (string kind in new[] { "torrent", "usenet" })
            {
                if (mode.Contains("torrent") && kind != "torrent" || mode.Contains("usenet") && kind != "usenet") continue;
                var data = await ReadHighWay(new Uri(HighWaySite, kind + ".php?action=list&json&order=1&suche="), authorization, jar, token);
                foreach (var item in ArdObjects(Map(data, "arguments"), kind == "torrent" ? "torrents" : "usenet"))
                {
                    if (Number(item, kind == "torrent" ? "percentDone" : "Prozent") != 100) continue;
                    var address = ReadMediaLink(page, Get(item, "link"));
                    if (address == null || !HighWayDirectory.IsMatch(address.AbsolutePath) || !IsHighWayOwnedLink(address)) continue;
                    var found = await DiscoverHighWay(address, destination, account, true, token);
                    if (found != null) results.AddRange(found);
                }
            }
            return results;
        }
        if (page.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
        {
            if (!expand) return null;
            var directory = await ReadPublicDirectory(page, destination, true, token);
            return directory == null ? null : new[] { directory };
        }
        var single = await DiscoverHttpAttachment(source, page, destination, token, IsHighWayOwnedLink,
            getOnUnsupportedHead: true, allowInline: true);
        return single == null ? null : new[] { single };
    }

    private async Task<Uri> ResolveHighWayCloud(Uri address, SavedAccount account, CancellationToken token)
    {
        if (!IsHighWayCloud(address)) return null;
        var (user, password) = await HighWayNewsCredentials(account, token);
        var metadata = await ReadHighWay(address, HighWayAuthorization(user, password), null, token);
        if (Get(metadata, "type") != "file" || !HighWayReady(metadata)) throw new IOException("The High-Way cloud file is not ready.");
        return ReadMediaLink(address, Get(metadata, "downloadUrl"));
    }
}
