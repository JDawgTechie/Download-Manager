using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Esoubory = "esoubory.cz";
    private static readonly Uri EsouboryApi = new("https://www.esoubory.cz/api/");
    private static readonly Regex EsouboryPath = new(@"\A/(?:[a-z]{2}/)?(?:file|soubor|redir)/(?<id>[a-f0-9]{8})/(?<name>[-a-z0-9]+?)(?:\.html)?/?\z", RegexOptions.IgnoreCase);

    private async Task<Dictionary<string, object>> ReadEsoubory(string route, string query, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(EsouboryApi, route + "?" + query));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"eSoubory returned HTTP {(int)response.StatusCode}.");
        var result = Parse(await ReadText(response.Content, token));
        string error = Get(result, "error");
        if (error == "not-enough-credits") throw new IOException("eSoubory reports insufficient download credit.");
        if (error is "invalid-email" or "invalid-api-access") throw new IOException("eSoubory did not accept the account credentials.");
        if (!string.IsNullOrWhiteSpace(error)) throw new IOException("eSoubory could not complete the request.");
        return Map(result, "data") ?? throw new IOException("eSoubory did not return the expected response.");
    }

    private async Task<string> EsouboryToken(SavedAccount account, CancellationToken token)
    {
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter an eSoubory password or API token.");
        string key = secret.StartsWith("token:", StringComparison.OrdinalIgnoreCase) ? secret.Substring(6).Trim() :
            Get(await ReadEsoubory("login", "email=" + Uri.EscapeDataString(account.Name ?? "") +
                "&password=" + Uri.EscapeDataString(secret), token), "token");
        if (string.IsNullOrWhiteSpace(key) || key.Length > 1024 || key.Any(char.IsControl))
            throw new IOException("eSoubory did not provide a valid token.");
        return key;
    }

    private async Task CheckEsouboryAccount(SavedAccount account, CancellationToken token)
    {
        string key = await EsouboryToken(account, token);
        var result = await ReadEsoubory("accountinfo", "token=" + Uri.EscapeDataString(key), token);
        if (string.IsNullOrWhiteSpace(Get(result, "last_login"))) throw new IOException("eSoubory did not confirm the account session.");
        if (Number(result, "credit") is long credit && credit is >= 0 and <= long.MaxValue / 1048576)
            account.EngineTraffic = credit * 1048576;
        account.EngineStatus = "Link generator available";
    }

    private async Task<string> RequestEsouboryLink(Uri source, SavedAccount account, CancellationToken token)
    {
        var canonical = EsouboryPath.Match(source.AbsolutePath);
        if (IsPostVideoAddress(source, Esoubory) && canonical.Success)
            source = new Uri(EsouboryApi, $"/en/file/{canonical.Groups["id"].Value}/{canonical.Groups["name"].Value}");
        string key = await EsouboryToken(account, token);
        var result = await ReadEsoubory("filelink", "token=" + Uri.EscapeDataString(key) + "&url=" + Uri.EscapeDataString(source.AbsoluteUri), token);
        return Get(result, "link");
    }

    private Task<IReadOnlyList<Package>> DiscoverEsoubory(Uri source, string destination, SavedAccount account, CancellationToken token) =>
        account is { Enabled: true, Provider: Esoubory } && IsPostVideoAddress(source, Esoubory) && EsouboryPath.IsMatch(source.AbsolutePath)
            ? DiscoverViaGeneratedLink(source, destination, account, token) : Task.FromResult<IReadOnlyList<Package>>(null);

    private async Task<DownloadFile> ResolveQueuedEsoubory(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Esoubory } || file.Size is not > 0 || file.HasEstimatedSize ||
            file.GeneratedLinkAccountName != null && !string.Equals(file.GeneratedLinkAccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        bool IsShare(Uri uri) => IsPostVideoAddress(uri, Esoubory) && EsouboryPath.IsMatch(uri.AbsolutePath);
        var page = IsShare(file.Url) ? file.Url : IsShare(source) ? source : null;
        if (page == null) return null;
        var current = (await DiscoverEsoubory(page, destination, account, token))?.SingleOrDefault()?.Files.SingleOrDefault();
        return string.Equals(current?.Name, file.Name, StringComparison.OrdinalIgnoreCase)
            ? RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file)) : null;
    }
}
