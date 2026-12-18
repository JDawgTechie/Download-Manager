using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Sendspace = "sendspace.com";
    private static readonly Uri SendspaceWeb = new("https://www.sendspace.com/");
    private readonly ConditionalWeakTable<SavedAccount, SendspaceBrowserSession> sendspaceSessions = new();
    private sealed class SendspaceBrowserSession
    {
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal string Credential { get; set; }
        internal CookieContainer Cookies { get; set; }
        internal DateTimeOffset Expires { get; set; }
    }
    private static readonly Regex SendspacePath = new(
        @"\A/(?<kind>file|pro/dl|folder|filegroup)/(?<id>(?:[a-zA-Z0-9]|%[0-9a-fA-F]{2})+)/?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex SendspaceAnchors = new(
        @"<a\b(?<attributes>[^>]*)>(?<text>.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static bool IsSendspaceAddress(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && IsHost(uri, Sendspace) && uri.IsDefaultPort && uri.UserInfo.Length == 0;

    private static Uri NormalizeSendspacePage(Uri uri)
    {
        if (!IsWeb(uri) || !IsHost(uri, Sendspace) || !uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
        var path = SendspacePath.Match(uri.AbsolutePath);
        if (!path.Success || path.Groups["kind"].Value != "filegroup" &&
            !path.Groups["id"].Value.All(char.IsLetterOrDigit))
            return null;
        return new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1, Fragment = "", Path = uri.AbsolutePath.TrimEnd('/') }.Uri;
    }

    private static bool IsSendspaceFile(Uri uri) =>
        IsSendspaceAddress(uri) && SendspacePath.Match(uri.AbsolutePath).Groups["kind"].Value is ("file" or "pro/dl");

    private async Task<Package> DiscoverSendspace(Uri source, string destination, CancellationToken token)
    {
        var page = NormalizeSendspacePage(source);
        if (page == null) return null;
        var package = new Package { Source = source, Destination = destination };
        if (IsSendspaceFile(page))
        {
            var file = await ReadSendspaceFile(page, token);
            package.Name = file.Name;
            package.Files.Add(file);
            return package;
        }

        var queue = new Queue<(Uri Page, string RelativeFolder)>();
        queue.Enqueue((page, null));
        var visited = new HashSet<Uri> { page };
        while (queue.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (current, folder) = queue.Dequeue();
            using var response = await OpenSendspaceAddress(current, token);
            response.EnsureSuccessStatusCode();
            string html = await ReadText(response.Content, token);
            var actual = response.RequestMessage.RequestUri;
            string heading = SendspaceText(Regex.Match(html, @"<h1\b[^>]*>(.*?)</h1>", RegexOptions.IgnoreCase |
                RegexOptions.Singleline).Groups[1].Value);
            package.Name ??= string.IsNullOrWhiteSpace(heading) || heading == "Folder View"
                ? SendspacePath.Match(page.AbsolutePath).Groups["id"].Value : heading;
            foreach (Match anchor in SendspaceAnchors.Matches(html))
            {
                if (!Uri.TryCreate(actual, WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href")),
                    out Uri address) || NormalizeSendspacePage(address) is not { } child ||
                    child.AbsolutePath is "/folder/Shared" or "/folder/Folder" || !visited.Add(child))
                    continue;
                if (visited.Count > 1000)
                    throw new InvalidDataException("This Sendspace share contains too many entries.");
                if (IsSendspaceFile(child))
                {
                    try
                    {
                        var file = await ReadSendspaceFile(child, token);
                        file.RelativeFolder = folder;
                        package.Files.Add(file);
                    }
                    catch (FileNotFoundException) { }
                }
                else
                {
                    bool sameFolder = child.AbsolutePath == current.AbsolutePath;
                    string label = SendspaceText(anchor.Groups["text"].Value);
                    string name = string.IsNullOrWhiteSpace(label)
                        ? SendspacePath.Match(child.AbsolutePath).Groups["id"].Value : label;
                    queue.Enqueue((child, sameFolder ? folder : Path.Combine(folder ?? "", FileNames.Safe(name))));
                }
            }
        }
        if (package.Files.Count == 0) throw new InvalidDataException("No downloadable Sendspace files were found in this share.");
        return package;
    }

    private async Task<DownloadFile> ReadSendspaceFile(Uri page, CancellationToken token, CookieContainer session = null)
    {
        using var response = await OpenSendspaceAddress(page, token, session: session);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new FileNotFoundException("This Sendspace file is no longer available.");
        response.EnsureSuccessStatusCode();
        var headers = response.Content.Headers;
        string name = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"');
        long? size = headers.ContentLength;
        bool estimated = false;
        if (IsSendspaceHtml(response))
        {
            string html = await ReadText(response.Content, token);
            var address = response.RequestMessage.RequestUri;
            if (SendspaceTarget(address, html) == null)
                throw new FileNotFoundException("Sendspace did not provide a public download link for this file.");
            name = SendspaceText(Regex.Match(html, @"<title>\s*Download (.*?) from Sendspace\.com\b",
                RegexOptions.IgnoreCase | RegexOptions.Singleline).Groups[1].Value);
            if (string.IsNullOrWhiteSpace(name))
                name = SendspaceText(Regex.Match(html, @"<h2\b[^>]*>(.*?)</h2>", RegexOptions.IgnoreCase |
                    RegexOptions.Singleline).Groups[1].Value);
            string label = Regex.Match(html, @"File Size:\s*(?:</[^>]+>\s*)?(?<size>[\d.,]+\s*[a-zA-Z]+)",
                RegexOptions.IgnoreCase).Groups["size"].Value;
            size = ReadPublishedSize(label);
            estimated = size.HasValue;
        }
        if (string.IsNullOrWhiteSpace(name))
            name = Uri.UnescapeDataString(response.RequestMessage.RequestUri.Segments.Last().Trim('/'));
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("Sendspace did not provide a file name.");
        return new DownloadFile { Url = page, Name = name, Size = size, HasEstimatedSize = estimated, Category = FileNames.Category(name) };
    }

    private static bool IsSendspaceHtml(HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/xhtml+xml") &&
        !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase);

    private static Uri SendspaceTarget(Uri page, string html)
    {
        foreach (Match anchor in SendspaceAnchors.Matches(html))
        {
            string attributes = anchor.Groups["attributes"].Value;
            string id = ReadHtmlAttribute(attributes, "id");
            if (!Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href")), out Uri target) ||
                !IsSendspaceAddress(target) || IsSendspaceFile(target) || target == page ||
                target.AbsolutePath == "/" || target.AbsolutePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                continue;
            if (id == "download_button" || target.Host is not (Sendspace or "www.sendspace.com") &&
                SendspaceText(anchor.Groups["text"].Value).Equals("Download", StringComparison.OrdinalIgnoreCase))
                return target;
        }
        return null;
    }

    private static string SendspaceText(string html) =>
        WebUtility.HtmlDecode(Regex.Replace(html, @"<[^>]*>", "")).Trim();

    private static bool IsSendspaceBrowserCredential(string secret) => secret.StartsWith("Password ", StringComparison.OrdinalIgnoreCase) ||
        secret.StartsWith("Cookies ", StringComparison.OrdinalIgnoreCase) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal);

    private async Task<CookieContainer> OpenSendspaceBrowserSession(SavedAccount account, CancellationToken token)
    {
        var state = sendspaceSessions.GetValue(account, _ => new SendspaceBrowserSession());
        await state.Gate.WaitAsync(token);
        try
        {
            string credential = account.ProtectedSecret;
            if (state.Credential == credential && state.Expires > DateTimeOffset.UtcNow) return state.Cookies;
            var session = new CookieContainer();
            string secret = account.Secret();
            if (secret.StartsWith("Password ", StringComparison.OrdinalIgnoreCase))
            {
                var (page, html) = await ReadScopedMemberPage(SendspaceWeb, new Uri(SendspaceWeb, "login.html"), session, token, siteName: "Sendspace");
                if (ShareChallenge.IsMatch(html) || Regex.IsMatch(html, @"\bdata-sitekey\s*=", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
                    throw new IOException("Complete Sendspace sign-in in your browser and provide the session cookies.");
                var (action, fields) = TakefileLoginForm(SendspaceWeb, page, html, account.Name, secret.Substring(9),
                    exactLoginPath: "/login.html");
                if (action == null || action.AbsolutePath != "/login.html")
                    throw new IOException("Sendspace did not publish a supported sign-in form. Provide your browser session cookies.");
                await ReadScopedMemberPage(SendspaceWeb, action, session, token, fields, "Sendspace");
            }
            else ImportTakefileSession(session, SendspaceWeb, secret.StartsWith("Cookies ", StringComparison.OrdinalIgnoreCase) ?
                secret.Substring(8).Trim() : secret, Sendspace);

            var (_, profile) = await ReadScopedMemberPage(SendspaceWeb, SendspaceWeb, session, token, siteName: "Sendspace");
            bool signedIn = SendspaceAnchors.Matches(profile).Cast<Match>().Any(anchor =>
                Uri.TryCreate(SendspaceWeb, WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href")), out var link) &&
                IsTakefileOrigin(SendspaceWeb, link) && (link.AbsolutePath == "/logout.html" ||
                    System.Web.HttpUtility.ParseQueryString(link.Query)["action"] == "logout"));
            if (!signedIn) throw new IOException("Sendspace did not confirm the signed-in session.");
            state.Credential = credential;
            state.Cookies = session;
            state.Expires = DateTimeOffset.UtcNow.AddMinutes(15);
            return session;
        }
        finally { state.Gate.Release(); }
    }

    private Task<HttpResponseMessage> OpenSendspaceAddress(Uri address, CancellationToken token,
        Action<HttpRequestMessage, Uri> setRange = null, Uri referer = null, CookieContainer session = null) =>
        GetFollowing(address, token, (request, uri) =>
        {
            if (!IsSendspaceAddress(uri))
                throw new InvalidDataException("Sendspace returned a download address outside its HTTPS service.");
            if (session != null && IsTakefileOrigin(SendspaceWeb, uri))
            {
                string cookie = session.GetCookieHeader(uri);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            setRange?.Invoke(request, uri);
            if (referer != null) request.Headers.Referrer = referer;
        });

    private async Task<HttpResponseMessage> OpenSendspace(Uri page, Action<HttpRequestMessage, Uri> setRange, CancellationToken token,
        CookieContainer session = null)
    {
        var response = await OpenSendspaceAddress(page, token, session: session);
        if (!response.IsSuccessStatusCode) return response;
        if (!IsSendspaceHtml(response))
        {
            if (setRange == null) return response;
            var file = response.RequestMessage.RequestUri;
            response.Dispose();
            return await OpenSendspaceAddress(file, token, setRange, session: session);
        }
        Uri target;
        Uri referer;
        using (response)
        {
            var address = response.RequestMessage.RequestUri;
            string html = await ReadText(response.Content, token);
            target = SendspaceTarget(address, html) ??
                throw new InvalidDataException("Sendspace did not provide a public download link for this file.");
            referer = new Uri(address.GetLeftPart(UriPartial.Path));
        }
        response = await OpenSendspaceAddress(target, token, setRange, referer, session);
        if (response.IsSuccessStatusCode && IsSendspaceHtml(response))
        {
            using (response) throw new InvalidDataException("Sendspace returned a web page instead of the file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedSendspaceFile(DownloadFile file, CancellationToken token)
    {
        var page = NormalizeSendspacePage(file.Url);
        if (page == null || !IsSendspaceFile(page) || file.RequiresAccount) return null;
        var candidate = await ReadSendspaceFile(page, token);
        if (!string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase) ||
            !MatchesQueuedMetadata(file, candidate, null) || file.Size.HasValue && !file.HasEstimatedSize && candidate.HasEstimatedSize)
            return null;
        candidate.Checksum = QueuedChecksum(file, ReadQueuedProperties(file));
        return candidate;
    }
}
