using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string WorldDebrid = "world-debrid.com";
    private static readonly Uri WorldDebridApi = new("https://world-debrid.com/api/v1/");
    private readonly ConditionalWeakTable<SavedAccount, WorldDebridAccess> worldDebridAccess = new();

    private sealed class WorldDebridAccess
    {
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal string Secret { get; set; }
        internal string Partnership { get; set; }
        internal string Token { get; set; }
        internal DateTimeOffset Expires { get; set; }
    }

    internal static bool IsWorldDebridPartnerKey(string value) => value is { Length: > 9 and <= 4096 } &&
        value.StartsWith("wdp_live_", StringComparison.Ordinal) && HttpToken68.IsMatch(value);

    private async Task<Dictionary<string, object>> RequestWorldDebrid(string endpoint, string bearer, CancellationToken token,
        Dictionary<string, object> fields = null)
    {
        var address = new Uri(WorldDebridApi, endpoint);
        using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Accept.ParseAdd("application/json");
        if (fields != null)
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(fields), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 402) throw new IOException("World-Debrid requires an active subscription for this request.");
        if (!response.IsSuccessStatusCode) throw new IOException($"World-Debrid returned HTTP {(int)response.StatusCode}.");
        var reply = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (reply?.TryGetValue("success", out var succeeded) != true || succeeded is not true || Map(reply, "data") is not { } result)
            throw new IOException("World-Debrid did not return a successful API result.");
        return result;
    }

    private async Task<string> OpenWorldDebridToken(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: WorldDebrid })
            throw new IOException("Select a saved World-Debrid account.");
        var access = worldDebridAccess.GetValue(account, _ => new WorldDebridAccess());
        await access.Gate.WaitAsync(token);
        try
        {
            if (!account.Enabled) throw new IOException("Select an enabled World-Debrid account.");
            string storedSecret = account.ProtectedSecret;
            string storedPartnership = account.ProtectedWorldDebridPartnerKey;
            if (access.Secret == storedSecret && access.Partnership == storedPartnership &&
                access.Expires > DateTimeOffset.UtcNow) return access.Token;
            string secret = SavedAccount.ReadProtectedValue(storedSecret).Trim();
            var record = ReadProviderJsonObject(secret);
            string bearer = record == null ? secret : Get(record, "access_token");
            if (bearer is { Length: > 0 } && !bearer.StartsWith("wdu_live_", StringComparison.Ordinal) &&
                !bearer.StartsWith("wdp_live_", StringComparison.Ordinal) && HttpToken68.IsMatch(bearer)) return bearer;
            string link = record == null ? secret : Get(record, "link_token");
            string partner = Get(record, "partner_key") ?? SavedAccount.ReadProtectedValue(storedPartnership);
            if (link is not { Length: > 0 } || !link.StartsWith("wdu_live_", StringComparison.Ordinal) || !HttpToken68.IsMatch(link) ||
                !IsWorldDebridPartnerKey(partner))
                throw new IOException("Enter an authorized World-Debrid access token or a record with your link token and approved partnership key.");
            var exchange = await RequestWorldDebrid("auth/token", partner, token, new Dictionary<string, object> { ["link_token"] = link });
            if (storedSecret != account.ProtectedSecret || storedPartnership != account.ProtectedWorldDebridPartnerKey || !account.Enabled)
                throw new IOException("The World-Debrid authorization changed. Retry with the saved credential.");
            bearer = Get(exchange, "access_token");
            if (string.IsNullOrWhiteSpace(bearer) || !HttpToken68.IsMatch(bearer))
                throw new IOException("World-Debrid did not issue an access token.");
            access.Secret = storedSecret;
            access.Partnership = storedPartnership;
            access.Token = bearer;
            long lifetime = Number(exchange, "expires_in") ?? 3600;
            access.Expires = DateTimeOffset.UtcNow.AddSeconds(Math.Min(86400, Math.Max(0, lifetime - 60)));
            return bearer;
        }
        finally { access.Gate.Release(); }
    }

    private async Task CheckWorldDebridAccount(SavedAccount account, CancellationToken token)
    {
        var plan = await RequestWorldDebrid("account", await OpenWorldDebridToken(account, token), token);
        if (!plan.TryGetValue("plan_active", out var active) || active is not bool)
            throw new IOException("World-Debrid did not return account status.");
        account.EngineStatus = active is true ? "Signed in (Premium)" : "Signed in";
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateWorldDebrid(Uri source, SavedAccount account,
        CancellationToken token)
    {
        if (!IsDebridPublicLink(source)) throw new IOException("Enter a public file URL for World-Debrid.");
        string bearer = await OpenWorldDebridToken(account, token);
        var plan = await RequestWorldDebrid("account", bearer, token);
        if (!plan.TryGetValue("plan_active", out var active) || active is not true)
            throw new IOException("This World-Debrid account has no active download plan.");
        var result = await RequestWorldDebrid("links/resolve", bearer, token,
            new Dictionary<string, object> { ["link"] = source.AbsoluteUri });
        var delivery = ReadMediaLink(WorldDebridApi, Get(result, "url"));
        if (!IsGeneratedFile(delivery, WorldDebrid))
            throw new IOException("World-Debrid did not return a secure download address.");
        int chunks = (int)Math.Min(Number(plan, "max_connections") ?? 4, AppSettings.MaximumChunksPerDownload);
        int files = (int)Math.Min(Number(plan, "max_downloads") ?? 0, AppSettings.MaximumSimultaneousDownloads);
        return (delivery, new SavedHttpPolicy(true, chunks != 1, 0, MaximumActiveFiles: files, MaximumChunks: chunks), null);
    }
}
