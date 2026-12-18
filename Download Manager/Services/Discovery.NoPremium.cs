using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string NoPremium = "nopremium.pl";
    private static readonly Uri NoPremiumApi = new("https://www.nopremium.pl/api/rest/");

    private async Task<Dictionary<string, object>> ReadNoPremiumApi(string route, Dictionary<string, string> fields, CancellationToken token)
    {
        fields["device"] = "Download Manager";
        fields["version"] = "1";
        var address = new Uri(NoPremiumApi, route);
        using var request = new HttpRequestMessage(HttpMethod.Post, address)
        {
            Content = new StringContent(new JavaScriptSerializer().Serialize(fields), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new IOException("NoPremium.pl rejected the saved sign-in.");
        if ((int)response.StatusCode == 429) throw new IOException("NoPremium.pl is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) throw new IOException($"NoPremium.pl returned HTTP {(int)response.StatusCode}.");
        string body = (await ReadText(response.Content, token)).TrimStart();
        if (!body.StartsWith("{", StringComparison.Ordinal)) throw new IOException("NoPremium.pl returned an invalid API response.");
        var data = Parse(body);
        if (Number(data, "error") is > 0) throw new IOException("NoPremium.pl rejected the request.");
        if (Number(Map(data, "file"), "error") is > 0) throw new IOException("NoPremium.pl could not prepare the supplied file link.");
        return data;
    }

    private async Task<string> OpenNoPremiumAccount(SavedAccount account, CancellationToken token)
    {
        string password = account.Secret();
        if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrEmpty(password))
            throw new IOException("Enter your NoPremium.pl login and password.");
        var result = await ReadNoPremiumApi("login", new() { ["login"] = account.Name, ["password"] = password }, token);
        string key = Get(result, "authtoken");
        if (!string.Equals(Get(result, "logged"), "true", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(key))
            throw new IOException("NoPremium.pl did not accept the saved sign-in.");
        return key;
    }

    private async Task CheckNoPremiumAccount(SavedAccount account, CancellationToken token)
    {
        string key = await OpenNoPremiumAccount(account, token);
        var details = Map(await ReadNoPremiumApi("account", new() { ["authtoken"] = key }, token), "account");
        if (details == null) throw new IOException("NoPremium.pl did not return account details.");
        decimal traffic = ReadQuota("transfer_left_gb") + ReadQuota("bonus_left_gb");
        account.EngineTraffic = (long)(traffic * (1024L * 1024 * 1024));
        account.EngineStatus = traffic > 0 || string.Equals(Get(details, "premium_active"), "true", StringComparison.OrdinalIgnoreCase)
            ? "Premium account" : "Free account";

        decimal ReadQuota(string field) => decimal.TryParse(Get(details, field), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var value) && value is >= 0 and <= 1_000_000_000 ? value : 0;
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateNoPremiumLink(Uri source,
        SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: NoPremium } || !IsDebridPublicLink(source))
            throw new IOException("Select an enabled NoPremium.pl account and supply a public file link.");
        string key = await OpenNoPremiumAccount(account, token);
        var checkedFile = await ReadNoPremiumApi("files/check", new()
        {
            ["authtoken"] = key, ["url"] = source.AbsoluteUri
        }, token);
        string hash = Get(Map(checkedFile, "file"), "hash");
        if (string.IsNullOrEmpty(hash)) throw new IOException("NoPremium.pl did not accept the file link.");
        var result = await ReadNoPremiumApi("files/download", new()
        {
            ["authtoken"] = key, ["hash"] = hash, ["mode"] = "qnap"
        }, token);
        var delivery = ReadMediaLink(NoPremiumApi, Get(Map(result, "file"), "url"));
        if (delivery == null) throw new IOException("NoPremium.pl did not return a file link.");
        return (delivery, new SavedHttpPolicy(true, true, 0), null);
    }
}
