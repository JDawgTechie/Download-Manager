using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string FilesMonster = "filesmonster.com";
    internal const string FlashFiles = "flash-files.com";
    internal const string FilestoreTo = "filestore.to";
    private const string FileUploadNet = "file-upload.net";
    private static readonly Uri FlashFilesOrigin = new("https://flash-files.com/");
    private static readonly Regex FlashFilePath = new(@"\A/[a-z0-9_-]{3,160}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FlashFileName = new("""Filename\s*:\s*(?:<span[^>]*>)?\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FlashFileSize = new("""Filesize\s*:\s*(?:<span[^>]*>)?\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Uri MonsterOrigin = new("https://filesmonster.com/");
    private static readonly Uri FilestoreToOrigin = new("https://filestore.to/");
    private static readonly Regex MonsterId = new(@"\A[a-z0-9_-]{1,200}\z", RegexOptions.IgnoreCase);
    private static readonly Regex MonsterRoute = new(@"\A/(?:player/v[0-9]+/video/[a-z0-9_-]+|dl/[a-z0-9_-]+/free/[^?#]+)\z", RegexOptions.IgnoreCase);
    private static readonly Regex MonsterName = new("""(?:\bclass=["']filename["'][^>]*>|File\s*name\s*:\s*</td>\s*<td[^>]*>)\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MonsterSize = new("""(?:\bclass=["']size["'][^>]*>|File\s*size\s*:\s*</td>\s*<td[^>]*>)\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MonsterPremiumPage = new("""["'](?<url>(?:https://(?:www\.)?filesmonster\.com)?/get/[^"'<>\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MonsterAjax = new("""\bget_link\(\s*["'](?<url>/dl/[^"'<>\s]+)["']\s*\)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MonsterWait = new("""\bid\s*=\s*["']sec["'][^>]*>\s*(?<value>[0-9]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilestoreName = new("""\bclass=["']file["'][^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilestoreSize = new("""\bclass=["']size["'][^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilestoreWait = new("""\bdata-wait\s*=\s*["'](?<value>[0-9]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilestoreButton = new(@">\s*Download(?:\s+starten)?\s*</button>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilestoreFrame = new("""<iframe\b(?<attrs>[^>]+)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UploadNetPage = new(@"\A/(?:(?:member/)?download-[0-9]+/[^/]+\.html|view-[0-9]+/[^/]+\.html|member/view_[0-9]+_[^/]+\.html|member/data3\.php)\z", RegexOptions.IgnoreCase);
    private static readonly Regex UploadNetFolder = new(@"\A/gal-[0-9]+/[a-z0-9]+/[0-9]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex UploadNetAction = new(@"\A/download[0-9]*\.php\z", RegexOptions.IgnoreCase);
    private static readonly Regex UploadNetName = new(@"<title>\s*File-Upload\.net\s*-\s*(?<value>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UploadNetSize = new(@"Dateigröße:\s*</label>\s*<span[^>]*>(?<value>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsMonsterLink(Uri source) =>
        (IsPostVideoAddress(source, FilesMonster) || IsPostVideoAddress(source, "filesmonsterdecrypted.com")) &&
        (MonsterRoute.IsMatch(source.AbsolutePath) || source.AbsolutePath == "/download.php" &&
            MonsterId.IsMatch(System.Web.HttpUtility.ParseQueryString(source.Query)["id"] ?? ""));

    private static bool IsFilestoreToLink(Uri source) => IsPostVideoAddress(source, FilestoreTo) && source.AbsolutePath == "/" &&
        MonsterId.IsMatch(System.Web.HttpUtility.ParseQueryString(source.Query)["d"] ?? "");

    private async Task<CookieContainer> OpenRegionalFileAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: FilesMonster or FilestoreTo or FlashFiles })
            throw new IOException("Select an enabled account for this file host.");
        bool monster = account.Provider == FilesMonster;
        bool flash = account.Provider == FlashFiles;
        Uri origin = monster ? MonsterOrigin : flash ? FlashFilesOrigin : FilestoreToOrigin;
        var jar = new CookieContainer();
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the account password or signed-in session cookies.");
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, origin, secret, account.Provider);
        else
        {
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, monster || flash ? "login.php" : "login"), jar, token, siteName: account.Provider);
            var (endpoint, fields) = ReadRegionalForm(origin, page, html, (_, contents) => contents.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0);
            if (endpoint == null || endpoint.AbsolutePath is not ("/login" or "/login.php"))
                throw new IOException($"Complete sign-in on {account.Provider} and enter the session cookies.");
            fields[monster ? "user" : flash ? "username" : "Email"] = account.Name;
            fields[monster ? "pass" : flash ? "password" : "Password"] = secret;
            await ReadScopedMemberPage(origin, endpoint, jar, token, fields, account.Provider);
        }
        var (_, profile) = await ReadScopedMemberPage(origin, new Uri(origin, monster ? "" : flash ? "myfiles.php" : "konto"), jar, token, siteName: account.Provider);
        if (profile.IndexOf(monster ? "logout=1" : "logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException($"{account.Provider} did not accept the saved sign-in.");
        bool premium = monster ? profile.IndexOf("Premium till", StringComparison.OrdinalIgnoreCase) >= 0 ||
            Regex.IsMatch(profile, @"membership type\s*:\s*<[^>]+>\s*Premium", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)) :
            flash ? profile.IndexOf("Expires On", StringComparison.OrdinalIgnoreCase) >= 0 :
            Regex.IsMatch(profile, """Premium-Status\s*</small>\s*<div[^>]+text-success""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        account.EngineStatus = premium ? "Signed in (Premium)" : "Signed in";
        return jar;
    }

    private static (Uri Address, Dictionary<string, string> Fields) ReadRegionalForm(Uri origin, Uri page, string html,
        Func<Uri, string, bool> predicate, string formName = null, string defaultAction = null)
    {
        if (ShareChallenge.IsMatch(html)) return default;
        foreach (Match form in TakefileForms.Matches(html))
        {
            string attrs = form.Groups["attributes"].Value;
            string contents = form.Groups["body"].Value;
            string rawAction = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "action"));
            if (rawAction.Length == 0 && defaultAction != null &&
                ReadHtmlAttribute(attrs, "id").Equals("premiumdownload", StringComparison.OrdinalIgnoreCase))
                rawAction = defaultAction;
            if (formName != null && !ReadHtmlAttribute(attrs, "name").Equals(formName, StringComparison.OrdinalIgnoreCase) ||
                !ReadHtmlAttribute(attrs, "method").Equals("post", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(page, rawAction, out var action) ||
                !IsTakefileOrigin(origin, action) || !predicate(action, contents)) continue;
            var fields = new Dictionary<string, string>();
            foreach (Match input in TakefileInputs.Matches(contents))
            {
                string element = input.Groups["attributes"].Value;
                string key = ReadHtmlAttribute(element, "name");
                if (key.Length > 0 && ReadHtmlAttribute(element, "type") is "hidden" or "submit")
                    fields[key] = WebUtility.HtmlDecode(ReadHtmlAttribute(element, "value"));
            }
            return (action, fields);
        }
        return default;
    }

    private async Task<Package> DiscoverRegionalFilePage(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        string folderId = IsPostVideoAddress(source, FilesMonster) && source.AbsolutePath == "/folders.php" ?
            System.Web.HttpUtility.ParseQueryString(source.Query)["fid"] : null;
        bool monsterFolder = expand && folderId != null && MonsterId.IsMatch(folderId);
        bool uploadFolder = expand && IsPostVideoAddress(source, FileUploadNet) && UploadNetFolder.IsMatch(source.AbsolutePath);
        string site = monsterFolder || IsMonsterLink(source) ? FilesMonster : IsFilestoreToLink(source) ? FilestoreTo :
            IsPostVideoAddress(source, FlashFiles) && FlashFilePath.IsMatch(source.AbsolutePath) ? FlashFiles :
            uploadFolder || IsPostVideoAddress(source, FileUploadNet) && UploadNetPage.IsMatch(source.AbsolutePath) ? FileUploadNet : null;
        if (site == null || account != null && (!account.Enabled || account.Provider != site)) return null;
        var origin = site == FilesMonster ? MonsterOrigin : site == FilestoreTo ? FilestoreToOrigin : site == FlashFiles ? FlashFilesOrigin : new Uri("https://" + source.Host + "/");
        var start = new Uri(origin, source.PathAndQuery);
        var jar = account == null ? new CookieContainer() : await OpenRegionalFileAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(origin, start, jar, token, siteName: site);
        var package = new Package { Source = source, Destination = destination, Account = account };
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        if (!monsterFolder && !uploadFolder)
        {
            string name = FilePageValue(site == FilesMonster ? MonsterName : site == FilestoreTo ? FilestoreName : site == FlashFiles ? FlashFileName : UploadNetName, html);
            if (name.Length == 0) name = EGalleryTitle(page, html);
            if (name.Length == 0) name = System.Web.HttpUtility.ParseQueryString(page.Query)[site == FilesMonster ? "id" : "d"] ?? "Download";
            package.Name = FileNames.Safe(name);
            string size = FilePageValue(site == FilesMonster ? MonsterSize : site == FilestoreTo ? FilestoreSize : site == FlashFiles ? FlashFileSize : UploadNetSize, html);
            AddFile(page, name, ParseDataHuSize(size.Replace(',', '.')));
            package.Files[0].HasEstimatedSize = package.Files[0].Size.HasValue && IsFFileSizeEstimate(size);
            return package;
        }

        package.Name = EGalleryTitle(page, html);
        var visited = new HashSet<Uri>();
        var targets = new HashSet<Uri>();
        for (int step = 0; step < 80 && visited.Add(page); step++)
        {
            Uri next = null;
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = link.Groups["attributes"].Value;
                if (!Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href")), out var target) ||
                    !IsTakefileOrigin(origin, target)) continue;
                if (site == FilesMonster ? IsMonsterLink(target) : UploadNetPage.IsMatch(target.AbsolutePath))
                {
                    if (!targets.Add(target)) continue;
                    string name = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
                    if (name.Length == 0) name = System.Web.HttpUtility.ParseQueryString(target.Query)["id"] ?? Uri.UnescapeDataString(target.Segments.Last());
                    AddFile(target, name, null);
                }
                else if (monsterFolder && target.AbsolutePath == "/folders.php" && !visited.Contains(target) &&
                    System.Web.HttpUtility.ParseQueryString(target.Query) is { } args && args["fid"] == folderId && int.TryParse(args["s"], out int offset) &&
                    (!int.TryParse(System.Web.HttpUtility.ParseQueryString(page.Query)["s"], out int current) || offset > current))
                {
                    if (next == null || int.Parse(System.Web.HttpUtility.ParseQueryString(next.Query)["s"]) > offset) next = target;
                }
            }
            if (next == null) break;
            (page, html) = await ReadScopedMemberPage(origin, next, jar, token, siteName: site);
        }
        return package.Files.Count == 0 ? null : package;

        void AddFile(Uri pageAddress, string name, long? size)
        {
            AddEGalleryFile(package, pageAddress, name, size);
            var file = package.Files[package.Files.Count - 1];
            file.FFilePage = new PublishedFilePage(site, pageAddress, account?.Name, null);
            file.RequiresAccount = account != null;
            file.HttpPolicy = new SavedHttpPolicy(premium && site != FlashFiles, premium && site != FlashFiles, site == FilestoreTo ? 2000 : 0, MaximumActiveFiles: premium ? 0 : 1);
        }
    }

    private async Task<HttpResponseMessage> OpenFileUploadNet(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowBrowser = true)
    {
        Uri start = file.FFilePage.Page;
        if (!IsPostVideoAddress(start, FileUploadNet) || !UploadNetPage.IsMatch(start.AbsolutePath))
            throw new InvalidDataException("The saved File Upload link is invalid.");
        var (address, jar) = await ResolveRegionalFilePage(file.FFilePage, null, token);
        if (address == null)
        {
            var (page, html) = await ReadScopedMemberPage(start, start, jar, token, siteName: FileUploadNet);
            var (endpoint, fields) = ReadRegionalForm(start, page, html, (target, _) => UploadNetAction.IsMatch(target.AbsolutePath));
            if (endpoint != null)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(fields) };
                request.Headers.Referrer = page;
                range(request, endpoint);
                string cookie = jar.GetCookieHeader(endpoint);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
                var response = await SendForHeaders(request, token);
                if (response.IsSuccessStatusCode && !IsUnexpectedHtml(response, file))
                    return RequireSavedDeliverySize(response, file, FileUploadNet);
                if ((int)response.StatusCode is 301 or 302 or 303 && response.Headers.Location is { } location)
                    Uri.TryCreate(endpoint, location, out address);
                response.Dispose();
            }
        }
        if (address == null && allowBrowser && RequestBrowserLink != null) (address, _) = await RequestBrowserLink(start, token);
        if (!IsPublishedFileDelivery(address)) throw new IOException("File Upload did not return a download link.");
        var download = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("The download redirected to an invalid address.");
            if (IsTakefileOrigin(start, target))
            {
                request.Headers.Referrer = start;
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range(request, target);
        });
        if (download.IsSuccessStatusCode && IsUnexpectedHtml(download, file))
        {
            using (download) throw new IOException("File Upload returned a page instead of the file.");
        }
        return RequireSavedDeliverySize(download, file, FileUploadNet);
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveRegionalFilePage(PublishedFilePage saved, SavedAccount account, CancellationToken token)
    {
        Uri start = saved.Page;
        string site = saved.Provider;
        var jar = account == null ? new CookieContainer() : await OpenRegionalFileAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(start, start, jar, token, siteName: site);
        if (site == FilesMonster)
        {
            var visited = new HashSet<Uri>();
            for (int step = 0; step < 5 && visited.Add(page); step++)
            {
                if (ShareChallenge.IsMatch(html)) break;
                string link = MonsterPremiumPage.Match(html).Groups["url"].Value;
                if (link.Length == 0) link = MonsterAjax.Match(html).Groups["url"].Value;
                if (link.Length == 0 || !Uri.TryCreate(page, WebUtility.HtmlDecode(link), out var next) || !IsTakefileOrigin(start, next)) break;
                if (int.TryParse(FilePageValue(MonsterWait, html), out int wait) && wait > 0)
                {
                    if (wait > 120) break;
                    await Task.Delay(TimeSpan.FromSeconds(wait), token);
                }
                (page, html) = await ReadScopedMemberPage(start, next, jar, token, siteName: site);
                string payload = html.TrimStart();
                if (!payload.StartsWith("{", StringComparison.Ordinal)) continue;
                var data = Parse(payload);
                if (Uri.TryCreate(Get(data, "url"), UriKind.Absolute, out var delivery) && IsPublishedFileDelivery(delivery))
                    return (delivery, jar);
            }
            return (null, jar);
        }

        if (site == FlashFiles)
        {
            if (account?.EngineStatus != "Signed in (Premium)") return (null, jar);
            var (endpoint, fields) = ReadRegionalForm(start, page, html, (target, _) => target.AbsolutePath == "/pre-down-file.php",
                defaultAction: "/pre-down-file.php");
            if (endpoint == null) return (null, jar);
            var (_, result) = await ReadScopedMemberPage(start, endpoint, jar, token, fields, FlashFiles);
            var ticket = Parse(result);
            string id = Get(ticket, "filehash"), value = Get(ticket, "downloadtoken");
            if (string.Equals(id, start.AbsolutePath.Trim('/'), StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
                return (new Uri(page, "/pd.php?id=" + Uri.EscapeDataString(id) + "&downloadtoken=" + Uri.EscapeDataString(value)), jar);
            return (null, jar);
        }

        if (site == FilestoreTo)
        {
            for (int step = 0; step < 2; step++)
            {
                var (endpoint, fields) = ReadRegionalForm(start, page, html, (_, contents) => FilestoreButton.IsMatch(contents));
                if (endpoint == null) break;
                if (account?.EngineStatus != "Signed in (Premium)" && int.TryParse(FilePageValue(FilestoreWait, html), out int wait) && wait > 0)
                {
                    if (wait > 120) return (null, jar);
                    await Task.Delay(TimeSpan.FromSeconds(wait), token);
                }
                (page, html) = await ReadScopedMemberPage(start, endpoint, jar, token, fields, site);
            }
            foreach (Match iframe in FilestoreFrame.Matches(html))
            {
                string attrs = iframe.Groups["attrs"].Value;
                if (ReadHtmlAttribute(attrs, "class") == "downframe" &&
                    Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "src")), out var address) &&
                    IsPublishedFileDelivery(address)) return (address, jar);
            }
        }

        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = link.Groups["attributes"].Value;
            string label = AlphaMarkupTags.Replace(link.Groups["label"].Value, "").Trim();
            if (!(site == FilestoreTo && label.Equals("hier", StringComparison.OrdinalIgnoreCase) ||
                site == FileUploadNet && ReadHtmlAttribute(attrs, "rel") == "lightbox")) continue;
            if (Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href")), out var address) &&
                IsPublishedFileDelivery(address) && address != start) return (address, jar);
        }

        return (null, jar);
    }
}
