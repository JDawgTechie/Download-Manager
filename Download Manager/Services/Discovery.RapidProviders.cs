using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Rapideo = "rapideo.net";
    private const string Rapids = "rapids.pl";
    private const string Rapidox = "rapidox.pl";
    private const string Rapidtraffic = "rapidtraffic.pl";
    private static readonly Uri RapideoApi = new("https://www.rapideo.net/api/rest/");
    private static readonly Uri RapidsApi = new("https://api.rapids.pl/api/");
    private static readonly Uri RapidoxOrigin = new("https://rapidox.pl/");
    private static readonly Uri RapidtrafficOrigin = new("https://www.rapidtraffic.pl/");
    private static readonly Regex RapidoxPanelId = new(@"/panel/pobierz-plik/(?<value>[0-9]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RapidoxLogout = new(
        """\bhref\s*=\s*["'][^"']*/panel/wyloguj["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RapidoxRows = new(
        """<span\b[^>]*\btitle\s*=\s*["'](?<source>https?://[^"']+)["'][^>]*>[^<]*</span>(?<value>.*?)(?=<span\b[^>]*\btitle\s*=|</tr>|$)""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex RapidtrafficReady = new(
        """\bid\s*=\s*["']fstatus_(?<value>[0-9]+)_0["'][^>]*>\s*Gotowy\s*<""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RapidtrafficItem = new(
        """\bid\s*=\s*["']fstatus_(?<value>[0-9]+)_0["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RapidtrafficTextArea = new(
        """<textarea\b[^>]*>(?<value>.*?)</textarea>""", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private readonly ConcurrentDictionary<SavedAccount, (string Secret, string Authentication)> rapidProviderSessions = new();
    private readonly SemaphoreSlim rapidtrafficQueue = new(1);

    private static bool IsRapidProvider(string provider) => provider is Rapideo or Rapids or Rapidox or Rapidtraffic;

    private async Task<Dictionary<string, object>> ReadRapidProviderApi(SavedAccount account, string route,
        Dictionary<string, string> fields, string access, CancellationToken token)
    {
        bool rapideo = account.Provider == Rapideo;
        using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post,
            new Uri(rapideo ? RapideoApi : RapidsApi, route));
        request.Headers.Accept.ParseAdd("application/json");
        if (fields != null)
        {
            if (rapideo)
            {
                fields["device"] = "Download Manager";
                fields["version"] = "1";
                if (access != null) fields["authtoken"] = access;
            }
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(fields), Encoding.UTF8, "application/json");
        }
        if (!rapideo && access != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"{account.Provider} returned HTTP {(int)response.StatusCode}.");
        return ReadProviderJsonObject(await ReadText(response.Content, token)) ??
            throw new IOException($"{account.Provider} returned an invalid API response.");
    }

    private async Task<string> OpenRapidProviderApi(SavedAccount account, CancellationToken token)
    {
        string credential = account.ProtectedSecret;
        if (rapidProviderSessions.TryGetValue(account, out var cached) && cached.Secret == credential) return cached.Authentication;
        bool rapideo = account.Provider == Rapideo;
        var response = await ReadRapidProviderApi(account, rapideo ? "login" : "auth/login", new()
        {
            [rapideo ? "login" : "username"] = account.Name,
            ["password"] = PremiumPassword(account)
        }, null, token);
        string access = Get(response, rapideo ? "authtoken" : "access_token");
        if (!ValidPortalToken(access) || rapideo && !ArdFlag(response, "logged"))
            throw new IOException($"{account.Provider} did not authorize the account.");
        rapidProviderSessions[account] = (credential, access);
        return access;
    }

    private async Task<(CookieContainer Jar, string Profile)> OpenRapidProviderWebsite(SavedAccount account, CancellationToken token)
    {
        bool rapidox = account.Provider == Rapidox;
        var origin = rapidox ? RapidoxOrigin : RapidtrafficOrigin;
        var jar = new CookieContainer();
        string secret = PremiumPassword(account);
        if (ReadSiteCookieHeader(secret, account.Provider, origin.Host) is { } cookies)
            ImportTakefileSession(jar, origin, cookies, account.Provider);
        else
        {
            string memberField = rapidox ? "login83" : "login";
            string passwordField = rapidox ? "password83" : "password";
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, rapidox ? "zaloguj_sie" : ""), jar, token,
                siteName: account.Provider);
            if (html.IndexOf("g-recaptcha", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new IOException($"Sign in to {account.Provider} in your browser and save the resulting session cookies.");
            var (action, fields) = ReadRegionalForm(origin, page, html, (_, form) =>
                HasPublishedFormField(form, memberField) && HasPublishedFormField(form, passwordField));
            if (action == null && !rapidox)
            {
                action = new Uri(origin, "login");
                fields = new() { ["redirect"] = "", ["fr"] = "1" };
            }
            if (action == null) throw new IOException($"{account.Provider} did not publish its sign-in form.");
            fields[memberField] = account.Name;
            fields[passwordField] = secret;
            await ReadScopedMemberPage(origin, action, jar, token, fields, account.Provider,
                request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
        }
        var (_, profile) = await ReadScopedMemberPage(origin, new Uri(origin, rapidox ? "panel/lista-plikow" : "files"), jar, token,
            siteName: account.Provider);
        if (rapidox ? !RapidoxLogout.IsMatch(profile) :
            profile.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) < 0 && profile.IndexOf(">Wyloguj<", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException($"{account.Provider} did not accept the saved sign-in.");
        return (jar, profile);
    }

    private async Task CheckRapidProvider(SavedAccount account, CancellationToken token)
    {
        if (account.Provider is Rapidox or Rapidtraffic)
            await OpenRapidProviderWebsite(account, token);
        else
        {
            string access = await OpenRapidProviderApi(account, token);
            bool rapideo = account.Provider == Rapideo;
            var details = await ReadRapidProviderApi(account, rapideo ? "account" : "users", rapideo ? new() : null, access, token);
            if (rapideo ? Map(details, "account") == null : details.Count == 0 || Number(details, "code") > 0)
                throw new IOException($"{account.Provider} did not return account details.");
        }
        account.EngineStatus = "Link generator available";
    }

    private async Task<Uri> GenerateRapidProviderApi(SavedAccount account, Uri source, CancellationToken token)
    {
        string access = await OpenRapidProviderApi(account, token);
        if (account.Provider == Rapideo)
        {
            var checkedFile = await ReadRapidProviderApi(account, "files/check", new() { ["url"] = source.AbsoluteUri }, access, token);
            string hash = Get(Map(checkedFile, "file"), "hash");
            if (string.IsNullOrWhiteSpace(hash)) throw new IOException("Rapideo did not accept this URL.");
            var result = await ReadRapidProviderApi(account, "files/download", new()
            {
                ["hash"] = hash, ["mode"] = "qnap"
            }, access, token);
            return ReadMediaLink(RapideoApi, Get(Map(result, "file"), "url"));
        }
        for (int attempt = 0; attempt <= 20; attempt++)
        {
            var result = await ReadRapidProviderApi(account, "files/check-and-add", new() { ["file"] = source.AbsoluteUri }, access, token);
            var file = Map(AlfafileRows(result, "data").FirstOrDefault(), "file");
            long? status = Number(Map(file, "status"), "code");
            if (status == 3) return ReadMediaLink(RapidsApi, Get(file, "download"));
            if (status == 4 || file == null) throw new IOException("Rapids.pl could not prepare the file.");
            if (attempt < 20) await Task.Delay(TimeSpan.FromSeconds(15), token);
        }
        throw new IOException("Rapids.pl is still preparing the download.");
    }

    private static string RapidInput(string html, string name) => TakefileInputs.Matches(html).Cast<Match>()
        .Select(input => input.Groups["attributes"].Value).Where(attrs => ReadHtmlAttribute(attrs, "name") == name)
        .Select(attrs => ReadHtmlAttribute(attrs, "value")).FirstOrDefault() ?? "";

    private async Task<Uri> GenerateRapidox(SavedAccount account, Uri source, CancellationToken token)
    {
        var (jar, _) = await OpenRapidProviderWebsite(account, token);
        var submit = new Uri(RapidoxOrigin, "panel/pobierz-plik");
        var (page, html) = await ReadScopedMemberPage(RapidoxOrigin, submit, jar, token, new()
        {
            ["check_links"] = source.AbsoluteUri
        }, Rapidox);
        string id = FilePageValue(RapidoxPanelId, page.AbsolutePath);
        if (id.Length == 0) id = FilePageValue(RapidoxPanelId, html);
        if (id.Length == 0) throw new IOException("Rapidox did not accept this URL.");
        string hash = RapidInput(html, "form_hash");
        string item = RapidInput(html, "download[]");
        for (int attempt = 0; (hash.Length == 0 || item.Length == 0) && attempt < 5; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), token);
            (_, html) = await ReadScopedMemberPage(RapidoxOrigin, new Uri(RapidoxOrigin, "panel/pobierz-plik/" + id), jar, token, siteName: Rapidox);
            hash = RapidInput(html, "form_hash");
            item = RapidInput(html, "download[]");
        }
        if (hash.Length == 0 || item.Length == 0) throw new IOException("Rapidox did not create a download entry.");
        var list = new Uri(RapidoxOrigin, "panel/lista-plikow");
        (_, html) = await ReadScopedMemberPage(RapidoxOrigin, list, jar, token, new()
        {
            ["download[]"] = item, ["form_hash"] = hash, ["download_files"] = "Pobierz!", ["pobieranie"] = "posrednie"
        }, Rapidox);
        for (int attempt = 0; attempt <= 40; attempt++)
        {
            var row = RapidoxRows.Matches(html).Cast<Match>().FirstOrDefault(match =>
                Uri.TryCreate(WebUtility.HtmlDecode(match.Groups["source"].Value), UriKind.Absolute, out var original) && original == source);
            if (row != null)
            {
                var delivery = AlphaEpisodeAnchors.Matches(row.Groups["value"].Value).Cast<Match>()
                    .Select(anchor => ReadMediaLink(list, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href")))
                    .FirstOrDefault(link => IsPostVideoAddress(link, Rapidox) && link.Host != Rapidox && link.Segments.Length >= 3);
                if (delivery != null) return delivery;
            }
            if (attempt == 40) break;
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            (_, html) = await ReadScopedMemberPage(RapidoxOrigin, list, jar, token, siteName: Rapidox);
        }
        throw new IOException("Rapidox is still preparing the download.");
    }

    private async Task<Uri> GenerateRapidtraffic(SavedAccount account, Uri source, CancellationToken token)
    {
        await rapidtrafficQueue.WaitAsync(token);
        try
        {
            var (jar, profile) = await OpenRapidProviderWebsite(account, token);
            string user = RapidInput(profile, "usr");
            if (!PixivId.IsMatch(user)) throw new IOException("Rapidtraffic did not publish the account download page.");
            var panel = new Uri(RapidtrafficOrigin, "index.php");
            var previous = new HashSet<string>(RapidtrafficItem.Matches(profile).Cast<Match>().Select(match => match.Groups["value"].Value));
            var (_, checkedLink) = await ReadScopedMemberPage(RapidtrafficOrigin, panel, jar, token, new()
            {
                ["v"] = "usr,sprawdzone|usr,linki", ["c"] = "pob", ["f"] = "sprawdzLinki", ["usr"] = user,
                ["progress_type"] = "check", ["linki"] = source.AbsoluteUri
            }, Rapidtraffic);
            if (checkedLink.IndexOf("file_error", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new IOException("Rapidtraffic did not accept this URL.");
            var (page, html) = await ReadScopedMemberPage(RapidtrafficOrigin, panel, jar, token, new()
            {
                ["v"] = "usr,pliki|usr,linki", ["c"] = "pob", ["f"] = "zapiszRozpoczete", ["usr"] = user,
                ["progress_type"] = "verified", ["link_ok[1]"] = source.AbsoluteUri
            }, Rapidtraffic);
            for (int attempt = 0; attempt <= 5; attempt++)
            {
                var ready = RapidtrafficReady.Matches(html).Cast<Match>().Select(match => match.Groups["value"].Value)
                    .Where(id => !previous.Contains(id)).Distinct().Take(2).ToArray();
                if (ready.Length == 1)
                {
                    string selection = "fil[" + ready[0] + "]";
                    var (action, fields) = ReadRegionalForm(RapidtrafficOrigin, page, html, (_, form) =>
                        HasPublishedFormField(form, selection) && form.IndexOf("wygeneruj linki", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (action != null)
                    {
                        foreach (string key in fields.Keys.Where(key => key.StartsWith("fil[", StringComparison.Ordinal)).ToArray())
                            fields.Remove(key);
                        fields[selection] = "on";
                        fields["perm"] = "wygeneruj linki";
                        (_, html) = await ReadScopedMemberPage(RapidtrafficOrigin, action, jar, token, fields, Rapidtraffic);
                        return ReadMediaLink(page, FilePageValue(RapidtrafficTextArea, html).Trim());
                    }
                }
                if (attempt == 5) break;
                await Task.Delay(TimeSpan.FromSeconds(3), token);
                (page, html) = await ReadScopedMemberPage(RapidtrafficOrigin, panel, jar, token, siteName: Rapidtraffic);
            }
            throw new IOException("Rapidtraffic did not publish a download form for the requested file.");
        }
        finally { rapidtrafficQueue.Release(); }
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateRapidProvider(SavedAccount account, Uri source,
        CancellationToken token)
    {
        var address = account.Provider switch
        {
            Rapidox => await GenerateRapidox(account, source, token),
            Rapidtraffic => await GenerateRapidtraffic(account, source, token),
            _ => await GenerateRapidProviderApi(account, source, token)
        };
        if (!IsPublishedFileDelivery(address)) throw new IOException($"{account.Provider} did not publish a secure download.");
        return (address, new SavedHttpPolicy(true, false, 0, ProbeRanges: false, MaximumChunks: 1), null);
    }
}
