using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string DummyCnl = "dummycnl.jdownloader.org";
    private const string DummyDirect = "dummydirect.jdownloader.org";
    private static readonly Regex DwnldPath = new(@"\A/[a-f0-9]{1,128}/?\z", RegexOptions.CultureInvariant);

    private static bool IsLegacyLinkPacket(Uri source) => source is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(source) && source.Host is DummyCnl or DummyDirect;

    private async Task<IReadOnlyList<Package>> DiscoverLegacyLinkPacket(Uri source, string destination, CancellationToken token)
    {
        string encoded = source.Host == DummyCnl && source.Fragment.Length > 0 ? source.Fragment.Substring(1) : source.AbsolutePath.Trim('/');
        if (encoded.Length == 0 || encoded.Length > MaximumCnlPayload * 2 || encoded.Length % 2 != 0 || !encoded.All(Uri.IsHexDigit))
            throw new InvalidDataException("The saved link packet is invalid.");
        Dictionary<string, object> packet;
        try
        {
            byte[] bytes = new byte[encoded.Length / 2];
            for (int index = 0; index < bytes.Length; index++) bytes[index] = Convert.ToByte(encoded.Substring(index * 2, 2), 16);
            packet = Parse(new UTF8Encoding(false, true).GetString(bytes));
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException("The saved link packet is invalid.");
        }
        if (source.Host == DummyCnl)
        {
            string encrypted = Get(packet, "crypted");
            var links = DecodeCnlLinks(encrypted?.Trim().Replace(' ', '+'), Get(packet, "k"), Get(packet, "jk"));
            if (links.Length == 0) throw new InvalidDataException("The saved Click'n'Load packet requires a supported key and public file links.");
            return await DiscoverBundleTargets(links, destination, token);
        }

        if (!Uri.TryCreate(Get(packet, "url"), UriKind.Absolute, out var address) || !IsDebridPublicLink(address) || IsLegacyLinkPacket(address))
            throw new InvalidDataException("The saved direct link does not contain a public file address.");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string cookie = Get(packet, "cookies");
        string referer = Get(packet, "referer");
        if (cookie != null && !IsSupportedSavedHttpHeader("Cookie", cookie, allowCredentials: true) ||
            referer != null && !IsSupportedSavedHttpHeader("Referer", referer))
            throw new InvalidDataException("The saved direct link contains invalid headers.");
        if (cookie != null) headers["Cookie"] = cookie;
        if (referer != null) headers["Referer"] = referer;
        string method = Get(packet, "method")?.ToUpperInvariant();
        if (method is not (null or "GET" or "HEAD" or "POST"))
            throw new InvalidDataException("The saved direct link uses an unsupported request method.");
        string form = Get(packet, "postData") ?? (method == "POST" ? "" : null);
        if (form != null && !IsSavedHttpForm(form) || (form != null || headers.Count != 0) && address.Scheme != "https")
            throw new InvalidDataException("The saved direct link cannot submit its request securely.");
        string name = FileNames.Safe(Get(packet, "name") ?? Uri.UnescapeDataString(address.Segments.Last().Trim('/')));
        long? size = Number(packet, "size");
        var package = new Package { Source = address, Destination = destination, Name = name };
        package.Files.Add(new DownloadFile
        {
            Url = address, Name = name, Category = FileNames.Category(name), Size = size >= 0 ? size : null,
            Checksum = QueuedHexDigest(Get(packet, "sha256"), 64) ?? QueuedHexDigest(Get(packet, "sha1"), 40) ??
                QueuedHexDigest(Get(packet, "md5"), 32),
            ProtectedHttpHeaders = form != null || headers.Count != 0 ? ProtectSavedHttpRequest(address, headers, form) : null,
            HttpPolicy = form != null ? new SavedHttpPolicy(false, false, 0, UsePost: true, ProbeRanges: false) : null
        });
        return new[] { package };
    }

    private static bool IsDwnldLink(Uri source) => (IsPostVideoAddress(source, "d-ld.net") || IsPostVideoAddress(source, "dwnld.net")) &&
        DwnldPath.IsMatch(source.AbsolutePath);

    private async Task<Uri> ResolveDwnldLink(Uri source, CancellationToken token)
    {
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var visited = new HashSet<Uri>();
        while (IsDwnldLink(address) && visited.Count < 5 && visited.Add(address))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using var response = await SendForHeaders(request, token);
            Uri next = null;
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location != null)
                next = new Uri(address, response.Headers.Location);
            else if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html")
            {
                string html = await ReadText(response.Content, token);
                if (!ShareChallenge.IsMatch(html)) next = ReadLiteralRedirect(address, html);
            }
            address = next ?? throw new IOException("The short link did not return a destination.");
            if (!IsDebridPublicLink(address) || IsLegacyLinkPacket(address)) throw new InvalidDataException("The short link destination is invalid.");
            if (IsDwnldLink(address) && address.Scheme != "https")
                throw new InvalidDataException("The short link redirected to an insecure relay.");
        }
        if (IsDwnldLink(address)) throw new IOException("The short link redirected in a loop.");
        return address;
    }
}
