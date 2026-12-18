using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Web.Script.Serialization;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml;
using System.Xml.Linq;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string ScribdProvider = "scribd.com";
    internal const string SdilejProvider = "sdilej.cz";
    internal const string SeedrProvider = "seedr.cc";
    private const string SendGbProvider = "sendgb.com";
    private const string SendFileProvider = "sendfile.su";
    private const string SendvidProvider = "sendvid.com";
    private static readonly Uri ScribdWeb = new("https://www.scribd.com/");
    private static readonly Uri SdilejWeb = new("https://sdilej.cz/");
    private static readonly Uri SeedrWeb = new("https://www.seedr.cc/");
    private static readonly Uri SendGbApi = new("https://api.sendgb.com/api/download/");
    private static readonly Uri SendspaceApi = new("https://api.sendspace.com/rest/");
    private static readonly Regex ScribdDocument = Route(@"/(?:doc|document|embeds?)/(?<value>[0-9]+)(?:/[^/]+)?");
    private static readonly Regex ScribdCollection = Route(@"/(?<kind>collections|user|author)/(?<value>[0-9]+)(?:/[^/]+)?");
    private static readonly Regex ScribdMetadata = new("""<script\b[^>]*\bdata-hypernova-key=["']doc_page["'][^>]*>(?<value>[\s\S]*?)</script>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ScribdFormat = new(@"\A[a-z0-9]{1,9}\z", RegexOptions.IgnoreCase);
    private static readonly Regex SdilejPath = Route(@"/(?<value>[a-f0-9]+)(?:/[^/]+)?");
    private static readonly Regex SeedrFile = Route(@"/download/file/(?<value>[0-9]+)");
    private static readonly Regex SeedrFolder = Route(@"/files(?:/(?<value>[0-9]+))?");
    private static readonly Regex SeedrArchive = Route(@"/download/archive/[a-f0-9]+");
    private static readonly Regex SendGbPath = Route(@"/(?:(?:[a-z]{2}/)?download/)?(?<value>[a-z0-9]{4,100})");
    private static readonly Regex SendFilePath = Route(@"/(?<value>[0-9]+)");
    private static readonly Regex SendvidPath = Route(@"/(?:embed/)?(?<value>[a-z0-9]+)");
    private static readonly Regex SendFileName = new(@"<td\b[^>]*>\s*Название\s*</td>\s*<td\b[^>]*>(?<value>[^<]+)",
        RegexOptions.IgnoreCase);
    private static readonly Regex SendFileSize = new(@"\((?<value>[0-9]+)B\)", RegexOptions.IgnoreCase);
    private static readonly Regex SendFileServer = new(@"\bserver_id\s*=\s*(?<value>[0-9]{1,6})\s*;");
    private static readonly Regex SendFileToken = new(@"\A[a-zA-Z0-9_.%+-]{1,500}\z");
    private static readonly Regex SendNowFolder = Route(@"/(?:s|e)/(?<value>[^/?#]+(?:/[^/?#]+)*)");
    private static readonly Regex SendNowPageLink = new(@"\A[0-9]{1,9}\z");
    internal Func<string, CancellationToken, Task<string>> RequestSendGbPassword { get; set; }

    internal static bool IsScribdSource(Uri source) => IsPostVideoAddress(source, ScribdProvider) &&
        (ScribdDocument.IsMatch(source.AbsolutePath) || ScribdCollection.IsMatch(source.AbsolutePath));

    internal static bool IsSdilejSource(Uri source) => IsPostVideoAddress(source, SdilejProvider) && SdilejPath.IsMatch(source.AbsolutePath);

    internal static bool IsSeedrSource(Uri source) => IsPostVideoAddress(source, SeedrProvider) &&
        (SeedrFile.IsMatch(source.AbsolutePath) || SeedrFolder.IsMatch(source.AbsolutePath) ||
        SeedrArchive.IsMatch(source.AbsolutePath) && !string.IsNullOrEmpty(HttpUtility.ParseQueryString(source.Query)["token"]));

    internal static bool IsSendspaceForAccount(Uri source) => source != null && NormalizeSendspacePage(source) is { } page && IsSendspaceFile(page);

    private static bool IsSendGbSource(Uri source) => IsPostVideoAddress(source, SendGbProvider) && SendGbId(source).Length > 0;
    private static bool IsSendFileSource(Uri source) => IsPostVideoAddress(source, SendFileProvider) && SendFilePath.IsMatch(source.AbsolutePath);
    private static bool IsSendvidSource(Uri source) => IsPostVideoAddress(source, SendvidProvider) && SendvidPath.IsMatch(source.AbsolutePath);

    private static string SendGbId(Uri source)
    {
        if (source.AbsolutePath.Equals("/upload/", StringComparison.OrdinalIgnoreCase))
        {
            string value = HttpUtility.ParseQueryString(source.Query)["utm_source"] ?? "";
            return SendGbPath.IsMatch("/" + value) ? value : "";
        }
        return FilePageValue(SendGbPath, source.AbsolutePath);
    }

    private static CookieContainer SCookies(SavedAccount account, Uri origin, string provider)
    {
        var cookies = new CookieContainer();
        string header = account is { Enabled: true } && account.Provider == provider
            ? ReadSiteCookieHeader(account.Secret(), provider, origin.Host) : null;
        if (header != null) ImportTakefileSession(cookies, origin, header, provider);
        return cookies;
    }

    private async Task CheckScribdAccount(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, ScribdWeb, ScribdProvider);
        if (cookies.Count == 0) throw new IOException("Enter an authorized Scribd browser session.");
        var (_, html) = await ReadScopedMemberPage(ScribdWeb, new Uri(ScribdWeb, "account-settings/account"), cookies, token, siteName: "Scribd");
        if (!html.Contains("/logout") && !Regex.IsMatch(html, "\"isLoggedIn\"\\s*:\\s*true"))
            throw new IOException("Scribd did not confirm the browser session.");
        account.EngineStatus = "Signed in";
    }

    private async Task<DownloadFile> ReadScribdDocument(Uri source, CookieContainer cookies, CancellationToken token)
    {
        string id = FilePageValue(ScribdDocument, source.AbsolutePath);
        if (id.Length == 0) return null;
        var (page, html) = await ReadScopedMemberPage(ScribdWeb, new Uri(ScribdWeb, source.PathAndQuery), cookies, token, siteName: "Scribd");
        Match script = ScribdMetadata.Match(html);
        if (!script.Success) return null;
        string json = script.Groups["value"].Value.Trim().TrimStart('<', '!', '-').TrimEnd('>', '-', '!').Trim();
        var state = ReadProviderJsonObject(json);
        var document = Map(state, "wordDocument") ?? Map(Map(state, "page"), "word_document");
        if (document == null) return null;
        var formats = AlfafileRows(document, "formats").Where(row => ScribdFormat.IsMatch(Get(row, "extension") ?? "")).ToArray();
        string requested = source.Fragment.StartsWith("#format-", StringComparison.Ordinal) ? source.Fragment.Substring(8) : null;
        var chosen = requested != null ? formats.FirstOrDefault(row => Get(row, "extension") == requested) :
            formats.FirstOrDefault(row => string.Equals(Get(row, "extension"), "pdf", StringComparison.OrdinalIgnoreCase)) ?? formats.FirstOrDefault();
        if (chosen == null) return null;
        string extension = Get(chosen, "extension");
        string title = Get(document, "title") ?? EGalleryTitle(page, html);
        string name = FileNames.Safe(title + "." + extension);
        return new DownloadFile
        {
            Name = name, Size = Number(chosen, "filesize"), Category = FileNames.Category(name),
            Url = new UriBuilder(page) { Fragment = "format-" + extension }.Uri,
            HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1)
        };
    }

    private async Task<Package> DiscoverScribd(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsScribdSource(source)) return null;
        var cookies = SCookies(account, ScribdWeb, ScribdProvider);
        var package = new Package { Source = source, Destination = destination, Name = "Scribd documents", Account = cookies.Count > 0 ? account : null };
        if (ScribdDocument.IsMatch(source.AbsolutePath))
        {
            if (await ReadScribdDocument(source, cookies, token) is not { } file) return null;
            if (cookies.Count > 0) BindFileToAccount(file, account);
            package.Name = file.Name;
            package.Files.Add(file);
            return package;
        }
        if (!expand) return null;

        Match collection = ScribdCollection.Match(source.AbsolutePath);
        string id = collection.Groups["value"].Value;
        string endpoint = collection.Groups["kind"].Value == "collections"
            ? $"collections/{id}/get_collection_documents?page="
            : $"profiles/content.json?content_key=all_documents&id={id}&page=";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 1; ; index++)
        {
            var (page, html) = await ReadScopedMemberPage(ScribdWeb, new Uri(ScribdWeb, endpoint + index), cookies, token, siteName: "Scribd");
            if (html.TrimStart().StartsWith("{", StringComparison.Ordinal))
            {
                var response = ReadProviderJsonObject(html);
                html = Get(response, "html") ?? Get(response, "content") ?? html;
            }
            int before = seen.Count;
            foreach (var address in SPageLinks(page, html).Where(IsScribdSource))
            {
                string docId = FilePageValue(ScribdDocument, address.AbsolutePath);
                if (docId.Length == 0 || !seen.Add(docId)) continue;
                try
                {
                    if (await ReadScribdDocument(address, cookies, token) is not { } file) continue;
                    if (cookies.Count > 0) BindFileToAccount(file, account);
                    package.Files.Add(file);
                }
                catch (IOException) when (!token.IsCancellationRequested) { }
            }
            if (seen.Count == before) break;
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenScribd(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, ScribdProvider);
        var cookies = SCookies(account, ScribdWeb, ScribdProvider);
        if (file.RequiresAccount && cookies.Count == 0) throw new IOException("Select the Scribd account used to add this document.");
        var refreshed = await ReadScribdDocument(file.Url, cookies, token);
        if (refreshed == null) throw new IOException("Scribd no longer offers this document in its selected format.");
        string id = FilePageValue(ScribdDocument, refreshed.Url.AbsolutePath);
        string extension = refreshed.Url.Fragment.Substring(8);
        var address = new Uri(ScribdWeb, $"document_downloads/{id}?extension={Uri.EscapeDataString(extension)}");
        return await OpenSScopedDelivery(file, ScribdWeb, address, cookies, range, token);
    }

    private async Task<HttpResponseMessage> OpenSScopedDelivery(DownloadFile file, Uri origin, Uri address, CookieContainer cookies,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("The provider returned an invalid download address.");
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("The file redirected to an invalid address.");
            if (IsTakefileOrigin(origin, target))
            {
                string cookie = cookies.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
                request.Headers.Referrer = origin;
            }
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The provider returned a webpage instead of the file.");
        }
        return response;
    }

    private async Task<CookieContainer> OpenSdilejAccount(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, SdilejWeb, SdilejProvider);
        if (account is not { Enabled: true, Provider: SdilejProvider }) return cookies;
        string secret = account.Secret();
        if (cookies.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(secret))
                throw new IOException("Enter the Sdilej account name and password.");
            var (page, html) = await ReadScopedMemberPage(SdilejWeb, new Uri(SdilejWeb, "prihlasit"), cookies, token, siteName: "Sdilej");
            var login = TakefileForms.Matches(html).Cast<Match>()
                .FirstOrDefault(form => ReadHtmlAttribute(form.Groups["attributes"].Value, "id") == "loginform");
            if (login == null) throw new IOException("Sdilej did not provide a supported sign-in form.");
            var (action, fields) = ReadRegionalForm(SdilejWeb, page, login.Value, (_, _) => true);
            if (action == null) throw new IOException("Sdilej did not provide a supported sign-in form.");
            fields["login"] = account.Name;
            fields["heslo"] = secret;
            var (_, result) = await ReadScopedMemberPage(SdilejWeb, action, cookies, token, fields, "Sdilej");
            if (result.Contains("logout.php")) return cookies;
        }
        var (_, profile) = await ReadScopedMemberPage(SdilejWeb, SdilejWeb, cookies, token, siteName: "Sdilej");
        if (!profile.Contains("logout.php")) throw new IOException("Sdilej did not confirm the saved account.");
        return cookies;
    }

    private async Task CheckSdilejAccount(SavedAccount account, CancellationToken token)
    {
        await OpenSdilejAccount(account, token);
        account.EngineStatus = "Signed in";
    }

    private async Task<(Uri Address, string Name, CookieContainer Cookies)> ResolveSdilej(Uri source, SavedAccount account, CancellationToken token)
    {
        var cookies = await OpenSdilejAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(SdilejWeb, new Uri(SdilejWeb, source.PathAndQuery), cookies, token, siteName: "Sdilej");
        Uri delivery = null;
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            var target = ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (!IsPostVideoAddress(target, SdilejProvider) || target.Scheme != "https") continue;
            string label = SendspaceText(anchor.Groups["label"].Value);
            if (target.AbsolutePath == "/sdilej_profi.php" && cookies.Count > 0) { delivery = target; break; }
            if (label.StartsWith("Stáhnout FREE", StringComparison.OrdinalIgnoreCase)) delivery ??= target;
        }
        string name = WebUtility.HtmlDecode(Regex.Match(html, """(?:title|class)=["'](?:filename|file-name)["'][^>]*>([^<]+)""",
            RegexOptions.IgnoreCase).Groups[1].Value).Trim();
        return (delivery, name.Length > 0 ? name : EGalleryTitle(page, html), cookies);
    }

    private async Task<Package> DiscoverSdilej(Uri source, string destination, SavedAccount account, CancellationToken token, bool allowBrowser = true)
    {
        if (!IsSdilejSource(source)) return null;
        var (delivery, name, _) = await ResolveSdilej(source, account, token);
        if (delivery == null)
        {
            if (!allowBrowser || RequestBrowserLink == null) return null;
            var (selected, _) = await RequestBrowserLink(JPublicAddress(source), token);
            if (!IsPublishedFileDelivery(selected) || IsSdilejSource(selected)) return null;
            var found = await DiscoverBundleTargets(new[] { selected }, destination, token);
            return found.Count == 1 ? found[0] : null;
        }
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name), Account = account?.Provider == SdilejProvider ? account : null };
        AddEGalleryFile(package, JPublicAddress(source), name);
        BindFileToAccount(package.Files.Last(), package.Account);
        return package;
    }

    private async Task<HttpResponseMessage> OpenSdilej(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, SdilejProvider);
        var (address, _, cookies) = await ResolveSdilej(file.Url, account, token);
        if (address == null) throw new IOException("Sdilej requires another download step in the browser.");
        return await OpenSScopedDelivery(file, SdilejWeb, address, cookies, range, token);
    }

    private static void SeedrHeaders(HttpRequestMessage request)
    {
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
    }

    private async Task<CookieContainer> OpenSeedrAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: SeedrProvider }) throw new IOException("Select a Seedr account.");
        var cookies = SCookies(account, SeedrWeb, SeedrProvider);
        if (cookies.Count > 0) return cookies;
        string password = account.Secret();
        if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(password))
            throw new IOException("Enter the Seedr credentials or an authorized browser session.");
        var (_, page) = await ReadScopedMemberPage(SeedrWeb, new Uri(SeedrWeb, "auth/pages/signup"), cookies, token, siteName: "Seedr");
        if (Regex.IsMatch(page, @"(?:h-captcha|g-recaptcha|data-sitekey)", RegexOptions.IgnoreCase))
            throw new IOException("Sign in to Seedr in the browser and use the authorized session.");
        var fields = new Dictionary<string, string> { ["username"] = account.Name, ["password"] = password, ["rememberme"] = "on" };
        await ReadScopedMemberPage(SeedrWeb, new Uri(SeedrWeb, "auth/login"), cookies, token, fields, "Seedr", SeedrHeaders);
        return cookies;
    }

    private async Task<Dictionary<string, object>> ReadSeedr(string path, CookieContainer cookies, CancellationToken token)
    {
        var (_, content) = await ReadScopedMemberPage(SeedrWeb, new Uri(SeedrWeb, path), cookies, token, siteName: "Seedr", headers: SeedrHeaders);
        return ReadProviderJsonObject(content);
    }

    private async Task CheckSeedrAccount(SavedAccount account, CancellationToken token)
    {
        var cookies = await OpenSeedrAccount(account, token);
        var profile = await ReadSeedr("account/settings", cookies, token);
        if (string.IsNullOrWhiteSpace(Get(Map(profile, "account"), "email"))) throw new IOException("Seedr did not confirm the account.");
        account.EngineStatus = "Signed in";
    }

    private async Task<IReadOnlyList<Package>> DiscoverSeedr(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsSeedrSource(source)) return null;
        if (SeedrArchive.IsMatch(source.AbsolutePath))
        {
            var package = new Package { Source = source, Destination = destination, Name = "Seedr archive" };
            AddEGalleryFile(package, new Uri(SeedrWeb, source.PathAndQuery), "Seedr archive.zip");
            return new[] { package };
        }

        string id = FilePageValue(SeedrFile, source.AbsolutePath);
        if (id.Length == 0 && !expand) return null;
        var cookies = await OpenSeedrAccount(account, token);
        if (id.Length > 0)
        {
            var file = await ReadSeedr($"download/file/{id}/url", cookies, token);
            string name = Get(file, "name");
            if (string.IsNullOrWhiteSpace(name) || !IsPublishedFileDelivery(ReadMediaLink(SeedrWeb, Get(file, "url")))) return null;
            var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name), Account = account };
            AddEGalleryFile(package, new Uri(SeedrWeb, $"download/file/{id}"), name, Number(file, "size"));
            BindFileToAccount(package.Files.Last(), account);
            return new[] { package };
        }

        var packages = new List<Package>();
        string folderId = FilePageValue(SeedrFolder, source.AbsolutePath);
        var pending = new Queue<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue(folderId.Length > 0 ? folderId : "0");
        while (pending.Count > 0)
        {
            string folder = pending.Dequeue();
            if (!seen.Add(folder)) continue;
            var listing = await ReadSeedr($"fs/folder/{folder}/items", cookies, token);
            var address = new Uri(SeedrWeb, $"files/{folder}");
            string title = (Get(listing, "path") ?? "").Trim('/');
            var package = new Package { Source = address, Destination = destination, Name = title.Length > 0 ? FileNames.Safe(title) : "Seedr files", Account = account };
            foreach (var entry in AlfafileRows(listing, "files"))
            {
                string item = Get(entry, "id") ?? "";
                string name = Get(entry, "name");
                if (!SaveTvId.IsMatch(item) || string.IsNullOrWhiteSpace(name)) continue;
                AddEGalleryFile(package, new Uri(SeedrWeb, $"download/file/{item}"), name, Number(entry, "size"));
                BindFileToAccount(package.Files.Last(), account);
                string hash = Get(entry, "hash");
                if (hash != null && Regex.IsMatch(hash, @"\A[a-f0-9]{32}\z", RegexOptions.IgnoreCase)) package.Files.Last().Checksum = hash;
            }
            if (package.Files.Count > 0) packages.Add(package);
            foreach (var child in AlfafileRows(listing, "folders"))
            {
                string item = Get(child, "id") ?? "";
                if (item != "0" && SaveTvId.IsMatch(item) && !seen.Contains(item)) pending.Enqueue(item);
            }
        }
        return packages;
    }

    private async Task<HttpResponseMessage> OpenSeedr(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (SeedrArchive.IsMatch(file.Url.AbsolutePath))
            return await OpenKFileDelivery(file, new Uri(SeedrWeb, file.Url.PathAndQuery), range, token);
        account = SelectBoundProviderAccount(file, account, SeedrProvider);
        string id = FilePageValue(SeedrFile, file.Url.AbsolutePath);
        var cookies = await OpenSeedrAccount(account, token);
        var info = await ReadSeedr($"download/file/{id}/url", cookies, token);
        var delivery = ReadMediaLink(SeedrWeb, Get(info, "url"));
        if (!IsPublishedFileDelivery(delivery)) throw new IOException("Seedr did not provide the requested file.");
        return await OpenSScopedDelivery(file, SeedrWeb, delivery, cookies, range, token);
    }

    internal static bool IsSShareForAccount(Uri source, string provider) => source is { IsAbsoluteUri: true } &&
        (provider is SendNow or Seedgrabber && AnonymousShareProvider(source) == provider ||
         provider == SendNow && SendNowDomains.Any(domain => IsPostVideoAddress(source, domain)) && SendNowFolder.IsMatch(source.AbsolutePath));

    private async Task<Package> DiscoverSendNowFolder(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string host = source.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? source.Host.Substring(4) : source.Host;
        if (!SendNowDomains.Contains(host) || !IsPostVideoAddress(source, host) ||
            !SendNowFolder.IsMatch(source.AbsolutePath)) return null;
        var origin = new Uri("https://send.now/");
        string slug = FilePageValue(SendNowFolder, source.AbsolutePath);
        var start = new Uri(origin, "/s/" + slug);
        var cookies = account?.Provider == SendNow ? await OpenShareSiteSession(account, token) : new CookieContainer();
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(Uri.UnescapeDataString(slug)), Account = cookies.Count > 0 ? account : null };
        var seen = new HashSet<Uri>();
        var visited = new HashSet<Uri>();
        for (Uri current = start; current != null && visited.Add(current);)
        {
            var (page, html) = await ReadScopedMemberPage(origin, current, cookies, token, siteName: "Send.now");
            Uri next = null;
            string index = HttpUtility.ParseQueryString(page.Query)["page"] ?? "1";
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                var address = ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (!IsTakefileOrigin(origin, address)) continue;
                if (AnonymousShareProvider(address) == SendNow && seen.Add(address))
                {
                    string name = SendspaceText(link.Groups["label"].Value);
                    AddEGalleryFile(package, address, string.IsNullOrWhiteSpace(name) ? null : name);
                    package.Files.Last().AnonymousShare = true;
                    package.Files.Last().RequiresAccount = package.Account != null;
                    package.Files.Last().HttpPolicy = SharePolicy(SendNow, account);
                }
                var query = HttpUtility.ParseQueryString(address.Query);
                if (query["op"] == "user_public" && SendNowPageLink.IsMatch(query["page"] ?? "") &&
                    int.TryParse(index, out int pageNumber) && int.TryParse(query["page"], out int candidate) && candidate == pageNumber + 1)
                    next = address;
            }
            current = next;
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static bool SendGbUnlocked(Dictionary<string, object> entry, Dictionary<string, object> transfer) =>
        IsArchiveFlagSet(Get(entry, "is_unlocked") ?? Get(transfer, "is_unlocked"));

    private async Task<Dictionary<string, object>> ReadSendGbTransfer(string id, string password, CancellationToken token)
    {
        string query = password == null ? "" : "?password=" + Uri.EscapeDataString(password);
        return await ReadSProviderJson(new Uri(SendGbApi, id + query), token) as Dictionary<string, object>;
    }

    private async Task<Package> DiscoverSendGb(Uri source, string destination, CancellationToken token, bool allowPasswordPrompt = true,
        string savedPassword = null)
    {
        if (!IsSendGbSource(source)) return null;
        string id = SendGbId(source);
        string password = SavedAccount.ReadProtectedValue(savedPassword);
        var transfer = await ReadSendGbTransfer(id, password, token);
        if (transfer == null || !IsArchiveFlagSet(Get(transfer, "ok"))) return null;
        if (IsArchiveFlagSet(Get(transfer, "is_protected")) && !SendGbUnlocked(transfer, transfer))
        {
            if (!allowPasswordPrompt || RequestSendGbPassword == null) return null;
            password = await RequestSendGbPassword(Get(transfer, "transfer_name") ?? SendGbProvider, token);
            if (string.IsNullOrEmpty(password)) return null;
            using var verify = new HttpRequestMessage(HttpMethod.Post, new Uri(SendGbApi, id + "/verify-password"));
            verify.Content = new StringContent(new JavaScriptSerializer().Serialize(new { password }), Encoding.UTF8, "application/json");
            using var validation = await SendForHeaders(verify, token);
            if (!validation.IsSuccessStatusCode ||
                !IsArchiveFlagSet(Get(ReadProviderJsonObject(await ReadText(validation.Content, token)), "ok")))
                throw new IOException("SendGB did not accept the transfer password.");
            transfer = await ReadSendGbTransfer(id, password, token);
            if (transfer == null || !SendGbUnlocked(transfer, transfer)) throw new IOException("SendGB did not accept the transfer password.");
        }
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(Get(transfer, "transfer_name") ?? id) };
        string protectedPassword = password == null ? null : savedPassword ?? SavedAccount.ProtectValue(password);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in AlfafileRows(transfer, "files").Where(row => SendGbUnlocked(row, transfer)))
        {
            string selection = Get(row, "selection_id");
            string name = Get(row, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (string.IsNullOrEmpty(selection) && AlfafileRows(transfer, "files").Skip(1).Any()) continue;
            if (!seen.Add(selection ?? "")) continue;
            var address = new UriBuilder("https", "www.sendgb.com") { Path = "/download/" + id, Fragment = "file-" + Uri.EscapeDataString(selection ?? "") }.Uri;
            AddEGalleryFile(package, address, name, Number(row, "size"));
            package.Files.Last().ProtectedSendGbPassword = protectedPassword;
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenSendGb(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string id = SendGbId(file.Url);
        string password = SavedAccount.ReadProtectedValue(file.ProtectedSendGbPassword);
        string selection = file.Url.Fragment.StartsWith("#file-", StringComparison.Ordinal) ? Uri.UnescapeDataString(file.Url.Fragment.Substring(6)) : "";
        var transfer = await ReadSendGbTransfer(id, password, token);
        if (transfer == null || !IsArchiveFlagSet(Get(transfer, "ok"))) throw new IOException("SendGB did not return the original transfer.");
        var rows = AlfafileRows(transfer, "files").ToArray();
        var row = selection.Length > 0 ? rows.SingleOrDefault(entry => Get(entry, "selection_id") == selection)
            : rows.Length == 1 ? rows[0] : null;
        string key = Get(row, "key");
        if (row == null || string.IsNullOrWhiteSpace(key) || !SendGbUnlocked(row, transfer))
            throw new IOException("SendGB did not authorize the selected file.");
        string query = "key=" + Uri.EscapeDataString(key) + (password == null ? "" : "&password=" + Uri.EscapeDataString(password));
        var response = await ReadSProviderJson(new Uri(SendGbApi, $"{id}/presign?{query}"), token) as Dictionary<string, object>;
        var delivery = ReadMediaLink(SendGbApi, Get(response, "url"));
        if (!IsPublishedFileDelivery(delivery)) throw new IOException("SendGB did not provide a download address.");
        return await OpenKFileDelivery(file, delivery, range, token, new UriBuilder(file.Url) { Fragment = "" }.Uri);
    }

    private async Task<Package> DiscoverSendFile(Uri source, string destination, CancellationToken token)
    {
        if (!IsSendFileSource(source)) return null;
        var (page, html) = await ReadSendFilePage(source, token);
        if (html == null || !SendFileServer.IsMatch(html)) return null;
        string title = WebUtility.HtmlDecode(FilePageValue(SendFileName, html)).Trim();
        if (title.Length == 0) title = EGalleryTitle(page, html);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title) };
        AddEGalleryFile(package, page, title, long.TryParse(FilePageValue(SendFileSize, html), out long size) ? size : null);
        package.Files.Last().HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: 1, MaximumChunks: 3);
        return package;
    }

    private Task<(Uri Page, string Html)> ReadSendFilePage(Uri source, CancellationToken token)
    {
        string id = FilePageValue(SendFilePath, source.AbsolutePath);
        return ReadScopedFilePage(source, target => target.Host is (SendFileProvider or "www.sendfile.su") &&
            FilePageValue(SendFilePath, target.AbsolutePath) == id, token);
    }

    private async Task<(Uri Page, string Html)> ReadScopedFilePage(Uri source, Func<Uri, bool> matches, CancellationToken token)
    {
        using var response = await GetFollowing(new UriBuilder(source) { Fragment = "" }.Uri, token, (_, target) =>
        {
            if (!IsDebridPublicLink(target) || !matches(target) || source.Scheme == "https" && target.Scheme != "https")
                throw new InvalidDataException("The service redirected outside the selected file page.");
        });
        return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"
            ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
    }

    private async Task<HttpResponseMessage> OpenLegacyPublicFile(DownloadFile file, Uri delivery, Func<Uri, bool> matches,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await GetFollowing(delivery, token, (request, target) =>
        {
            if (!IsDebridPublicLink(target) || !matches(target) || delivery.Scheme == "https" && target.Scheme != "https")
                throw new InvalidDataException("The service redirected outside the selected public file.");
            range?.Invoke(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The service returned a page instead of the requested file.");
        }
        return RequireSavedDeliverySize(response, file, delivery.Host);
    }

    private async Task<HttpResponseMessage> OpenSendFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, html) = await ReadSendFilePage(file.Url, token);
        string id = FilePageValue(SendFilePath, file.Url.AbsolutePath);
        string server = html == null ? "" : FilePageValue(SendFileServer, html);
        if (server.Length == 0 || id.Length == 0) throw new IOException("SendFile did not publish a file server.");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(page, "/get_download_link.php"));
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["file_id"] = id });
        using var response = await SendForHeaders(request, token);
        string key = response.IsSuccessStatusCode ? (await ReadText(response.Content, token)).Trim() : "";
        if (!SendFileToken.IsMatch(key) || key is "." or "..") throw new IOException("SendFile did not provide a file token.");
        string host = $"s{server}.sendfile.su";
        string prefix = $"/download/{id}/";
        var delivery = new Uri($"{page.Scheme}://{host}{prefix}{Uri.EscapeDataString(Uri.UnescapeDataString(key))}");
        return await OpenLegacyPublicFile(file, delivery, target => target.Host == host &&
            target.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal), range, token);
    }

    private async Task<(Uri Page, Uri Delivery, string Title)> ResolveSendvid(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), SendvidProvider, token);
        if (html == null) return default;
        var address = SaintPlayerSource.Matches(html).Cast<Match>().Select(tag =>
            ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["value"].Value, "src")))
            .FirstOrDefault(link => IsPublishedFileDelivery(link) && link.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
        return (page, address, EGalleryTitle(page, html));
    }

    private async Task<Package> DiscoverSendvid(Uri source, string destination, CancellationToken token)
    {
        if (!IsSendvidSource(source)) return null;
        var (page, delivery, title) = await ResolveSendvid(source, token);
        if (delivery == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = title };
        AddEGalleryFile(package, page, title.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? title : title + ".mp4");
        return package;
    }

    private async Task<HttpResponseMessage> OpenSendvid(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, delivery, _) = await ResolveSendvid(file.Url, token);
        if (delivery == null) throw new IOException("Sendvid did not publish a video source.");
        return await OpenKFileDelivery(file, delivery, range, token, page);
    }

    private async Task<XDocument> ReadSendspaceAccountApi(SavedAccount account, string method, string id, CancellationToken token)
    {
        string session = account is { Enabled: true, Provider: Sendspace } ? account.Secret()?.Trim() : null;
        if (session?.StartsWith("session_key=", StringComparison.OrdinalIgnoreCase) == true) session = session.Substring(12);
        if (!ValidPortalToken(session)) throw new IOException("Enter an authorized Sendspace session key.");
        string body = $"?method={method}&response_format=xml&session_key={Uri.EscapeDataString(session)}";
        if (id != null) body += "&file_id=" + Uri.EscapeDataString(id);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(SendspaceApi, body));
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"Sendspace returned HTTP {(int)response.StatusCode}.");
        using var text = new StringReader(await ReadText(response.Content, token));
        using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 1024 * 1024 });
        return XDocument.Load(reader);
    }

    private async Task CheckSendspaceAccount(SavedAccount account, CancellationToken token)
    {
        if (IsSendspaceBrowserCredential(account.Secret()))
        {
            await OpenSendspaceBrowserSession(account, token);
            account.EngineStatus = "Signed in";
            return;
        }
        var data = await ReadSendspaceAccountApi(account, "auth.checksession", null, token);
        bool valid = data.Descendants().Any(element => element.Name.LocalName == "session" &&
            (element.Value == "ok" || (string)element.Attribute("status") == "ok" || (string)element.Attribute("session") == "ok")) ||
            data.Descendants().Attributes("session").Any(attribute => attribute.Value == "ok");
        if (!valid) throw new IOException("Sendspace did not confirm the session key.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Package> DiscoverSendspaceAccount(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (account?.Provider != Sendspace || !IsSendspaceForAccount(source)) return null;
        var page = NormalizeSendspacePage(source);
        if (IsSendspaceBrowserCredential(account.Secret()))
        {
            var session = await OpenSendspaceBrowserSession(account, token);
            var file = await ReadSendspaceFile(new Uri(SendspaceWeb, page.PathAndQuery), token, session);
            BindFileToAccount(file, account);
            file.HttpPolicy = new SavedHttpPolicy(true, false, 750, MaximumChunks: 1);
            var browserPackage = new Package { Source = source, Destination = destination, Name = FileNames.Safe(file.Name), Account = account };
            browserPackage.Files.Add(file);
            return browserPackage;
        }
        var info = await ReadSendspaceAccountApi(account, "download.getinfo", page.AbsoluteUri, token);
        var entry = info.Descendants().FirstOrDefault(element => IsPublishedFileDelivery(ReadMediaLink(page, (string)element.Attribute("url"))));
        if (entry == null) return null;
        string name = (string)entry.Attribute("name") ?? (string)entry.Attribute("file_name") ?? Path.GetFileName(page.AbsolutePath);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name), Account = account };
        AddEGalleryFile(package, page, name, long.TryParse((string)entry.Attribute("size"), out long size) ? size : null);
        BindFileToAccount(package.Files.Last(), account);
        package.Files.Last().HttpPolicy = new SavedHttpPolicy(true, false, 750, MaximumChunks: 1);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedSTransfer(DownloadFile file, string destination, SavedAccount account, CancellationToken token,
        Uri packageSource = null)
    {
        try
        {
            string provider = file.EngineHost switch
            {
                "sendgbcom" or "sendgbcomfolder" => SendGbProvider,
                "sendfilesu" => SendFileProvider,
                "sendvidcom" => SendvidProvider,
                _ => file.EngineHost
            };
            if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account?.Provider != provider ||
                file.HasSegmentedMedia) return null;
            bool IsItem(Uri address) => provider switch
            {
                ScribdProvider => IsScribdSource(address) && ScribdDocument.IsMatch(address.AbsolutePath),
                SdilejProvider => IsSdilejSource(address),
                SeedrProvider => IsSeedrSource(address) && !SeedrFolder.IsMatch(address.AbsolutePath),
                SendGbProvider => IsSendGbSource(address),
                SendFileProvider => IsSendFileSource(address),
                SendvidProvider => IsSendvidSource(address),
                Sendspace => IsSendspaceForAccount(address),
                _ => false
            };
            var source = IsItem(file.Url) ? file.Url : IsItem(packageSource) ? packageSource : null;
            if (source == null && provider is SendFileProvider or Sendspace)
            {
                var retained = ReadQueuedStreamPages(file, packageSource, IsItem)
                    .GroupBy(address => provider == SendFileProvider ? FilePageValue(SendFilePath, address.AbsolutePath) :
                        NormalizeSendspacePage(address).AbsolutePath, StringComparer.Ordinal).Take(2).ToArray();
                if (retained.Length == 1)
                    source = retained[0].First();
            }
            if (source == null) return null;
            var properties = ReadQueuedProperties(file);
            if (provider == ScribdProvider)
            {
                string format = Get(properties, "PROPERTY_DOWNLOADLINK_LAST_CHOSEN_FORMAT") ?? Path.GetExtension(file.Name).TrimStart('.');
                if (ScribdFormat.IsMatch(format)) source = new UriBuilder(source) { Fragment = "format-" + format }.Uri;
            }

            Package package = provider switch
            {
                ScribdProvider => await DiscoverScribd(source, destination, account, false, token),
                SdilejProvider => await DiscoverSdilej(source, destination, account, token, allowBrowser: false),
                SeedrProvider => (await DiscoverSeedr(source, destination, account, false, token))?.SingleOrDefault(),
                SendGbProvider => await DiscoverSendGb(source, destination, token, allowPasswordPrompt: false,
                    savedPassword: file.ProtectedSendGbPassword),
                SendFileProvider => await DiscoverSendFile(source, destination, token),
                SendvidProvider => await DiscoverSendvid(source, destination, token),
                Sendspace => await DiscoverSendspaceAccount(source, destination, account, token),
                _ => null
            };
            if (package == null) return null;
            string selection = provider == SendGbProvider
                ? (source.Fragment.StartsWith("#file-", StringComparison.Ordinal) ? Uri.UnescapeDataString(source.Fragment.Substring(6)) :
                    Get(properties, "selection_id")) : null;
            Uri direct = !IsItem(file.Url) && IsPublishedFileDelivery(file.Url) ? file.Url : null;
            var matches = package.Files.Where(candidate =>
                string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) &&
                (selection == null || Uri.UnescapeDataString(candidate.Url.Fragment) == "#file-" + selection) &&
                (candidate.Size == null || MatchesQueuedMetadata(file, candidate, null))).Take(2).ToArray();
            if (matches.Length != 1) return null;
            var match = matches[0];
            match.RelativeFolder = file.RelativeFolder ?? match.RelativeFolder;
            if (direct == null && match.Size.HasValue)
                return RestoreIdentifiedQueuedFile(file, match, QueuedChecksum(file, properties));
            return await ProbeQueuedFile(file, match, (item, range, cancel) => provider switch
            {
                ScribdProvider => OpenScribd(item, account, range, cancel),
                SdilejProvider => OpenSdilej(item, account, range, cancel),
                SeedrProvider => OpenSeedr(item, account, range, cancel),
                SendGbProvider => OpenSendGb(item, range, cancel),
                SendFileProvider => OpenSendFile(item, range, cancel),
                SendvidProvider => OpenSendvid(item, range, cancel),
                _ => OpenSendspaceAccount(item, account, range, cancel)
            }, token, direct);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or HttpRequestException or TimeoutException or RegexMatchTimeoutException or XmlException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> OpenSendspaceAccount(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, Sendspace);
        var page = NormalizeSendspacePage(file.Url);
        if (IsSendspaceBrowserCredential(account.Secret()))
        {
            var session = await OpenSendspaceBrowserSession(account, token);
            return RequireSavedDeliverySize(await OpenSendspace(new Uri(SendspaceWeb, page.PathAndQuery), range, token, session), file, "Sendspace");
        }
        var info = await ReadSendspaceAccountApi(account, "download.getinfo", page.AbsoluteUri, token);
        var delivery = info.Descendants().Attributes("url").Select(attribute => ReadMediaLink(page, attribute.Value))
            .FirstOrDefault(IsPublishedFileDelivery);
        if (delivery == null) throw new IOException("Sendspace did not authorize a download for this account.");
        return await OpenKFileDelivery(file, delivery, range, token, page);
    }
}
