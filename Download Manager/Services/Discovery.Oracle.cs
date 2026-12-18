using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Oracle = "oracle.com";
    private static readonly Uri OracleOrigin = new("https://www.oracle.com/");
    private static readonly Uri OracleLearning = new("https://learn.oracle.com/");
    private static readonly Uri[] OracleCookieOrigins =
        { OracleOrigin, OracleLearning, new("https://updates.oracle.com/"), new("https://login.oracle.com/"), new("https://profile.oracle.com/") };
    private static readonly Regex OracleSignOut = new("""\b(?:Sign\s+Out|SignOut|signout\.jsp)\b""", RegexOptions.IgnoreCase);
    private static readonly Regex OracleUserField = new("""\bname\s*=\s*["']ssousername["']""", RegexOptions.IgnoreCase);
    private static readonly Regex OracleCoursePath = new(@"\A/ols/course/[a-z0-9-]+/[0-9]+/[0-9]+/[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OracleCourseData = new("""\bglobalConsData\s*=\s*(?<value>\{.*?\})\s*;\s*(?:</script>|[\r\n])""",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex OracleBookLarge = new("""bookConfig\.largePath\s*=\s*["'](?<value>[^"']+)""", RegexOptions.IgnoreCase);
    private static readonly Regex OracleBookPages = new("""\bpage\s*:\s*["'](?<value>[0-9]+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex OracleBookCaption = new("""\bcaption\s*:\s*["'](?<value>[^"']+)""", RegexOptions.IgnoreCase);
    private static readonly Regex OracleScripts = new("""<script\b(?<attrs>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex OraclePlayerId = new(@"\A[a-zA-Z0-9_-]{1,100}\z");
    private static readonly Regex OracleNumber = new(@"\A[0-9]{1,30}\z");

    private static string OracleDownloadName(Uri address)
    {
        if (!IsPostVideoAddress(address, Oracle)) return null;
        var query = HttpUtility.ParseQueryString(address.Query);
        if (address.Host == "updates.oracle.com" && address.AbsolutePath.StartsWith("/Orion/Services/download/", StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(query["aru"], out _)) return query["patch_file"];
        return address.AbsolutePath.EndsWith("/download", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(query["token"]) ? query["fileName"] : null;
    }

    private static bool IsOracleSignInHost(Uri address) => address is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        address.Host is "www.oracle.com" or "login.oracle.com" or "profile.oracle.com";

    private async Task<(Uri Page, string Html)> ReadOracleSignIn(Uri address, CookieContainer jar, CancellationToken token,
        Dictionary<string, string> fields = null)
    {
        for (int hop = 0; hop <= 8 && IsOracleSignInHost(address); hop++)
        {
            using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, address);
            if (fields != null) request.Content = new FormUrlEncodedContent(fields);
            string cookies = jar.GetCookieHeader(address);
            if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
            using var response = await SendForHeaders(request, token);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
                foreach (string value in values)
                    try { jar.SetCookies(address, value); }
                    catch (CookieException) { }
            if ((int)response.StatusCode is 301 or 302 or 303 && response.Headers.Location != null)
            {
                fields = null;
                address = new Uri(address, response.Headers.Location);
                continue;
            }
            if (!response.IsSuccessStatusCode) throw new IOException("Oracle could not finish sign-in. Complete it in your browser and save the session cookies.");
            return (address, await ReadText(response.Content, token));
        }
        throw new IOException("Oracle redirected to a different sign-in service. Save the session cookies after signing in through your browser.");
    }

    private async Task<CookieContainer> OpenOracleSession(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true, Provider: Oracle }) return jar;
        string password = account.Secret() ?? "";
        var homepage = new Uri(OracleOrigin, "index.html");
        if (IsAbbyWintersCookie(password) || password.TrimStart().StartsWith("[", StringComparison.Ordinal))
            foreach (var origin in OracleCookieOrigins) ImportTakefileSession(jar, origin, password, Oracle);
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || password.Length == 0) throw new IOException("Enter your Oracle sign-in.");
            var route = new Uri(OracleOrigin, "webapps/redirect/signon?nexturl=" + Uri.EscapeDataString(homepage.AbsoluteUri));
            var (page, html) = await ReadOracleSignIn(route, jar, token);
            bool submitted = false;
            for (int step = 0; step < 4 && !OracleSignOut.IsMatch(html); step++)
            {
                if (ShareChallenge.IsMatch(html) || html.IndexOf("readerpwderrormsg", StringComparison.OrdinalIgnoreCase) >= 0) break;
                var form = TakefileForms.Matches(html).Cast<Match>().FirstOrDefault(item =>
                    ReadHtmlAttribute(item.Groups["attributes"].Value, "method").Equals("post", StringComparison.OrdinalIgnoreCase));
                if (form == null) break;
                string target = ReadHtmlAttribute(form.Groups["attributes"].Value, "action");
                if (!Uri.TryCreate(page, WebUtility.HtmlDecode(target), out var action) || !IsOracleSignInHost(action)) break;
                string body = form.Groups["body"].Value;
                var fields = TakefileInputs.Matches(body).Cast<Match>().Select(input => input.Groups["attributes"].Value)
                    .Where(attrs => ReadHtmlAttribute(attrs, "type").Equals("hidden", StringComparison.OrdinalIgnoreCase))
                    .Select(attrs => (Key: ReadHtmlAttribute(attrs, "name"), Value: WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"))))
                    .Where(input => input.Key.Length > 0).GroupBy(input => input.Key).ToDictionary(group => group.Key, group => group.First().Value);
                if (OracleUserField.IsMatch(body))
                {
                    if (submitted || action.Host is not ("login.oracle.com" or "profile.oracle.com")) break;
                    fields["ssousername"] = account.Name;
                    fields["password"] = password;
                    submitted = true;
                }
                else if (fields.Count == 0) break;
                (page, html) = await ReadOracleSignIn(action, jar, token, fields);
            }
        }
        var (_, profile) = await ReadOracleSignIn(homepage, jar, token);
        if (!OracleSignOut.IsMatch(profile)) throw new IOException("Oracle did not verify the saved account. Complete sign-in in your browser and save its session cookies.");
        return jar;
    }

    private async Task CheckOracleAccount(SavedAccount account, CancellationToken token)
    {
        await OpenOracleSession(account, token);
        account.EngineStatus = "Signed in";
    }

    private async Task<IReadOnlyList<Package>> DiscoverOracle(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Oracle) || account != null && account.Provider != Oracle) return null;
        string download = OracleDownloadName(source);
        bool course = source.Host == OracleLearning.Host && OracleCoursePath.IsMatch(source.AbsolutePath);
        bool book = source.Host == OracleLearning.Host &&
            source.AbsolutePath.Equals("/ords/training/DL4_EKITDOCUMENT.getPDF", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(HttpUtility.ParseQueryString(source.Query)["p_url"]);
        if (download == null && !course && !book) return null;
        var page = JPublicAddress(source);
        if (download != null)
        {
            var archive = new Package { Source = page, Destination = destination, Name = FileNames.Safe(download), Account = account };
            AddEGalleryFile(archive, page, archive.Name);
            BindFileToAccount(archive.Files[0], account);
            archive.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
            return new[] { archive };
        }

        var jar = await OpenOracleSession(account, token);
        var (document, html) = await ReadScopedMemberPage(OracleLearning, page, jar, token, siteName: "Oracle Learning");
        var package = new Package { Source = document, Destination = destination, Name = EGalleryTitle(document, html), Account = account };
        if (course)
        {
            var data = ReadProviderJsonObject(OracleCourseData.Match(html).Groups["value"].Value);
            package.Name = FileNames.Safe(Get(data, "name") ?? package.Name);
            foreach (var lesson in ArdObjects(data, "components"))
            {
                string playerAccount = Get(lesson, "playerAccountId");
                string video = Get(lesson, "videoId");
                string playerId = Get(lesson, "playerId") ?? "default";
                if (!OracleNumber.IsMatch(playerAccount ?? "") || !OracleNumber.IsMatch(video ?? "") || !OraclePlayerId.IsMatch(playerId)) continue;
                var url = new Uri($"https://players.brightcove.net/{playerAccount}/{playerId}_default/index.html?videoId={video}");
                if (!TryBrightcovePlayer(url, out var player)) continue;
                var result = await DiscoverBrightcove(url, player, destination, token);
                var best = result.Files.OrderByDescending(file => file.Size ?? 0).FirstOrDefault();
                if (best != null) package.Files.Add(best);
            }
        }
        else
        {
            var scripts = OracleScripts.Matches(html).Cast<Match>().Select(match =>
                    ReadMediaLink(document, ReadHtmlAttribute(match.Groups["attrs"].Value, "src")))
                .Where(address => IsTakefileOrigin(OracleLearning, address) && address.AbsolutePath.EndsWith(".js", StringComparison.OrdinalIgnoreCase)).Distinct();
            Uri images = null;
            string caption = null;
            var numbers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var script in scripts)
            {
                var (location, body) = await ReadScopedMemberPage(OracleLearning, script, jar, token, siteName: "Oracle Learning");
                string folder = FilePageValue(OracleBookLarge, body);
                if (folder.Length > 0) images = ReadMediaLink(location, folder.TrimEnd('/') + "/");
                foreach (Match match in OracleBookPages.Matches(body)) numbers.Add(match.Groups["value"].Value);
                if (caption == null && numbers.Count > 0) caption = FilePageValue(OracleBookCaption, body);
                if (images != null && numbers.Count > 0) break;
            }
            if (IsTakefileOrigin(OracleLearning, images))
            {
                if (!string.IsNullOrWhiteSpace(caption)) package.Name = FileNames.Safe(caption);
                foreach (string number in numbers.OrderBy(value => value.Length).ThenBy(value => value, StringComparer.Ordinal))
                {
                    AddEGalleryFile(package, new Uri(images, number + ".jpg"), number + ".jpg");
                    BindFileToAccount(package.Files.Last(), account);
                    package.Files.Last().OracleLearningImage = true;
                }
            }
        }
        return package.Files.Count == 0 ? null : new[] { package };
    }

    private async Task<DownloadFile> ResolveQueuedOracle(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != Oracle) return null;
        bool direct = OracleDownloadName(saved.Url) != null;
        var page = direct ? saved.Url : IsPostVideoAddress(source, Oracle) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverOracle(page, destination, account, token);
        if (packages == null) return null;
        var files = packages.SelectMany(package => package.Files).Where(file =>
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (direct || file.Url == saved.Url || file.BrightcoveRendition != null && file.BrightcoveRendition == saved.BrightcoveRendition))
            .Take(2).ToArray();
        if (files.Length != 1) return null;
        var selected = files[0];
        if (selected.Hls != null)
        {
            var stream = new Package();
            stream.Files.Add(selected);
            return MatchQueuedHlsVariant(saved, stream);
        }
        if (selected.Dash != null)
        {
            var stream = new Package();
            stream.Files.Add(selected);
            return MatchQueuedDashTracks(saved, stream);
        }
        if (selected.BrightcoveRendition != null)
            return RestoreIdentifiedQueuedFile(saved, selected, ReadQueuedChecksum(saved));
        return await ProbeQueuedFile(saved, selected,
            (file, range, cancellation) => OpenOracleFile(file, account, range, cancellation), token);
    }

    private async Task<HttpResponseMessage> OpenOracleFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, Oracle);
        var jar = await OpenOracleSession(account, token);
        var response = await GetFollowing(file.Url, token, (request, address) =>
        {
            if (address.Scheme != "https" || !IsPostVideoAddress(address, Oracle))
                throw new InvalidDataException("Oracle redirected outside its file service.");
            string cookie = jar.GetCookieHeader(address);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            range(request, address);
        });
        if (response.IsSuccessStatusCode && !IsUnexpectedHtml(response, file)) return response;
        response.Dispose();
        throw new IOException("Oracle did not return an authorized file for this download.");
    }
}
