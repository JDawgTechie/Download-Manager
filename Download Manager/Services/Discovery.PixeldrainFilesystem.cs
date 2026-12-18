using System.Collections;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static string PixeldrainFilesystemPath(Uri source)
    {
        string path = source.AbsolutePath;
        string prefix;
        if (path.StartsWith("/d/", StringComparison.Ordinal) && source.Query.Length == 0)
            prefix = "/d/";
        else if (path.StartsWith("/api/filesystem/", StringComparison.Ordinal) && source.Query is "" or "?attach")
            prefix = "/api/filesystem/";
        else
            return null;

        string[] segments = path.Substring(prefix.Length).TrimEnd('/').Split('/');
        string bucket = segments[0];
        if (bucket != "me" && !IsPixeldrainId(bucket)) return null;
        for (int index = 1; index < segments.Length; index++)
        {
            string name = Uri.UnescapeDataString(segments[index]);
            if (!IsPixeldrainNodeName(name)) return null;
            segments[index] = Uri.EscapeDataString(name);
        }
        return "filesystem/" + string.Join("/", segments);
    }

    private static bool IsPersonalPixeldrainPath(string resource) =>
        resource == "filesystem/me" || resource.StartsWith("filesystem/me/", StringComparison.Ordinal);

    private async Task<DownloadFile> ResolveQueuedPixeldrainNode(DownloadFile file, string destination, SavedAccount account,
        string resource, string checksum, CancellationToken token)
    {
        bool personal = IsPersonalPixeldrainPath(resource);
        if (personal && (account?.Provider != Pixeldrain || checksum?.Length != 64)) return null;

        var stat = await GetPixeldrainJson(resource + "?stat", account, token);
        var node = PixeldrainStatNode(stat);
        if (node == null) return null;
        int nameOffset = resource.LastIndexOf('/');
        if (nameOffset > "filesystem".Length &&
            !string.Equals(Get(node, "name"), Uri.UnescapeDataString(resource.Substring(nameOffset + 1)), StringComparison.Ordinal))
            return null;

        var package = new Package { Source = file.Url, Destination = destination, Account = account };
        if (!AddPixeldrainNode(package, node, resource, file.RelativeFolder)) return null;
        var candidate = package.Files[0];
        if (personal && !string.Equals(checksum, candidate.Checksum, StringComparison.OrdinalIgnoreCase)) return null;
        candidate.RequiresAccount = personal || file.RequiresAccount;
        return RestoreIdentifiedQueuedFile(file, candidate, checksum);
    }

    private static Dictionary<string, object> PixeldrainStatNode(Dictionary<string, object> stat) =>
        stat.TryGetValue("path", out object path) && path is IList { Count: > 0 } nodes
            ? nodes[nodes.Count - 1] as Dictionary<string, object> : null;

    private async Task<Package> DiscoverPixeldrainFilesystem(Uri source, string destination, SavedAccount account,
        string root, CancellationToken token)
    {
        var package = new Package { Source = source, Destination = destination, Account = account };
        var pending = new Stack<(string Resource, string Folder)>();
        pending.Push((root, null));
        while (pending.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            var (resource, folder) = pending.Pop();
            var stat = await GetPixeldrainJson(resource + "?stat", account, token);
            var node = PixeldrainStatNode(stat);
            if (node == null) return null;
            package.Name ??= Get(node, "name") ?? source.Host;
            if (Get(node, "type") == "file")
            {
                if (!AddPixeldrainNode(package, node, resource, folder)) return null;
                continue;
            }

            if (Get(node, "type") != "dir" || !stat.TryGetValue("children", out object entries) || entries is not IList children)
                return null;
            var childrenSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object child in children)
            {
                if (child is not Dictionary<string, object> entry) return null;
                string name = Get(entry, "name");
                if (!IsPixeldrainNodeName(name) || !childrenSeen.Add(FileNames.Safe(name))) return null;
                string childResource = resource + "/" + Uri.EscapeDataString(name);
                if (Get(entry, "type") == "dir")
                    pending.Push((childResource, Path.Combine(folder ?? "", FileNames.Safe(name))));
                else if (!AddPixeldrainNode(package, entry, childResource, folder))
                    return null;
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static bool IsPixeldrainNodeName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") && !name.Contains('/') && !name.Contains('\\');

    private static bool AddPixeldrainNode(Package package, Dictionary<string, object> node, string resource, string folder)
    {
        string name = Get(node, "name");
        if (Get(node, "type") != "file" || !IsPixeldrainNodeName(name) || !string.IsNullOrEmpty(Get(node, "abuse_type")))
            return false;
        string hash = Get(node, "sha256_sum");
        package.Files.Add(new DownloadFile
        {
            Name = name, Url = new Uri(PixeldrainOrigin, resource + "?attach"), RelativeFolder = folder,
            Category = FileNames.Category(name), Size = Number(node, "file_size"),
            Checksum = hash?.Length == 64 && hash.All(Uri.IsHexDigit) ? hash : null,
            RequiresAccount = IsPersonalPixeldrainPath(resource),
            PixeldrainAccountName = package.Account?.Provider == Pixeldrain ? package.Account.Name : null
        });
        return true;
    }
}
