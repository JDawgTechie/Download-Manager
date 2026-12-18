using System.Collections;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private sealed record MegaFolderLink(string Handle, byte[] Key, string Selection, string SelectionType);
    private static readonly Regex MegaLegacyFolderFile = new(
        @"\A/#N!(?<file>[A-Za-z0-9_-]{8})!(?<key>[A-Za-z0-9_-]{43})=?[#!]{3}n=(?<folder>[A-Za-z0-9_-]{8})\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex MegaKeylessFolderSelection = new(
        @"\A/folder/(?<folder>[A-Za-z0-9_-]{8})/(?<type>file|folder)/(?<selection>[A-Za-z0-9_-]{8})/?\z",
        RegexOptions.CultureInvariant);

    private static MegaFolderFile ReadMegaLegacyFolderFile(Uri address)
    {
        if (!MegaPublicLink.IsShareSite(address)) return null;
        var match = MegaLegacyFolderFile.Match(MegaPublicLink.LinkRoute(address));
        return match.Success ? new MegaFolderFile(match.Groups["folder"].Value, match.Groups["file"].Value,
            match.Groups["key"].Value) : null;
    }

    private async Task<DownloadFile> ReadMegaSelectedFolderFile(Uri source, MegaFolderFile entry, CancellationToken token)
    {
        var key = MegaPublicLink.Decode(entry.FileKey);
        if (key?.Length != 32) return null;
        var file = await ReadMegaFile(source, MegaPublicLink.FromExternalKey(entry.FileHandle, key, entry.FolderHandle), false, token);
        file.MegaFolderEntry = entry;
        return file;
    }

    private static MegaFolderLink ReadMegaFolderLink(Uri address)
    {
        if (!MegaPublicLink.IsShareSite(address)) return null;
        string value = MegaPublicLink.LinkRoute(address);
        var match = Regex.Match(value,
            @"\A/folder/(?<id>[A-Za-z0-9_-]{8})/?#(?<key>[A-Za-z0-9_-]{22})(?:/(?<type>file|folder)/(?<selection>[A-Za-z0-9_-]{8}))?\z",
            RegexOptions.CultureInvariant);
        if (!match.Success)
            match = Regex.Match(value, @"\A/#F!(?<id>[A-Za-z0-9_-]{8})!(?<key>[A-Za-z0-9_-]{22})(?:!(?<selection>[A-Za-z0-9_-]{8}))?\z",
                RegexOptions.CultureInvariant);
        if (!match.Success)
            match = Regex.Match(value, @"\A/#N!(?<selection>[A-Za-z0-9_-]{8})!(?<key>[A-Za-z0-9_-]{22})={0,2}[#!]{3}n=(?<id>[A-Za-z0-9_-]{8})\z",
                RegexOptions.CultureInvariant);
        byte[] key = match.Success ? MegaPublicLink.Decode(match.Groups["key"].Value) : null;
        return key?.Length == 16 ? new MegaFolderLink(match.Groups["id"].Value, key,
            match.Groups["selection"].Value, match.Groups["type"].Value) : null;
    }

    private async Task<Package> DiscoverMegaFolder(Uri source, string destination, CancellationToken token)
    {
        if (ReadMegaLegacyFolderFile(source) is { } legacy)
        {
            var file = await ReadMegaSelectedFolderFile(source, legacy, token);
            if (file == null) return null;
            var package = new Package { Source = source, Destination = destination, Name = file.Name };
            package.Files.Add(file);
            return package;
        }
        var share = ReadMegaFolderLink(source);
        return share == null ? null : await DiscoverMegaFolderEntries(source, share, destination, token);
    }

    private async Task<Package> DiscoverMegaFolderEntries(Uri source, MegaFolderLink share, string destination, CancellationToken token)
    {
        var nodes = await ReadMegaFolderNodes(share.Handle, token);
        var roots = nodes.Values.Where(node => !nodes.ContainsKey(Get(node, "p") ?? "")).ToArray();
        if (roots.Length != 1 || Number(roots[0], "t") != 1)
            throw new InvalidDataException("MEGA did not return a complete shared folder tree.");

        string root = Get(roots[0], "h");
        string selected = share.Selection.Length == 0 ? root : share.Selection;
        if (!nodes.TryGetValue(selected, out var selectedNode) || !IsWithinMegaFolder(nodes, root, selected) ||
            share.SelectionType == "file" && Number(selectedNode, "t") != 0 ||
            share.SelectionType == "folder" && Number(selectedNode, "t") != 1)
            throw new InvalidDataException("The selected MEGA item is outside the shared folder.");

        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var unwrap = aes.CreateDecryptor(share.Key, null);
        var children = nodes.Values.ToLookup(node => Get(node, "p"), StringComparer.Ordinal);
        var package = new Package { Source = source, Destination = destination };
        var pending = new Queue<(Dictionary<string, object> Node, string Path)>();
        pending.Enqueue((selectedNode, null));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (node, path) = pending.Dequeue();
            string handle = Get(node, "h");
            bool folder = Number(node, "t") == 1;
            var (name, fileKey) = ReadMegaNode(node, folder, unwrap);
            package.Name ??= name;
            if (folder)
            {
                string directory = handle == selected ? null : Path.Combine(path ?? "", FileNames.Safe(name));
                foreach (var child in children[handle]) pending.Enqueue((child, directory));
            }
            else
            {
                if (Number(node, "t") != 0 || Number(node, "s") is not long size)
                    throw new InvalidDataException("MEGA returned an incomplete shared file.");
                package.Files.Add(new DownloadFile
                {
                    Name = name, Url = source, Category = FileNames.Category(name), Size = size, RelativeFolder = path,
                    MegaPublicFile = true, MegaFolderEntry = new MegaFolderFile(share.Handle, handle, MegaPublicLink.Encode(fileKey))
                });
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static bool IsWithinMegaFolder(Dictionary<string, Dictionary<string, object>> nodes, string root, string handle)
    {
        for (int depth = 0; depth < nodes.Count && handle != null; depth++)
        {
            if (handle == root) return true;
            if (!nodes.TryGetValue(handle, out var node)) return false;
            handle = Get(node, "p");
        }
        return false;
    }

    private static (string Name, byte[] NodeKey) ReadMegaNode(Dictionary<string, object> node, bool folder,
        ICryptoTransform unwrap, string owner = null)
    {
        string attributes = Get(node, "a");
        string keys = Get(node, "k");
        foreach (string assignment in keys?.Split('/') ?? Array.Empty<string>())
        {
            int separator = assignment.IndexOf(':');
            if (owner != null && (separator < 0 || assignment.Substring(0, separator) != owner)) continue;
            var encoded = assignment.Substring(separator + 1);
            byte[] ciphertext = MegaPublicLink.Decode(encoded);
            if (ciphertext?.Length != (folder ? 16 : 32)) continue;

            var nodeKey = new byte[ciphertext.Length];
            unwrap.TransformBlock(ciphertext, 0, ciphertext.Length, nodeKey, 0);
            byte[] key = folder ? nodeKey : Enumerable.Range(0, 16)
                .Select(index => (byte)(nodeKey[index] ^ nodeKey[index + 16])).ToArray();
            try
            {
                string name = Get(Parse(MegaPublicLink.ReadAttributes(attributes, key)), "n");
                if (IsMegaNodeName(name)) return (name, nodeKey);
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException or CryptographicException) { }
        }
        throw new InvalidDataException("The MEGA folder key could not decrypt a shared item.");
    }

    private async Task<Dictionary<string, Dictionary<string, object>>> ReadMegaFolderNodes(string handle, CancellationToken token)
    {
        var response = await SendMegaCommand(new { a = "f", c = 1, r = 1, ca = 1 }, handle, token);
        var nodes = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        AddMegaFolderNodes(response, nodes, token);
        if (response.TryGetValue("a", out object initialActions) && initialActions is IList initial)
            ApplyMegaFolderActions(initial, nodes, token);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        while (Get(response, "sn") is { Length: > 0 } cursor)
        {
            token.ThrowIfCancellationRequested();
            if (!cursors.Add(cursor)) throw new InvalidDataException("MEGA repeated a folder listing cursor.");
            string query = "&n=" + handle + "&sn=" + Uri.EscapeDataString(cursor);
            response = await PostMega("sc", query, "", token) as Dictionary<string, object>
                ?? throw new InvalidDataException("MEGA did not return the next folder page.");
            if (!response.TryGetValue("a", out object actions) || actions is not IList items || items.Count == 0) break;
            ApplyMegaFolderActions(items, nodes, token);
        }
        return nodes;
    }

    private static void AddMegaFolderNodes(Dictionary<string, object> page,
        Dictionary<string, Dictionary<string, object>> nodes, CancellationToken token)
    {
        if (page?.TryGetValue("f", out object files) != true || files is not IList items) return;
        foreach (object item in items)
        {
            token.ThrowIfCancellationRequested();
            var node = item as Dictionary<string, object>;
            string handle = Get(node, "h");
            if (!MegaPublicLink.IsHandle(handle)) throw new InvalidDataException("MEGA returned an invalid folder entry.");
            nodes[handle] = node;
        }
    }

    private static void ApplyMegaFolderActions(IList actions, Dictionary<string, Dictionary<string, object>> nodes,
        CancellationToken token)
    {
        foreach (object action in actions)
        {
            token.ThrowIfCancellationRequested();
            var item = action as Dictionary<string, object>;
            string handle = Get(item, "n");
            switch (Get(item, "a"))
            {
                case "t":
                    AddMegaFolderNodes(Map(item, "t"), nodes, token);
                    break;
                case "d" when handle != null:
                    var children = nodes.Values.ToLookup(node => Get(node, "p"), StringComparer.Ordinal);
                    var pending = new Queue<string>();
                    pending.Enqueue(handle);
                    while (pending.Count > 0)
                    {
                        string removed = pending.Dequeue();
                        if (nodes.Remove(removed))
                            foreach (var child in children[removed]) pending.Enqueue(Get(child, "h"));
                    }
                    break;
                case "u" when handle != null && Get(item, "at") is { } attributes && nodes.TryGetValue(handle, out var node):
                    node["a"] = attributes;
                    break;
            }
        }
    }
}
