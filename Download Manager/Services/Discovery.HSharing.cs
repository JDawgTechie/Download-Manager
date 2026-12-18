using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex HexloadDelivery = new("""(?:start_worker|ldl\.ld)\(\s*["'](?<link>[a-zA-Z0-9+/=]{4,4096})["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<(Uri Url, string Name, long? Size)> ProbeHexloadDelivery(Uri page, string content,
        CookieContainer session, CancellationToken token)
    {
        string encoded = content.TrimStart().StartsWith("{", StringComparison.Ordinal) ?
            Get(Parse(content), "link") : HexloadDelivery.Match(content).Groups["link"].Value;
        if (string.IsNullOrEmpty(encoded) || encoded.Length > 4096) return default;
        string decoded;
        try { decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded)); }
        catch (FormatException) { return default; }
        if (!Uri.TryCreate(decoded, UriKind.Absolute, out var address) || address == page || !IsAnonymousDelivery(address, Hexload))
            return default;
        using var response = await OpenAnonymousShareResponse(address, Hexload, session, HttpMethod.Head, null, token);
        return HasAnonymousAttachment(response) ? AnonymousAttachment(response) : default;
    }
}
