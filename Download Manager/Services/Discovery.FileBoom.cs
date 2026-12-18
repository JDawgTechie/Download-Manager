using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string FileBoom = "fileboom.me";
    private static readonly Uri FileBoomApi = new("https://fboom.me/api/v2/");
    private static readonly Regex FileBoomPath = new(@"\A/(?:f|file|preview)/(?:info/)?(?<id>[a-z0-9_-]{13,200})(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);

    internal static bool IsFileBoom(Uri source) => (IsPostVideoAddress(source, FileBoom) || IsPostVideoAddress(source, "fboom.me")) &&
        FileBoomPath.IsMatch(source.AbsolutePath);

    private async Task<Dictionary<string, object>> ReadFileBoom(string path, object body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(FileBoomApi, path))
        {
            Content = new StringContent(new JavaScriptSerializer().Serialize(body), Encoding.UTF8, "application/json")
        };
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        string text = (await ReadText(response.Content, token)).TrimStart();
        return text.StartsWith("{", StringComparison.Ordinal) ? Parse(text) : null;
    }

    private async Task<string> OpenFileBoomAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: FileBoom }) throw new IOException("Select an enabled FileBoom account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the FileBoom password or an authorized Bearer token.");
        string auth = secret.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? secret.Substring(7).Trim() :
            Get(await ReadFileBoom("login", new { username = account.Name, password = secret }, token), "auth_token");
        if (auth is not { Length: > 0 and <= 4096 } || !HttpToken68.IsMatch(auth))
            throw new IOException("FileBoom did not issue a token. If sign-in requires verification, complete it on FileBoom.");
        var profile = await ReadFileBoom("accountinfo", new { auth_token = auth }, token);
        if (!string.Equals(Get(profile, "status"), "success", StringComparison.OrdinalIgnoreCase))
            throw new IOException("FileBoom did not accept the saved account.");
        long? expires = Number(profile, "account_expires");
        account.EngineStatus = expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? "Signed in (Premium)" : "Signed in";
        account.EngineTraffic = Number(profile, "available_traffic");
        return auth;
    }

    private async Task<Package> DiscoverFileBoom(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsFileBoom(source) || account != null && (account.Provider != FileBoom || !account.Enabled)) return null;
        string id = FileBoomPath.Match(source.AbsolutePath).Groups["id"].Value;
        if (account != null) await OpenFileBoomAccount(account, token);
        var results = await ReadFileBoom("getfilesinfo", new { ids = new[] { id }, extended_info = true }, token);
        var item = ArdObjects(results, "files").FirstOrDefault(row =>
            id.Equals(Get(row, "id"), StringComparison.Ordinal) || id.Equals(Get(row, "requested_id"), StringComparison.Ordinal));
        string name = Get(item, "name");
        if (string.IsNullOrWhiteSpace(name) || ArdFlag(item, "is_folder") || ArdFlag(item, "isDeleted") ||
            string.Equals(Get(item, "is_available"), "false", StringComparison.OrdinalIgnoreCase)) return null;
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        var page = new Uri("https://" + FileBoom + "/file/" + id);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name), Account = account };
        AddEGalleryFile(package, page, name, Number(item, "size"));
        var file = package.Files[0];
        file.RequiresAccount = account != null;
        file.FFilePage = new PublishedFilePage(FileBoom, page, account?.Name, null);
        file.HttpPolicy = new SavedHttpPolicy(premium, premium, 0, MaximumActiveFiles: premium ? 0 : 1);
        return package;
    }

    private async Task<Uri> ResolveFileBoom(Uri page, SavedAccount account, CancellationToken token)
    {
        if (!IsFileBoom(page)) return null;
        var fields = new Dictionary<string, string> { ["file_id"] = FileBoomPath.Match(page.AbsolutePath).Groups["id"].Value };
        if (account != null) fields["auth_token"] = await OpenFileBoomAccount(account, token);
        for (int step = 0; step < 4; step++)
        {
            var response = await ReadFileBoom("geturl", fields, token);
            if (Uri.TryCreate(Get(response, "url"), UriKind.Absolute, out var address) && IsPublishedFileDelivery(address))
                return address;
            string key = Get(response, "free_download_key");
            long? seconds = Number(response, "time_wait");
            if (string.IsNullOrWhiteSpace(key) || seconds is not (>= 0 and <= 180)) return null;
            fields["free_download_key"] = key;
            await Task.Delay(TimeSpan.FromSeconds(seconds.Value), token);
        }
        return null;
    }
}
