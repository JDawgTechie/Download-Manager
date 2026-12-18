using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Workupload = "workupload.com";
    private static readonly Uri WorkuploadOrigin = new("https://workupload.com/");
    private static readonly Regex WorkuploadPath = new(
        @"\A/(?<type>file|start|report|archive)/(?<id>[A-Za-z0-9]{1,100})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex WorkuploadName = new(
        """<td\b[^>]*>\s*(?:Dateiname|File\s*name|Archivname|Archive\s*name)\s*:?\s*(?:&nbsp;)?\s*</td>\s*<td\b[^>]*>(?<value>[^<]+)|<p\b[^>]*\bclass\s*=\s*["']intro["'][^>]*>\s*<b\b[^>]*>(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WorkuploadSize = new(
        @"<td\b[^>]*>\s*(?:Dateigröße|File\s*size)\s*:\s*(?:&nbsp;)?\s*</td>\s*<td\b[^>]*>(?<value>[^<]+)",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WorkuploadChecksum = new(
        @"\b(?<hash>[a-f0-9]{64})\s*\(SHA256\)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WorkuploadRows = new(
        @"<tr\b[^>]*>(?<body>.*?)</tr\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex WorkuploadLinks = new(
        @"<a\b(?<attributes>[^>]*)>(?<label>.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex WorkuploadArchiveName = new(
        """\bclass\s*=\s*["'][^"']*(?:filename|td-overflow)[^"']*["'][^>]*>\s*<(?:p|b)\b[^>]*>(?<name>[^<]+)|\bclass\s*=\s*["'][^"']*filecontent[^"']*["'][^>]*\bdata-content\s*=\s*["'](?<name>[^"']+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WorkuploadForms = new(
        @"<form\b(?<attributes>[^>]*)>(?<body>.*?)</form\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex WorkuploadInputs = new(
        @"<input\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal Func<string, CancellationToken, Task<string>> RequestWorkuploadPassword { get; set; }

    private static bool IsWorkuploadWeb(Uri uri) => uri != null && IsWeb(uri) && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        uri.Host is (Workupload or "www.workupload.com" or "en.workupload.com");

    private static Uri WorkuploadPage(Uri source)
    {
        if (!IsWorkuploadWeb(source)) return null;
        var path = WorkuploadPath.Match(source.AbsolutePath);
        if (!path.Success) return null;
        string kind = path.Groups["type"].Value == "archive" ? "archive" : "file";
        return new Uri(WorkuploadOrigin, kind + "/" + path.Groups["id"].Value);
    }

    private static bool IsWorkuploadFile(Uri source) => IsWorkuploadWeb(source) && source.Scheme == "https" &&
        WorkuploadPath.Match(source.AbsolutePath).Groups["type"].Value == "file";

    private async Task<Package> DiscoverWorkupload(Uri source, string destination, CancellationToken token)
    {
        var page = WorkuploadPage(source);
        if (page == null) return null;
        bool archive = !IsWorkuploadFile(page);
        var cookies = new CookieContainer();
        var listing = await ReadWorkuploadPage(page, cookies, archive ? "archive" : "file", null, allowPrompt: true, token);
        if (listing.Html == null) return null;
        var package = new Package { Source = page, Destination = destination };
        string name = WorkuploadText(WorkuploadName.Match(listing.Html).Groups["value"].Value);
        string password = listing.Password == null ? null : SavedAccount.ProtectValue(listing.Password);
        if (!archive)
        {
            var file = WorkuploadFile(page, listing.Html, name, password);
            if (file == null) return null;
            package.Name = file.Name;
            package.Files.Add(file);
            return package;
        }

        package.Name = name.Length == 0 ? WorkuploadPath.Match(page.AbsolutePath).Groups["id"].Value : name;
        var seen = new HashSet<Uri>();
        foreach (Match row in WorkuploadRows.Matches(listing.Html))
        {
            string body = row.Groups["body"].Value;
            foreach (Match link in WorkuploadLinks.Matches(body))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (!Uri.TryCreate(page, href, out var target) ||
                    WorkuploadPage(target) is not { } address || !IsWorkuploadFile(address) || !seen.Add(address))
                    continue;
                string linkName = WorkuploadText(WorkuploadArchiveName.Match(body).Groups["name"].Value);
                if (linkName.Length == 0) linkName = WorkuploadText(link.Groups["label"].Value);
                if (linkName.Length == 0 || linkName.Equals("Download", StringComparison.OrdinalIgnoreCase) ||
                    linkName.Equals("Herunterladen", StringComparison.OrdinalIgnoreCase))
                    return null;
                string label = WorkuploadText(Regex.Match(body,
                    @"<td\b[^>]*>\s*(?<size>[\d.,]+\s*[KMGT]?B)\s*</td>", RegexOptions.IgnoreCase,
                    TimeSpan.FromSeconds(1)).Groups["size"].Value);
                var file = WorkuploadFile(address, "", linkName, password);
                file.Size = ReadPublishedSize(label);
                package.Files.Add(file);
                break;
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static DownloadFile WorkuploadFile(Uri page, string html, string name, string password)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return new DownloadFile
        {
            Url = page, Name = name, Category = FileNames.Category(name),
            Size = ReadPublishedSize(WorkuploadText(WorkuploadSize.Match(html).Groups["value"].Value)),
            HasEstimatedSize = true,
            Checksum = WorkuploadChecksum.Match(html).Groups["hash"].Value is { Length: 64 } checksum ? checksum : null,
            ProtectedWorkuploadPassword = password,
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
        };
    }

    private static string WorkuploadText(string html) =>
        WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]*>", "", RegexOptions.None, TimeSpan.FromSeconds(1))).Trim();

    private async Task<(string Html, string Password)> ReadWorkuploadPage(Uri page, CookieContainer cookies,
        string type, string password, bool allowPrompt, CancellationToken token)
    {
        string html;
        using (var response = await SendWorkuploadPage(page, cookies, token))
        {
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                throw new FileNotFoundException("This Workupload share is unavailable.");
            if (!response.IsSuccessStatusCode) return default;
            html = await ReadText(response.Content, token);
        }
        if (IsWorkuploadChallenge(html)) return default;
        string formName = "passwordprotected_" + type;
        var form = FindWorkuploadForm(html, formName);
        if (form == null) return (html, password);
        if (password == null && allowPrompt && RequestWorkuploadPassword != null)
            password = await RequestWorkuploadPassword(page.Segments.Last(), token);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(password)) return default;
        string action = WebUtility.HtmlDecode(ReadHtmlAttribute(form.Groups["attributes"].Value, "action"));
        if (!Uri.TryCreate(page, action, out var target) || target != page) return default;
        var fields = new Dictionary<string, string>
        {
            [formName + "[key]"] = page.Segments.Last(),
            [formName + "[submit]"] = ""
        };
        foreach (Match input in WorkuploadInputs.Matches(form.Groups["body"].Value))
        {
            string attributes = input.Groups["attributes"].Value;
            string name = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "name"));
            if (name.Length > 0 && ReadHtmlAttribute(attributes, "type").Equals("hidden", StringComparison.OrdinalIgnoreCase))
                fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "value"));
        }
        fields[formName + "[password]"] = password;
        using var result = await SendWorkuploadPage(page, cookies, token, fields);
        if (!result.IsSuccessStatusCode) return default;
        html = await ReadText(result.Content, token);
        return IsWorkuploadChallenge(html) || FindWorkuploadForm(html, formName) != null ? default : (html, password);
    }

    private static Match FindWorkuploadForm(string html, string name) => WorkuploadForms.Matches(html).Cast<Match>()
        .FirstOrDefault(form => ReadHtmlAttribute(form.Groups["attributes"].Value, "name") == name ||
            WorkuploadInputs.Matches(form.Groups["body"].Value).Cast<Match>().Any(input =>
                ReadHtmlAttribute(input.Groups["attributes"].Value, "name") == name + "[password]"));

    private static bool IsWorkuploadChallenge(string html) =>
        html.IndexOf("Checking that you are not a robot", StringComparison.OrdinalIgnoreCase) >= 0 ||
        html.IndexOf("workupload - Are you a human?", StringComparison.OrdinalIgnoreCase) >= 0;

    private async Task<HttpResponseMessage> SendWorkuploadPage(Uri page, CookieContainer cookies, CancellationToken token,
        Dictionary<string, string> fields = null, Uri referer = null, bool json = false)
    {
        for (int redirect = 0; redirect < 4; redirect++)
        {
            using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, page);
            if (fields != null) request.Content = new FormUrlEncodedContent(fields);
            if (referer != null || fields != null) request.Headers.Referrer = referer ?? page;
            if (json)
            {
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            }
            string cookie = cookies.GetCookieHeader(page);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            var response = await SendForHeaders(request, token);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (string value in values)
                {
                    try { cookies.SetCookies(page, value); }
                    catch (CookieException) { }
                }
            }
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location == null)
                return response;
            Uri next = new(page, response.Headers.Location);
            int status = (int)response.StatusCode;
            response.Dispose();
            if (status is 307 or 308 && fields != null ||
                !IsWorkuploadWeb(next) || next.Scheme != "https" || next.Host != page.Host ||
                next.AbsolutePath.TrimEnd('/') != page.AbsolutePath.TrimEnd('/'))
                throw new IOException("Workupload redirected outside the requested page.");
            fields = null;
            page = next;
        }
        throw new IOException("Workupload redirected too many times.");
    }

    private async Task<HttpResponseMessage> OpenWorkupload(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        var page = WorkuploadPage(file.Url);
        var cookies = new CookieContainer();
        var listing = await ReadWorkuploadPage(page, cookies, "file", SavedAccount.ReadProtectedValue(file.ProtectedWorkuploadPassword),
            allowPrompt: true, token);
        if (listing.Html == null) throw new IOException("Workupload could not open this file. Check the share in your browser.");
        string id = page.Segments.Last();
        var start = new Uri(WorkuploadOrigin, "start/" + id);
        using (var response = await SendWorkuploadPage(start, cookies, token, referer: page))
        {
            response.EnsureSuccessStatusCode();
            if (IsWorkuploadChallenge(await ReadText(response.Content, token)))
                throw new IOException("Workupload requires a browser security check.");
        }
        using var server = await SendWorkuploadPage(new Uri(WorkuploadOrigin, "api/file/getDownloadServer/" + id),
            cookies, token, referer: start, json: true);
        server.EnsureSuccessStatusCode();
        if (server.Content.Headers.ContentType?.MediaType is not ("application/json" or "text/javascript"))
            throw new IOException("Workupload did not provide a download server.");
        var data = Parse(await ReadText(server.Content, token));
        if (data == null || data.TryGetValue("success", out var success) && success is false ||
            !Uri.TryCreate(Get(Map(data, "data"), "url"), UriKind.Absolute, out var address))
            throw new IOException("Workupload did not provide a download address.");
        var download = await GetFollowing(address, token, (request, uri) =>
        {
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !IsHost(uri, Workupload))
                throw new IOException("Workupload returned an address outside its download service.");
            request.Headers.Referrer = page;
            setRange(request, uri);
        });
        if (download.IsSuccessStatusCode &&
            download.Content.Headers.ContentType?.MediaType is ("text/html" or "application/xhtml+xml") &&
            !string.Equals(download.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            using (download) throw new IOException("Workupload returned a page instead of the requested file.");
        }
        return download;
    }

    private async Task<DownloadFile> ResolveQueuedWorkupload(DownloadFile file, Uri source, CancellationToken token)
    {
        var page = WorkuploadPage(file.Url);
        if (!IsWorkuploadFile(page)) page = WorkuploadPage(source);
        if (!IsWorkuploadFile(page) || file.RequiresAccount) return null;
        try
        {
            var properties = ReadQueuedProperties(file);
            string password = SavedAccount.ReadProtectedValue(file.ProtectedWorkuploadPassword);
            if (password.Length == 0) password = Get(properties, "pass");
            var listing = await ReadWorkuploadPage(page, new CookieContainer(), "file", password, allowPrompt: false, token);
            if (listing.Html == null) return null;
            var candidate = WorkuploadFile(page, listing.Html,
                WorkuploadText(WorkuploadName.Match(listing.Html).Groups["value"].Value),
                listing.Password == null ? null : SavedAccount.ProtectValue(listing.Password));
            if (!MatchesQueuedMetadata(file, candidate, null) ||
                !string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)) return null;
            string saved = QueuedChecksum(file, properties);
            if (saved is { Length: 64 } && candidate.Checksum != null &&
                !string.Equals(saved, candidate.Checksum, StringComparison.OrdinalIgnoreCase)) return null;
            candidate.Checksum ??= saved;
            candidate.RelativeFolder = file.RelativeFolder;
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or
            TimeoutException or ArgumentException or InvalidDataException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
