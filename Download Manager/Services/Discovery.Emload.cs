using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Emload = "emload.com";
    private static readonly Uri EmloadOrigin = new("https://www.emload.com/");
    private static readonly string[] EmloadDomains = { Emload, "emload.al", "wdupload.com" };
    private static readonly Regex EmloadPath = new(@"\A/(?:v2/)?(?<kind>file|folder)/(?<id>[a-zA-Z0-9_-]{1,128})(?:/[^/]+)?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex EmloadProfile = new(@"\bume\s*=\s*(?<profile>\{(?:[^{}""\\]+|""(?:\\.|[^""\\])*""|(?<depth>\{)|(?<-depth>\}))*(?(depth)(?!))\})",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex EmloadDelivery = new("""https://[^\s"'<>]+/v2/dl[^\s"'<>]*""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex EmloadClientKey = new(
        """\bapp\s*:\s*["'](?<key>[a-zA-Z0-9_-]{16,128})["']""", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private readonly ConcurrentDictionary<SavedAccount, (string Secret, CookieContainer Cookies, DateTimeOffset Expires)> emloadSessions = new();

    internal static bool IsEmloadShare(Uri source) => EmloadDomains.Any(domain => IsPostVideoAddress(source, domain)) && EmloadPath.IsMatch(source.AbsolutePath);
    internal static bool IsEmloadAccountHost(string host) => EmloadDomains.Contains(host, StringComparer.OrdinalIgnoreCase);
    private static bool IsEmloadFileServer(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        EmloadDomains.Any(domain => IsHost(address, domain));

    private async Task<CookieContainer> OpenEmloadAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Emload }) throw new IOException("Select an enabled Emload account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret))
            throw new IOException("Sign in to Emload in your browser and enter its session cookies.");
        bool hasCookie = IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal);
        if (!hasCookie && emloadSessions.TryGetValue(account, out var saved) &&
            saved.Secret == account.ProtectedSecret && saved.Expires > DateTimeOffset.UtcNow)
            return saved.Cookies;
        var jar = new CookieContainer();
        if (hasCookie) ImportTakefileSession(jar, EmloadOrigin, secret, Emload);
        else await SignInEmload(account.Name, secret, jar, token);
        var (page, html) = await ReadScopedMemberPage(EmloadOrigin, new Uri(EmloadOrigin, "me/"), jar, token, siteName: "Emload");
        if (page.AbsolutePath.TrimEnd('/') != "/me" || html.IndexOf("/user/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("Emload did not confirm the saved session.");
        string profile = EmloadProfile.Match(html).Groups["profile"].Value;
        var info = profile.Length == 0 ? null : Parse(profile);
        var quota = Map(info, "bw");
        if (Number(quota, "avl") is long available && Number(quota, "cons") is long consumed && available >= consumed)
            account.EngineTraffic = available - consumed;
        account.EngineStatus = Map(info, "pro") != null ? "Signed in (Premium)" : "Signed in";
        if (!hasCookie) emloadSessions[account] = (account.ProtectedSecret, jar, DateTimeOffset.UtcNow.AddMinutes(10));
        return jar;
    }

    private async Task SignInEmload(string username, string password, CookieContainer jar, CancellationToken token)
    {
        var entry = new Uri(EmloadOrigin, "user/login");
        var (_, login) = await ReadScopedMemberPage(EmloadOrigin, entry, jar, token, siteName: "Emload");
        if (ShareChallenge.IsMatch(login) || login.IndexOf("g-recaptcha", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new IOException("Finish Emload verification in your browser and enter its session cookies.");
        var (_, settings) = await ReadScopedMemberPage(EmloadOrigin, new Uri(EmloadOrigin, "java/mycloud.js"), jar, token, siteName: "Emload");
        string key = EmloadClientKey.Match(settings).Groups["key"].Value;
        if (key.Length == 0) throw new IOException("Emload did not publish its sign-in configuration. Use a browser session.");
        var fields = new Dictionary<string, string>
        {
            ["email"] = username, ["password"] = password, ["keep"] = "1", ["useraccess"] = "", ["access_token"] = key
        };
        var (_, body) = await ReadScopedMemberPage(EmloadOrigin, new Uri(EmloadOrigin, "api/0/signmein"), jar,
            token, fields, "Emload", request =>
            {
                request.Headers.TryAddWithoutValidation("Origin", EmloadOrigin.GetLeftPart(UriPartial.Authority));
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.Referrer = entry;
            });
        var reply = ReadProviderJsonObject(body);
        string session = Get(reply, "doz");
        if (Get(reply, "result") != "ok" || string.IsNullOrEmpty(session))
            throw new IOException("Emload did not accept the saved credentials. Use the browser if verification is required.");
        jar.Add(EmloadOrigin, new Cookie("userdata", Uri.EscapeDataString(session), "/") { Secure = true });
    }

    private static void ApplyEmloadRequest(HttpRequestMessage request, Uri target, Uri source, CookieContainer jar)
    {
        if (!IsEmloadFileServer(target)) throw new InvalidDataException("Emload redirected outside its file service.");
        if (target.Host != source.Host) return;
        request.Headers.Referrer = source;
        string cookie = jar?.GetCookieHeader(target);
        if (!string.IsNullOrEmpty(cookie)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
    }

    private async Task<Uri> ReadEmloadDownload(Uri page, CookieContainer jar, bool browser, CancellationToken token)
    {
        using var response = await GetFollowing(page, token, (request, target) => ApplyEmloadRequest(request, target, page, jar));
        if (HasAnonymousAttachment(response)) return response.RequestMessage.RequestUri;
        if (!response.IsSuccessStatusCode) return null;
        string html = await ReadText(response.Content, token);
        if (html.IndexOf("don't have sufficient funds", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new IOException("Emload reports insufficient funds for this file.");
        Uri actual = response.RequestMessage.RequestUri;
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
            if (label.StartsWith("Download Now", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(actual, href, out var address) &&
                IsEmloadFileServer(address) && address != actual && !IsEmloadShare(address)) return address;
        }
        string linkValue = WebUtility.HtmlDecode(EmloadDelivery.Match(html).Value);
        if (Uri.TryCreate(linkValue, UriKind.Absolute, out var published) && IsEmloadFileServer(published)) return published;
        if (browser && RequestBrowserLink != null)
        {
            var (chosen, _) = await RequestBrowserLink(page, token);
            token.ThrowIfCancellationRequested();
            if (IsEmloadFileServer(chosen) && chosen != page && !IsEmloadShare(chosen)) return chosen;
        }
        return null;
    }

    private async Task<Package> DiscoverEmload(Uri source, string destination, SavedAccount account, CancellationToken token,
        bool allowBrowser = true)
    {
        if (!IsEmloadShare(source) || account != null && account is not { Enabled: true, Provider: Emload }) return null;
        var page = new Uri(EmloadOrigin, source.PathAndQuery);
        var jar = account == null ? null : await OpenEmloadAccount(account, token);
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        var policy = new SavedHttpPolicy(premium, premium, 0, MaximumActiveFiles: premium ? 0 : 1);
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (EmloadPath.Match(page.AbsolutePath).Groups["kind"].Value == "folder")
        {
            await ReadEmloadFolder(package, page, account, jar ?? new CookieContainer(), policy, token);
        }
        else
        {
            var address = await ReadEmloadDownload(page, jar, allowBrowser, token);
            if (address == null) return null;
            using var head = await GetFollowing(address, token, (request, target) => ApplyEmloadRequest(request, target, page, jar), HttpMethod.Head);
            using var firstByte = head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ||
                HasAnonymousAttachment(head) && !head.Content.Headers.ContentLength.HasValue
                ? await GetFollowing(address, token, (request, target) =>
                {
                    ApplyEmloadRequest(request, target, page, jar);
                    request.Headers.Range = new RangeHeaderValue(0, 0);
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                }) : null;
            var response = firstByte ?? head;
            if (!HasAnonymousAttachment(response)) return null;
            var (_, name, size) = AnonymousAttachment(response);
            if (response.StatusCode == HttpStatusCode.PartialContent) size = response.Content.Headers.ContentRange?.Length;
            package.Name = name;
            AddEmloadFile(package, page, name, size, account, policy);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task ReadEmloadFolder(Package package, Uri root, SavedAccount account, CookieContainer jar,
        SavedHttpPolicy policy, CancellationToken token)
    {
        var pending = new Queue<(Uri Page, string Folder)>();
        var visited = new HashSet<(string Id, int Page)>();
        var files = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue((root, null));
        while (pending.Count > 0 && visited.Count < 300 && files.Count < 10000)
        {
            var (address, relative) = pending.Dequeue();
            string folderId = EmloadPath.Match(address.AbsolutePath).Groups["id"].Value;
            int.TryParse(HttpUtility.ParseQueryString(address.Query)["page"], out int index);
            if (!visited.Add((folderId, Math.Max(index, 1)))) continue;
            var (page, html) = await ReadScopedMemberPage(EmloadOrigin, address, jar, token, siteName: "Emload");
            package.Name ??= EGalleryTitle(page, html);
            if (ShareChallenge.IsMatch(html)) continue;
            foreach (Match item in AlphaEpisodeAnchors.Matches(html))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(item.Groups["attributes"].Value, "href"));
                if (href.Length == 0 || !Uri.TryCreate(page, href, out var asset) || !IsEmloadShare(asset)) continue;
                var match = EmloadPath.Match(asset.AbsolutePath);
                string id = match.Groups["id"].Value;
                string name = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(item.Groups["label"].Value, "")).Trim();
                if (name.Length == 0) name = id;
                var child = new Uri(EmloadOrigin, asset.PathAndQuery);
                if (match.Groups["kind"].Value == "file")
                {
                    if (files.Add(id)) AddEmloadFile(package, child, FileNames.Safe(name), null, account, policy, relative);
                }
                else if (id != folderId)
                    pending.Enqueue((child, Path.Combine(relative ?? "", FileNames.Safe(name))));
                else if (int.TryParse(HttpUtility.ParseQueryString(child.Query)["page"], out int more) && more > 1)
                    pending.Enqueue((child, relative));
            }
        }
    }

    private static void AddEmloadFile(Package package, Uri page, string name, long? size, SavedAccount account,
        SavedHttpPolicy policy, string relative = null) =>
        package.Files.Add(new DownloadFile { Url = page, Name = name, Size = size, Category = FileNames.Category(name),
            EmloadShare = true, EmloadAccountName = account?.Name, RequiresAccount = account != null, HttpPolicy = policy,
            RelativeFolder = relative });

    private async Task<DownloadFile> ResolveQueuedEmload(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || saved.RequiresAccount && account == null ||
            saved.EmloadAccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        bool IsFile(Uri address) => IsEmloadShare(address) && EmloadPath.Match(address.AbsolutePath).Groups["kind"].Value == "file";
        var page = IsFile(saved.Url) ? saved.Url : IsEmloadFileServer(saved.Url) && IsFile(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverEmload(page, destination, account, token, allowBrowser: false);
        var candidate = package?.Files.SingleOrDefault();
        return candidate != null && string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase)
            ? RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved)) : null;
    }

    private async Task<HttpResponseMessage> OpenEmloadFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (!IsTakefileOrigin(EmloadOrigin, file.Url) || !EmloadPath.IsMatch(file.Url.AbsolutePath) || file.RequiresAccount &&
            (account is not { Enabled: true, Provider: Emload } || !string.Equals(account.Name, file.EmloadAccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved Emload link or account is unavailable.");
        var jar = file.RequiresAccount ? await OpenEmloadAccount(account, token) : null;
        var address = await ReadEmloadDownload(file.Url, jar, true, token) ?? throw new IOException("Emload did not publish a download link.");
        var response = await GetFollowing(address, token, (request, target) =>
        {
            ApplyEmloadRequest(request, target, file.Url, jar);
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Emload returned a page instead of a file.");
        }
        return RequireSavedDeliverySize(response, file, "Emload");
    }
}
