using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string OtrFiles = "otr-files.de";
    internal const string OtrDatenkeller = "otr.datenkeller.net";
    private static readonly Uri OtrFilesOrigin = new("https://www.otr-files.de/");
    private static readonly Uri DatenkellerOrigin = new("https://otr.datenkeller.net/");
    private static readonly Regex OtrMirrorLiveSession = new("""\bname\s*=\s*["']logout["']""", RegexOptions.IgnoreCase);
    private static readonly Regex OtrMirrorExpiration = new(@"Account Ablaufdatum:.*?<font[^>]*>\s*(?<value>[0-9]{1,2}\.[a-z]+\.[0-9]{4})",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex OtrFilesDeliveryPath = new(@"\A/(?:dl-slot|dl[0-9]+)/(?:[0-9]+/)?[a-z0-9]+/[^/]+\.(?:otrkey|otr2)\z",
        RegexOptions.IgnoreCase);
    private static readonly Regex OtrFilesPublishedLink = new("""["'](?<value>(?:https?://[^"'<>]+)?/dl(?:-slot|[0-9]+)/[^"'<>]+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex DatenkellerQueueId = new("""queueManager\.init\(\s*["'](?<value>[a-f0-9]{1,128})["']""", RegexOptions.IgnoreCase);
    private static readonly Regex DatenkellerCount = new("""startCount\(\s*[0-9]+\s*,\s*[0-9]+\s*,\s*'(?<directory>[^'<>]+)'\s*,\s*'(?<host>[^'<>]+)'\s*,\s*'(?<file>[^'<>]+)'""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private readonly SavedHttpSpacing datenKellerStarts = new();

    private static string OtrMirrorProvider(Uri address)
    {
        if (IsPostVideoAddress(address, OtrFiles) || IsPostVideoAddress(address, "otr-files.net")) return OtrFiles;
        return IsPostVideoAddress(address, OtrDatenkeller) || IsPostVideoAddress(address, "otr.datenkeller.at") ? OtrDatenkeller : null;
    }

    private static string OtrMirrorName(Uri address)
    {
        string site = OtrMirrorProvider(address);
        if (site == null) return null;
        var query = HttpUtility.ParseQueryString(address.Query);
        string name = site == OtrFiles
            ? address.AbsolutePath == "/" ? query["file"] :
                address.AbsolutePath == "/index.php" && query["option"] == "com_content" && query["task"] == "view" ? query["f"] : null
            : address.AbsolutePath.StartsWith("/queueForFile/", StringComparison.OrdinalIgnoreCase)
                ? Uri.UnescapeDataString(address.Segments.Last()) : address.AbsolutePath == "/" ? query["file"] ?? query["getFile"] : null;
        name = WebUtility.HtmlDecode(name);
        return name is { Length: > 0 and <= 255 } && !name.Any(char.IsControl) &&
            name.IndexOfAny(new[] { '/', '\\' }) < 0 &&
            FileNames.Extension(name).ToLowerInvariant() is ".otrkey" or ".otr2" ? name : null;
    }

    internal static bool IsOtrFilesRecording(Uri address) => OtrMirrorProvider(address) == OtrFiles && OtrMirrorName(address) != null;
    internal static bool IsDatenkellerRecording(Uri address) => OtrMirrorProvider(address) == OtrDatenkeller && OtrMirrorName(address) != null;

    private async Task<(CookieContainer Jar, bool Premium)> ReadOtrFilesAccount(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true, Provider: OtrFiles }) return (jar, false);
        string secret = account.Secret() ?? "";
        Uri homepage = new(OtrFilesOrigin, "index.php");
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, OtrFilesOrigin, secret, OtrFiles);
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0) throw new IOException("Enter the OTR Files username and password.");
            var (page, html) = await ReadScopedMemberPage(OtrFilesOrigin, homepage, jar, token, siteName: "OTR Files");
            var (action, form) = ReadRegionalForm(OtrFilesOrigin, page, html, (_, contents) =>
                HasPublishedFormField(contents, "username") && HasPublishedFormField(contents, "passwd"));
            if (action == null) throw new IOException("OTR Files did not publish a supported sign-in form.");
            form["username"] = account.Name;
            form["passwd"] = secret;
            form["remember"] = "yes";
            await ReadScopedMemberPage(OtrFilesOrigin, action, jar, token, form, "OTR Files");
        }
        var (_, profile) = await ReadScopedMemberPage(OtrFilesOrigin, homepage, jar, token, siteName: "OTR Files");
        if (!OtrMirrorLiveSession.IsMatch(profile)) throw new IOException("OTR Files did not accept the saved sign-in.");
        string expiration = FilePageValue(OtrMirrorExpiration, profile);
        bool premium = DateTime.TryParseExact(expiration, new[] { "d.MMM.yyyy", "d.MMMM.yyyy" },
            CultureInfo.GetCultureInfo("de-DE"), DateTimeStyles.None, out var expires) ||
            DateTime.TryParseExact(expiration, new[] { "d.MMM.yyyy", "d.MMMM.yyyy" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out expires);
        premium &= expires.Date >= TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, OtrTimeZone).Date;
        return (jar, premium);
    }

    private async Task CheckOtrFilesAccount(SavedAccount account, CancellationToken token)
    {
        var (_, premium) = await ReadOtrFilesAccount(account, token);
        account.EngineStatus = premium ? "Donor account" : "Free account";
        account.EngineUnlimitedTraffic = true;
    }

    private async Task<Dictionary<string, object>> CallDatenkeller(string action, Dictionary<string, string> fields, CancellationToken token)
    {
        fields["api_version"] = "1";
        fields["action"] = action;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(DatenkellerOrigin, "api.php"))
        {
            Content = new FormUrlEncodedContent(fields)
        };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("Datenkeller is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) throw new IOException($"Datenkeller returned HTTP {(int)response.StatusCode}.");
        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (data == null || string.Equals(Get(data, "status"), "fail", StringComparison.OrdinalIgnoreCase))
            throw new IOException(action == "login" ? "Datenkeller did not accept the saved account." : "Datenkeller did not accept the file request.");
        return data;
    }

    private async Task<Dictionary<string, object>> ReadDatenkellerAccount(SavedAccount account, CancellationToken token)
    {
        string secret = account.Secret() ?? "";
        if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0) throw new IOException("Enter the Datenkeller username and password.");
        var profile = await CallDatenkeller("login", new() { ["username"] = account.Name, ["password"] = secret }, token);
        if (string.IsNullOrEmpty(Get(profile, "apikey"))) throw new IOException("Datenkeller did not issue a download key.");
        return profile;
    }

    private async Task CheckDatenkellerAccount(SavedAccount account, CancellationToken token)
    {
        var profile = await ReadDatenkellerAccount(account, token);
        account.EngineStatus = Number(profile, "expires") > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? "Premium account" : "Inactive account";
        account.EngineUnlimitedTraffic = true;
    }

    private async Task<Package> DiscoverOtrMirror(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string filename = OtrMirrorName(source);
        if (filename == null) return null;
        string provider = OtrMirrorProvider(source);
        if (account != null && account.Provider != provider) return null;
        var package = new Package { Source = source, Name = FileNames.Safe(filename), Destination = destination, Account = account };
        long? size = null;
        if (provider == OtrDatenkeller)
        {
            var data = await CallDatenkeller("validate", new() { ["file"] = filename }, token);
            var file = Map(Map(data, "file_ok"), filename);
            if (file == null) return null;
            size = Number(file, "filesize");
        }
        AddEGalleryFile(package, JPublicAddress(source), package.Name, size);
        BindFileToAccount(package.Files[0], account);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0,
            MaximumActiveFiles: provider == OtrFiles ? account == null ? 1 : 3 : account == null ? 5 : 1, MaximumChunks: 1);
        return package;
    }

    private static Uri OtrFilesDelivery(Uri page, string html, bool premium)
    {
        var links = OtrFilesPublishedLink.Matches(html).Cast<Match>().Select(link =>
            ReadMediaLink(page, link.Groups["value"].Value.Replace("http://", "https://")));
        return links.FirstOrDefault(link => OtrMirrorProvider(link) == OtrFiles && OtrFilesDeliveryPath.IsMatch(link.AbsolutePath) &&
            link.AbsolutePath.StartsWith("/dl-slot/", StringComparison.OrdinalIgnoreCase) != premium);
    }

    private async Task<HttpResponseMessage> OpenOtrFilesMirror(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, OtrFiles);
        if (file.RequiresAccount && account is not { Enabled: true, Provider: OtrFiles })
            throw new IOException("Select the saved OTR Files account for this recording.");
        var (jar, premium) = await ReadOtrFilesAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(OtrFilesOrigin, new Uri(OtrFilesOrigin, file.Url.PathAndQuery),
            jar, token, siteName: "OTR Files");
        var delivery = OtrFilesDelivery(page, html, premium);
        if (delivery == null)
        {
            var option = MirrorAnchors.Matches(html).Cast<Match>()
                .Select(anchor => ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attrs"].Value, "href")))
                .FirstOrDefault(address => IsTakefileOrigin(OtrFilesOrigin, address) && address != page &&
                    address.AbsolutePath == "/index.php" && OtrMirrorName(address) == OtrMirrorName(file.Url));
            if (option != null)
            {
                (page, html) = await ReadScopedMemberPage(OtrFilesOrigin, option, jar, token, siteName: "OTR Files");
                delivery = OtrFilesDelivery(page, html, premium);
            }
        }
        if (delivery == null) throw new IOException("OTR Files did not offer a download slot for this recording.");
        return await OpenKFileDelivery(file, delivery, range, token, page);
    }

    private async Task<Uri> ReadDatenkellerTicket(string filename, CancellationToken token)
    {
        var jar = new CookieContainer();
        var page = new Uri(DatenkellerOrigin, "queueForFile/" + Uri.EscapeDataString(filename));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromHours(10));
        string id = null;
        while (true)
        {
            if (id == null)
            {
                var (location, html) = await ReadScopedMemberPage(DatenkellerOrigin, page, jar, deadline.Token, siteName: "Datenkeller");
                var published = MirrorAnchors.Matches(html).Cast<Match>().Select(match => match.Groups["attrs"].Value)
                    .Where(attrs => ReadHtmlAttribute(attrs, "class").Split(' ').Contains("download-button"))
                    .Select(attrs => ReadMediaLink(location, ReadHtmlAttribute(attrs, "href"))).FirstOrDefault(address => address != null);
                if (published != null) return published;
                var count = DatenkellerCount.Match(html);
                if (count.Success)
                {
                    var address = ReadMediaLink(location, "https://" + count.Groups["host"].Value + "/" +
                        count.Groups["directory"].Value + "/" + count.Groups["file"].Value);
                    if (address != null) return address;
                }
                id = FilePageValue(DatenkellerQueueId, html);
                if (id.Length == 0) id = null;
            }
            if (id != null)
            {
                var (_, status) = await ReadScopedMemberPage(DatenkellerOrigin,
                    new Uri(DatenkellerOrigin, "queue/api/status/" + id), jar, deadline.Token, siteName: "Datenkeller");
                var data = ReadProviderJsonObject(status);
                string state = Get(data, "status");
                if (string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase))
                    return ReadMediaLink(DatenkellerOrigin, Get(data, "download_link"));
                if (state is "failed" or "expired") throw new IOException("Datenkeller could not finish the download queue request.");
            }
            await Task.Delay(TimeSpan.FromSeconds(20), deadline.Token);
        }
    }

    private async Task<HttpResponseMessage> OpenDatenkellerFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, OtrDatenkeller);
        if (file.RequiresAccount && account is not { Enabled: true, Provider: OtrDatenkeller })
            throw new IOException("Select the saved Datenkeller account for this recording.");
        string filename = OtrMirrorName(file.Url);
        Uri delivery;
        if (account is { Enabled: true, Provider: OtrDatenkeller })
        {
            var profile = await ReadDatenkellerAccount(account, token);
            if (Number(profile, "expires") is not long validUntil || validUntil <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                throw new IOException("Datenkeller requires an active account for premium delivery.");
            var ticket = await CallDatenkeller("getpremlink", new()
            {
                ["username"] = account.Name, ["password"] = account.Secret(), ["apikey"] = Get(profile, "apikey"),
                ["filename"] = filename
            }, token);
            delivery = ReadMediaLink(DatenkellerOrigin, Get(ticket, "dllink"));
        }
        else delivery = await ReadDatenkellerTicket(filename, token);
        if (delivery == null) throw new IOException("Datenkeller did not offer a file link for this recording.");
        datenKellerStarts.IncreaseInterval(30000);
        return await datenKellerStarts.Send(() => OpenKFileDelivery(file, delivery, range, token, DatenkellerOrigin), token);
    }
}
