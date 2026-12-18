using System.IO;
using System.Security.Cryptography;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static bool IsMegaAccountPage(Uri source)
    {
        if (!MegaPublicLink.IsShareSite(source) || source.Fragment.Length != 0) return false;
        string[] path = source.AbsolutePath.Trim('/').Split('/');
        return path[0] == "fm" && (path.Length == 1 ||
            path.Length == 2 && (path[1] == "shares" || MegaPublicLink.IsHandle(path[1])) ||
            path.Length == 3 && path[1] == "shares" && MegaPublicLink.IsHandle(path[2]));
    }

    private async Task<Package> DiscoverMegaAccountFiles(Uri source, string destination, SavedAccount account,
        CancellationToken token, string expectedUser = null)
    {
        var session = await GetMegaSession(account, null, token);
        if (expectedUser != null && session.User != expectedUser)
            throw new IOException("Select the MEGA account used to add this private file.");
        var loaded = await SendSignedMegaCommand(account, new { a = "f", c = 1, r = 1 }, null, token, session.User);
        var nodes = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        AddMegaFolderNodes(loaded, nodes, token);
        var roots = nodes.Values.Where(node => Number(node, "t") == 2).Take(2).ToArray();
        if (roots.Length != 1) throw new InvalidDataException("MEGA did not return the account's Cloud Drive.");
        string root = Get(roots[0], "h");
        string[] path = source.AbsolutePath.Trim('/').Split('/');
        bool sharesPage = path.Length > 1 && path[1] == "shares";
        bool listShares = sharesPage && path.Length == 2;
        string selected = path.Length > 1 && !listShares ? path[path.Length - 1] : root;
        var inbound = nodes.Values.Where(node => Number(node, "t") == 1 &&
            Number(node, "r") is >= 0 && MegaPublicLink.Decode(Get(node, "su"))?.Length == 8).ToArray();
        bool ownDrive = !sharesPage && IsWithinMegaFolder(nodes, root, selected);
        if (!nodes.TryGetValue(selected, out var selectedNode) || !ownDrive && !listShares &&
            !inbound.Any(share => IsWithinMegaFolder(nodes, Get(share, "h"), selected)))
            throw new IOException("The selected item is outside this MEGA account's Cloud Drive and incoming shares.");

        byte[] master = MegaPublicLink.Decode(SavedAccount.ReadProtectedValue(session.ProtectedMasterKey));
        if (master?.Length != 16) throw new InvalidDataException("MEGA did not provide a valid account key.");
        using var aes = CreateMegaAccountCipher();
        using var unwrap = aes.CreateDecryptor(master, null);
        Dictionary<string, byte[]> shareKeys;
        try
        {
            shareKeys = ownDrive ? new(StringComparer.Ordinal) : await ReadMegaInboundKeys(account, session.User, master, token);
        }
        finally { Array.Clear(master, 0, master.Length); }
        try
        {
            return BuildMegaAccountPackage(source, destination, account, session.User, nodes,
                listShares ? inbound : new[] { selectedNode }, listShares ? null : selected, root, unwrap, shareKeys, token);
        }
        finally
        {
            foreach (var key in shareKeys.Values) Array.Clear(key, 0, key.Length);
        }
    }

    private static Package BuildMegaAccountPackage(Uri source, string destination, SavedAccount account, string user,
        Dictionary<string, Dictionary<string, object>> nodes, IEnumerable<Dictionary<string, object>> entries,
        string selected, string root, ICryptoTransform unwrap, Dictionary<string, byte[]> shareKeys, CancellationToken token)
    {
        var package = new Package { Source = source, Destination = destination, Account = account,
            Name = selected == null ? "MEGA Incoming Shares" : null };
        var children = nodes.Values.ToLookup(node => Get(node, "p"), StringComparer.Ordinal);
        var pending = new Queue<(Dictionary<string, object> Node, string Folder)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in entries) pending.Enqueue((node, null));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (node, folder) = pending.Dequeue();
            string handle = Get(node, "h");
            if (!seen.Add(handle)) continue;
            long? type = Number(node, "t");
            if (handle == root)
            {
                package.Name = "MEGA Cloud Drive";
                foreach (var child in children[handle]) pending.Enqueue((child, folder));
                continue;
            }
            if (type is not (0 or 1)) continue;
            string name;
            byte[] key;
            try { (name, key) = ReadMegaAccountNode(node, type == 1, unwrap, user, nodes, shareKeys); }
            catch (InvalidDataException) when (handle != selected) { continue; }
            try
            {
                name = FileNames.Safe(name);
                package.Name ??= name;
                if (type == 1)
                {
                    string local = handle == selected ? folder : Path.Combine(folder ?? "", name);
                    foreach (var child in children[handle]) pending.Enqueue((child, local));
                }
                else if (Number(node, "s") is long size)
                {
                    package.Files.Add(new DownloadFile
                    {
                        Name = name, Url = new Uri("https://mega.nz/fm/" + handle), Size = size, Category = FileNames.Category(name),
                        RelativeFolder = folder, RequiresAccount = true, MegaPublicFile = true,
                        CloudShareFile = new CloudShareDownload(Mega, account.Name, handle)
                        {
                            MegaAccountUser = user,
                            MegaProtectedNodeKey = SavedAccount.ProtectValue(MegaPublicLink.Encode(key))
                        }
                    });
                }
            }
            finally { Array.Clear(key, 0, key.Length); }
        }
        if (package.Files.Count == 0) return null;
        package.SetAccountStatus(AccountState.Connected);
        return package;
    }

    private static (string Name, byte[] NodeKey) ReadMegaAccountNode(Dictionary<string, object> node, bool folder,
        ICryptoTransform unwrap, string user, Dictionary<string, Dictionary<string, object>> nodes, Dictionary<string, byte[]> shareKeys)
    {
        try { return ReadMegaNode(node, folder, unwrap, user); }
        catch (InvalidDataException) when (shareKeys.Count > 0) { }

        var ancestor = node;
        using var aes = CreateMegaAccountCipher();
        for (int depth = 0; ancestor != null && depth < nodes.Count; depth++)
        {
            string handle = Get(ancestor, "h");
            if (shareKeys.TryGetValue(handle, out var key))
            {
                using var shared = aes.CreateDecryptor(key, null);
                try { return ReadMegaNode(node, folder, shared, handle); }
                catch (InvalidDataException) { }
            }
            string parent = Get(ancestor, "p");
            ancestor = parent != null && nodes.TryGetValue(parent, out var entry) ? entry : null;
        }
        throw new InvalidDataException("The signed-in MEGA account could not decrypt this shared item.");
    }

    private async Task<Dictionary<string, byte[]>> ReadMegaInboundKeys(SavedAccount account, string user, byte[] master,
        CancellationToken token)
    {
        var response = await SendSignedMegaCommand(account, new { a = "uga", u = user, ua = "^!keys", v = 1 }, null, token, user);
        byte[] data = MegaPublicLink.Decode(Get(response, "av"));
        if (data is not { Length: > 30 } || data[0] != 20 || data[1] != 0)
            throw new InvalidDataException("MEGA did not return a supported account share-key container.");

        using var extract = new HMACSHA256(new byte[32]);
        byte[] derived = extract.ComputeHash(master);
        byte[] expanded = null;
        byte[] key = null;
        byte[] plaintext = null;
        try
        {
            using var expand = new HMACSHA256(derived);
            expanded = expand.ComputeHash(new byte[] { 1, 1 });
            key = expanded.Take(16).ToArray();
            plaintext = DecryptMegaAesGcm(key, data.Skip(2).Take(12).ToArray(),
                data.Skip(14).Take(data.Length - 30).ToArray(), data.Skip(data.Length - 16).ToArray());
            return ParseMegaInboundKeys(plaintext, user, token);
        }
        finally
        {
            Array.Clear(derived, 0, derived.Length);
            if (expanded != null) Array.Clear(expanded, 0, expanded.Length);
            if (key != null) Array.Clear(key, 0, key.Length);
            if (plaintext != null) Array.Clear(plaintext, 0, plaintext.Length);
        }
    }

    private static Dictionary<string, byte[]> ParseMegaInboundKeys(byte[] records, string user, CancellationToken token)
    {
        bool validIdentity = false;
        int shareStart = -1;
        int shareLength = 0;
        byte[] identity = MegaPublicLink.Decode(user);
        for (int offset = 0; offset < records.Length;)
        {
            token.ThrowIfCancellationRequested();
            if (records.Length - offset < 4) throw new InvalidDataException("The MEGA share-key record is truncated.");
            int length = (records[offset + 1] << 16) | (records[offset + 2] << 8) | records[offset + 3];
            int start = offset + 4;
            if (length > records.Length - start) throw new InvalidDataException("The MEGA share-key record exceeds the container.");
            if (records[offset] == 3)
                validIdentity = length == 8 && identity?.Length == 8 && MegaFixedTimeEquals(identity, records, start);
            if (records[offset] == 48)
            {
                if (shareStart >= 0 || length % 23 != 0) throw new InvalidDataException("The MEGA share-key list is invalid.");
                shareStart = start;
                shareLength = length;
            }
            offset = start + length;
        }
        if (!validIdentity) throw new InvalidDataException("The MEGA share keys belong to a different account.");
        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            for (int offset = shareStart; offset < shareStart + shareLength; offset += 23)
            {
                string handle = MegaPublicLink.Encode(records.Skip(offset).Take(6).ToArray());
                if (keys.ContainsKey(handle)) throw new InvalidDataException("MEGA returned a duplicate share key.");
                var key = new byte[16];
                Buffer.BlockCopy(records, offset + 6, key, 0, key.Length);
                keys.Add(handle, key);
            }
            return keys;
        }
        catch
        {
            foreach (var key in keys.Values) Array.Clear(key, 0, key.Length);
            throw;
        }
    }
}
