using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string WeTransferProvider = "wetransfer.com";
    private static readonly Uri WeTransferAccountEndpoint = new("https://wetransfer.com/adroit/api/v1/users/me");
    private static readonly Regex WeTransferBearer = new(@"\A[a-zA-Z0-9._~+/=-]{12,8192}\z", RegexOptions.CultureInvariant);
    private static readonly Regex WeTransferPath = new(
        @"\A/downloads/(?<transfer>[a-f0-9]{46})/(?:(?<recipient>[a-f0-9]{46})/)?(?<key>[a-f0-9]{4,12})/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex WeTransferFileId = new(@"\A[a-fA-F0-9]{46}\z", RegexOptions.CultureInvariant);
    private static readonly Regex WeTransferCsrf = new(
        """<meta\b(?=[^>]*\bname\s*=\s*["']csrf-token["'])[^>]*\bcontent\s*=\s*(?<quote>["'])(?<token>[^"'<>\r\n]+)\k<quote>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal Func<string, CancellationToken, Task<string>> RequestWeTransferPassword { get; set; }

    private static bool IsWeTransferAddress(Uri uri) =>
        uri != null && IsWeb(uri) && uri.IsDefaultPort && uri.UserInfo.Length == 0;

    private static bool IsWeTransferShortLink(Uri uri) => IsWeTransferAddress(uri) &&
        uri.Host is ("we.tl" or "shorturls.wetransfer.com" or "go.wetransfer.com") &&
        Regex.IsMatch(uri.AbsolutePath, @"\A/(?:t-)?[A-Za-z0-9_-]{1,100}/?\z");

    private static bool IsWeTransferPage(Uri uri) => IsWeTransferAddress(uri) &&
        uri.Host is ("wetransfer.com" or "www.wetransfer.com") && WeTransferPath.IsMatch(uri.AbsolutePath);

    private static bool IsWeTransferDelivery(Uri uri) => IsWeTransferAddress(uri) && uri.Scheme == Uri.UriSchemeHttps &&
        (IsHost(uri, "wetransfer.com") || IsHost(uri, "wetransfer.net") ||
         uri.Host is ("wt-prod-euwest1-storm.s3.amazonaws.com" or "wt-prod-euwest1-storm.s3-accelerate.amazonaws.com" or
             "wt-prod-euwest1-storm.s3.eu-west-1.amazonaws.com" or "wt-prod-useast1-storm.s3.amazonaws.com" or
             "wt-prod-useast1-storm.s3-accelerate.amazonaws.com" or "wt-prod-useast1-storm.s3.us-east-1.amazonaws.com") ||
         uri.Host is ("s3.amazonaws.com" or "s3.eu-west-1.amazonaws.com" or "s3.us-east-1.amazonaws.com" or
             "s3-accelerate.amazonaws.com") &&
         (uri.AbsolutePath.StartsWith("/wt-prod-euwest1-storm/", StringComparison.Ordinal) ||
          uri.AbsolutePath.StartsWith("/wt-prod-useast1-storm/", StringComparison.Ordinal)));

    private static bool NeedsWeTransferBrowser(Dictionary<string, object> data) =>
        Get(data, "downloader_email_verification") is not (null or "" or "anonymous") ||
        IsArchiveFlagSet(Get(data, "requires_email_verification")) || IsArchiveFlagSet(Get(data, "requires_sign_in"));

    private static bool IsWeTransferBrowserFile(Uri uri) => IsWeTransferDelivery(uri) && !IsWeTransferPage(uri) &&
        !uri.AbsolutePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath != "/";

    private async Task CheckWeTransferAccount(SavedAccount account, CancellationToken token)
    {
        string secret = account.Secret()?.Trim();
        string bearer = secret;
        if (!string.IsNullOrEmpty(secret) && secret[0] == '{')
        {
            var saved = ReadProviderJsonObject(secret);
            bearer = Get(Map(saved, "data") ?? saved, "access_token");
        }
        if (!WeTransferBearer.IsMatch(bearer ?? ""))
            throw new IOException("Enter a WeTransfer access token or a saved sign-in token record.");
        var profile = await ReadSProviderJson(WeTransferAccountEndpoint, token, bearer) as Dictionary<string, object>;
        var user = Map(profile, "data") ?? profile;
        string email = Get(user, "email");
        if (string.IsNullOrWhiteSpace(email) && string.IsNullOrWhiteSpace(Get(user, "id")) &&
            string.IsNullOrWhiteSpace(Get(user, "public_id")))
            throw new IOException("WeTransfer did not return an account for the saved sign-in.");
        if (account.Name.Contains('@') && !string.IsNullOrWhiteSpace(email) &&
            !string.Equals(account.Name, email, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The WeTransfer token belongs to another account.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Package> DiscoverWeTransfer(Uri source, string destination, CancellationToken token)
    {
        if (!IsWeTransferPage(source) && !IsWeTransferShortLink(source)) return null;
        var session = await ReadWeTransferSession(source, token);
        if (session == null) return null;
        string password = null;
        var result = await RequestWeTransfer(session, "prepare-download", password, token);
        if (result.Data?.TryGetValue("password_protected", out var protection) == true && protection is true)
        {
            if (RequestWeTransferPassword == null) return null;
            password = await RequestWeTransferPassword("WeTransfer", token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(password)) throw new InvalidDataException("WeTransfer password entry was canceled.");
            result = await RequestWeTransfer(session, "prepare-download", password, token);
            if (Get(result.Data, "message") == "invalid_transfer_password")
                throw new InvalidDataException("WeTransfer rejected the transfer password.");
        }

        if (NeedsWeTransferBrowser(result.Data) && RequestBrowserLink != null)
        {
            var (address, _) = await RequestBrowserLink(session.Page, token);
            if (!IsWeTransferBrowserFile(address)) return null;
            var attachment = await DiscoverHttpAttachment(session.Page, address, destination, token, IsWeTransferBrowserFile,
                getOnUnsupportedHead: true);
            var file = attachment?.Files.SingleOrDefault();
            if (file?.Size is not > 0) return null;
            file.Url = session.Page;
            file.WeTransferFile = new WeTransferDownload(null, file.Name, file.Size, null, BrowserVerification: true);
            file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
            file.HttpPolicy = new SavedHttpPolicy(true, false, 0, ProbeRanges: false);
            return attachment;
        }
        if (!result.Success) return null;
        return BuildWeTransferPackage(session, result.Data, destination, password, entireTransfer: false);
    }

    private static Package BuildWeTransferPackage(WeTransferSession session, Dictionary<string, object> data,
        string destination, string password, bool entireTransfer)
    {
        if (data == null || Get(data, "state") != "downloadable" ||
            !string.Equals(Get(data, "id"), session.TransferId, StringComparison.OrdinalIgnoreCase) ||
            Get(data, "downloader_email_verification") is not (null or "" or "anonymous"))
            return null;
        var package = new Package
        {
            Source = session.Page, Destination = destination,
            Name = Get(data, "display_name") ?? Get(data, "recommended_filename") ?? "WeTransfer"
        };
        string protectedPassword = password == null ? null : SavedAccount.ProtectValue(password);
        var policy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false);
        if (entireTransfer || data.TryGetValue("per_file_download_available", out var individual) && individual is false)
        {
            string name = Get(data, "recommended_filename");
            if (string.IsNullOrWhiteSpace(name)) return null;
            package.Files.Add(new DownloadFile
            {
                Name = name, Url = session.Page, Size = Number(data, "size"), Category = FileNames.Category(name),
                HasEstimatedSize = true, HttpPolicy = policy,
                WeTransferFile = new WeTransferDownload(null, name, null, protectedPassword)
            });
            return package;
        }
        if (!data.TryGetValue("items", out var files) || files is not IList rows || rows.Count == 0)
            return null;

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in rows)
        {
            if (item is not Dictionary<string, object> row) return null;
            string id = Get(row, "id");
            string[] path = Get(row, "name")?.Split('/');
            if (id == null || !WeTransferFileId.IsMatch(id) || !ids.Add(id) || path == null ||
                path.Any(segment => string.IsNullOrWhiteSpace(segment) || segment is "." or ".." || segment.Contains('\\')) ||
                Number(row, "size") is not long size)
                return null;
            string name = path[path.Length - 1];
            var address = new UriBuilder(session.Page) { Fragment = "file-" + id }.Uri;
            package.Files.Add(new DownloadFile
            {
                Name = name, Url = address, Size = size, Category = FileNames.Category(name), HasEstimatedSize = true,
                HttpPolicy = policy, WeTransferFile = new WeTransferDownload(id, name, size, protectedPassword),
                RelativeFolder = path.Length > 1
                    ? Path.Combine(new[] { session.TransferId }.Concat(path.Take(path.Length - 1).Select(FileNames.Safe)).ToArray())
                    : null
            });
        }
        return package;
    }

    private sealed record WeTransferSession(Uri Page, string TransferId, string RecipientId, string SecurityHash, string Token, string Cookies);

    private async Task<WeTransferSession> ReadWeTransferSession(Uri source, CancellationToken token)
    {
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        Uri page = null;
        string path = IsWeTransferPage(address) ? address.AbsolutePath.TrimEnd('/') : null;
        var cookies = new CookieContainer();
        for (int redirects = 0; redirects <= 8; redirects++)
        {
            bool receiver = IsWeTransferPage(address);
            if (address.Scheme != "https" || !receiver && !IsWeTransferShortLink(address) ||
                path != null && (!receiver || !address.AbsolutePath.TrimEnd('/').Equals(path, StringComparison.OrdinalIgnoreCase)))
                return null;
            if (receiver)
            {
                page = address;
                path ??= page.AbsolutePath.TrimEnd('/');
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            string cookie = cookies.GetCookieHeader(address);
            if (receiver && cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var response = await SendForHeaders(request, token);
            if (receiver && response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (string value in values)
                {
                    try { cookies.SetCookies(address, value); }
                    catch (CookieException) { }
                }
            }
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location != null)
            {
                address = new Uri(address, response.Headers.Location);
                continue;
            }
            if ((int)response.StatusCode == 429)
                throw new InvalidDataException("WeTransfer asked Download Manager to wait before trying again.");
            if (!receiver || !response.IsSuccessStatusCode) return null;
            var match = WeTransferPath.Match(page.AbsolutePath);
            string csrf = WebUtility.HtmlDecode(WeTransferCsrf.Match(await ReadText(response.Content, token)).Groups["token"].Value);
            if (csrf.Length == 0 || csrf.Any(char.IsControl)) return null;
            string id = match.Groups["transfer"].Value;
            return new WeTransferSession(page, id, match.Groups["recipient"].Value, match.Groups["key"].Value,
                csrf, cookies.GetCookieHeader(new Uri(page, "/api/v4/transfers/" + id + "/")));
        }
        return null;
    }

    private async Task<(bool Success, Dictionary<string, object> Data)> RequestWeTransfer(WeTransferSession session,
        string action, string password, CancellationToken token, string intent = null, string fileId = null)
    {
        var payload = new Dictionary<string, object> { ["security_hash"] = session.SecurityHash };
        if (session.RecipientId.Length > 0) payload["recipient_id"] = session.RecipientId;
        if (password != null) payload["password"] = password;
        if (intent != null) payload["intent"] = intent;
        if (fileId != null) payload["file_ids"] = new[] { fileId };
        var endpoint = new Uri(session.Page, "/api/v4/transfers/" + session.TransferId + "/" + action);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Content = new StringContent(new JavaScriptSerializer().Serialize(payload), Encoding.UTF8, "application/json");
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = session.Page;
        request.Headers.TryAddWithoutValidation("Origin", session.Page.GetLeftPart(UriPartial.Authority));
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", session.Token);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        if (session.Cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", session.Cookies);
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429)
            throw new InvalidDataException("WeTransfer asked Download Manager to wait before trying again.");
        if (response.Content.Headers.ContentType?.MediaType != "application/json") return (false, null);
        try { return (response.IsSuccessStatusCode, Parse(await ReadText(response.Content, token))); }
        catch (ArgumentException) { return (false, null); }
        catch (InvalidOperationException) { return (false, null); }
    }

    private async Task<HttpResponseMessage> OpenWeTransferFile(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        if (!IsWeTransferPage(file.Url) ||
            file.WeTransferFile.FileId is { } id && !WeTransferFileId.IsMatch(id))
            throw new InvalidDataException("The saved WeTransfer file address is invalid.");
        if (file.WeTransferFile.BrowserVerification)
            return await OpenVerifiedWeTransfer(file, setRange, token);
        var session = await ReadWeTransferSession(file.Url, token) ??
            throw new IOException("WeTransfer could not open this transfer. Check the link in your browser.");
        string fileId = file.WeTransferFile.FileId;
        var result = await RequestWeTransfer(session, "download", SavedAccount.ReadProtectedValue(file.WeTransferFile.ProtectedPassword),
            token, fileId == null ? "entire_transfer" : "single_file", fileId);
        if (NeedsWeTransferBrowser(result.Data)) return await OpenVerifiedWeTransfer(file, setRange, token);
        if (!result.Success || !Uri.TryCreate(Get(result.Data, "direct_link"), UriKind.Absolute, out var address))
            throw new IOException("WeTransfer did not provide a download address. Check the transfer in your browser.");
        var response = await GetFollowing(address, token, (request, uri) =>
        {
            if (!IsWeTransferDelivery(uri)) throw new InvalidDataException("WeTransfer returned an unsupported download server.");
            setRange(request, uri);
        });
        if (response.IsSuccessStatusCode &&
            response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json") &&
            !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new InvalidDataException("WeTransfer returned a page instead of the file.");
        }
        return response;
    }

    private async Task<HttpResponseMessage> OpenVerifiedWeTransfer(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var page = JPublicAddress(file.Url);
        var cached = ReadMediaLink(page, SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery));
        if (IsWeTransferBrowserFile(cached))
        {
            var response = await OpenAdditionalUFile(file, page, cached, IsWeTransferBrowserFile, range, token);
            if (response.IsSuccessStatusCode) return RequireSavedDeliverySize(response, file, "WeTransfer");
            response.Dispose();
        }
        if (RequestBrowserLink == null) throw new IOException("Verify access to this WeTransfer file in your browser.");
        var (selected, _) = await RequestBrowserLink(page, token);
        if (!IsWeTransferBrowserFile(selected)) throw new IOException("Select the verified file download in your browser.");
        var attachment = await DiscoverHttpAttachment(page, selected, null, token, IsWeTransferBrowserFile, getOnUnsupportedHead: true);
        if (!MatchesBrowserRelayFile(file, attachment?.Files.SingleOrDefault()))
            throw new IOException("The browser download does not match the saved WeTransfer file.");
        var download = await OpenAdditionalUFile(file, page, selected, IsWeTransferBrowserFile, range, token);
        if (download.IsSuccessStatusCode)
        {
            file.WeTransferFile = file.WeTransferFile with { BrowserVerification = true };
            file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(selected.AbsoluteUri);
        }
        return RequireSavedDeliverySize(download, file, "WeTransfer");
    }
}
