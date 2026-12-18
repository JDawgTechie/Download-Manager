using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Multcloud = "multcloud.com";
    private const string MultcloudDownloadPath = "/action/share!downloadShare";
    private static readonly Uri MultcloudOrigin = new("https://multcloud.com/");
    private static readonly Regex MultcloudShare = new(@"\A/download/(?<id>[a-z0-9-]{1,160})/?\z", RegexOptions.IgnoreCase);

    private static bool IsMultcloudDirect(Uri source) => IsPostVideoAddress(source, Multcloud) &&
        source.AbsolutePath.Equals(MultcloudDownloadPath, StringComparison.OrdinalIgnoreCase) && source.Query.Length > 1;

    private static Match MultcloudSelection(Uri source) => IsPostVideoAddress(source, Multcloud)
        ? MultcloudShare.Match(source.AbsolutePath) : null;

    private async Task<Dictionary<string, object>> ReadMultcloudRoot(string share, string password, CookieContainer jar, CancellationToken token)
    {
        var endpoint = new Uri(MultcloudOrigin, "/action/share!getRootDirectory");
        var (_, html) = await ReadScopedMemberPage(MultcloudOrigin, endpoint, jar, token,
            new Dictionary<string, string> { ["shareId"] = share, ["sharePwd"] = password ?? "" }, Multcloud,
            request =>
            {
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                request.Headers.Referrer = new Uri(MultcloudOrigin, "download/" + share);
            });
        return html != null && html.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(html) : null;
    }

    private static IEnumerable<Dictionary<string, object>> MultcloudItems(Dictionary<string, object> entry)
    {
        if (entry == null) yield break;
        var pending = new Stack<Dictionary<string, object>>();
        pending.Push(entry);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!string.IsNullOrWhiteSpace(Get(current, "fileId")) && !string.IsNullOrWhiteSpace(Get(current, "tokenId")) &&
                !string.IsNullOrWhiteSpace(Get(current, "cloudType")) &&
                !ArdFlag(current, "isFolder") && !ArdFlag(current, "folder"))
                yield return current;
            foreach (string key in new[] { "data", "files", "children", "entries", "list", "result" })
            {
                if (!current.TryGetValue(key, out var value)) continue;
                if (value is Dictionary<string, object> child) pending.Push(child);
                else if (value is IList items)
                    foreach (var item in items.OfType<Dictionary<string, object>>().Reverse()) pending.Push(item);
            }
        }
    }

    private async Task<DownloadFile> ResolveQueuedMultcloud(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var direct = IsMultcloudDirect(saved.Url) ? saved.Url : null;
        var values = direct == null ? null : HttpUtility.ParseQueryString(direct.Query);
        string id = saved.MultcloudFileId ?? values?["drives.fileId"];
        var page = MultcloudSelection(saved.Url)?.Success == true ? saved.Url :
            MultcloudSelection(source)?.Success == true ? source : direct;
        if (page == null) return null;
        string share = values?["shareId"];
        if (direct != null && page != direct && !string.IsNullOrEmpty(share) &&
            !share.Equals(MultcloudSelection(page).Groups["id"].Value, StringComparison.OrdinalIgnoreCase)) return null;
        string password = SavedAccount.ReadProtectedValue(saved.ProtectedMultcloudPassword);
        var package = await DiscoverMultcloud(page, destination, token, password, allowPrompt: false);
        var matches = package?.Files.Where(file => (page == direct || id == null || file.MultcloudFileId == id) &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches?.Length == 1 ? await ProbeQueuedFile(saved, matches[0], OpenMultcloud, token) : null;
    }

    private async Task<Package> DiscoverMultcloud(Uri source, string destination, CancellationToken token, string storedPassword = null,
        bool allowPrompt = true)
    {
        if (IsMultcloudDirect(source))
        {
            var values = HttpUtility.ParseQueryString(source.Query);
            string name = values["drives.fileName"] ?? "Multcloud download";
            long? size = long.TryParse(values["drives.fileSize"], out long bytes) && bytes > 0 ? bytes : ParseDataHuSize(values["drives.fileSize"]);
            var direct = new Package { Source = source, Destination = destination, Name = name };
            AddEGalleryFile(direct, JPublicAddress(source), name, size);
            return direct;
        }
        if (MultcloudSelection(source) is not { Success: true } selection) return null;
        string share = selection.Groups["id"].Value.ToLowerInvariant();
        var page = new Uri(MultcloudOrigin, "download/" + share);
        var jar = new CookieContainer();
        await ReadScopedMemberPage(MultcloudOrigin, page, jar, token, siteName: Multcloud);
        string password = storedPassword;
        var root = await ReadMultcloudRoot(share, password, jar, token);
        var items = MultcloudItems(root).ToArray();
        if (items.Length == 0 && password == null && allowPrompt && RequestAllsyncPassword != null &&
            (ArdFlag(root, "needPassword") || ArdFlag(root, "passwordRequired") || ArdFlag(root, "isPassword")))
        {
            password = await RequestAllsyncPassword(Multcloud, token);
            if (string.IsNullOrEmpty(password)) throw new IOException("Enter the password for the Multcloud share.");
            items = MultcloudItems(await ReadMultcloudRoot(share, password, jar, token)).ToArray();
        }
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(Get(root, "name") ?? share) };
        string savedPassword = password == null ? null : SavedAccount.ProtectValue(password);
        foreach (var group in items.GroupBy(item => Get(item, "fileId"), StringComparer.Ordinal))
        {
            var item = group.First();
            string name = Get(item, "name") ?? group.Key;
            AddEGalleryFile(package, page, name, Number(item, "size"));
            var file = package.Files.Last();
            file.MultcloudFileId = group.Key;
            file.ProtectedMultcloudPassword = savedPassword;
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<HttpResponseMessage> OpenMultcloud(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var jar = new CookieContainer();
        var delivery = JPublicAddress(file.Url);
        if (file.MultcloudFileId != null)
        {
            string share = MultcloudSelection(file.Url).Groups["id"].Value.ToLowerInvariant();
            string password = SavedAccount.ReadProtectedValue(file.ProtectedMultcloudPassword);
            await ReadScopedMemberPage(MultcloudOrigin, file.Url, jar, token, siteName: Multcloud);
            var item = MultcloudItems(await ReadMultcloudRoot(share, password, jar, token))
                .FirstOrDefault(value => Get(value, "fileId") == file.MultcloudFileId);
            if (item == null) throw new IOException("Multcloud did not renew the selected file.");
            var query = HttpUtility.ParseQueryString("");
            query["drives.cloudType"] = Get(item, "cloudType");
            query["drives.tokenId"] = Get(item, "tokenId");
            query["drives.fileId"] = file.MultcloudFileId;
            query["drives.fileName"] = Get(item, "name") ?? file.Name;
            query["drives.fileSize"] = "0";
            query["shareId"] = share;
            delivery = new Uri(MultcloudOrigin, MultcloudDownloadPath + "?" + query);
        }
        var response = await GetFollowing(delivery, token, (request, address) =>
        {
            if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("Multcloud redirected outside its download service.");
            range(request, address);
        }, cookies: jar);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Multcloud returned a page instead of the requested file.");
        }
        return response;
    }
}
