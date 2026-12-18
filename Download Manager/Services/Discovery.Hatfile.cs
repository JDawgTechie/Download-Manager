using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Hatfile = "hatfile.com";
    private static readonly Uri HatfileApi = new("https://a.hatfile.com/JD2/api.php");
    private static readonly System.Text.RegularExpressions.Regex HatfilePath = new(
        @"\A/[a-f0-9]{6}-[a-f0-9]{6}(?:/[^/]+)?/?\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private readonly ConditionalWeakTable<DownloadFile, HatfileDelivery> hatfileDeliveries = new();

    private sealed class HatfileDelivery
    {
        internal SemaphoreSlim Gate { get; } = new(1);
        internal SavedAccount Account { get; set; }
        internal Uri Address { get; set; }
        internal DateTimeOffset Expires { get; set; }
    }

    private static bool IsHatfilePage(Uri page) => IsPostVideoAddress(page, Hatfile) && HatfilePath.IsMatch(page.AbsolutePath);

    private async Task<Dictionary<string, object>> HatfileRequest(object parameters, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, HatfileApi)
        {
            Content = new StringContent(new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(parameters), Encoding.UTF8, "application/json")
        };
        using var reply = await SendForHeaders(request, token);
        reply.EnsureSuccessStatusCode();
        var result = Parse(await ReadText(reply.Content, token));
        if (Number(result, "status") == 0 && ArdFlag(result, "success") && Map(result, "data") is { } data) return data;
        throw Number(result, "status") switch
        {
            1 or 2 => new IOException("Hatfile did not accept the saved account."),
            3 => new IOException("Hatfile requires an active premium account."),
            4 or 5 => new IOException("The Hatfile session expired."),
            101 or 102 => new FileNotFoundException("The Hatfile download is unavailable."),
            104 => new IOException("The Hatfile account has insufficient transfer credit."),
            _ => new IOException("Hatfile could not complete the request.")
        };
    }

    private async Task<string> HatfileLogin(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Hatfile } || string.IsNullOrWhiteSpace(account.Name))
            throw new IOException("Select an enabled Hatfile account.");
        string password = account.Secret();
        if (string.IsNullOrEmpty(password)) throw new IOException("Enter the Hatfile account password.");
        string session = Get(await HatfileRequest(new { action = "login", login = account.Name, password }, token), "session");
        if (string.IsNullOrWhiteSpace(session)) throw new IOException("Hatfile did not provide an account session.");
        return session;
    }

    private async Task CheckHatfile(SavedAccount account, CancellationToken token)
    {
        string session = await HatfileLogin(account, token);
        var result = await HatfileRequest(new { action = "account", session }, token);
        account.EngineStatus = ArdFlag(result, "premium") ? "Signed in (Premium)" : "Signed in";
        account.EngineUnlimitedTraffic = ArdFlag(result, "traffic_unlimited");
        account.EngineTraffic = Number(result, "trafficleft");
    }

    private async Task<Package> DiscoverHatfile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsHatfilePage(source) || account != null && account.Provider != Hatfile) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var data = await HatfileRequest(new { action = "fileinfo", url = page.AbsoluteUri }, token);
        if (!ArdFlag(data, "online")) throw new FileNotFoundException("The Hatfile download is unavailable.");
        string name = Get(data, "filename");
        var package = new Package { Source = source, Destination = destination, Name = name, Account = account };
        AddEGalleryFile(package, page, name, Number(data, "filesize"));
        var file = package.Files[0];
        file.RequiresAccount = true;
        bool resume = ArdFlag(data, "resumable");
        int chunks = (int)Math.Max(1, Math.Min(AppSettings.MaximumChunksPerDownload, Number(data, "maxchunks") ?? 1));
        file.HttpPolicy = new SavedHttpPolicy(resume, resume && chunks > 1, 0, MaximumChunks: chunks);
        file.FFilePage = new PublishedFilePage(Hatfile, page, account?.Name, null);
        return package;
    }

    private async Task<Uri> ResolveHatfile(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (!IsHatfilePage(file.FFilePage.Page) || account is not { Enabled: true, Provider: Hatfile })
            throw new IOException("Select an enabled Hatfile account.");
        var delivery = hatfileDeliveries.GetOrCreateValue(file);
        await delivery.Gate.WaitAsync(token);
        try
        {
            if (delivery.Address != null && ReferenceEquals(delivery.Account, account) && delivery.Expires > DateTimeOffset.UtcNow)
                return delivery.Address;
            string session = await HatfileLogin(account, token);
            var result = await HatfileRequest(new { action = "download", session, url = file.FFilePage.Page.AbsoluteUri }, token);
            var address = ReadMediaLink(file.FFilePage.Page, Get(result, "direct_url"));
            if (address == null) throw new IOException("Hatfile did not provide a downloadable link.");
            long expiry = Number(result, "expires_at") ?? 0;
            delivery.Account = account;
            delivery.Address = address;
            delivery.Expires = expiry is > 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(expiry).AddSeconds(-15) :
                DateTimeOffset.UtcNow.AddMinutes(1);
            var credit = Map(result, "account");
            if (credit != null && Number(credit, "trafficleft") is long remaining) account.EngineTraffic = remaining;
            return address;
        }
        finally { delivery.Gate.Release(); }
    }
}
