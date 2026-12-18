using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Boxbit = "boxbit.app";
    private static readonly Uri BoxbitApi = new("https://api.boxbit.app/");
    private static readonly Regex BoxbitFilePath = new(
        @"\A/[a-f0-9]{32}(?:/[^/]+)?/?\z", RegexOptions.CultureInvariant);

    private static bool IsBoxbitFile(Uri address) => IsPostVideoAddress(address, Boxbit) && address.Scheme == "https" &&
        address.Host == "download.boxbit.app" && BoxbitFilePath.IsMatch(address.AbsolutePath);

    private async Task<Dictionary<string, object>> ReadBoxbit(string path, object fields, string accessToken, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BoxbitApi, path));
        request.Headers.Accept.ParseAdd("application/json");
        if (accessToken != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new StringContent(new JavaScriptSerializer().Serialize(fields), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new IOException($"Boxbit did not accept the request (HTTP {(int)response.StatusCode}).");
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<(string User, string Token)> OpenBoxbitSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Boxbit } || string.IsNullOrWhiteSpace(account.Name) ||
            account.Secret() is not { Length: > 0 } password)
            throw new IOException("Select an enabled Boxbit account with its email and password.");
        var result = await ReadBoxbit("auth/login", new { email = account.Name, password }, null, token);
        string user = Get(Map(result, "user"), "uuid");
        string accessToken = Get(Map(result, "auth"), "access_token");
        if (!Guid.TryParse(user, out _) || string.IsNullOrWhiteSpace(accessToken))
            throw new IOException("Boxbit did not return an authenticated session.");
        return (user, accessToken);
    }

    private async Task CheckBoxbitAccount(SavedAccount account, CancellationToken token)
    {
        await OpenBoxbitSession(account, token);
        account.EngineStatus = "Signed in";
    }

    private async Task<Uri> ResolveBoxbit(Uri source, string user, string accessToken, CancellationToken token)
    {
        if (IsBoxbitFile(source)) return source;
        if (!IsDebridPublicLink(source)) throw new IOException("Enter a public file URL to use the Boxbit account.");
        var result = await ReadBoxbit($"users/{user}/downloader/request-file", new { link = source.AbsoluteUri }, accessToken, token);
        return Uri.TryCreate(Get(result, "link"), UriKind.Absolute, out var address) && IsBoxbitFile(address) ? address :
            throw new IOException("Boxbit did not return a downloadable file.");
    }

    private Task<HttpResponseMessage> ReadBoxbitFile(Uri source, string accessToken, HttpMethod method,
        Action<HttpRequestMessage, Uri> range, CancellationToken token) =>
        GetFollowing(source, token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsPostVideoAddress(target, Boxbit))
                throw new InvalidDataException("The file redirected outside Boxbit.");
            if (accessToken != null && target.Host == source.Host)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            range?.Invoke(request, target);
        }, method);

    private async Task<Package> DiscoverBoxbit(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (account == null ? !IsBoxbitFile(source) : account.Provider != Boxbit) return null;
        var (user, accessToken) = account == null ? (null, null) : await OpenBoxbitSession(account, token);
        var address = await ResolveBoxbit(source, user, accessToken, token);
        using var response = await ReadBoxbitFile(address, accessToken, HttpMethod.Head, null, token);
        if (!response.IsSuccessStatusCode || !HasAnonymousAttachment(response) &&
            response.Content.Headers.ContentType?.MediaType is null or "text/html" or "application/json")
            return null;
        var headers = response.Content.Headers;
        string name = FileNames.Safe(headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"') ??
            Uri.UnescapeDataString(address.Segments.Last().Trim('/')));
        var package = new Package { Source = source, Name = name, Destination = destination, Account = account };
        package.Files.Add(new DownloadFile
        {
            Url = source, Name = name, Size = headers.ContentLength, Category = FileNames.Category(name),
            RequiresAccount = account != null, BoxbitAccountName = account?.Name,
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
        });
        return package;
    }

    internal async Task<IReadOnlyList<Package>> DiscoverViaBoxbit(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var package = await DiscoverBoxbit(source, destination, account, token);
        return package == null ? throw new IOException("Boxbit did not return a downloadable file.") : new[] { package };
    }

    private async Task<DownloadFile> ResolveQueuedBoxbit(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account == null && file.RequiresAccount || account != null && account.Provider != Boxbit ||
            file.BoxbitAccountName != null && !string.Equals(file.BoxbitAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var original = IsBoxbitFile(file.Url) ? file.Url : null;
        if (account != null)
        {
            if (original == null && IsDebridPublicLink(file.Url)) original = file.Url;
            if (IsBoxbitFile(original) && IsDebridPublicLink(source) && !IsPostVideoAddress(source, Boxbit)) original = source;
        }
        if (original == null || IsPostVideoAddress(original, Boxbit) && !IsBoxbitFile(original)) return null;
        var package = await DiscoverBoxbit(original, destination, account, token);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
        return RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file));
    }

    private async Task<HttpResponseMessage> OpenBoxbit(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (file.RequiresAccount && !string.Equals(file.BoxbitAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved Boxbit account for this file.");
        var (user, accessToken) = file.RequiresAccount ? await OpenBoxbitSession(account, token) : (null, null);
        var address = await ResolveBoxbit(file.Url, user, accessToken, token);
        var response = await ReadBoxbitFile(address, accessToken, HttpMethod.Get, range, token);
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            !HasAnonymousAttachment(response) && response.Content.Headers.ContentType?.MediaType == "application/json" ||
            file.Size is long expected && (response.Content.Headers.ContentRange?.Length ??
                response.Content.Headers.ContentLength) is long size && size != expected))
        {
            using (response) throw new IOException("Boxbit did not return a file matching the saved download.");
        }
        return response;
    }
}
