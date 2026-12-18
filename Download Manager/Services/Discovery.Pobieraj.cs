using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Pobieraj = "pobieraj.to";
    private const string Twojplik = "twojplik.to";
    private static readonly string[] PobierajDomains = { Pobieraj, "pobieraj.net", "pobieraj.io", "rapidu.vip" };
    private static readonly string[] TwojplikDomains = { Twojplik, "twojplik.pl", "plik.to" };
    private static readonly Regex PobierajPath = Route(@"/(?:(?:download|view)/)?(?<code>[a-z0-9-]{20,})(?:/(?<name>[^/]+))?");

    internal static string PobierajProvider(Uri address) =>
        !IsWebDestination(address) || !PobierajPath.IsMatch(address.AbsolutePath) ? null :
        PobierajDomains.Any(domain => IsPostVideoAddress(address, domain)) ? Pobieraj :
        TwojplikDomains.Any(domain => IsPostVideoAddress(address, domain)) ? Twojplik : null;

    private static Uri PobierajApi(string site) => new(site == Twojplik ?
        "https://jd2.twojplik.pl/api/v1/" : "https://jd2.pobieraj.to/api/v1/");

    private async Task<Dictionary<string, object>> PobierajRequest(string site, string route,
        Dictionary<string, string> fields, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(PobierajApi(site), route))
        {
            Content = new FormUrlEncodedContent(fields)
        };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException("The provider no longer has this file.");
        if (!response.IsSuccessStatusCode) throw new IOException($"{site} returned HTTP {(int)response.StatusCode}.");
        var result = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (!string.Equals(Get(result, "status"), "true", StringComparison.OrdinalIgnoreCase) || Map(result, "data") is not { } data)
        {
            string detail = Get(result, "alertText");
            if (detail?.IndexOf("file not found", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new FileNotFoundException("The provider no longer has this file.");
            throw new IOException("The provider declined this file or account request.");
        }
        return data;
    }

    private async Task<Dictionary<string, object>> PobierajProfile(SavedAccount account, CancellationToken token)
    {
        string password = account.Secret() ?? "";
        if (string.IsNullOrWhiteSpace(account.Name) || password.Length == 0)
            throw new IOException("Enter the download API credentials from the provider's account panel.");
        var envelope = await PobierajRequest(account.Provider, "user/getUserSession",
            new() { ["login"] = account.Name, ["password"] = password }, token);
        var user = Map(envelope, "user");
        if (string.IsNullOrWhiteSpace(Get(user, "sessionKey"))) throw new IOException("The provider did not issue an API session.");
        var premium = Map(user, "premium");
        account.EngineStatus = Get(premium, "name") ?? "Signed in";
        account.EngineTraffic = Number(premium, "transferLeft");
        account.EngineUnlimitedTraffic = false;
        return user;
    }

    private async Task<Package> DiscoverPobieraj(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string site = PobierajProvider(source);
        if (site == null || account != null && account.Provider != site) return null;
        var selected = PobierajPath.Match(source.AbsolutePath);
        string id = selected.Groups["code"].Value;
        var info = await PobierajRequest(site, "file/getFilesData", new() { ["files"] = id + "|" }, token);
        var file = AlfafileRows(info, "files").FirstOrDefault(row => string.Equals(Get(row, "code"), id, StringComparison.OrdinalIgnoreCase));
        if (file == null || string.Equals(Get(file, "status"), "false", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("The provider no longer has this file.");
        var title = FileNames.Safe(Get(file, "name") ?? Uri.UnescapeDataString(selected.Groups["name"].Value));
        var package = new Package { Source = source, Name = title, Account = account, Destination = destination };
        AddEGalleryFile(package, new Uri("https://" + site + "/download/" + id), title, Number(file, "size"));
        package.Files[0].RequiresAccount = true;
        BindFileToAccount(package.Files[0], account);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        if (account?.Enabled == true)
        {
            var profile = Map(await PobierajProfile(account, token), "premium");
            int chunks = (int)Math.Max(1, Math.Min(16, Number(profile, "chunksPerFile") ?? 1));
            int active = (int)Math.Max(1, Math.Min(20, Number(profile, "filesAtOnce") ?? 1));
            package.Files[0].HttpPolicy = new SavedHttpPolicy(true, chunks > 1, 0, active, MaximumChunks: chunks);
        }
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedPobieraj(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Pobieraj } || saved.FileAccount?.Matches(account) == false ||
            saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = PobierajProvider(saved.Url) == Pobieraj ? saved.Url : PobierajProvider(source) == Pobieraj ? source : null;
        if (page == null) return null;
        var package = await DiscoverPobieraj(page, destination, account, token);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RelativeFolder = saved.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenPobieraj(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string site = PobierajProvider(file.Url);
        if (account is not { Enabled: true } || account.Provider != site || file.FileAccount?.Matches(account) == false)
            throw new IOException("Select the saved provider account for this file.");
        var user = await PobierajProfile(account, token);
        string code = PobierajPath.Match(file.Url.AbsolutePath).Groups["code"].Value;
        var result = await PobierajRequest(site, "file/getDirectlink", new() { ["fileCode"] = code, ["sessionKey"] = Get(user, "sessionKey") }, token);
        var delivery = ReadMediaLink(file.Url, Get(Map(result, "file"), "directlink"));
        if (!IsPublishedFileDelivery(delivery)) throw new IOException("The provider did not issue a file link.");
        return await OpenKFileDelivery(file, delivery, range, token, file.Url);
    }
}
