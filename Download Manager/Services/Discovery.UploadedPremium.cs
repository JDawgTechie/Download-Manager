using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string UploadedPremiumLink = "uploadedpremiumlink.net";
    private static readonly Uri UploadedPremiumApi = new("https://api.uploadedpremiumlink.net/wp-json/api/");
    private readonly ConcurrentDictionary<(string Account, string Credential, Uri Source), (string Id, SavedHttpPolicy Policy, DateTimeOffset Started)>
        uploadedPremiumPending = new();

    private async Task<(Dictionary<string, object> Data, string Error)> ReadUploadedPremium(
        SavedAccount account, string action, Dictionary<string, string> fields, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: UploadedPremiumLink }) throw new IOException("Select an enabled UploadedPremiumLink account.");
        string key = account.Secret().Trim();
        if (key.Length == 0 || key.Length > 512 || key.Any(char.IsWhiteSpace)) throw new IOException("Enter your UploadedPremiumLink API key.");
        fields["api_key"] = key;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(UploadedPremiumApi, action))
        {
            Content = new FormUrlEncodedContent(fields)
        };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new IOException($"UploadedPremiumLink returned HTTP {(int)response.StatusCode} without an API response.");
        var result = ReadProviderJsonObject(await ReadText(response.Content, token));
        var data = Map(result, "data");
        if (response.IsSuccessStatusCode && ArdFlag(result, "success") && data != null) return (data, null);
        string code = Get(data, "category_error") ?? Get(data, "code");
        if (code == "FILE_NOT_FOUND") throw new FileNotFoundException("UploadedPremiumLink reports that the source file is unavailable.");
        return (null, code ?? "API_ERROR");
    }

    private async Task CheckUploadedPremium(SavedAccount account, CancellationToken token)
    {
        var (profile, _) = await ReadUploadedPremium(account, "user", new(), token);
        if (string.IsNullOrWhiteSpace(Get(profile, "username")))
            throw new IOException("UploadedPremiumLink did not accept the API key.");
        long? limit = Number(profile, "daily_traffic_limit");
        long? used = Number(profile, "daily_traffic_used");
        account.EngineTraffic = Number(profile, "daily_traffic_left") ??
            (limit.HasValue && used.HasValue ? Math.Max(0, limit.Value - used.Value) : null);
        account.EngineUnlimitedTraffic = account.EngineTraffic == null &&
            "Unlimited".Equals(Get(profile, "traffic_left"), StringComparison.OrdinalIgnoreCase);
        account.EngineStatus = Get(profile, "type") ?? "Signed in";
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateUploadedPremium(
        Uri source, SavedAccount account, string password, CancellationToken token)
    {
        if (!IsDebridPublicLink(source) || account is not { Enabled: true, Provider: UploadedPremiumLink })
            throw new IOException("Select an UploadedPremiumLink account and enter a public file URL.");
        var key = (account.Name, account.ProtectedSecret, source);
        if (!uploadedPremiumPending.TryGetValue(key, out var pending) || DateTimeOffset.UtcNow - pending.Started > TimeSpan.FromHours(12))
        {
            var fields = new Dictionary<string, string> { ["link"] = source.AbsoluteUri };
            if (!string.IsNullOrEmpty(password)) fields["password"] = password;
            var (data, error) = await ReadUploadedPremium(account, "generate_link_by_api", fields, token);
            if (error == "LINK_PASS_PROTECTED" && RequestPastePassword != null)
            {
                password = await RequestPastePassword(source.Host, token);
                if (string.IsNullOrEmpty(password)) throw new IOException("This file requires its source password.");
                fields["password"] = password;
                (data, error) = await ReadUploadedPremium(account, "generate_link_by_api", fields, token);
            }
            if (data == null) throw new IOException($"UploadedPremiumLink could not generate a download ({error}).");
            bool resume = !string.Equals(Get(data, "resumable"), "false", StringComparison.OrdinalIgnoreCase);
            int chunks = (int)Math.Min(AppSettings.MaximumChunksPerDownload, Number(data, "maxchunks") ?? 0);
            var policy = new SavedHttpPolicy(resume, resume && chunks != 1, 0, ProbeRanges: resume, MaximumChunks: resume ? chunks : 1);
            string delayed = Get(data, "delayed");
            if (string.IsNullOrWhiteSpace(delayed) || delayed.Equals("false", StringComparison.OrdinalIgnoreCase) || delayed == "0")
                return (UploadedPremiumDelivery(Get(data, "link")), policy, password);

            pending = (delayed, policy, DateTimeOffset.UtcNow);
            uploadedPremiumPending[key] = pending;
        }
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var (data, error) = await ReadUploadedPremium(account, "check_delayed_link", new() { ["id"] = pending.Id }, token);
            if (data == null) throw new IOException($"UploadedPremiumLink could not check the delayed download ({error}).");
            long? status = Number(data, "status");
            if (status == 2)
            {
                var delivery = UploadedPremiumDelivery(Get(data, "link"));
                uploadedPremiumPending.TryRemove(key, out _);
                return (delivery, pending.Policy, password);
            }
            if (status != 1)
            {
                uploadedPremiumPending.TryRemove(key, out _);
                throw new IOException("UploadedPremiumLink could not prepare the delayed download.");
            }
            if (attempt < 3)
            {
                long seconds = Math.Max(1, Math.Min(10, Number(data, "time_left") ?? 5));
                await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            }
        }
        throw new IOException("UploadedPremiumLink is still preparing the delayed download.");
    }

    private static Uri UploadedPremiumDelivery(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var delivery) || !IsGeneratedFile(delivery, UploadedPremiumLink))
            throw new IOException("UploadedPremiumLink did not return a secure download link.");
        return delivery;
    }
}
