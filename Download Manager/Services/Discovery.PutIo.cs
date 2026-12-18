using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string PutIo = "put.io";
    private static readonly Uri PutIoApi = new("https://api.put.io/v2/");
    private static readonly Regex PutIoPath = new(
        @"\A/(?:v2/)?(?:files/(?<id>[0-9]{1,20})(?:/(?<variant>mp4)/download(?:/[^/]+)?|/download(?:/[^/]+)?)?|download/(?<id>[0-9]{1,20})|(?<zip>zipstream)/(?<id>[0-9]{1,20})(?:/[^/]+)?)/?\z",
        RegexOptions.CultureInvariant);

    private static bool IsPutIoToken(string value) => value is { Length: > 0 and <= 512 } && HttpToken68.IsMatch(value);

    private static string PutIoAccountToken(SavedAccount account)
    {
        if (account?.Provider != PutIo || !account.Enabled) return null;
        string token = SavedAccount.ReadProtectedValue(account.ProtectedPutIoToken);
        return IsPutIoToken(token) ? token : null;
    }

    private static (Uri Address, string Id, string Kind, string Token) PutIoLink(Uri uri)
    {
        if (uri == null || !IsWeb(uri) || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !IsHost(uri, PutIo))
            return default;
        var path = PutIoPath.Match(uri.AbsolutePath);
        if (!path.Success || !long.TryParse(path.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id < 1)
            return default;
        string token = HttpUtility.ParseQueryString(uri.Query)["oauth_token"];
        if (token != null && !IsPutIoToken(token))
            throw new InvalidDataException("The put.io link contains an invalid OAuth token.");
        string number = id.ToString(CultureInfo.InvariantCulture);
        if (path.Groups["zip"].Success)
            return (new Uri(PutIoApi, "/zipstream/" + number), number, "zip", token);
        if (path.Groups["variant"].Success)
            return (new Uri(PutIoApi, "files/" + number + "/mp4/download"), number, "mp4", token);
        return (new Uri(PutIoApi, "files/" + number + "/download"), number, "original", token);
    }

    internal static Uri PutIoQueueSource(Uri source)
    {
        if (source == null || !IsWeb(source) || !IsHost(source, PutIo)) return source;
        var query = HttpUtility.ParseQueryString(source.Query);
        if (query["oauth_token"] == null) return source;
        query.Remove("oauth_token");
        return new UriBuilder(source) { Query = query.ToString() }.Uri;
    }

    private async Task<HttpResponseMessage> GetPutIoDelivery(Uri endpoint, string accessToken, CancellationToken token,
        HttpMethod method, Action<HttpRequestMessage, Uri> range = null)
    {
        return await GetFollowing(endpoint, token, (request, uri) =>
        {
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                !IsHost(uri, PutIo) && !IsHost(uri, "cdn77.org"))
                throw new IOException("put.io redirected outside its delivery service.");
            if (uri.Host == PutIoApi.Host && uri.AbsolutePath == endpoint.AbsolutePath)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            range?.Invoke(request, uri);
        }, method);
    }

    private async Task<Dictionary<string, object>> ReadPutIoData(string path, string property, string accessToken,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(PutIoApi, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        CheckPutIoResponse(response);
        return Map(Parse(await ReadText(response.Content, token)), property) ??
            throw new IOException("put.io did not return the requested information.");
    }

    private static void CheckPutIoResponse(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new IOException("put.io rejected access. Check that the OAuth token is valid for this account or file.");
        if (response.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException("put.io could not find this file.");
        if ((int)response.StatusCode == 429) throw new IOException("put.io asked Download Manager to wait before trying again.");
        response.EnsureSuccessStatusCode();
    }

    private async Task CheckPutIoAccount(SavedAccount account, string accessToken, CancellationToken token)
    {
        var info = await ReadPutIoData("account/info", "info", accessToken, token);
        string expiration = Get(info, "plan_expiration_date");
        account.EngineStatus = DateTimeOffset.TryParse(expiration, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires)
            ? expires > DateTimeOffset.UtcNow ? "Premium account" : "Free account"
            : null;
    }

    private async Task<Package> DiscoverPutIo(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var selection = PutIoLink(source);
        if (selection.Address == null) return null;
        string accessToken = selection.Token ?? PutIoAccountToken(account);
        if (accessToken == null) return null;
        string name;
        long? size;
        string checksum = null;
        if (selection.Kind == "original")
        {
            var file = await ReadPutIoData("files/" + selection.Id, "file", accessToken, token);
            if (Get(file, "id") != selection.Id || Get(file, "file_type") == "FOLDER" ||
                Get(file, "content_type") == "application/x-directory")
                throw new IOException("This put.io link does not identify a downloadable file.");
            name = Get(file, "name");
            size = Number(file, "size");
            string md5 = Get(file, "md5");
            if (md5?.Length == 32 && md5.All(Uri.IsHexDigit)) checksum = md5;
        }
        else
        {
            using var response = await GetPutIoDelivery(selection.Address, accessToken, token, HttpMethod.Head);
            CheckPutIoResponse(response);
            var headers = response.Content.Headers;
            if (headers.ContentType?.MediaType is "text/html" or "application/json")
                throw new IOException("put.io did not provide metadata for this download.");
            name = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"') ??
                "put.io " + selection.Id + (selection.Kind == "zip" ? ".zip" : ".mp4");
            size = headers.ContentLength;
        }
        if (string.IsNullOrWhiteSpace(name)) throw new IOException("put.io did not provide a file name.");

        var package = new Package { Source = selection.Address, Destination = destination, Name = name };
        package.Files.Add(new DownloadFile
        {
            Name = name, Size = size, Checksum = checksum, Category = FileNames.Category(name), Url = selection.Address,
            PutIoFile = selection.Token == null
                ? new PutIoDownload(account.Name, null)
                : new PutIoDownload(null, SavedAccount.ProtectValue(accessToken)),
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
        });
        if (selection.Token == null) package.Account = account;
        return package;
    }

    private async Task<HttpResponseMessage> OpenPutIo(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var selection = PutIoLink(file.Url);
        var credentials = file.PutIoFile;
        string secret = credentials.AccountName == null ? SavedAccount.ReadProtectedValue(credentials.ProtectedToken)
            : string.Equals(credentials.AccountName, account?.Name, StringComparison.OrdinalIgnoreCase) ? PutIoAccountToken(account) : null;
        if (selection.Address == null || !IsPutIoToken(secret))
            throw new IOException("The put.io OAuth token for this download is unavailable.");
        var response = await GetPutIoDelivery(selection.Address, secret, token, HttpMethod.Get, range);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
            response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json") &&
            !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new IOException("put.io did not authorize this download or returned a page in place of the file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedPutIo(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        try
        {
            var properties = ReadQueuedProperties(file);
            string savedAccount = Get(properties, "requires_account");
            if (savedAccount != null && !string.Equals(savedAccount, account?.Name, StringComparison.OrdinalIgnoreCase))
                return null;
            var address = PutIoLink(file.Url).Address != null ? file.Url : source;
            var package = await DiscoverPutIo(address, destination, account, token);
            var candidate = package?.Files.SingleOrDefault();
            if (!MatchesQueuedMetadata(file, candidate, null)) return null;
            string saved = QueuedChecksum(file, properties);
            if (saved?.Length == 32 && candidate.Checksum != null &&
                !string.Equals(saved, candidate.Checksum, StringComparison.OrdinalIgnoreCase)) return null;
            candidate.Checksum = saved ?? candidate.Checksum;
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or InvalidDataException or
            HttpRequestException or TimeoutException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }
}
