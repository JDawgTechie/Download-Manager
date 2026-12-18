using System.Text;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal static bool TryParseFlashGet(string input, out Uri address)
    {
        address = null;
        const string scheme = "flashget://";
        const string marker = "[FLASHGET]";
        if (input == null || !input.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) || input.Length > 32768) return false;
        string payload = input.Substring(scheme.Length).Split('&')[0];
        try
        {
            string decoded = new UTF8Encoding(false, true).GetString(DecodeBundleBase64(Uri.UnescapeDataString(payload))).Trim();
            if (decoded.StartsWith(marker, StringComparison.OrdinalIgnoreCase) && decoded.EndsWith(marker, StringComparison.OrdinalIgnoreCase) &&
                decoded.Length > marker.Length * 2)
                decoded = decoded.Substring(marker.Length, decoded.Length - marker.Length * 2);
            return Uri.TryCreate(decoded, UriKind.Absolute, out address) && IsDebridPublicLink(address);
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException)
        {
            return false;
        }
    }
}
