using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string RealDebrid = "real-debrid.com";
    private const string RealDebridPublicClient = "X245A4XAIBGVM";
    private static readonly Uri RealDebridApi = new("https://api.real-debrid.com/rest/1.0/");
    private static readonly Uri RealDebridOAuth = new("https://api.real-debrid.com/oauth/v2/");
    private readonly ConditionalWeakTable<SavedAccount, SemaphoreSlim> realDebridLocks = new();
    internal Func<Uri, string, CancellationToken, Task> ShowRealDebridAuthorization { get; set; }

    private sealed record RealDebridAuthorization(string ClientId, string ClientSecret, string AccessToken, string RefreshToken,
        long ExpiresAt)
    {
        public RealDebridAuthorization() : this(null, null, null, null, 0) { }
    }

    private async Task CheckRealDebridAccount(SavedAccount account, CancellationToken token)
    {
        string bearer = await RealDebridToken(account, token);
        var user = await ReadRealDebridUser(bearer, token);
        if (user == null)
        {
            bearer = await RealDebridToken(account, token, rejectedToken: bearer);
            user = await ReadRealDebridUser(bearer, token);
        }
        if (Number(user, "id") is not > 0 || string.IsNullOrWhiteSpace(Get(user, "username")))
            throw new InvalidDataException("Real-Debrid did not confirm the signed-in account.");
        account.EngineStatus = Get(user, "type") == "premium" ? "Premium" : "Free account";
        account.EngineTraffic = null;
        account.EngineUnlimitedTraffic = false;
    }

    private async Task<Dictionary<string, object>> ReadRealDebridUser(string bearer, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(RealDebridApi, "user"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return null;
        response.EnsureSuccessStatusCode();
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<string> RealDebridToken(SavedAccount account, CancellationToken token, string rejectedToken = null)
    {
        var gate = realDebridLocks.GetValue(account, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        try
        {
            var serializer = new JavaScriptSerializer();
            var saved = string.IsNullOrEmpty(account.ProtectedRealDebridAuthorization) ? null :
                serializer.Deserialize<RealDebridAuthorization>(SavedAccount.ReadProtectedValue(account.ProtectedRealDebridAuthorization));
            if (saved != null && saved.AccessToken != rejectedToken &&
                saved.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds()) return saved.AccessToken;

            RealDebridAuthorization authorization = null;
            if (saved != null)
                authorization = await ExchangeRealDebridCode(saved.ClientId, saved.ClientSecret, saved.RefreshToken, token, true);
            authorization ??= await AuthorizeRealDebrid(token);
            account.ProtectedRealDebridAuthorization = SavedAccount.ProtectValue(serializer.Serialize(authorization));
            return authorization.AccessToken;
        }
        finally { gate.Release(); }
    }

    private async Task<RealDebridAuthorization> AuthorizeRealDebrid(CancellationToken token)
    {
        var show = ShowRealDebridAuthorization ??
            throw new InvalidDataException("Open account settings to authorize Real-Debrid.");
        var (_, device) = await ReadRealDebridOAuth("device/code?client_id=" + RealDebridPublicClient + "&new_credentials=yes", token);
        string code = Get(device, "device_code");
        string userCode = Get(device, "user_code");
        if (!ValidRealDebridCredential(code) || !ValidRealDebridCredential(userCode) ||
            Number(device, "expires_in") is not long expires || expires <= 0 ||
            !Uri.TryCreate(Get(device, "verification_url"), UriKind.Absolute, out var verification) ||
            verification.Scheme != Uri.UriSchemeHttps || verification.Host != RealDebrid || !verification.IsDefaultPort ||
            verification.UserInfo.Length != 0 || verification.AbsolutePath != "/device")
            throw new InvalidDataException("Real-Debrid did not return a valid authorization code.");

        int interval = (int)Math.Max(5, Math.Min(1800, Number(device, "interval") ?? 5));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(expires, 1800)));
        Task dialog = show(verification, userCode, deadline.Token);
        try
        {
            while (true)
            {
                Task delay = Task.Delay(TimeSpan.FromSeconds(interval), deadline.Token);
                if (await Task.WhenAny(dialog, delay) == dialog)
                {
                    token.ThrowIfCancellationRequested();
                    if (deadline.IsCancellationRequested) throw new TimeoutException("The Real-Debrid authorization code expired.");
                    throw new InvalidDataException("Real-Debrid authorization was canceled.");
                }
                await delay;
                var (status, credentials) = await ReadRealDebridOAuth("device/credentials?client_id=" + RealDebridPublicClient +
                    "&code=" + Uri.EscapeDataString(code), deadline.Token, allowPending: true);
                if (status == HttpStatusCode.Forbidden) continue;
                return await ExchangeRealDebridCode(Get(credentials, "client_id"), Get(credentials, "client_secret"),
                    code, deadline.Token, false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The Real-Debrid authorization code expired.");
        }
        finally
        {
            deadline.Cancel();
            try { await dialog; }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }
    }

    private async Task<RealDebridAuthorization> ExchangeRealDebridCode(string client, string secret, string code,
        CancellationToken token, bool refreshing)
    {
        if (!ValidRealDebridCredential(client) || !ValidRealDebridCredential(secret) || !ValidRealDebridCredential(code))
            throw new InvalidDataException("Real-Debrid returned invalid device credentials.");
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = client, ["client_secret"] = secret, ["code"] = code,
            ["grant_type"] = "http://oauth.net/grant_type/device/1.0"
        });
        var (status, data) = await ReadRealDebridOAuth("token", token, body, allowInvalidRefresh: refreshing);
        if (status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized) return null;
        string access = Get(data, "access_token");
        string refresh = Get(data, "refresh_token");
        if (!ValidRealDebridCredential(access) || !ValidRealDebridCredential(refresh) ||
            Number(data, "expires_in") is not long life || life is <= 0 or > 31536000 ||
            !string.Equals(Get(data, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Real-Debrid did not issue a usable access token.");
        return new RealDebridAuthorization(client, secret, access, refresh, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + life);
    }

    private async Task<(HttpStatusCode Status, Dictionary<string, object> Body)> ReadRealDebridOAuth(string endpoint,
        CancellationToken token, HttpContent body = null, bool allowPending = false, bool allowInvalidRefresh = false)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, new Uri(RealDebridOAuth, endpoint))
        {
            Content = body
        };
        using var response = await SendForHeaders(request, token);
        if (allowPending && response.StatusCode == HttpStatusCode.Forbidden ||
            allowInvalidRefresh && response.StatusCode is (HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized))
            return (response.StatusCode, null);
        response.EnsureSuccessStatusCode();
        return (response.StatusCode, Parse(await ReadText(response.Content, token)));
    }

    private static bool ValidRealDebridCredential(string value) =>
        value?.Length is > 0 and <= 1024 &&
        value.All(character => character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-' or '.');
}
