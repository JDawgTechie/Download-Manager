using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex MegaEncodedLink = new(@"\Amega://(?<folder>f)?enc(?<version>[0-9]*)\?(?<payload>[A-Za-z0-9_-]{1,8192})\z", RegexOptions.IgnoreCase);
    private static readonly Regex MegaDecodedFile = new(@"\A![a-zA-Z0-9_-]{8}![a-zA-Z0-9_-]{43}\z");
    private static readonly Regex MegaDecodedFolder = new(@"\A![a-zA-Z0-9_-]{8}![a-zA-Z0-9_-]{22}(?:[!?][a-zA-Z0-9_-]{8})?\z");

    internal static bool TryDecodeMegaLink(string value, out Uri address)
    {
        address = null;
        var match = MegaEncodedLink.Match(value ?? "");
        if (!match.Success) return false;
        byte[] encrypted = MegaPublicLink.Decode(match.Groups["payload"].Value);
        if (encrypted == null || encrypted.Length == 0 || encrypted.Length % 16 != 0) return false;
        byte[] key = ReadMegaEncodingBytes(match.Groups["version"].Value == "2"
            ? "ed1f4c200b35139806b260563b3d3876f011b4750f3a1a4a5efd0bbe67554b44"
            : "6b316f36416c2d316b7a3f217a30357958585858585858585858585858585858");
        byte[] iv = ReadMegaEncodingBytes("79f10a01844a0b27ff5b2d4e0ed3163e");
        try
        {
            using var cipher = Aes.Create();
            using var decoder = cipher.CreateDecryptor(key, iv);
            var bytes = decoder.TransformFinalBlock(encrypted, 0, encrypted.Length);
            string target = new UTF8Encoding(false, true).GetString(bytes);
            bool folder = match.Groups["folder"].Success;
            if (!(folder ? MegaDecodedFolder : MegaDecodedFile).IsMatch(target)) return false;
            address = new Uri("https://mega.nz/#" + (folder ? "F" : "") + target);
            return true;
        }
        catch (Exception error) when (error is CryptographicException or DecoderFallbackException)
        {
            return false;
        }
    }

    private static byte[] ReadMegaEncodingBytes(string encoded)
    {
        var data = new byte[encoded.Length / 2];
        for (int index = 0; index < data.Length; index++) data[index] = Convert.ToByte(encoded.Substring(index * 2, 2), 16);
        return data;
    }
}