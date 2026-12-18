using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Dropx = "dropx.to";
    private static readonly Uri DropxApi = new("https://dropx.to/api/jd/");

    private async Task<Dictionary<string, object>> ReadDropx(SavedAccount account, string route,
        IEnumerable<KeyValuePair<string, string>> fields, CancellationToken token)
    {
        string key = account.Secret()?.Trim();
        if (string.IsNullOrWhiteSpace(key) || key.Length > 4096 || !HttpToken68.IsMatch(key))
            throw new IOException("Enter the API token from your DropX account.");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(DropxApi, route))
        {
            Content = new FormUrlEncodedContent(fields ?? Enumerable.Empty<KeyValuePair<string, string>>())
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"DropX returned HTTP {(int)response.StatusCode}.");
        return Parse(await ReadText(response.Content, token));
    }

    private static void RequireDropxSuccess(Dictionary<string, object> result)
    {
        if (!ArdFlag(result, "success"))
            throw new IOException($"DropX could not complete the request (service code {Number(result, "status")?.ToString() ?? "unknown"}).");
    }

    private async Task CheckDropxAccount(SavedAccount account, CancellationToken token)
    {
        var result = await ReadDropx(account, "account", null, token);
        RequireDropxSuccess(result);
        var profile = Map(result, "account") ?? throw new IOException("DropX did not return the account profile.");
        account.EngineStatus = Get(profile, "type_label") ?? "Signed in";
        account.EngineTraffic = Number(profile, "trafficleft");
    }

    private async Task<DownloadFile> ResolveQueuedDropx(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Dropx } || saved.Size is not > 0 || saved.HasEstimatedSize ||
            saved.GeneratedLinkAccountName is { } name && !string.Equals(name, account.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var original = saved.GeneratedLinkProvider == Dropx && IsDebridPublicLink(saved.Url) && !IsHost(saved.Url, Dropx)
            ? saved.Url : IsDebridPublicLink(source) && !IsHost(source, Dropx) ? source : null;
        if (original == null) return null;
        string password = SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedPassword) ??
            Get(ReadQueuedProperties(saved), "pass");
        var (address, policy, _) = await RequestDropx(account, original, password, allowPrompt: false, token);
        var package = await DiscoverHttpAttachment(original, address, destination, token,
            candidate => IsGeneratedFile(candidate, Dropx), getOnUnsupportedHead: true, allowInline: true);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase) || current.Size != saved.Size)
            return null;
        current.Url = original;
        current.GeneratedLinkAccountName = account.Name;
        current.GeneratedLinkProvider = Dropx;
        current.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
        current.GeneratedLinkProtectedPassword = string.IsNullOrEmpty(password) ? null : SavedAccount.ProtectValue(password);
        current.RequiresAccount = true;
        current.HttpPolicy = policy;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> RequestDropx(SavedAccount account, Uri source,
        string password, bool allowPrompt, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Dropx } || !IsDebridPublicLink(source))
            throw new IOException("Select an enabled DropX account and enter a public file URL.");
        var catalog = await ReadDropx(account, "hosts", null, token);
        RequireDropxSuccess(catalog);
        var host = ArdObjects(catalog, "supportedhosts").FirstOrDefault(row => Get(row, "host") is { Length: > 0 } domain && IsHost(source, domain));
        if (host != null && !ArdFlag(host, "currently_working")) throw new IOException("DropX reports that this host is unavailable.");
        var fields = new Dictionary<string, string> { ["url"] = source.AbsoluteUri };
        if (password != null) fields["password"] = password;
        var result = await ReadDropx(account, "download", fields, token);
        if (Number(result, "status") == 110 && allowPrompt)
        {
            password = await ReadDropCollectionPassword(source.Host, token);
            fields["password"] = password;
            result = await ReadDropx(account, "download", fields, token);
        }
        RequireDropxSuccess(result);
        var delivery = Map(result, "data");
        if (!Uri.TryCreate(Get(delivery, "link"), UriKind.Absolute, out var address) || !IsGeneratedFile(address, Dropx))
            throw new IOException("DropX did not return a downloadable link.");
        bool resume = ArdFlag(delivery, "resumable");
        int chunks = (int)Math.Min(64, Math.Max(0, Number(delivery, "maxchunks") ?? Number(host, "maxChunks") ?? 1));
        int active = (int)Math.Min(64, Math.Max(0, Number(host, "maxDownloads") ?? 0));
        return (address, new SavedHttpPolicy(resume, resume && chunks != 1, 0,
            MaximumActiveFiles: active, MaximumChunks: chunks), password);
    }
}
