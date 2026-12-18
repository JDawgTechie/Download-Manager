using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string FilerNet = "filer.net";
    private static readonly Uri FilerNetOrigin = new("https://filer.net/");
    private static readonly Regex FilerNetFile = new(@"\A/(?:app\.php/)?(?:get|dl)/(?<id>[a-z0-9]{16,160})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FilerNetFolder = new(@"\A/folder/(?<id>[a-z0-9]{1,160})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FilerNetHash = new(@"\A[a-z0-9]{16,160}\z", RegexOptions.IgnoreCase);

    private static AuthenticationHeaderValue FilerAuthentication(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: FilerNet } || string.IsNullOrWhiteSpace(account.Name) ||
            account.Name.IndexOf(':') >= 0 || account.Name.Any(char.IsControl))
            throw new IOException("Select an enabled Filer.net account with its account name.");
        string password = account.Secret();
        if (string.IsNullOrEmpty(password)) throw new IOException("Enter the Filer.net password.");
        return new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(account.Name + ":" + password)));
    }

    private async Task<Dictionary<string, object>> ReadFilerNet(string path, CancellationToken token, AuthenticationHeaderValue credentials = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(FilerNetOrigin, path));
        request.Headers.Authorization = credentials;
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        string body = (await ReadText(response.Content, token)).TrimStart();
        return body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
    }

    private async Task<AuthenticationHeaderValue> OpenFilerNetAccount(SavedAccount account, CancellationToken token)
    {
        var auth = FilerAuthentication(account);
        var result = await ReadFilerNet("api/profile.json", token, auth);
        var profile = Map(result, "data");
        if (profile == null) throw new IOException("Filer.net did not accept the saved credentials.");
        if (!ArdFlag(profile, "premium")) throw new IOException("Filer.net requires a premium account for authenticated transfers.");
        if (long.TryParse(Get(profile, "traffic_left"), out long remaining))
        {
            account.EngineTraffic = Math.Max(0, remaining);
            if (remaining < 0) throw new IOException("Filer.net reports that the account has used its transfer quota.");
        }
        account.EngineStatus = "Signed in (Premium)";
        return auth;
    }

    private async Task<Package> DiscoverFilerNet(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, FilerNet) || account != null && (!account.Enabled || account.Provider != FilerNet)) return null;
        var folder = FilerNetFolder.Match(source.AbsolutePath);
        var direct = FilerNetFile.Match(source.AbsolutePath);
        if (!direct.Success && (!folder.Success || !expand)) return null;
        var auth = account == null ? null : await OpenFilerNetAccount(account, token);
        string id = (folder.Success ? folder : direct).Groups["id"].Value;
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (direct.Success)
        {
            var status = await ReadFilerNet("api/status/" + id + ".json", token);
            var data = Map(status, "data") ?? status;
            if (string.IsNullOrWhiteSpace(Get(data, "file_name") ?? Get(data, "name")))
            {
                var matrix = await ReadFilerNet("api/multi_status/" + id + ".json", token);
                data = Map(Map(matrix, "data"), id) ?? Map(matrix, id);
            }
            if (data != null) AddFile(id, data);
            if (package.Files.Count != 0) package.Name = package.Files[0].Name;
        }
        else
        {
            string route = "api/folder/" + id;
            var data = await ReadFilerNet(route, token);
            for (int attempt = 0; Number(data, "code") == 201 && attempt < 3; attempt++)
            {
                string password = await ReadDropCollectionPassword(id, token);
                data = await ReadFilerNet(route + "?password=" + Uri.EscapeDataString(password), token);
            }
            if (Number(data, "code") == 201) throw new IOException("Filer.net did not accept the folder password.");
            package.Name = FileNames.Safe(Get(data, "name") ?? id);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in ArdObjects(data, "files"))
            {
                string hash = Get(item, "hash");
                if (hash != null && seen.Add(hash)) AddFile(hash, item);
            }
        }
        return package.Files.Count == 0 ? null : package;

        void AddFile(string hash, Dictionary<string, object> item)
        {
            string name = Get(item, "file_name") ?? Get(item, "name");
            string reportedId = Get(item, "file_hash");
            if (!FilerNetHash.IsMatch(hash) || string.IsNullOrWhiteSpace(name) ||
                reportedId != null && !reportedId.Equals(hash, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Get(item, "online"), "false", StringComparison.OrdinalIgnoreCase)) return;
            var page = new Uri(FilerNetOrigin, "get/" + hash);
            AddEGalleryFile(package, page, name, Number(item, "file_size") ?? Number(item, "size"));
            var file = package.Files[package.Files.Count - 1];
            file.RequiresAccount = auth != null;
            file.FFilePage = new PublishedFilePage(FilerNet, page, account?.Name, null);
            file.HttpPolicy = new SavedHttpPolicy(true, false, 500, MaximumActiveFiles: auth == null ? 1 : 10, MaximumChunks: 1);
        }
    }

    private async Task<Uri> ResolveFilerNet(Uri page, SavedAccount account, CancellationToken token)
    {
        if (!IsTakefileOrigin(FilerNetOrigin, page) || !FilerNetFile.IsMatch(page.AbsolutePath))
            throw new InvalidDataException("The saved Filer.net file is invalid.");
        if (account == null) return null;
        string id = FilerNetFile.Match(page.AbsolutePath).Groups["id"].Value;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(FilerNetOrigin, "api/dl/" + id + ".json"));
        request.Headers.Authorization = FilerAuthentication(account);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } target &&
            Uri.TryCreate(FilerNetOrigin, target, out var direct) && IsPublishedFileDelivery(direct))
            return direct;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new IOException("Filer.net refused the account download.");
        return null;
    }
}
