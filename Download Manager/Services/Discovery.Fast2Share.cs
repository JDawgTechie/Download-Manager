using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Fast2Share = "fast2share.com";
    private static readonly Uri Fast2ShareApi = new("https://api.fast2share.com/v1/");
    private static readonly Uri Fast2ShareOrigin = new("https://fast2share.com/");
    private static readonly Regex Fast2SharePath = new(@"\A/f/(?<id>[a-zA-Z0-9-]{1,128})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex Fast2ShareId = new(@"\A[a-zA-Z0-9-]{1,128}\z", RegexOptions.CultureInvariant);

    internal static bool IsFast2Share(Uri address) => (IsPostVideoAddress(address, Fast2Share) || IsPostVideoAddress(address, "f2s.im")) &&
        Fast2SharePath.IsMatch(address.AbsolutePath);

    private async Task<Dictionary<string, object>> ReadFast2Share(string route, string bearer, object fields, CancellationToken token)
    {
        using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, new Uri(Fast2ShareApi, route));
        request.Headers.Accept.ParseAdd("application/json");
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (fields != null) request.Content = new StringContent(new JavaScriptSerializer().Serialize(fields), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"Fast2Share returned HTTP {(int)response.StatusCode}.");
        var data = Parse(await ReadText(response.Content, token));
        if (ArdFlag(data, "need_2fa")) throw new IOException("Complete two-factor sign-in on Fast2Share and use an authorized API token.");
        if (data == null || data.ContainsKey("error")) throw new IOException("Fast2Share did not accept the request.");
        return data;
    }

    private async Task<string> OpenFast2ShareAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Fast2Share }) throw new IOException("Select an enabled Fast2Share account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the Fast2Share password or a Bearer token.");
        string bearer = secret.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? secret.Substring(7).Trim() :
            Get(await ReadFast2Share("auth/login", null, new { email = account.Name, password = secret, device_name = "Download Manager" }, token), "token");
        if (bearer is not { Length: > 0 and <= 4096 } || !HttpToken68.IsMatch(bearer))
            throw new IOException("Fast2Share did not issue a valid token.");
        var profile = await ReadFast2Share("user", bearer, null, token);
        string plan = Get(Map(profile, "plan"), "name");
        if (string.IsNullOrWhiteSpace(plan)) throw new IOException("Fast2Share did not identify an account plan.");
        account.EngineStatus = "Plan: " + plan;
        var quota = Map(profile, "download_quota");
        account.EngineTraffic = Number(quota, "remaining_bytes");
        account.EngineUnlimitedTraffic = ArdFlag(quota, "unlimited");
        return bearer;
    }

    private static bool Fast2Premium(SavedAccount account) => account?.EngineStatus?.StartsWith("Plan: ", StringComparison.Ordinal) == true &&
        !account.EngineStatus.Equals("Plan: free", StringComparison.OrdinalIgnoreCase);

    private async Task<Package> DiscoverFast2Share(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsFast2Share(source) || account != null && account is not { Enabled: true, Provider: Fast2Share }) return null;
        string id = Fast2SharePath.Match(source.AbsolutePath).Groups["id"].Value;
        var page = new Uri(Fast2ShareOrigin, "f/" + id);
        if (account == null)
        {
            if (RequestBrowserLink == null) return null;
            var (address, _) = await RequestBrowserLink(page, token);
            if (!IsFast2Delivery(address) || IsFast2Share(address)) return null;
            var guest = await DiscoverHttpAttachment(page, address, destination, token, IsFast2Delivery, getOnUnsupportedHead: true);
            if (guest != null) guest.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 1);
            return guest;
        }
        string bearer = await OpenFast2ShareAccount(account, token);
        var data = await ReadFast2Share("files/" + id, bearer, null, token);
        string name = Get(data, "name");
        if (string.IsNullOrWhiteSpace(name) || Get(data, "status") == "failed") return null;
        bool premium = Fast2Premium(account);
        if (!premium && Get(data, "access") == "premium") throw new IOException("This Fast2Share file requires a premium account.");
        name = FileNames.Safe(name);
        string checksum = Get(data, "sha256");
        var package = new Package { Source = source, Name = name, Destination = destination, Account = account };
        package.Files.Add(new DownloadFile
        {
            Url = page, Name = name, Size = Number(data, "size"), Fast2ShareFileId = id, Fast2ShareAccountName = account.Name,
            Category = FileNames.Category(name), Checksum = checksum is { Length: 64 } && checksum.All(Uri.IsHexDigit) ? checksum : null,
            RequiresAccount = true, HttpPolicy = new SavedHttpPolicy(true, premium, 0, MaximumActiveFiles: premium ? 0 : 1)
        });
        return package;
    }

    private static bool IsFast2Delivery(Uri target) => target is { Scheme: "https" } && IsDebridPublicLink(target);

    private async Task<DownloadFile> ResolveQueuedFast2Share(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Fast2Share } ||
            file.Fast2ShareAccountName != null && !string.Equals(file.Fast2ShareAccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var page = IsFast2Share(file.Url) ? file.Url : IsFast2Share(source) ? source : null;
        if (page == null || file.Fast2ShareFileId != null && Fast2SharePath.Match(page.AbsolutePath).Groups["id"].Value != file.Fast2ShareFileId)
            return null;
        var current = (await DiscoverFast2Share(page, destination, account, token))?.Files.SingleOrDefault();
        return string.Equals(current?.Name, file.Name, StringComparison.OrdinalIgnoreCase)
            ? RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file)) : null;
    }

    private async Task<HttpResponseMessage> OpenFast2ShareFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (!IsFast2Share(file.Url) || !Fast2ShareId.IsMatch(file.Fast2ShareFileId) ||
            Fast2SharePath.Match(file.Url.AbsolutePath).Groups["id"].Value != file.Fast2ShareFileId || account is not { Enabled: true, Provider: Fast2Share } ||
            !string.Equals(file.Fast2ShareAccountName, account.Name, StringComparison.OrdinalIgnoreCase)) throw new IOException("The saved Fast2Share file or account is unavailable.");
        string bearer = await OpenFast2ShareAccount(account, token);
        Uri address;
        if (Fast2Premium(account))
        {
            var data = await ReadFast2Share("files/" + file.Fast2ShareFileId + "/download", bearer, null, token);
            Uri.TryCreate(Get(data, "download_url"), UriKind.Absolute, out address);
        }
        else if (RequestBrowserLink != null) (address, _) = await RequestBrowserLink(file.Url, token);
        else address = null;
        if (!IsFast2Delivery(address) || IsFast2Share(address)) throw new IOException("Fast2Share did not return a file link.");
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsFast2Delivery(target)) throw new InvalidDataException("Fast2Share redirected to an invalid file address.");
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Fast2Share returned a page instead of the file.");
        }
        return RequireSavedDeliverySize(response, file, "Fast2Share");
    }
}
