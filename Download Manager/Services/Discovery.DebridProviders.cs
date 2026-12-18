using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string DebridLink = "debrid-link.com";
    private const string DebridItalia = "debriditalia.com";
    private const string DebridPlanet = "debridplanet.com";
    private static readonly Uri DebridLinkApi = new("https://debrid-link.com/api/v2/");
    private static readonly Uri DebridItaliaApi = new("https://debriditalia.com/api.php");
    private static readonly Uri DebridPlanetApi = new("https://debridplanet.com/v1/");
    private static readonly Regex DebridItaliaStatus = new(@"<status>\s*(?<status>valid|expired|invalid)\s*</status>",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private readonly ConcurrentDictionary<SavedAccount, (string Credential, string Token)> debridPlanetTokens = new();
    private readonly ConditionalWeakTable<DownloadFile, SemaphoreSlim> debridDeliveryGates = new();

    private static bool IsDebridItaliaDelivery(Uri address) => address is { Scheme: "https" } &&
        IsDebridPublicLink(address) && IsHost(address, DebridItalia) &&
        address.AbsolutePath.StartsWith("/dl/", StringComparison.Ordinal);

    private static bool IsNewDebridProvider(string provider) => provider is DebridLink or DebridItalia or DebridPlanet or Deepbrid;

    private async Task<DownloadFile> ResolveQueuedDirectDebrid(DownloadFile saved, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        Predicate<Uri> allowed = saved.EngineHost == Deepbrid ? IsDeepbridDelivery : IsDebridItaliaDelivery;
        if (!allowed(saved.Url)) return null;
        var package = await DiscoverHttpAttachment(saved.Url, saved.Url, destination, token, allowed,
            getOnUnsupportedHead: true, allowInline: true);
        var current = package?.Files.SingleOrDefault();
        return current != null && string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase)
            ? RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved)) : null;
    }

    private static HttpResponseMessage RequireSavedDeliverySize(HttpResponseMessage response, DownloadFile file, string provider)
    {
        var headers = response.Content?.Headers;
        long? length = headers?.ContentRange?.Length ??
            (response.StatusCode == HttpStatusCode.OK ? headers?.ContentLength : null);
        if (response.IsSuccessStatusCode && length.HasValue && file.Size.HasValue &&
            !file.HasEstimatedSize && length != file.Size)
        {
            using (response) throw new IOException($"{provider} returned a file with a different size.");
        }
        return response;
    }

    private async Task<HttpResponseMessage> OpenRenewableDebridDelivery(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        bool Allowed(Uri target) => account.Provider == Deepbrid
            ? IsDeepbridTransfer(target, file.Url) : IsGeneratedFile(target, account.Provider);
        async Task<HttpResponseMessage> Open(Uri address)
        {
            var response = await GetFollowing(address, token, (request, target) =>
            {
                if (!Allowed(target)) throw new InvalidDataException("The download redirected outside its file service.");
                range(request, target);
            });
            if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
            {
                using (response) throw new IOException("The link generator returned a page instead of the file.");
            }
            return RequireSavedDeliverySize(response, file, account.Provider);
        }

        var gate = debridDeliveryGates.GetValue(file, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(token);
        try
        {
            if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var saved) &&
                Allowed(saved))
            {
                var response = await Open(saved);
                if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone))
                    return response;
                response.Dispose();
                file.GeneratedLinkProtectedDelivery = null;
            }
            string password = SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedPassword);
            var address = account.Provider switch
            {
                Dropx => (await RequestDropx(account, file.Url, password, allowPrompt: false, token)).Address,
                Deepbrid => (await GenerateDeepbrid(account, file.Url, password, allowPrompt: false, token)).Address,
                _ => await ResolveGeneratedLink(file.Url, account, token)
            };
            var renewed = await Open(address);
            if (renewed.IsSuccessStatusCode)
                file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
            return renewed;
        }
        finally { gate.Release(); }
    }

    private async Task<string> RequestDebridLink(SavedAccount account, Uri source, CancellationToken token)
    {
        string key = account.Secret()?.Trim() ?? "";
        if (key.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) key = key.Substring(7).Trim();
        if (!ValidPortalToken(key))
            throw new IOException("Open your Debrid-Link account and paste a personal API key in Settings.");
        string path = source == null ? "account/infos" : "downloader/add";
        using var request = new HttpRequestMessage(source == null ? HttpMethod.Get : HttpMethod.Post, new Uri(DebridLinkApi, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.Accept.ParseAdd("application/json");
        if (source != null)
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["url"] = source.AbsoluteUri });
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new IOException("Debrid-Link rejected the saved credential. Update the personal API key in Settings.");
        if (!response.IsSuccessStatusCode) throw new IOException($"Debrid-Link returned HTTP {(int)response.StatusCode}.");
        var body = Parse(await ReadText(response.Content, token));
        var value = Map(body, "value");
        if (Get(body, "error") is "badToken" or "badSign")
            throw new IOException("Debrid-Link rejected the saved credential. Update the personal API key in Settings.");
        if (!ArdFlag(body, "success") || value == null) throw new IOException("Debrid-Link did not authorize the request.");
        if (source != null) return Get(value, "downloadUrl");
        account.EngineStatus = Get(value, "accountType") switch
        {
            "0" => "Free account",
            "1" => "Premium account",
            "2" => "Lifetime account",
            _ => "API account"
        };
        return "";
    }

    private async Task<string> RequestDebridItalia(SavedAccount account, Uri source, CancellationToken token)
    {
        string password = account.Secret();
        if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(password))
            throw new IOException("Enter your Debrid Italia username and password.");
        var fields = HttpUtility.ParseQueryString("");
        fields[source == null ? "check" : "generate"] = "on";
        fields["u"] = account.Name;
        fields["p"] = password;
        if (source != null) fields["link"] = source.AbsoluteUri;
        var address = new UriBuilder(DebridItaliaApi) { Query = fields.ToString() }.Uri;
        string body;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) throw new IOException($"Debrid Italia returned HTTP {(int)response.StatusCode}.");
            body = (await ReadText(response.Content, token)).Trim();
        }
        catch (HttpRequestException) when (!token.IsCancellationRequested) { throw new IOException("Debrid Italia could not be reached."); }
        if (source != null) return body;
        string status = DebridItaliaStatus.Match(body).Groups["status"].Value.ToLowerInvariant();
        if (status is not ("valid" or "expired")) throw new IOException("Debrid Italia did not accept the saved credentials.");
        account.EngineStatus = status == "expired" ? "Subscription expired" : "Premium account";
        return "";
    }

    private async Task<(HttpStatusCode Status, object Body)> ReadDebridPlanet(string path, object body, string bearer,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(DebridPlanetApi, path));
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = body == null ? new StringContent("") :
            new StringContent(new JavaScriptSerializer().Serialize(body), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return (response.StatusCode, null);
        try { return (response.StatusCode, new JavaScriptSerializer().DeserializeObject(await ReadText(response.Content, token))); }
        catch (ArgumentException) { throw new IOException("DebridPlanet returned an invalid API response."); }
    }

    private async Task<string> OpenDebridPlanetAccount(SavedAccount account, CancellationToken token)
    {
        string credential = account.ProtectedSecret;
        if (debridPlanetTokens.TryGetValue(account, out var saved) && saved.Credential == credential) return saved.Token;
        string password = account.Secret();
        if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(password))
            throw new IOException("Enter your DebridPlanet username and password.");
        string hash;
        using (var sha = SHA256.Create()) hash = Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(password)));
        var (_, result) = await ReadDebridPlanet("login.php", new { username = account.Name, password = hash }, null, token);
        string access = Get(result as Dictionary<string, object>, "token");
        if (!ValidPortalToken(access)) throw new IOException("DebridPlanet did not accept the saved credentials.");
        debridPlanetTokens[account] = (credential, access);
        return access;
    }

    private async Task<string> RequestDebridPlanet(SavedAccount account, Uri source, CancellationToken token)
    {
        string bearer = await OpenDebridPlanetAccount(account, token);
        string path = source == null ? "user-info.php" : "gen_link.php";
        var payload = source == null ? null : new { listurl = new[] { source.AbsoluteUri } };
        var (status, result) = await ReadDebridPlanet(path, payload, bearer, token);
        if (status == HttpStatusCode.Unauthorized)
        {
            debridPlanetTokens.TryRemove(account, out _);
            bearer = await OpenDebridPlanetAccount(account, token);
            (_, result) = await ReadDebridPlanet(path, payload, bearer, token);
        }
        var body = source == null ? result as Dictionary<string, object> :
            (result as object[])?.OfType<Dictionary<string, object>>().FirstOrDefault();
        if (Get(body, "success") != "1" && !ArdFlag(body, "success"))
            throw new IOException("DebridPlanet did not authorize the request.");
        return source == null ? "" : Get(Map(body, "data"), "link");
    }

    private Task<string> RequestNewDebrid(SavedAccount account, Uri source, CancellationToken token) => account.Provider switch
    {
        Deepbrid => RequestDeepbrid(account, source, token),
        DebridLink => RequestDebridLink(account, source, token),
        DebridItalia => RequestDebridItalia(account, source, token),
        _ => RequestDebridPlanet(account, source, token)
    };
}
