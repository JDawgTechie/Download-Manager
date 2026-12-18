using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const int MegaLinkKeyOffset = 40;
    private const int MegaLinkTagSize = 32;
    private static readonly Regex MegaKeylessPath = new(
        @"\A/(?:(?:file|embed)/!?(?<file>[A-Za-z0-9_-]{8})/?|folder/(?<folder>[A-Za-z0-9_-]{8})/?|#F!(?<folder>[A-Za-z0-9_-]{8})!?|#!(?<file>[A-Za-z0-9_-]{8})!?)#?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private sealed record MegaLockedLink(string Handle, bool Folder, byte[] Envelope);
    internal Func<bool, CancellationToken, Task<string>> RequestMegaLinkSecret { get; set; }

    private static MegaLockedLink ReadMegaLockedLink(Uri source)
    {
        if (!MegaPublicLink.IsShareSite(source)) return null;
        string path = MegaPublicLink.LinkRoute(source);
        if (path.StartsWith("/#P!", StringComparison.Ordinal))
        {
            string encoded = path.Substring(4);
            byte[] envelope = encoded.Length is 118 or 139 ? MegaPublicLink.Decode(encoded) : null;
            if (envelope?.Length is not (88 or 104) || envelope[0] is not (1 or 2) || envelope[1] is not (0 or 1) ||
                envelope.Length != MegaLinkKeyOffset + (envelope[1] == 0 ? 16 : 32) + MegaLinkTagSize)
                throw new InvalidDataException("This MEGA password-protected link is invalid or uses an unsupported format.");
            return new MegaLockedLink(MegaPublicLink.Encode(envelope.Skip(2).Take(6).ToArray()), envelope[1] == 0, envelope);
        }

        var match = MegaKeylessPath.Match(path);
        if (!match.Success) return null;
        bool folder = match.Groups["folder"].Success;
        return new MegaLockedLink(match.Groups[folder ? "folder" : "file"].Value, folder, null);
    }

    private async Task<Package> DiscoverMegaLockedLink(Uri source, string destination, CancellationToken token)
    {
        var locked = ReadMegaLockedLink(source);
        if (locked == null) return null;
        bool passwordProtected = locked.Envelope != null;
        var prompt = RequestMegaLinkSecret;
        if (prompt == null) throw new IOException(passwordProtected ? "Enter the MEGA share password." : "Enter the MEGA link's decryption key.");
        string secret = await prompt(passwordProtected, token);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(secret)) throw new IOException("MEGA link entry was canceled.");
        byte[] key = passwordProtected ? await Task.Run(() => UnlockMegaEnvelope(locked, secret), token) :
            MegaPublicLink.Decode(secret.Trim().TrimStart('#'));
        try
        {
            if (key?.Length != (locked.Folder ? 16 : 32)) throw new InvalidDataException("The MEGA decryption key has an invalid length.");
            token.ThrowIfCancellationRequested();
            if (locked.Folder)
            {
                var folder = await DiscoverMegaFolderEntries(source, new MegaFolderLink(locked.Handle, key, "", ""), destination, token);
                if (folder == null) return null;
                foreach (var item in folder.Files)
                {
                    var entry = item.MegaFolderEntry;
                    item.CloudShareFile = new CloudShareDownload(Mega, null, entry.FileHandle)
                    { MegaFolderHandle = entry.FolderHandle, MegaProtectedNodeKey = SavedAccount.ProtectValue(entry.FileKey) };
                    item.MegaFolderEntry = null;
                }
                return folder;
            }

            var file = await ReadMegaFile(source, MegaPublicLink.FromExternalKey(locked.Handle, key), false, token);
            file.CloudShareFile = new CloudShareDownload(Mega, null, locked.Handle)
            { MegaProtectedNodeKey = SavedAccount.ProtectValue(MegaPublicLink.Encode(key)) };
            var package = new Package { Source = source, Name = file.Name, Destination = destination };
            package.Files.Add(file);
            return package;
        }
        finally { if (key != null) Array.Clear(key, 0, key.Length); }
    }

    private static byte[] UnlockMegaEnvelope(MegaLockedLink locked, string password)
    {
        byte[] envelope = locked.Envelope;
        int tagOffset = envelope.Length - MegaLinkTagSize;
        const int saltOffset = 8;
        using var kdf = new Rfc2898DeriveBytes(password, envelope.Skip(saltOffset).Take(MegaLinkKeyOffset - saltOffset).ToArray(),
            100000, HashAlgorithmName.SHA512);
        byte[] derived = kdf.GetBytes(64);
        byte[] macKey = derived.Skip(32).ToArray();
        try
        {
            using var mac = new HMACSHA256(envelope[0] == 1 ? envelope.Take(tagOffset).ToArray() : macKey);
            byte[] tag = envelope[0] == 1 ? mac.ComputeHash(macKey) : mac.ComputeHash(envelope, 0, tagOffset);
            if (!MegaFixedTimeEquals(tag, envelope, tagOffset))
                throw new InvalidDataException("The MEGA share password did not unlock this link.");
            byte[] key = new byte[tagOffset - MegaLinkKeyOffset];
            for (int index = 0; index < key.Length; index++) key[index] = (byte)(envelope[MegaLinkKeyOffset + index] ^ derived[index]);
            return key;
        }
        finally
        {
            Array.Clear(macKey, 0, macKey.Length);
            Array.Clear(derived, 0, derived.Length);
        }
    }

    private static bool MegaFixedTimeEquals(byte[] expected, byte[] actual, int offset = 0)
    {
        if (actual.Length - offset < expected.Length) return false;
        int difference = 0;
        for (int index = 0; index < expected.Length; index++) difference |= expected[index] ^ actual[offset + index];
        return difference == 0;
    }
}
