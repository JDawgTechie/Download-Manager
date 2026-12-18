using System.IO;
using System.Net;
using System.Net.Http;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Opdeb = "opdeb.com";
    private static readonly Uri OpdebOrigin = new("https://opdeb.com/");

    private async Task<Dictionary<string, object>> ReadOpdeb(SavedAccount account, string route,
        CancellationToken token, Uri source = null, string linkedIp = null)
    {
        string key = account?.Secret()?.Trim();
        if (account is not { Enabled: true, Provider: Opdeb } || string.IsNullOrEmpty(key))
            throw new IOException("Enter a valid Opdeb API key.");
        var query = HttpUtility.ParseQueryString("");
        query["key"] = key;
        if (source != null) query["link"] = source.AbsoluteUri;
        if (!string.IsNullOrEmpty(linkedIp)) query["ip"] = linkedIp;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(OpdebOrigin, "apiv1/" + route + "?" + query));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("Opdeb is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) throw new IOException($"Opdeb returned HTTP {(int)response.StatusCode}.");
        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (data == null) throw new IOException("Opdeb returned an invalid API response.");
        string error = Get(data, "message");
        if (string.IsNullOrEmpty(error)) return data;
        if (error.StartsWith("AUTH_", StringComparison.OrdinalIgnoreCase)) throw new IOException("Opdeb did not authorize this account.");
        if (error == "GEN_LIMIT") throw new IOException("Opdeb reports that the file or account limit has been reached.");
        throw new IOException(route == "account" ? "Opdeb did not validate the API key." : "Opdeb could not generate the download link.");
    }

    private async Task<Dictionary<string, object>> ReadOpdebAccount(SavedAccount account, CancellationToken token)
    {
        var profile = ArdObjects(await ReadOpdeb(account, "account", token), "account").FirstOrDefault();
        if (string.IsNullOrWhiteSpace(Get(profile, "username"))) throw new IOException("Opdeb did not return the saved account.");
        return profile;
    }

    private async Task CheckOpdebAccount(SavedAccount account, CancellationToken token)
    {
        var profile = await ReadOpdebAccount(account, token);
        bool active = Number(profile, "plan_expire") > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        account.EngineStatus = active ? Get(profile, "plan_name") ?? "Premium account" : "Inactive plan";
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateOpdeb(Uri source, SavedAccount account,
        CancellationToken token)
    {
        if (!IsDebridPublicLink(source)) throw new IOException("Enter a public file link for Opdeb.");
        var profile = await ReadOpdebAccount(account, token);
        if (Number(profile, "plan_expire") is not long expires || expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new IOException("Opdeb requires an active plan for generated downloads.");
        string ip = Get(profile, "ip_linked");
        if (!IPAddress.TryParse(ip, out _)) ip = null;
        var data = await ReadOpdeb(account, "generator", token, source, ip);
        var ticket = ArdObjects(data, "generator").FirstOrDefault();
        string link = Get(ticket, "link");
        var address = ReadMediaLink(OpdebOrigin, link);
        if (address == null) throw new IOException("Opdeb did not publish a file download.");
        return (address, new SavedHttpPolicy(true, true, 0), null);
    }
}
