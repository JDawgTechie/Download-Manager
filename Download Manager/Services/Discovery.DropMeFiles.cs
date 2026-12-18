using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string DropMeFiles = "dropmefiles.com";
    private const string DropMeFilesUkraine = "dropmefiles.com.ua";
    private static readonly Regex DropMeFilesPath = new(
        @"\A/(?:(?:[a-z]{2})/{1,2})?(?<id>[A-Za-z0-9]{3,100})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DropMeFilesElements = new(
        @"<(?:a|button|span|div)\b(?<attributes>[^>]+)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DropMeFilesPasswordForms = new(
        @"<form\b(?<attributes>[^>]*)>(?<body>.*?)</form\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex DropMeFilesInput = new(@"<input\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DropMeFilesSize = new(
        """\bclass\s*=\s*["'][^"']*\bfileSize\b[^"']*["'][^>]*>\s*(?<size>[^<]+)|<td\s+style\s*=\s*["']font-size:\s*70%;\s*["'][^>]*>\s*(?<size>[\d.,]+\s*[a-z]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DropMeFilesTitle = new(
        """\bdocument\.title\s*=\s*["'](?:Download file\s+)?(?<name>[^"']+)|"Download file\s+(?<name>[^"]+)";""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal Func<string, CancellationToken, Task<string>> RequestDropMeFilesPassword { get; set; }

    private static string DropMeFilesDomain(Uri source)
    {
        if (source == null || !IsWeb(source) || !source.IsDefaultPort || source.UserInfo.Length != 0) return null;
        string host = source.Host.StartsWith("www.", StringComparison.Ordinal) ? source.Host.Substring(4) : source.Host;
        return host is (DropMeFiles or DropMeFilesUkraine or "dropmefiles.net" or "dropmefiles.top") ? host : null;
    }

    private static Uri DropMeFilesPage(Uri source)
    {
        string domain = DropMeFilesDomain(source);
        if (domain == null) return null;
        var match = DropMeFilesPath.Match(source.AbsolutePath);
        if (!match.Success || domain == DropMeFiles && source.AbsolutePath.Split('/').Count(part => part.Length > 0) != 1)
            return null;
        string id = match.Groups["id"].Value;
        return new UriBuilder(source) { Scheme = "https", Port = -1, Host = domain, Fragment = "",
            Path = "/" + (domain == DropMeFiles ? "" : "en/") + id }.Uri;
    }

    private static bool IsDropMeFilesDelivery(Uri uri, Uri share) => uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && (share.Host == DropMeFiles ? IsHost(uri, DropMeFiles)
            : IsHost(uri, DropMeFilesUkraine) || IsHost(uri, "dropmefiles.net") || IsHost(uri, "dropmefiles.top"));

    private static bool DropMeFilesPasswordForm(string html, string field) =>
        DropMeFilesPasswordForms.Matches(html).Cast<Match>().Any(form =>
        {
            var fields = DropMeFilesInput.Matches(form.Groups["body"].Value).Cast<Match>()
                .Select(input => ReadHtmlAttribute(input.Groups["attributes"].Value, "name")).ToArray();
            return fields.Contains(field) && !fields.Contains("username");
        });

    private async Task<(DownloadFile File, Uri Address, CookieContainer Cookies)> ReadDropMeFiles(Uri page, string password, bool allowPrompt,
        CancellationToken token)
    {
        var cookies = new CookieContainer();
        cookies.SetCookies(page, "language=en; Path=/");
        string html = await GetDropMeFilesPage(page, cookies, token);
        if (html == null) return default;
        bool originalSite = page.Host == DropMeFiles;
        if (DropMeFilesPasswordForm(html, originalSite ? "password" : "pass"))
        {
            if (ShareChallenge.IsMatch(html)) return default;
            if (string.IsNullOrEmpty(password) && allowPrompt && RequestDropMeFilesPassword != null)
                password = await RequestDropMeFilesPassword("DropMeFiles", token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(password)) return default;
            if (!originalSite)
            {
                html = await UnlockRegionalDropMeFiles(page, html, password, cookies, token);
                if (html == null || DropMeFilesPasswordForm(html, "pass")) return default;
            }
            else
            {
                string id = DropMeFilesPath.Match(page.AbsolutePath).Groups["id"].Value;
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(page, "/s1/checkPassword"));
                request.Headers.Referrer = page;
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["uid"] = id, ["password"] = password });
                using var response = await SubmitDropMeFiles(request, cookies, token);
                if (!response.IsSuccessStatusCode) return default;
                Dictionary<string, object> result;
                try { result = Parse(await ReadText(response.Content, token)); }
                catch (ArgumentException) { return default; }
                catch (InvalidOperationException) { return default; }
                if (Get(result, "result") != "ok") return default;
                html = await GetDropMeFilesPage(page, cookies, token);
                if (html == null) return default;
            }
        }
        foreach (Match match in DropMeFilesElements.Matches(html))
        {
            string attrs = match.Groups["attributes"].Value;
            string classes = ReadHtmlAttribute(attrs, "class");
            string attribute = originalSite ? "data-downloadurl" : "data-link";
            string value = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, attribute));
            if (value.Length == 0) continue;
            string name;
            if (originalSite)
            {
                if (!classes.Split(' ').Contains("start_dl_btn")) continue;
                int separator = value.IndexOf(':');
                int addressStart = value.IndexOf(":https://", StringComparison.OrdinalIgnoreCase);
                if (addressStart < 0) addressStart = value.IndexOf(":http://", StringComparison.OrdinalIgnoreCase);
                if (separator < 0 || addressStart <= separator) continue;
                name = value.Substring(separator + 1, addressStart - separator - 1).Trim();
                value = value.Substring(addressStart + 1);
            }
            else
            {
                if (!classes.Split(' ').Contains("hidden-link")) continue;
                name = WebUtility.HtmlDecode(DropMeFilesTitle.Match(html).Groups["name"].Value).Trim();
            }
            if (string.IsNullOrWhiteSpace(name) || !Uri.TryCreate(value, UriKind.Absolute, out var address)) continue;
            if (address.Scheme == "http" && address.IsDefaultPort)
                address = new UriBuilder(address) { Scheme = "https", Port = -1 }.Uri;
            if (!IsDropMeFilesDelivery(address, page)) continue;
            string size = WebUtility.HtmlDecode(DropMeFilesSize.Match(html).Groups["size"].Value).Trim().Replace(',', '.');
            return (new DownloadFile
            {
                Url = page, Name = name, Size = ReadPublishedSize(size), HasEstimatedSize = true,
                Category = FileNames.Category(name),
                ProtectedDropMeFilesPassword = string.IsNullOrEmpty(password) ? null : SavedAccount.ProtectValue(password),
                HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
            }, address, cookies);
        }
        return default;
    }

    private async Task<string> UnlockRegionalDropMeFiles(Uri page, string html, string password,
        CookieContainer cookies, CancellationToken token)
    {
        foreach (Match form in DropMeFilesPasswordForms.Matches(html))
        {
            var inputs = DropMeFilesInput.Matches(form.Groups["body"].Value).Cast<Match>()
                .Select(input => input.Groups["attributes"].Value).ToArray();
            if (!inputs.Any(input => ReadHtmlAttribute(input, "name") == "pass") ||
                inputs.Any(input => ReadHtmlAttribute(input, "name") is "username" or "email")) continue;
            string attributes = form.Groups["attributes"].Value;
            string formAction = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "action"));
            if (!string.Equals(ReadHtmlAttribute(attributes, "method"), "post", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(page, formAction, out var address) || !IsTakefileOrigin(page, address) ||
                DropMeFilesPage(address) != page) continue;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string input in inputs)
            {
                string key = ReadHtmlAttribute(input, "name");
                if (key.Length > 0 && string.Equals(ReadHtmlAttribute(input, "type"), "hidden", StringComparison.OrdinalIgnoreCase))
                    fields[key] = WebUtility.HtmlDecode(ReadHtmlAttribute(input, "value"));
            }
            fields["pass"] = password;
            using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new FormUrlEncodedContent(fields) };
            request.Headers.Referrer = page;
            using var response = await SubmitDropMeFiles(request, cookies, token);
            if ((int)response.StatusCode is 301 or 302 or 303 && response.Headers.Location is { } location)
            {
                var next = new Uri(address, location);
                return IsTakefileOrigin(page, next) && DropMeFilesPage(next) == page
                    ? await GetDropMeFilesPage(next, cookies, token) : null;
            }
            return response.IsSuccessStatusCode ? await ReadText(response.Content, token) : null;
        }
        return null;
    }

    private async Task<HttpResponseMessage> SubmitDropMeFiles(HttpRequestMessage request, CookieContainer cookies, CancellationToken token)
    {
        string header = cookies.GetCookieHeader(request.RequestUri);
        if (header.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", header);
        var response = await SendForHeaders(request, token);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            foreach (string value in values)
            {
                try { cookies.SetCookies(request.RequestUri, value); }
                catch (CookieException) { }
            }
        }
        return response;
    }

    private async Task<string> GetDropMeFilesPage(Uri page, CookieContainer cookies, CancellationToken token)
    {
        Uri current = page;
        var share = DropMeFilesPage(page);
        if (share == null) return null;
        for (int redirect = 0; redirect < 5; redirect++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await SubmitDropMeFiles(request, cookies, token);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                throw new FileNotFoundException("This DropMeFiles share is unavailable.");
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location != null)
            {
                var next = new Uri(current, response.Headers.Location);
                if (next.Scheme != "https" || DropMeFilesPage(next) != share) return null;
                current = next;
                continue;
            }
            return response.IsSuccessStatusCode ? await ReadText(response.Content, token) : null;
        }
        return null;
    }

    private async Task<Package> DiscoverDropMeFiles(Uri source, string destination, CancellationToken token)
    {
        var page = DropMeFilesPage(source);
        if (page == null) return null;
        var result = await ReadDropMeFiles(page, null, allowPrompt: true, token);
        if (result.File == null) return null;
        var package = new Package { Source = page, Destination = destination, Name = result.File.Name };
        package.Files.Add(result.File);
        return package;
    }

    private async Task<HttpResponseMessage> OpenDropMeFiles(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        var result = await ReadDropMeFiles(file.Url, SavedAccount.ReadProtectedValue(file.ProtectedDropMeFilesPassword), allowPrompt: false, token);
        if (result.Address == null) throw new IOException("DropMeFiles did not provide a download link. Check the share in your browser.");
        if (!string.Equals(FileNames.Safe(result.File.Name), FileNames.Safe(file.Name), StringComparison.OrdinalIgnoreCase))
            throw new IOException("DropMeFiles returned a different file for this share.");
        return await SendDropMeFilesDelivery(file, result.Address, result.Cookies, setRange, token);
    }

    private async Task<HttpResponseMessage> SendDropMeFilesDelivery(DownloadFile file, Uri address, CookieContainer cookies,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, uri) =>
        {
            if (!IsDropMeFilesDelivery(uri, file.Url)) throw new IOException("DropMeFiles redirected outside its delivery service.");
            request.Headers.Referrer = file.Url;
            if (IsTakefileOrigin(file.Url, uri))
            {
                string cookie = cookies.GetCookieHeader(uri);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            setRange(request, uri);
        });
        if (response.IsSuccessStatusCode &&
            response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json") &&
            !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new IOException("DropMeFiles returned a page instead of the requested file.");
        }
        return RequireSavedDeliverySize(response, file, "DropMeFiles");
    }

    private async Task<DownloadFile> ResolveQueuedDropMeFiles(DownloadFile file, Uri source, CancellationToken token)
    {
        var page = DropMeFilesPage(file.Url);
        if (page == null && file.Url != null)
        {
            var shares = ReadQueuedStreamPages(file, source, address => DropMeFilesPage(address) != null)
                .Select(DropMeFilesPage).Where(original => IsDropMeFilesDelivery(file.Url, original))
                .Distinct().Take(2).ToArray();
            if (shares.Length == 1) page = shares[0];
        }
        if (page == null || file.RequiresAccount || file.Size is not > 0 || file.HasEstimatedSize) return null;
        try
        {
            var properties = ReadQueuedProperties(file);
            string password = SavedAccount.ReadProtectedValue(file.ProtectedDropMeFilesPassword);
            if (string.IsNullOrEmpty(password)) password = Get(properties, "pass") ?? Get(ReadProviderJsonObject(file.EngineLink), "pass");
            var (current, address, cookies) = await ReadDropMeFiles(page, password, allowPrompt: false, token);
            if (current == null || !string.Equals(FileNames.Safe(current.Name), FileNames.Safe(file.Name), StringComparison.OrdinalIgnoreCase))
                return null;
            using var response = await SendDropMeFilesDelivery(current, address, cookies, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token);
            if (!response.IsSuccessStatusCode ||
                response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return null;
            current.Size = response.StatusCode switch
            {
                HttpStatusCode.PartialContent when response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range
                    => range.Length,
                HttpStatusCode.OK => response.Content.Headers.ContentLength,
                _ => null
            };
            current.HasEstimatedSize = false;
            current.RelativeFolder = file.RelativeFolder;
            return RestoreIdentifiedQueuedFile(file, current, QueuedChecksum(file, properties));
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or
            TimeoutException or ArgumentException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
