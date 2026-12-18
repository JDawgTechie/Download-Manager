using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Smash = "fromsmash.com";
    private static readonly Uri SmashIdentityEndpoint = new("https://iam.eu-central-1.fromsmash.co/account");
    private static readonly Uri SmashLinkOrigin = new("https://link.fromsmash.co/");
    private static readonly Regex SmashId = new(@"\A[A-Za-z0-9][A-Za-z0-9_.~-]{0,149}\z", RegexOptions.CultureInvariant);
    private static readonly Regex SmashRegionalHost = new(@"\Atransfer\.[a-z]{2}(?:-[a-z0-9]+){2,4}\.fromsmash\.co\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex SmashDeliveryHost = new(@"\Adownload\.[a-z]{2}(?:-[a-z0-9]+){2,4}\.fromsmash\.co\z",
        RegexOptions.CultureInvariant);
    private readonly SemaphoreSlim smashSessionLock = new(1, 1);
    private string smashToken;
    private DateTimeOffset smashTokenExpires;

    internal Func<string, CancellationToken, Task<string>> RequestSmashPassword { get; set; }

    private sealed record SmashShare(Uri Page, string TransferId, Uri Region);

    private static Uri SmashPage(Uri source)
    {
        if (source == null || !IsWeb(source) || !source.IsDefaultPort || source.UserInfo.Length != 0 || !IsHost(source, Smash))
            return null;
        string slug = source.AbsolutePath.Trim('/');
        if (!SmashId.IsMatch(slug) || slug is "pricing" or "premium" or "help" or "login" or "about" or "terms-policies")
            return null;
        return new UriBuilder(source) { Scheme = "https", Port = -1, Path = "/" + slug, Fragment = "" }.Uri;
    }

    private async Task<SmashShare> OpenSmashShare(Uri page, CancellationToken token)
    {
        string slug = page.Segments.Last();
        var address = new Uri(SmashLinkOrigin, "target/" + Uri.EscapeDataString(page.Host + "/" + slug) + "?version=10-2019");
        var result = await SendSmash(address, HttpMethod.Get, page, token, await GetSmashToken(token));
        if (result.Status != HttpStatusCode.OK) return null;
        var target = Map(result.Data, "target");
        string transfer = Get(target, "target") ?? slug;
        if (!SmashId.IsMatch(transfer) || !Uri.TryCreate(Get(target, "url"), UriKind.Absolute, out var region) ||
            region.Scheme != "https" || !region.IsDefaultPort || region.UserInfo.Length != 0 || !SmashRegionalHost.IsMatch(region.Host))
            return null;
        return new SmashShare(page, transfer, new Uri(region.GetLeftPart(UriPartial.Authority)));
    }

    private async Task<string> GetSmashToken(CancellationToken token)
    {
        await smashSessionLock.WaitAsync(token);
        try
        {
            if (smashTokenExpires > DateTimeOffset.UtcNow) return smashToken;
            var result = await SendSmash(SmashIdentityEndpoint, HttpMethod.Post, new Uri("https://fromsmash.com/"), token, body: "{}");
            if (result.Status != HttpStatusCode.OK && result.Status != HttpStatusCode.Created)
                throw new IOException("Smash could not start a recipient session.");
            var credentials = Map(Map(result.Data, "account"), "token");
            string accessToken = Get(credentials, "token");
            if (accessToken is not { Length: > 0 and <= 4096 } || !HttpToken68.IsMatch(accessToken))
                throw new IOException("Smash did not provide a recipient session.");
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset expiry = DateTimeOffset.TryParse(Get(credentials, "expiration"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var expires) ? expires.AddMinutes(-1) : now;
            smashToken = accessToken;
            smashTokenExpires = expiry < now.AddHours(1) ? expiry : now.AddHours(1);
            return accessToken;
        }
        finally { smashSessionLock.Release(); }
    }

    private async Task<(HttpStatusCode Status, Dictionary<string, object> Data)> SendSmash(Uri endpoint, HttpMethod method,
        Uri page, CancellationToken token, string bearer = null, string password = null, string body = null)
    {
        using var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = new Uri(page.GetLeftPart(UriPartial.Authority) + "/");
        request.Headers.TryAddWithoutValidation("Origin", page.GetLeftPart(UriPartial.Authority));
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (!string.IsNullOrEmpty(password))
            request.Headers.TryAddWithoutValidation("Smash-Authorization", Convert.ToBase64String(Encoding.UTF8.GetBytes(password)));
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("Smash asked Download Manager to wait before trying again.");
        if (response.Content.Headers.ContentType?.MediaType is not ("application/json" or "text/json"))
            return (response.StatusCode, null);
        try { return (response.StatusCode, Parse(await ReadText(response.Content, token))); }
        catch (ArgumentException) { return (response.StatusCode, null); }
        catch (InvalidOperationException) { return (response.StatusCode, null); }
    }

    private static Uri SmashTransferEndpoint(SmashShare share, string operation, string query = "") =>
        new(share.Region, "/transfer/" + Uri.EscapeDataString(share.TransferId) + "/" + operation + "?version=07-2020" + query);

    private async Task<Package> DiscoverSmash(Uri source, string destination, CancellationToken token)
    {
        var page = SmashPage(source);
        if (page == null) return null;
        var share = await OpenSmashShare(page, token);
        if (share == null) return null;
        string selected = HttpUtility.ParseQueryString(source.Fragment.TrimStart('#'))["fileid"];
        if (selected != null && !SmashId.IsMatch(selected)) return null;
        return await ReadSmashPackage(share, selected, destination, token, allowPrompt: true);
    }

    private async Task<Package> ReadSmashPackage(SmashShare share, string selected, string destination, CancellationToken token,
        bool allowPrompt, string password = null)
    {
        string bearer = await GetSmashToken(token);
        var endpoint = SmashTransferEndpoint(share, "preview");
        var result = await SendSmash(endpoint, HttpMethod.Get, share.Page, token, bearer, password);
        if (result.Status == HttpStatusCode.Forbidden &&
            Get(result.Data, "error")?.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            if (!allowPrompt || RequestSmashPassword == null) return null;
            password = await RequestSmashPassword("Smash", token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(password)) throw new InvalidDataException("Smash password entry was canceled.");
            result = await SendSmash(endpoint, HttpMethod.Get, share.Page, token, bearer, password);
            if (result.Status == HttpStatusCode.Forbidden) throw new InvalidDataException("Smash rejected the transfer password.");
        }
        var transfer = Map(result.Data, "transfer");
        if (result.Status != HttpStatusCode.OK || transfer == null) return null;
        if (!string.Equals(Get(transfer, "status"), "Uploaded", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("This Smash transfer is unavailable.");
        if (Get(transfer, "emailRequired")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true ||
            Get(transfer, "recipientEmailRequired")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true)
            return null;

        string protectedPassword = string.IsNullOrEmpty(password) ? null : SavedAccount.ProtectValue(password);
        var package = new Package { Source = share.Page, Destination = destination, Name = Get(transfer, "title") ?? share.TransferId };
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        string cursor = null;
        do
        {
            string query = "&limit=9" + (cursor == null ? "" : "&start=" + Uri.EscapeDataString(cursor));
            var listing = await SendSmash(SmashTransferEndpoint(share, "files/preview", query), HttpMethod.Get,
                share.Page, token, bearer, password);
            if (listing.Status != HttpStatusCode.OK || listing.Data == null ||
                !listing.Data.TryGetValue("files", out var value) || value is not IList rows)
                return null;
            foreach (object row in rows)
            {
                if (row is not Dictionary<string, object> item) return null;
                string id = Get(item, "id");
                if (id == null || !SmashId.IsMatch(id)) return null;
                if (!files.Add(id) || selected != null && id != selected) continue;
                string[] path = Get(item, "name")?.Split('/');
                if (path == null || path.Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".." || part.Contains('\\')) ||
                    Number(item, "size") is not long size)
                    return null;
                string name = path.Last();
                package.Files.Add(new DownloadFile
                {
                    Url = new UriBuilder(share.Page) { Fragment = "fileid=" + id }.Uri,
                    Name = name, Size = size, Category = FileNames.Category(name),
                    RelativeFolder = path.Length > 1 ? Path.Combine(path.Take(path.Length - 1).Select(FileNames.Safe).ToArray()) : null,
                    SmashFile = new SmashDownload(share.TransferId, id, protectedPassword),
                    HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
                });
                if (selected != null) return package;
            }
            cursor = Get(listing.Data, "next");
            if (string.IsNullOrEmpty(cursor)) break;
            if (cursor.Length > 2048 || !cursors.Add(cursor) || cursors.Count > 2000) return null;
        } while (!token.IsCancellationRequested);
        token.ThrowIfCancellationRequested();
        long? total = Number(transfer, "filesNumber");
        return package.Files.Count == 0 || total.HasValue && total != package.Files.Count ? null : package;
    }

    private async Task<HttpResponseMessage> OpenSmashFile(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        var entry = file.SmashFile;
        if (SmashPage(file.Url) is not { } page || entry.FileId == null || !SmashId.IsMatch(entry.FileId))
            throw new InvalidDataException("The saved Smash file is invalid.");
        var share = await OpenSmashShare(page, token);
        if (share == null || share.TransferId != entry.TransferId)
            throw new IOException("Smash no longer resolves this link to the saved transfer.");

        string bearer = await GetSmashToken(token);
        string body = new JavaScriptSerializer().Serialize(new { files = new[] { new { id = entry.FileId } } });
        var result = await SendSmash(SmashTransferEndpoint(share, "urls"), HttpMethod.Put, page, token,
            bearer, SavedAccount.ReadProtectedValue(entry.ProtectedPassword), body);
        var transfer = Map(result.Data, "transfer");
        if (result.Status != HttpStatusCode.OK || transfer == null || !transfer.TryGetValue("files", out var value) ||
            value is not IList { Count: 1 } files || files[0] is not Dictionary<string, object> row ||
            Get(row, "id") is string responseId && responseId != entry.FileId ||
            !Uri.TryCreate(Get(row, "url"), UriKind.Absolute, out var address))
            throw new IOException("Smash did not provide a download for the selected file.");
        var response = await GetFollowing(address, token, (request, uri) =>
        {
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !SmashDeliveryHost.IsMatch(uri.Host))
                throw new IOException("Smash redirected outside its download service.");
            setRange(request, uri);
        });
        if (response.IsSuccessStatusCode &&
            response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json") &&
            !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new IOException("Smash returned a page instead of the requested file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedSmash(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        try
        {
            var properties = ReadQueuedProperties(file);
            string id = Get(properties, "fileid") ?? HttpUtility.ParseQueryString(file.Url.Fragment.TrimStart('#'))["fileid"];
            string transfer = Get(properties, "folderid");
            var page = SmashPage(source) ?? SmashPage(file.Url);
            if (page == null || id == null || !SmashId.IsMatch(id) || file.RequiresAccount) return null;
            var share = await OpenSmashShare(page, token);
            if (share == null || transfer != null && share.TransferId != transfer) return null;
            string password = Get(properties, "static_download_password") ?? Get(properties, "pass");
            var package = await ReadSmashPackage(share, id, destination, token, allowPrompt: false, password);
            var candidate = package?.Files.SingleOrDefault();
            if (!MatchesQueuedMetadata(file, candidate, null)) return null;
            candidate.Checksum = QueuedChecksum(file, properties);
            return candidate;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or InvalidDataException or
            HttpRequestException or TimeoutException or ArgumentException)
        {
            return null;
        }
    }
}
