using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Zbigz = "zbigz.com";
    private static readonly Uri ZbigzOrigin = new("https://zbigz.com/");
    private static readonly Uri ZbigzApi = new("https://api.zbigz.com/");
    private static readonly Regex ZbigzWebFile = Route(@"/file/[a-z0-9]+/[0-9]+");
    private static readonly Regex ZbigzApiFile = Route(@"/v1/storage/get/[a-f0-9]+");
    private const string ZbigzSignIn = "Sign in at https://zbigz.com/ and save the browser session cookies in your existing Zbigz account.";

    private static bool IsZbigzFile(Uri address) => IsPostVideoAddress(address, Zbigz) &&
        (address.Host is "zbigz.com" or "www.zbigz.com" && ZbigzWebFile.IsMatch(address.AbsolutePath) ||
         address.Host == ZbigzApi.Host && ZbigzApiFile.IsMatch(address.AbsolutePath));

    private static CookieContainer ZbigzSession(SavedAccount account)
    {
        string secret = account?.Secret()?.Trim();
        if (secret?.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) == true) secret = secret.Substring(7).Trim();
        if (account is not { Enabled: true, Provider: Zbigz } || string.IsNullOrWhiteSpace(secret) ||
            !IsAbbyWintersCookie(secret) && !secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            throw new IOException(ZbigzSignIn);
        var jar = new CookieContainer();
        ImportTakefileSession(jar, ZbigzApi, secret, Zbigz);
        if (!secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, ZbigzOrigin, secret, Zbigz);
        if (jar.Count == 0) throw new IOException(ZbigzSignIn);
        return jar;
    }

    private async Task CheckZbigzAccount(SavedAccount account, CancellationToken token)
    {
        var jar = ZbigzSession(account);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(ZbigzApi, "v1/account/info"));
        request.Content = new MultipartFormDataContent { { new StringContent("undefined"), "undefined" } };
        string cookie = jar.GetCookieHeader(request.RequestUri);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        var profile = response.IsSuccessStatusCode ? ReadProviderJsonObject(await ReadText(response.Content, token)) : null;
        if (string.IsNullOrWhiteSpace(Get(profile, "email"))) throw new IOException(ZbigzSignIn);
        account.EngineStatus = string.IsNullOrWhiteSpace(Get(profile, "premium_valid_date")) ? "Signed in" : "Signed in (Premium)";
    }

    private async Task<HttpResponseMessage> ReadZbigzFile(Uri source, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var jar = ZbigzSession(account);
        string credentialHost = source.Host == "www.zbigz.com" ? "zbigz.com" : source.Host;
        var entry = new UriBuilder(JPublicAddress(source)) { Host = credentialHost }.Uri;
        var response = await GetFollowing(entry, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target) || target.Scheme != "https")
                throw new InvalidDataException("Zbigz returned an invalid download address.");
            if (IsZbigzFile(target) && (target.Host == credentialHost || target.Host == ZbigzApi.Host))
            {
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range?.Invoke(request, target);
        });
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden &&
            IsZbigzFile(response.RequestMessage.RequestUri))
        {
            using (response) throw new IOException(ZbigzSignIn);
        }
        return response;
    }

    private async Task<Package> DiscoverZbigzFile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsZbigzFile(source) || account is not { Enabled: true, Provider: Zbigz }) return null;
        using var response = await ReadZbigzFile(source, account, null, token);
        if (!HasAnonymousAttachment(response)) return null;
        var (_, name, size) = AnonymousAttachment(response);
        var package = new Package { Source = source, Name = name, Destination = destination, Account = account };
        AddEGalleryFile(package, JPublicAddress(source), name, size);
        var file = package.Files.Last();
        BindFileToAccount(file, account);
        file.FFilePage = new PublishedFilePage(Zbigz, file.Url, account.Name, null);
        file.HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumChunks: 5);
        return package;
    }

    private async Task<HttpResponseMessage> OpenZbigzFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false ||
            !string.Equals(file.FFilePage?.AccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved Zbigz account for this file.");
        var response = await ReadZbigzFile(file.Url, account, range, token);
        if (response.IsSuccessStatusCode && !HasAnonymousAttachment(response))
        {
            using (response) throw new IOException("Zbigz did not return the selected file.");
        }
        return RequireSavedDeliverySize(response, file, "Zbigz");
    }
}
