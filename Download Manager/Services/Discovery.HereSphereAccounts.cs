using System.IO;
using System.Net.Http;
using System.Text;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string BabeVr = "babevr.com";
    private const string KinkVr = "kinkvr.com";
    private const string BadoinkVr = "badoinkvr.com";
    private const string VrCosplayX = "vrcosplayx.com";
    private const string Povr = "povr.com";

    private async Task CheckHereSphereAccount(SavedAccount account, CancellationToken token)
    {
        var (access, _) = await AuthenticateHereSphere(account, token);
        account.EngineStatus = access == 1 ? "Premium account" : "Free account";
    }

    private async Task<(long Access, string Token)> AuthenticateHereSphere(SavedAccount account, CancellationToken token)
    {
        string password = account.Secret();
        if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrEmpty(password))
            throw new IOException("Enter the account username and password.");
        var endpoint = new Uri("https://" + account.Provider + "/heresphere/auth");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        string json = new JavaScriptSerializer().Serialize(new { username = account.Name, password });
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode)
            throw new IOException($"{account.Provider} did not accept the saved credentials.");
        var profile = Parse(await ReadText(response.Content, token));
        long? access = Number(profile, "access");
        string auth = Get(profile, "auth-token");
        if (access is not (0 or 1) || !ValidPortalToken(auth))
            throw new IOException($"{account.Provider} did not return a valid member session.");
        return (access.Value, auth);
    }
}
