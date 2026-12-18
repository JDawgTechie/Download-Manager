using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed class MegaPublicLink
{
    public string Handle { get; }
    public string FolderHandle { get; }
    public byte[] Key { get; }
    public byte[] Nonce { get; }
    public byte[] ExpectedMac { get; }
    public string TransferTag { get; }

    private MegaPublicLink(string handle, byte[] linkKey, string folderHandle = null)
    {
        Handle = handle;
        FolderHandle = folderHandle;
        Key = Enumerable.Range(0, 16).Select(index => (byte)(linkKey[index] ^ linkKey[index + 16])).ToArray();
        Nonce = linkKey.Skip(16).Take(8).ToArray();
        ExpectedMac = linkKey.Skip(24).Take(8).ToArray();
        using var sha256 = SHA256.Create();
        TransferTag = "\"mega-" + Discovery.Hex(sha256.ComputeHash(Encoding.ASCII.GetBytes(folderHandle + handle).Concat(linkKey).ToArray())) + "\"";
    }

    internal static MegaPublicLink Parse(Uri address)
    {
        if (!IsShareSite(address)) return null;

        var link = Regex.Match(LinkRoute(address),
            @"\A/(?:(?:file|embed)/!?(?<id>[A-Za-z0-9_-]{8})/?[#!]|#!(?<id>[A-Za-z0-9_-]{8})!)(?<key>[A-Za-z0-9_-]{43})\z",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        byte[] key = link.Success ? Decode(link.Groups["key"].Value) : null;
        return key?.Length == 32 ? new MegaPublicLink(link.Groups["id"].Value, key) : null;
    }

    internal static bool IsShareSite(Uri address) =>
        address is { IsAbsoluteUri: true } && address.Scheme is ("http" or "https") &&
        address.IsDefaultPort && address.UserInfo.Length == 0 &&
        address.Host is ("mega.nz" or "www.mega.nz" or "mega.co.nz" or "www.mega.co.nz");

    internal static bool IsHandle(string value) =>
        value != null && Regex.IsMatch(value, @"\A[A-Za-z0-9_-]{8}\z", RegexOptions.CultureInvariant);

    internal static string LinkRoute(Uri address) => (address.AbsolutePath + address.Fragment)
        .Replace("%23", "#")
        .Replace("%21", "!");

    internal static MegaPublicLink FromExternalKey(string identity, byte[] key, string folderHandle = null) =>
        new(identity, key, folderHandle);

    internal static MegaPublicLink FromQueuedFile(DownloadFile file)
    {
        if (file.CloudShareFile is { Provider: Discovery.Mega } accountFile)
        {
            byte[] privateKey = Decode(SavedAccount.ReadProtectedValue(accountFile.MegaProtectedNodeKey));
            try
            {
                return IsHandle(accountFile.Identity) && privateKey?.Length == 32 &&
                    (accountFile.MegaFolderHandle == null || IsHandle(accountFile.MegaFolderHandle))
                    ? new MegaPublicLink(accountFile.Identity, privateKey, accountFile.MegaFolderHandle) : null;
            }
            finally
            {
                if (privateKey != null) Array.Clear(privateKey, 0, privateKey.Length);
            }
        }
        if (file.MegaFolderEntry is not { } entry) return Parse(file.Url);
        if (!IsHandle(entry.FolderHandle) || !IsHandle(entry.FileHandle)) return null;
        byte[] key = Decode(entry.FileKey);
        return key?.Length == 32 ? new MegaPublicLink(entry.FileHandle, key, entry.FolderHandle) : null;
    }

    internal static byte[] Decode(string input)
    {
        if (string.IsNullOrEmpty(input)) return null;
        string value = input.Replace('-', '+').Replace('_', '/');
        try { return Convert.FromBase64String(value.PadRight((value.Length + 3) / 4 * 4, '=')); }
        catch (FormatException) { return null; }
    }

    internal static string Encode(byte[] key) =>
        Convert.ToBase64String(key).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal string ReadAttributes(string encoded) => ReadAttributes(encoded, Key);

    internal static string ReadAttributes(string encoded, byte[] key)
    {
        byte[] encrypted = Decode(encoded);
        if (encrypted == null || encrypted.Length % 16 != 0)
            throw new InvalidDataException("MEGA returned invalid file attributes.");
        using var aes = Aes.Create();
        aes.Padding = PaddingMode.None;
        using var decrypt = aes.CreateDecryptor(key, new byte[16]);
        byte[] decoded = decrypt.TransformFinalBlock(encrypted, 0, encrypted.Length);
        string text = new UTF8Encoding(false, true).GetString(decoded).TrimEnd('\0');
        if (!text.StartsWith("MEGA{", StringComparison.Ordinal))
            throw new InvalidDataException("The MEGA link could not decrypt the file attributes.");
        return text.Substring(4);
    }
}
