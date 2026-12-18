using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Get24 = "get24.org";
    private static readonly Uri Get24Origin = new("https://get24.org/");

    private async Task<Dictionary<string, object>> ReadGet24(SavedAccount account, Uri source, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Get24 } || string.IsNullOrWhiteSpace(account.Name))
            throw new IOException("Select an enabled Get24 account.");
        string password = account.Secret();
        if (string.IsNullOrEmpty(password)) throw new IOException("Enter the Get24 account password.");
        using var sha = SHA256.Create();
        byte[] secret = Encoding.UTF8.GetBytes(password);
        string digest;
        try { digest = Hex(sha.ComputeHash(secret)); }
        finally { Array.Clear(secret, 0, secret.Length); }
        var fields = new Dictionary<string, string> { ["email"] = account.Name, ["passwd_sha256"] = digest };
        if (source != null)
        {
            if (!IsDebridPublicLink(source)) throw new InvalidDataException("Enter a public download URL for Get24.");
            fields["link"] = source.AbsoluteUri;
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Get24Origin, source == null ? "api/login" : "api/debrid/geturl"))
        {
            Content = new FormUrlEncodedContent(fields)
        };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new IOException("Get24 rejected the credentials or this link is unavailable on the selected plan.");
        if ((int)response.StatusCode == 429) throw new IOException("Get24 is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) throw new IOException($"Get24 returned HTTP {(int)response.StatusCode}.");
        var data = Parse(await ReadText(response.Content, token));
        if (!ArdFlag(data, "ok")) throw new IOException(source == null ? "Get24 did not accept the saved credentials." :
            "Get24 could not generate a file link for this account.");
        return data;
    }

    private async Task CheckGet24Account(SavedAccount account, CancellationToken token)
    {
        var profile = await ReadGet24(account, null, token);
        string plan = Get(profile, "plan");
        account.EngineStatus = string.IsNullOrWhiteSpace(plan) ? "Signed in" : "Plan " + plan;
        string left = Get(profile, "transfer_left_gib") ?? Get(profile, "transfer_left");
        if (decimal.TryParse(left, System.Globalization.NumberStyles.AllowDecimalPoint,
            System.Globalization.CultureInfo.InvariantCulture, out decimal remaining) && remaining >= 0 && remaining <= long.MaxValue / 1073741824m)
            account.EngineTraffic = (long)(remaining * 1073741824m);
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateGet24(SavedAccount account, Uri source, CancellationToken token)
    {
        var data = await ReadGet24(account, source, token);
        if (!Uri.TryCreate(Get(data, "url"), UriKind.Absolute, out var address) || !IsPublishedFileDelivery(address))
            throw new IOException("Get24 did not return a downloadable link.");
        int chunks = (int)Math.Max(1, Math.Min(AppSettings.MaximumChunksPerDownload, Number(data, "max_chunks") ?? 1));
        return (address, new SavedHttpPolicy(true, chunks > 1, 0, MaximumActiveFiles: 3, ProbeRanges: false, MaximumChunks: chunks), null);
    }
}
