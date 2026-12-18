using System.IO;
using System.Net.Http;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string MegaDebrid = "mega-debrid.eu";
    private static readonly Uri MegaDebridApi = new("https://www.mega-debrid.eu/api.php");

    private async Task<Dictionary<string, object>> ReadMegaDebrid(string query, Dictionary<string, string> fields, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, new Uri(MegaDebridApi, query));
            if (fields != null) request.Content = new FormUrlEncodedContent(fields);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) return null;
            string body = (await ReadText(response.Content, token)).TrimStart();
            return body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
        }
        catch (HttpRequestException) when (!token.IsCancellationRequested)
        {
            throw new IOException("Mega-Debrid could not be reached.");
        }
    }

    private async Task<string> OpenMegaDebrid(SavedAccount account, CancellationToken token)
    {
        string secret = account.Secret();
        if (account is not { Enabled: true, Provider: MegaDebrid } || string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrEmpty(secret))
            throw new IOException("Enter the Mega-Debrid username and password.");
        var reply = await ReadMegaDebrid("?action=connectUser&login=" + Uri.EscapeDataString(account.Name) +
            "&password=" + Uri.EscapeDataString(secret), null, token);
        string session = Get(reply, "token");
        if (!string.Equals(Get(reply, "response_code"), "ok", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(session))
            throw new IOException("Mega-Debrid did not accept the saved credentials.");
        account.EngineStatus = "Signed in";
        return session;
    }

    private async Task CheckMegaDebrid(SavedAccount account, CancellationToken token)
    {
        await OpenMegaDebrid(account, token);
        var hosts = await ReadMegaDebrid("?action=getHostersList", null, token);
        if (!string.Equals(Get(hosts, "response_code"), "ok", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Mega-Debrid did not return its supported file hosts.");
    }

    private async Task<string> GenerateMegaDebrid(SavedAccount account, Uri source, CancellationToken token)
    {
        string session = await OpenMegaDebrid(account, token);
        var reply = await ReadMegaDebrid("?action=getLink&token=" + Uri.EscapeDataString(session),
            new Dictionary<string, string> { ["link"] = source.AbsoluteUri }, token);
        if (!string.Equals(Get(reply, "response_code"), "ok", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Mega-Debrid could not generate a download for this link.");
        return Get(reply, "debridLink");
    }
}