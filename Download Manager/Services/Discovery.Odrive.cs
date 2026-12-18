using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Odrive = "odrive.com";
    private static readonly Uri OdriveOrigin = new("https://www.odrive.com/");
    private static readonly Regex OdriveSharePath = new(@"\A/(?:s|folder)/(?<id>[a-z0-9%_.~/-]{1,800})/?\z", RegexOptions.IgnoreCase);

    internal Func<string, CancellationToken, Task<string>> RequestOdrivePassword { get; set; }

    private static string OdriveFolder(Uri address)
    {
        if (!IsPostVideoAddress(address, Odrive)) return null;
        string id = Uri.UnescapeDataString(OdriveSharePath.Match(address.AbsolutePath).Groups["id"].Value).Trim('/');
        return ValidOdriveIdentity(id) ? id : null;
    }

    private static bool ValidOdriveIdentity(string value) => !string.IsNullOrEmpty(value) && value.Length <= 800 &&
        !value.Any(char.IsControl) && !value.Contains("\\") && !value.Contains("?") && !value.Contains("#") &&
        !value.Split('/').Any(segment => segment is "" or "." or "..");

    private static string OdriveItemId(Dictionary<string, object> item) => Get(item, "linkUri")?.Trim('/');

    private static Uri OdriveFolderPage(string id) =>
        new(OdriveOrigin, "folder/" + string.Join("/", id.Split('/').Select(Uri.EscapeDataString)));

    private async Task<(Dictionary<string, object> Data, bool PasswordRequired)> ReadOdriveFolder(string id, string password,
        CancellationToken token)
    {
        var query = HttpUtility.ParseQueryString("");
        query["weblinkUri"] = "/" + id;
        query["password"] = password ?? "";
        var address = new Uri(OdriveOrigin, "rest/weblink/list_folder?" + query);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.Referrer = OdriveFolderPage(id);
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("odrive is limiting requests. Try again later.");
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) return (null, true);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.BadRequest) return default;
        string body = (await ReadText(response.Content, token)).TrimStart();
        if (!body.StartsWith("{", StringComparison.Ordinal)) return default;
        var data = Parse(body);
        return (Map(data, "data"), Get(data, "errorCode") == "404");
    }

    private async Task<Package> DiscoverOdrive(Uri source, string destination, CancellationToken token)
    {
        string root = OdriveFolder(source);
        if (root == null) return null;
        var package = new Package { Source = OdriveFolderPage(root), Destination = destination, Name = FileNames.Safe(root.Split('/').Last()) };
        var pending = new Queue<(string Id, string RelativeFolder)>();
        pending.Enqueue((root, null));
        var visitedFolders = new HashSet<string>(StringComparer.Ordinal) { root };
        string password = HttpUtility.ParseQueryString(source.Query)["password"];
        string protectedPassword = string.IsNullOrEmpty(password) ? null : SavedAccount.ProtectValue(password);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var folder = pending.Dequeue();
            var (data, passwordRequired) = await ReadOdriveFolder(folder.Id, password, token);
            if (passwordRequired && folder.Id == root)
            {
                if (RequestOdrivePassword == null) throw new IOException("Enter the password for this odrive share.");
                password = await RequestOdrivePassword(package.Name, token);
                if (string.IsNullOrEmpty(password)) throw new IOException("Enter the password for this odrive share.");
                (data, passwordRequired) = await ReadOdriveFolder(folder.Id, password, token);
                protectedPassword = SavedAccount.ProtectValue(password);
            }
            if (passwordRequired) throw new IOException("odrive did not accept the share password.");
            if (data == null && folder.Id == root) return null;
            if (folder.Id == root && Get(data, "name") is { Length: > 0 } name) package.Name = FileNames.Safe(name);

            var fileIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in ArdObjects(data, "items"))
            {
                string id = OdriveItemId(item);
                string label = Get(item, "name");
                if (!ValidOdriveIdentity(id) || string.IsNullOrWhiteSpace(label)) continue;
                if (string.Equals(Get(item, "fileType"), "folder", StringComparison.OrdinalIgnoreCase))
                {
                    if (visitedFolders.Add(id))
                        pending.Enqueue((id, Path.Combine(folder.RelativeFolder ?? "", FileNames.Safe(label))));
                    continue;
                }
                if (!fileIds.Add(id)) continue;
                AddEGalleryFile(package, OdriveFolderPage(folder.Id), FileNames.Safe(label), Number(item, "size"));
                var file = package.Files.Last();
                file.RelativeFolder = folder.RelativeFolder;
                file.OdriveEntry = new OdriveDownload(folder.Id, id, protectedPassword);
                file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<HttpResponseMessage> OpenOdriveFile(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var saved = file.OdriveEntry;
        if (saved == null || OdriveFolder(file.Url) != saved.Folder || !ValidOdriveIdentity(saved.Identity))
            throw new IOException("The saved odrive file no longer identifies its share.");
        string password = SavedAccount.ReadProtectedValue(saved.ProtectedPassword);
        var (listing, passwordRequired) = await ReadOdriveFolder(saved.Folder, password, token);
        if (passwordRequired && RequestOdrivePassword != null)
        {
            password = await RequestOdrivePassword(file.Name, token);
            if (!string.IsNullOrEmpty(password))
            {
                (listing, passwordRequired) = await ReadOdriveFolder(saved.Folder, password, token);
                if (!passwordRequired && listing != null) file.OdriveEntry = saved with { ProtectedPassword = SavedAccount.ProtectValue(password) };
            }
        }
        var item = ArdObjects(listing, "items").FirstOrDefault(candidate => OdriveItemId(candidate) == saved.Identity);
        var delivery = ReadMediaLink(OdriveOrigin, Get(item, "downloadUrl"));
        if (delivery == null || file.Size is long size && Number(item, "size") is long current && size != current)
            throw new IOException("odrive did not return a matching download for the saved file.");
        return await OpenKFileDelivery(file, delivery, range, token, file.Url);
    }

    private async Task<DownloadFile> ResolveQueuedOdrive(DownloadFile file, Uri source, CancellationToken token)
    {
        var properties = ReadQueuedProperties(file);
        string folder = file.OdriveEntry?.Folder ?? Get(properties, "folderid")?.Trim('/');
        if (!ValidOdriveIdentity(folder)) folder = OdriveFolder(file.Url) ?? OdriveFolder(source);
        string id = file.OdriveEntry?.Identity;
        if (id == null && file.Url is { IsAbsoluteUri: true, Host: "odrivedecrypted" })
            id = Uri.UnescapeDataString(file.Url.AbsolutePath).Trim('/');
        if (file.RequiresAccount || !ValidOdriveIdentity(folder) || !ValidOdriveIdentity(id)) return null;
        string password = SavedAccount.ReadProtectedValue(file.OdriveEntry?.ProtectedPassword);
        if (password == null && OdriveFolder(source) is { } root &&
            (folder == root || folder.StartsWith(root + "/", StringComparison.Ordinal)))
            password = HttpUtility.ParseQueryString(source.Query)["password"];
        var (data, passwordRequired) = await ReadOdriveFolder(folder, password, token);
        if (passwordRequired || data == null) return null;
        var matches = ArdObjects(data, "items").Where(item => OdriveItemId(item) == id &&
            !string.Equals(Get(item, "fileType"), "folder", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1 || string.IsNullOrWhiteSpace(Get(matches[0], "name"))) return null;
        string name = FileNames.Safe(Get(matches[0], "name"));
        var current = new DownloadFile
        {
            Url = OdriveFolderPage(folder), Name = name, Category = FileNames.Category(name), Size = Number(matches[0], "size"),
            OdriveEntry = new OdriveDownload(folder, id, password == null ? null : SavedAccount.ProtectValue(password)),
            RelativeFolder = file.RelativeFolder, HttpPolicy = new SavedHttpPolicy(true, true, 0)
        };
        return RestoreIdentifiedQueuedFile(file, current, QueuedChecksum(file, properties));
    }
}
