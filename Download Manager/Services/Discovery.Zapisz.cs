using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Zapisz = "zapisz.se";
    private static readonly Uri ZapiszOrigin = new("https://zapisz.se/");
    private static readonly Regex ZapiszFile = Route(@"/files/(?<value>[0-9]{1,18})(?:/[^/]+)?");

    private static bool IsZapiszFile(Uri address) => IsPostVideoAddress(address, Zapisz) && ZapiszFile.IsMatch(address.AbsolutePath);

    private async Task<(Dictionary<string, object> Data, bool Preparing, TimeSpan Delay)> SendZapisz(
        SavedAccount account, HttpMethod method, string path, CancellationToken token, string body = null, string key = null)
    {
        string secret = account?.Secret()?.Trim();
        if (secret?.StartsWith("key:", StringComparison.OrdinalIgnoreCase) == true ||
            secret?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
            secret = secret.Substring(secret.IndexOfAny(new[] { ':', ' ' }) + 1).Trim();
        if (account is not { Enabled: true, Provider: Zapisz } || !ValidPortalToken(secret))
            throw new IOException("Select a saved Zapisz API key.");
        using var request = new HttpRequestMessage(method, new Uri(ZapiszOrigin, "api/v1/" + path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        request.Headers.Accept.ParseAdd("application/json");
        if (key != null) request.Headers.Add("Idempotency-Key", key);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new IOException("Zapisz rejected this credential. Enter the API key from the Zapisz account in the existing saved account.");
        if (response.StatusCode == HttpStatusCode.Conflict && path.EndsWith("/download", StringComparison.Ordinal))
        {
            var retry = response.Headers.RetryAfter;
            var delay = retry?.Delta ?? (retry?.Date is { } until ? until - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(3));
            return (null, true, delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay);
        }
        if (!response.IsSuccessStatusCode) throw new IOException($"Zapisz returned HTTP {(int)response.StatusCode}.");
        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (data == null) throw new IOException("Zapisz returned invalid file information.");
        return (data, false, TimeSpan.Zero);
    }

    private async Task CheckZapiszAccount(SavedAccount account, CancellationToken token)
    {
        var profile = (await SendZapisz(account, HttpMethod.Get, "account", token)).Data;
        var info = Map(profile, "account");
        if (string.IsNullOrWhiteSpace(Get(info, "username"))) throw new IOException("Zapisz did not confirm the API key.");
        account.EngineTraffic = Number(info, "transfer_balance_bytes");
        account.EngineStatus = "Signed in";
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy)> ResolveZapiszFile(long id, SavedAccount account, CancellationToken token)
    {
        string path = "files/" + id.ToString(CultureInfo.InvariantCulture) + "/download";
        var deadline = DateTimeOffset.UtcNow.AddMinutes(3);
        while (true)
        {
            var reply = await SendZapisz(account, HttpMethod.Post, path, token, "");
            if (!reply.Preparing)
            {
                var download = Map(reply.Data, "download");
                if ((Number(download, "file_id") ?? Number(reply.Data, "file_id")) is long returnedId && returnedId != id)
                    throw new IOException("Zapisz returned a different file.");
                var address = ReadMediaLink(ZapiszOrigin, Get(download, "url"));
                if (!IsPublishedFileDelivery(address) || address.Scheme != "https")
                    throw new IOException("Zapisz did not return the requested download.");
                bool resume = string.Equals(Get(download, "resume"), "true", StringComparison.OrdinalIgnoreCase);
                int chunks = (int)Math.Min(Math.Max(Number(download, "chunks") ?? 1, 1), 64);
                return (address, new SavedHttpPolicy(resume, resume && chunks > 1, 0, ProbeRanges: resume, MaximumChunks: chunks));
            }
            if (reply.Delay >= deadline - DateTimeOffset.UtcNow) throw new IOException("Zapisz is still preparing the file.");
            await Task.Delay(reply.Delay, token);
        }
    }

    private async Task<Package> DiscoverZapisz(Uri source, string destination, SavedAccount account, bool submit, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Zapisz }) return null;
        long id;
        if (IsZapiszFile(source))
        {
            if (!long.TryParse(FilePageValue(ZapiszFile, source.AbsolutePath), out id) || id <= 0) return null;
        }
        else
        {
            if (!submit || !IsDebridPublicLink(source) || IsPostVideoAddress(source, Zapisz)) return null;
            string key;
            using (var sha = SHA256.Create())
                key = Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(account.Name + "\n" + source.AbsoluteUri)));
            string body = new JavaScriptSerializer().Serialize(new { links = new[] { source.AbsoluteUri } });
            var data = (await SendZapisz(account, HttpMethod.Post, "files", token, body, key)).Data;
            var result = AlfafileRows(data, "results").FirstOrDefault();
            if (Get(result, "status") is not ("added" or "existing") || Number(result, "file_id") is not long existing || existing <= 0)
                throw new IOException("Zapisz did not accept the link.");
            id = existing;
        }
        var (address, policy) = await ResolveZapiszFile(id, account, token);
        var package = await DiscoverHttpAttachment(source, address, destination, token,
            IsPublishedFileDelivery, getOnUnsupportedHead: true, allowInline: true);
        if (package == null) return null;
        package.Account = account;
        var file = package.Files.Single();
        file.Url = new Uri(ZapiszOrigin, "files/" + id.ToString(CultureInfo.InvariantCulture) + "/");
        file.GeneratedLinkAccountName = account.Name;
        file.GeneratedLinkProvider = Zapisz;
        BindFileToAccount(file, account);
        file.HttpPolicy = policy;
        return package;
    }

    private async Task<HttpResponseMessage> OpenZapiszFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Zapisz } || file.FileAccount?.Matches(account) == false ||
            !string.Equals(account.Name, file.GeneratedLinkAccountName, StringComparison.OrdinalIgnoreCase) ||
            !long.TryParse(FilePageValue(ZapiszFile, file.Url.AbsolutePath), out long id) || id <= 0)
            throw new IOException("Select the saved Zapisz account for this file.");
        var (address, policy) = await ResolveZapiszFile(id, account, token);
        file.HttpPolicy = policy;
        return RequireSavedDeliverySize(await OpenKFileDelivery(file, address, policy.Resume ? range : null, token), file, "Zapisz");
    }
}
