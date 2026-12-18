using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string BlockFileStore = "blockfilestore.com";
    private static readonly Uri BlockFileOrigin = new("https://www.blockfilestore.com/");
    private static readonly Regex BlockFileIdPattern = new(@"\A[a-f0-9-]{8,64}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsBlockFileId(string id) => id != null && BlockFileIdPattern.IsMatch(id);

    private static string BlockFileId(Uri source)
    {
        if (!IsPostVideoAddress(source, BlockFileStore)) return null;
        string id = source.AbsolutePath.Equals("/api/download", StringComparison.OrdinalIgnoreCase)
            ? HttpUtility.ParseQueryString(source.Query)["id"]
            : source.AbsolutePath.StartsWith("/down/", StringComparison.OrdinalIgnoreCase) ? source.Segments.Last().Trim('/') : null;
        return IsBlockFileId(id) ? id : null;
    }

    private static bool IsBlockFileDelivery(Uri uri) => uri is { Scheme: "https" } && IsPostVideoAddress(uri, BlockFileStore);

    private async Task<Dictionary<string, object>> ReadBlockFileApi(string path, CancellationToken token)
    {
        using var response = await GetFollowing(new Uri(BlockFileOrigin, path), token, (request, address) =>
        {
            if (!IsBlockFileDelivery(address) || address.Host != BlockFileOrigin.Host)
                throw new InvalidDataException("The BlockFileStore API redirected outside its service.");
            request.Headers.Accept.ParseAdd("application/json");
        });
        if (!response.IsSuccessStatusCode) return null;
        string json = await ReadText(response.Content, token);
        return json.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Map(Parse(json), "result") : null;
    }

    private async Task<Package> DiscoverBlockFile(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, BlockFileStore)) return null;
        if (BlockFileId(source) is { } id)
        {
            var info = await ReadBlockFileApi("api/file/get-public-file?fileId=" + id, token);
            if (MakeBlockFile(info, id, "") is not { } file) return null;
            var package = new Package { Source = source, Destination = destination, Name = file.Name };
            package.Files.Add(file);
            return package;
        }
        if (!source.AbsolutePath.StartsWith("/folder/", StringComparison.OrdinalIgnoreCase)) return null;
        string root = source.Segments.Last().Trim('/');
        if (!IsBlockFileId(root)) return null;

        var folder = new Package { Source = source, Destination = destination, Name = root };
        var pending = new Queue<(string Id, string Path)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Enqueue((root, ""));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var current = pending.Dequeue();
            if (!seen.Add(current.Id)) continue;
            var metadata = await ReadBlockFileApi($"api/folder/get-public-folder?folderId={current.Id}&originalFolderId={root}", token);
            if (metadata == null)
            {
                if (current.Id == root) return null;
                throw new IOException("BlockFileStore did not return a subfolder from the public share.");
            }
            string name = FileNames.Safe(Get(Map(metadata, "detail"), "name") ?? current.Id);
            string path = current.Id == root ? "" : Path.Combine(current.Path, name);
            if (current.Id == root) folder.Name = name;
            foreach (var item in ArdObjects(metadata, "items"))
            {
                string itemId = Get(item, "id");
                if (!IsBlockFileId(itemId)) continue;
                if (ArdFlag(item, "isFolder"))
                {
                    pending.Enqueue((itemId, path));
                }
                else if (MakeBlockFile(item, itemId, path) is { } file)
                {
                    if (!paths.Add(Path.Combine(path, file.Name)))
                    {
                        string extension = FileNames.Extension(file.Name);
                        string basename = file.Name.Substring(0, file.Name.Length - extension.Length);
                        for (int index = 2; !paths.Add(Path.Combine(path, file.Name = $"{basename} ({index}){extension}")); index++) { }
                    }
                    folder.Files.Add(file);
                }
            }
        }
        return folder.Files.Count > 0 ? folder : null;
    }

    private static DownloadFile MakeBlockFile(Dictionary<string, object> data, string id, string folder)
    {
        string name = Get(data, "name");
        if (string.IsNullOrWhiteSpace(name)) return null;
        string safe = FileNames.Safe(name);
        return new DownloadFile
        {
            Url = new Uri(BlockFileOrigin, "down/" + id), Name = safe, Size = Number(data, "size"),
            RelativeFolder = folder, Category = FileNames.Category(safe)
        };
    }

    private async Task<DownloadFile> ResolveQueuedBlockFile(DownloadFile file, Uri source, CancellationToken token)
    {
        string id = BlockFileId(file.Url);
        string sourceId = BlockFileId(source);
        if (id == null && IsBlockFileDelivery(file.Url)) id = sourceId;
        if (id == null || sourceId != null && !id.Equals(sourceId, StringComparison.OrdinalIgnoreCase)) return null;

        var metadata = await ReadBlockFileApi("api/file/get-public-file?fileId=" + id, token);
        if (Get(metadata, "id") is { } currentId && !id.Equals(currentId, StringComparison.OrdinalIgnoreCase)) return null;
        var replacement = RestoreIdentifiedQueuedFile(file, MakeBlockFile(metadata, id, file.RelativeFolder), ReadQueuedChecksum(file));
        if (replacement != null) replacement.Name = file.Name;
        return replacement;
    }

    private async Task<HttpResponseMessage> OpenBlockFile(DownloadFile file, string id, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var info = await ReadBlockFileApi("api/file/get-public-file?fileId=" + id, token);
        if (file.Size is long length && Number(info, "size") is long current && length != current ||
            !Uri.TryCreate(Get(info, "url"), UriKind.Absolute, out var address) || !IsBlockFileDelivery(address))
            throw new IOException("BlockFileStore did not provide a matching downloadable file.");
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsBlockFileDelivery(target)) throw new InvalidDataException("The file redirected outside BlockFileStore.");
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("BlockFileStore returned a page instead of the file.");
        }
        return response;
    }
}
