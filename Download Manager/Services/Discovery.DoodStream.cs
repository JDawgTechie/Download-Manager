using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string DoodStream = "dood.re";
    private const string DoodAccountSite = "doodstream.com";
    private static readonly Uri DoodApi = new("https://doodapi.co/api/");
    private static readonly Uri DoodAccountOrigin = new("https://doodstream.com/");
    private static readonly string[] DoodDomains =
    {
        DoodStream, "doods.pro", "dood.so", DoodAccountSite, "dood.to", "doodapi.com", "dood.watch", "dood.cx",
        "doodstream.co", "dood.la", "dood.ws", "dood.pm", "dood.sh", "dood.one", "dood.tech", "dood.wf", "dood.yt",
        "dooood.com", "ds2play.com", "ds2video.com", "d0o0d.com", "do0od.com", "d0000d.com", "d000d.com",
        "dood.li", "dood.work", "dooodster.com", "vidply.com", "do7go.com", "all3do.com", "doply.net",
        "vide0.net", "vvide0.com", "d-s.io", "dsvplay.com", "myvidplay.com", "playmogo.com", "pooop.online"
    };
    private static readonly Regex DoodPath = new(
        @"\A/(?<kind>d|e|f)/(?<id>[a-z0-9]{1,100})/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DoodDownloadPath = new(
        @"\A/download/[a-z0-9]+(?:/[^/]+)+/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DoodMediaSource = new(
        """\b(?:file|src)\s*:\s*["'](?<url>https://[^"'\s<>]+\.(?:mp4|m3u8)(?:\?[^"'\s<>]*)?)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private readonly ConditionalWeakTable<DownloadFile, SemaphoreSlim> doodDeliveryLocks = new();

    private sealed record DoodSession(Uri Origin, CookieContainer Cookies);
    private sealed record DoodPage(Uri Page, string Html, Uri Asset, string Name, long? Size);

    internal static bool IsDoodShare(Uri source) => IsDoodSite(source) && DoodPath.IsMatch(source.AbsolutePath);
    internal static bool IsDoodAccountHost(string host) => DoodDomains.Contains(host, StringComparer.OrdinalIgnoreCase);
    internal static bool IsDoodFolder(Uri source) => IsDoodShare(source) &&
        DoodPath.Match(source.AbsolutePath).Groups["kind"].Value.Equals("f", StringComparison.OrdinalIgnoreCase);
    private static bool IsDoodSite(Uri source) => DoodDomains.Any(domain => IsPostVideoAddress(source, domain));

    private static bool IsDoodStorage(Uri address) => address is { Scheme: "https" } &&
        IsDebridPublicLink(address) && (IsDoodSite(address) || IsHost(address, "doodcdn.io") ||
            IsHost(address, "doodcdn.com") || IsHost(address, "doodcdn.co") || IsHost(address, "dood.video"));

    private static string DoodKey(SavedAccount account)
    {
        string secret = account?.Secret()?.Trim();
        if (secret?.StartsWith("key:", StringComparison.OrdinalIgnoreCase) != true) return null;
        secret = secret.Substring(4).Trim();
        if (!ValidPortalToken(secret)) throw new IOException("Enter a valid DoodStream API key after key:.");
        return secret;
    }

    private async Task<Dictionary<string, object>> ReadDoodApi(string endpoint, string key, CancellationToken token, string query = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(DoodApi, endpoint + "?key=" + Uri.EscapeDataString(key) + query));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("DoodStream requests are temporarily limited.");
        if (!response.IsSuccessStatusCode) return null;
        var result = Parse(await ReadText(response.Content, token));
        if (Number(result, "status") == 429) throw new IOException("DoodStream requests are temporarily limited.");
        return Number(result, "status") == 200 ? result : null;
    }

    private async Task<DoodSession> OpenDoodSession(SavedAccount account, CancellationToken token)
    {
        string secret = account.Secret()?.TrimStart();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter DoodStream browser cookies, an API key, or your password.");
        var origin = DoodAccountOrigin;
        var jar = new CookieContainer();
        if (secret.StartsWith("[", StringComparison.Ordinal))
        {
            foreach (string domain in DoodDomains)
            {
                if (ReadSiteCookieHeader(secret, domain, domain) == null && ReadSiteCookieHeader(secret, domain, "www." + domain) == null) continue;
                string host = ReadSiteCookieHeader(secret, domain, domain) != null ? domain : "www." + domain;
                origin = new Uri("https://" + host + "/");
                ImportTakefileSession(jar, origin, secret, domain);
                break;
            }
        }
        else if (IsAbbyWintersCookie(secret))
            ImportTakefileSession(jar, origin, secret, DoodAccountSite);
        else
        {
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "login"), jar, token, siteName: "DoodStream");
            if (ShareChallenge.IsMatch(html)) throw new IOException("Sign in to DoodStream in the browser and enter the session cookies.");
            var (action, fields) = TakefileLoginForm(origin, page, html, account.Name, secret, allowLoginHtml: true);
            if (action == null) throw new IOException("Sign in to DoodStream in the browser and enter the session cookies.");
            await ReadScopedMemberPage(origin, action, jar, token, fields, "DoodStream");
        }
        var (_, profile) = await ReadScopedMemberPage(origin, new Uri(origin, "?op=my_account"), jar, token, siteName: "DoodStream");
        if (!MemberLogout.IsMatch(profile) && !AnonfilePublishedLogout.IsMatch(profile) && !TakefileAccountLinks.IsMatch(profile))
            throw new IOException("DoodStream did not accept the saved account session.");
        account.EngineStatus = ShareAccountStatus(profile);
        return new DoodSession(origin, jar);
    }

    private async Task CheckDoodAccount(SavedAccount account, CancellationToken token)
    {
        if (DoodKey(account) is not { } key)
        {
            await OpenDoodSession(account, token);
            return;
        }
        var accountData = Map(await ReadDoodApi("account/info", key, token), "result");
        if (string.IsNullOrWhiteSpace(Get(accountData, "email")))
            throw new IOException("DoodStream did not confirm the API key.");
        account.EngineStatus = "API account";
    }

    private async Task<DoodPage> ReadDoodPage(Uri address, DoodSession session, CancellationToken token)
    {
        using var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsDoodStorage(target)) throw new InvalidDataException("DoodStream redirected outside its media service.");
            if (session != null && IsTakefileOrigin(session.Origin, target))
            {
                string cookie = session.Cookies.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
        });
        var page = response.RequestMessage.RequestUri;
        if (IsDoodVideoResponse(response))
        {
            var (_, name, size) = AnonymousAttachment(response);
            return new DoodPage(page, null, page, name, size);
        }
        if ((!response.IsSuccessStatusCode && response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)) ||
            !IsDoodSite(page) || response.Content.Headers.ContentType?.MediaType != "text/html") return null;
        string html = await ReadText(response.Content, token);
        if (html.IndexOf("video you are looking for is not found", StringComparison.OrdinalIgnoreCase) >= 0) return null;
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        title = Regex.Replace(title, @"\s*-\s*DoodStream\s*\z", "", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        return new DoodPage(page, html, null, title, null);
    }

    private static bool IsDoodVideoResponse(HttpResponseMessage response) => response.IsSuccessStatusCode &&
        (HasAnonymousAttachment(response) || response.Content.Headers.ContentType?.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true ||
            response.Content.Headers.ContentType?.MediaType == "application/octet-stream" && !IsDoodSite(response.RequestMessage.RequestUri));

    private static Uri DoodDirectMedia(DoodPage entry)
    {
        if (entry.Asset != null || entry.Html == null || ShareChallenge.IsMatch(entry.Html)) return entry.Asset;
        foreach (Match item in PostMediaTags.Matches(entry.Html))
        {
            string tag = item.Groups["tag"].Value;
            if (!tag.Equals("video", StringComparison.OrdinalIgnoreCase) && !tag.Equals("source", StringComparison.OrdinalIgnoreCase)) continue;
            string src = WebUtility.HtmlDecode(ReadHtmlAttribute(item.Groups["attributes"].Value, "src"));
            if (Uri.TryCreate(entry.Page, src, out var address) && IsDoodStorage(address) && IsDoodMediaPath(address))
                return address;
        }
        var match = DoodMediaSource.Match(WebUtility.HtmlDecode(entry.Html));
        if (Uri.TryCreate(match.Groups["url"].Value, UriKind.Absolute, out var published) && IsDoodStorage(published))
            return published;
        return null;
    }

    private static bool IsDoodMediaPath(Uri address) =>
        FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm" or ".m3u8";

    private async Task<DoodPage> ResolveDoodVideo(Uri page, SavedAccount account, bool browser, CancellationToken token)
    {
        string key = DoodKey(account);
        var selection = DoodPath.Match(page.AbsolutePath);
        string id = selection.Groups["id"].Value;
        var session = account != null && key == null ? await OpenDoodSession(account, token) : null;
        string title = null;
        long? size = null;
        if (key != null)
        {
            var info = ArdObjects(await ReadDoodApi("file/info", key, token, "&file_code=" + Uri.EscapeDataString(id)), "result")
                .FirstOrDefault(item => Get(item, "filecode") == id && Number(item, "status") == 200);
            title = Get(info, "title");
            size = Number(info, "size");
            string allowed = Get(info, "protected_dl");
            if (!string.IsNullOrEmpty(allowed) && Uri.TryCreate(page, allowed, out var protectedPage) &&
                IsDoodSite(protectedPage) && DoodPath.Match(protectedPage.AbsolutePath) is { Success: true } link &&
                link.Groups["kind"].Value == "d" && link.Groups["id"].Value == id)
                page = protectedPage;
        }
        if (session != null && page.Host != session.Origin.Host) page = new Uri(session.Origin, page.PathAndQuery);
        var entry = await ReadDoodPage(page, session, token);
        if (entry == null) return null;
        page = entry.Page;
        if (IsDoodShare(page) && !string.Equals(DoodPath.Match(page.AbsolutePath).Groups["id"].Value, id,
            StringComparison.OrdinalIgnoreCase)) return null;
        title ??= string.IsNullOrWhiteSpace(entry.Name) ? id : entry.Name;
        Uri media = DoodDirectMedia(entry);
        if (media == null && entry.Html != null && !ShareChallenge.IsMatch(entry.Html))
        {
            foreach (Match row in AlphaEpisodeAnchors.Matches(entry.Html))
            {
                string attributes = row.Groups["attributes"].Value;
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
                if (href.Length == 0 || !Uri.TryCreate(entry.Page, href, out var address) ||
                    !IsDoodStorage(address) || address == entry.Page) continue;
                if (IsDoodMediaPath(address))
                {
                    media = address;
                    break;
                }
                if (!DoodDownloadPath.IsMatch(address.AbsolutePath) || !IsDoodSite(address)) continue;
                var download = await ReadDoodPage(address, session, token);
                media = download == null ? null : DoodDirectMedia(download);
                if (media != null) break;
                page = download?.Page ?? address;
            }
        }
        if (media == null && browser && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsDoodStorage(selected) && !IsDoodShare(selected)) media = selected;
        }
        return new DoodPage(page, entry.Html, media, title, size ?? entry.Size);
    }

    private async Task<Package> DiscoverDoodStream(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsDoodShare(source) || account != null && account is not { Enabled: true, Provider: DoodStream }) return null;
        var original = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (source.Host is "d-s.io" or "pooop.online") original = new Uri(DoodAccountOrigin, source.PathAndQuery);
        var selection = DoodPath.Match(original.AbsolutePath);
        var package = new Package { Source = original, Destination = destination, Account = account };
        if (IsDoodFolder(original))
        {
            if (!expand) return null;
            var visitedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Queue<(Uri Address, string Relative)>();
            pending.Enqueue((original, null));
            while (pending.Count > 0 && visitedFolders.Count < 300 && seenFiles.Count < 10000)
            {
                token.ThrowIfCancellationRequested();
                var (folderLink, relative) = pending.Dequeue();
                if (!visitedFolders.Add(DoodPath.Match(folderLink.AbsolutePath).Groups["id"].Value)) continue;
                var folder = await ReadDoodPage(folderLink, null, token);
                if (folder?.Html == null || ShareChallenge.IsMatch(folder.Html)) continue;
                package.Name ??= FileNames.Safe(string.IsNullOrWhiteSpace(folder.Name) ? selection.Groups["id"].Value : folder.Name);
                foreach (Match row in AlphaEpisodeAnchors.Matches(folder.Html))
                {
                    string href = WebUtility.HtmlDecode(ReadHtmlAttribute(row.Groups["attributes"].Value, "href"));
                    if (href.Length == 0 || !Uri.TryCreate(folder.Page, href, out var address) || !IsDoodShare(address)) continue;
                    string id = DoodPath.Match(address.AbsolutePath).Groups["id"].Value;
                    string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(row.Groups["label"].Value, "")).Trim();
                    string name = string.IsNullOrWhiteSpace(label) ? id : label;
                    var child = new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
                    if (IsDoodFolder(child))
                        pending.Enqueue((child, Path.Combine(relative ?? "", FileNames.Safe(name))));
                    else if (seenFiles.Add(id))
                        AddDoodFile(package, child, name, null, account, relative, listed: true);
                }
            }
        }
        else
        {
            var entry = await ResolveDoodVideo(original, account, false, token);
            if (entry == null) return null;
            if (IsDoodPlaylist(entry.Asset))
            {
                var stream = await DiscoverHlsPackage(original, entry.Asset, FileNames.Safe(entry.Name), destination, token, entry.Page);
                if (stream == null) return null;
                stream.Account = account;
                foreach (var file in stream.Files)
                {
                    file.RequiresAccount = account != null;
                    file.FileAccount = account == null ? null : new DownloadAccount(account.Provider, account.Name);
                }
                return stream;
            }
            AddDoodFile(package, original, entry.Name, entry.Size, account);
            if (entry.Asset != null)
            {
                package.Files[0].ProtectedDoodDelivery = SavedAccount.ProtectValue(entry.Asset.AbsoluteUri);
                package.Files[0].DoodReferrer = entry.Page;
            }
            package.Name = package.Files[0].Name;
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static bool IsDoodPlaylist(Uri address) => IsDoodStorage(address) &&
        address.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    private static void AddDoodFile(Package package, Uri source, string title, long? size, SavedAccount account,
        string relative = null, bool listed = false)
    {
        string name = FileNames.Safe(Path.HasExtension(title) && FileNames.Extension(title).ToLowerInvariant() is ".mp4" or ".webm" ?
            title : title + ".mp4");
        package.Files.Add(new DownloadFile
        {
            Url = source, Name = name, Size = size, Category = FileCategory.Video, RequiresAccount = account != null,
            RelativeFolder = relative, DoodListed = listed,
            FileAccount = account == null ? null : new DownloadAccount(account.Provider, account.Name),
            HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: 10, ProbeRanges: true, MaximumChunks: 2)
        });
    }

    private static void RequireDoodAccount(DownloadFile file, SavedAccount account)
    {
        if (file.RequiresAccount && (account is not { Enabled: true, Provider: DoodStream } ||
            file.FileAccount is { } bound && !string.Equals(account.Name, bound.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the DoodStream account used to add this video.");
    }

    internal async Task<DownloadFile> PrepareListedDoodFile(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        RequireDoodAccount(file, account);
        var package = await DiscoverDoodStream(file.Url, null, file.RequiresAccount ? account : null, false, token);
        return package?.Files.FirstOrDefault();
    }

    private async Task<Uri> RenewDoodPlaylist(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        RequireDoodAccount(file, account);
        var current = await ResolveDoodVideo(file.Url, file.RequiresAccount ? account : null, true, token);
        return IsDoodPlaylist(current?.Asset) ? current.Asset :
            throw new IOException("DoodStream did not renew the saved playlist.");
    }

    private async Task<DownloadFile> ResolveQueuedDoodStream(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.RequiresAccount && account == null ||
            account != null && account is not { Enabled: true, Provider: DoodStream } ||
            saved.FileAccount?.Matches(account) == false)
            return null;
        var pages = ReadQueuedStreamPages(saved, source, address => IsDoodShare(address) && !IsDoodFolder(address))
            .GroupBy(address => DoodPath.Match(address.AbsolutePath).Groups["id"].Value, StringComparer.Ordinal)
            .Take(2).ToArray();
        if (pages.Length != 1) return null;
        var page = pages[0].First();
        var package = await DiscoverDoodStream(page, destination, account, false, token);
        var oldDelivery = DirectHttpAddress(saved.Url?.OriginalString);
        if (saved.Hls != null || IsDoodPlaylist(oldDelivery))
        {
            var matches = package?.Files.Where(file => IsMatchingPublishedHls(file.Hls, saved.Hls, oldDelivery)).Take(2).ToArray();
            if (matches?.Length != 1) return null;
            matches[0].Name = saved.Name;
            matches[0].RelativeFolder = saved.RelativeFolder;
            matches[0].Checksum = ReadQueuedChecksum(saved);
            return matches[0];
        }
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var current = package?.Files.Where(file => file.Hls == null).SingleOrDefault();
        if (current == null || current.ProtectedDoodDelivery == null ||
            !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        if (!current.Size.HasValue)
        {
            using var response = await OpenDoodStream(current, account, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token, allowBrowser: false);
            if (response.StatusCode != HttpStatusCode.PartialContent ||
                response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
                response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range) return null;
            current.Size = range.Length;
        }
        current.RelativeFolder = saved.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenDoodStream(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowBrowser = true)
    {
        RequireDoodAccount(file, account);
        var deliveryLock = doodDeliveryLocks.GetValue(file, _ => new SemaphoreSlim(1, 1));
        string failedDelivery = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Uri address;
            Uri referrer;
            string selected;
            await deliveryLock.WaitAsync(token);
            try
            {
                selected = file.ProtectedDoodDelivery;
                if (selected == null || selected == failedDelivery ||
                    !Uri.TryCreate(SavedAccount.ReadProtectedValue(selected), UriKind.Absolute, out address) || !IsDoodStorage(address))
                {
                    var entry = await ResolveDoodVideo(file.Url, file.RequiresAccount ? account : null, allowBrowser, token);
                    address = entry?.Asset;
                    if (address == null || address.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("DoodStream did not return a downloadable video.");
                    selected = file.ProtectedDoodDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
                    file.DoodReferrer = entry.Page;
                }
                referrer = IsDoodSite(file.DoodReferrer) ? file.DoodReferrer : file.Url;
            }
            finally { deliveryLock.Release(); }
            var response = await GetFollowing(address, token, (request, target) =>
            {
                if (!IsDoodStorage(target)) throw new InvalidDataException("DoodStream redirected outside its file delivery service.");
                request.Headers.Referrer = new Uri(referrer.GetLeftPart(UriPartial.Authority));
                range(request, target);
            });
            if (attempt == 0 && response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone)
            {
                response.Dispose();
                failedDelivery = selected;
                continue;
            }
            if (response.IsSuccessStatusCode && !IsDoodVideoResponse(response))
            {
                using (response) throw new IOException("DoodStream returned a page instead of a video.");
            }
            return RequireSavedDeliverySize(response, file, "DoodStream");
        }
        throw new IOException("DoodStream did not accept the renewed download address.");
    }
}
