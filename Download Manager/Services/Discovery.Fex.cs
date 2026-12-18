using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Fex = "fex.net";
    private static readonly Uri FexApi = new("https://api.fex.net/api/");
    private static readonly Regex FexSharePath = new(@"\A/(?:[a-z]{2}/)?s/(?<share>[a-z0-9]{3,128})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FexFilePath = new(@"\A/folder/(?<share>[a-z0-9]{3,128})/file/(?<id>[0-9]{1,18})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FexKey = new(@"\A[a-z0-9]{3,128}\z", RegexOptions.IgnoreCase);

    private async Task<(HttpStatusCode Status, Dictionary<string, object> Data)> ReadFex(string route, string bearer, object fields,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, new Uri(FexApi, route));
        request.Headers.Accept.ParseAdd("application/json");
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (fields != null) request.Content = new StringContent(new JavaScriptSerializer().Serialize(fields), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        return (response.StatusCode, response.IsSuccessStatusCode ? Parse(await ReadText(response.Content, token)) : null);
    }

    private async Task<string> ReadFexToken(string route, object fields, CancellationToken token)
    {
        var (_, result) = await ReadFex(route, null, fields, token);
        string bearer = Get(result, "token");
        if (bearer is not { Length: > 0 and <= 4096 } || !HttpToken68.IsMatch(bearer) || !SavedCookiePairs.IsMatch("token=" + bearer))
            throw new IOException("FEX.NET did not issue a valid share session.");
        return bearer;
    }

    private static string FexChildren(string share, long? folder, string password, int page) =>
        "v2/file/share/" + (password == null ? "" : "s/") + "children/" + share +
        (folder.HasValue ? "/" + folder.Value : "") + "?page=" + page + "&sort_by=name&per_page=500&is_desc=1";

    private async Task<Package> DiscoverFex(Uri source, string destination, CancellationToken token,
        FexDownload saved = null, bool allowPrompt = true, string bearer = null)
    {
        if (!IsPostVideoAddress(source, Fex)) return null;
        var selection = FexSharePath.Match(source.AbsolutePath);
        var direct = FexFilePath.Match(source.AbsolutePath);
        if (!selection.Success && !direct.Success) return null;
        string share = (selection.Success ? selection : direct).Groups["share"].Value;
        long? folderId = long.TryParse(source.Fragment.TrimStart('#'), out long requestedFolder) && requestedFolder > 0 ? requestedFolder : null;
        long? fileId = direct.Success && long.TryParse(direct.Groups["id"].Value, out long requestedFile) ? requestedFile : null;
        var package = new Package { Source = source, Destination = destination, Name = share };
        string protectedPassword = saved?.ProtectedPassword;
        string password = protectedPassword == null ? null : SavedAccount.ReadProtectedValue(protectedPassword);
        if (protectedPassword != null && password == null) return null;
        bearer ??= password == null ? await ReadFexToken("v1/anonymous/upload-token", null, token) :
            await ReadFexToken("v2/file/share/" + share + "/auth", new { password }, token);
        var folders = new Queue<(long? Id, string Path)>();
        var visited = new HashSet<long?>();
        var files = new HashSet<long>();
        folders.Enqueue((saved?.ParentId ?? folderId, null));
        while (folders.Count > 0 && visited.Count < 500)
        {
            var folder = folders.Dequeue();
            if (!visited.Add(folder.Id)) continue;
            for (int page = 1; page <= 500; page++)
            {
                var (status, data) = await ReadFex(FexChildren(share, folder.Id, password, page), bearer, null, token);
                if (status == HttpStatusCode.Unauthorized && password == null)
                {
                    if (!allowPrompt) return null;
                    password = await ReadDropCollectionPassword(share, token);
                    bearer = await ReadFexToken("v2/file/share/" + share + "/auth", new { password }, token);
                    protectedPassword = SavedAccount.ProtectValue(password);
                    (status, data) = await ReadFex(FexChildren(share, folder.Id, password, page), bearer, null, token);
                }
                if (fileId.HasValue && saved?.ParentId == folder.Id && folder.Id.HasValue &&
                    status is HttpStatusCode.Gone or HttpStatusCode.NotFound) return null;
                if (data == null) throw new IOException($"FEX.NET returned HTTP {(int)status} for the share.");
                foreach (var entry in ArdObjects(data, "children"))
                {
                    long? id = Number(entry, "id");
                    string name = Get(entry, "name");
                    if (id is not > 0 || string.IsNullOrWhiteSpace(name)) continue;
                    name = FileNames.Safe(name);
                    if (ArdFlag(entry, "is_dir"))
                    {
                        folders.Enqueue((id, folder.Path == null ? name : Path.Combine(folder.Path, name)));
                        continue;
                    }
                    if (fileId.HasValue && id != fileId || !Uri.TryCreate(Get(entry, "download_url"), UriKind.Absolute, out var delivery) ||
                        !IsFexDelivery(delivery) || !files.Add(id.Value)) continue;
                    package.Files.Add(new DownloadFile
                    {
                        Url = new Uri($"https://fex.net/folder/{share}/file/{id}"), Name = name, Size = Number(entry, "size"), Category = FileNames.Category(name),
                        RelativeFolder = folder.Path, FexFile = new FexDownload(share, id.Value, folder.Id, delivery, protectedPassword)
                    });
                }
                if (fileId.HasValue && package.Files.Count > 0) return package;
                if (page >= (Number(Map(data, "pagination"), "pages") ?? 1)) break;
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static bool IsFexDelivery(Uri target) => target is { Scheme: "https" } && IsDebridPublicLink(target);

    private async Task<DownloadFile> ResolveQueuedFex(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount) return null;
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        bool IsFile(Uri address) => IsPostVideoAddress(address, Fex) && FexFilePath.IsMatch(address.AbsolutePath);
        var pages = ReadQueuedStreamPages(file, source, IsFile)
            .Concat(ReadQueuedDescriptorPages(file, IsFile))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"))).Where(IsFile).ToArray();
        if (pages.Select(address => address.AbsolutePath.TrimEnd('/')).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
            return null;
        var page = pages.FirstOrDefault();
        if (page == null && file.FexFile is { Id: > 0 } retained && FexKey.IsMatch(retained.Share ?? ""))
            page = new Uri($"https://fex.net/folder/{retained.Share}/file/{retained.Id}");
        if (page == null) return null;
        var match = FexFilePath.Match(page.AbsolutePath);
        string share = match.Groups["share"].Value;
        if (!long.TryParse(match.Groups["id"].Value, out long id) || id <= 0) return null;
        var saved = file.FexFile;
        if (saved != null && (!string.Equals(saved.Share, share, StringComparison.OrdinalIgnoreCase) || saved.Id != id)) return null;
        if (saved?.ProtectedPassword == null &&
            (Get(properties, "downloadPassword") ?? Get(descriptor, "downloadPassword")) is { Length: > 0 and <= 1024 } password)
            saved = new FexDownload(share, id, saved?.ParentId, saved?.Delivery, SavedAccount.ProtectValue(password));
        var current = await RediscoverFexFile(page, destination, saved, token);
        if (current == null || !string.Equals(file.Name, current.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RelativeFolder = file.RelativeFolder ?? current.RelativeFolder;
        return RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file));
    }

    private async Task<DownloadFile> RediscoverFexFile(Uri page, string destination, FexDownload saved,
        CancellationToken token, string bearer = null)
    {
        var current = (await DiscoverFex(page, destination, token, saved, allowPrompt: false, bearer: bearer))?.Files.SingleOrDefault();
        if (current == null && saved?.ParentId != null)
            current = (await DiscoverFex(page, destination, token, saved with { ParentId = null },
                allowPrompt: false, bearer: bearer))?.Files.SingleOrDefault();
        return current;
    }

    private async Task<HttpResponseMessage> OpenFexFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var saved = file.FexFile;
        if (!FexKey.IsMatch(saved.Share ?? "") || saved.Id <= 0 || !IsFexDelivery(saved.Delivery))
            throw new InvalidDataException("The saved FEX.NET file is invalid.");
        string password = string.IsNullOrEmpty(saved.ProtectedPassword) ? null : SavedAccount.ReadProtectedValue(saved.ProtectedPassword);
        if (!string.IsNullOrEmpty(saved.ProtectedPassword) && password == null)
            throw new IOException("The saved FEX.NET share password could not be read. Add the share again.");
        string bearer = password == null ? await ReadFexToken("v1/anonymous/upload-token", null, token) :
            await ReadFexToken("v2/file/share/" + saved.Share + "/auth", new { password }, token);
        FexDownload refreshed = null;
        var response = await RequestFile(saved.Delivery);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.NotFound)
        {
            response.Dispose();
            var page = new Uri($"https://fex.net/folder/{saved.Share}/file/{saved.Id}");
            var current = await RediscoverFexFile(page, null, saved, token, bearer);
            if (current?.FexFile is not { } selection) throw new IOException("FEX.NET did not return the saved file.");
            if (file.Size.HasValue && !file.HasEstimatedSize && current.Size is long size && size != file.Size)
                throw new IOException("FEX.NET returned a file with a different size.");
            refreshed = selection;
            response = await RequestFile(refreshed.Delivery);
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("FEX.NET returned a page instead of the file.");
        }
        response = RequireSavedDeliverySize(response, file, "FEX.NET");
        if (refreshed != null && response.IsSuccessStatusCode) file.FexFile = refreshed;
        return response;

        Task<HttpResponseMessage> RequestFile(Uri address) => GetFollowing(address, token, (request, target) =>
        {
            if (!IsFexDelivery(target)) throw new InvalidDataException("FEX.NET redirected to an invalid file address.");
            if (IsHost(target, Fex)) request.Headers.TryAddWithoutValidation("Cookie", "token=" + bearer);
            range(request, target);
        });
    }
}
