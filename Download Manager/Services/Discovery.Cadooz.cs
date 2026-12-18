using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Cadooz = "cadooz.com";
    private static readonly Regex VoucherKey = new(@"\A[a-zA-Z0-9]{20}\z", RegexOptions.CultureInvariant);
    private static readonly Regex VoucherCodeMarkup = new(@"\bclass\s*=\s*[""'][^""']*\becard-data-code\b",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsCadoozVoucher(Uri source)
    {
        if (!IsPostVideoAddress(source, Cadooz) || source.Host != "ecard.cadooz.com") return false;
        string parameter = source.AbsolutePath switch
        {
            "/frontend/ecard.do" => "id",
            "/frontend/barcode.do" => "hndshk",
            _ => null
        };
        return parameter != null && HttpUtility.ParseQueryString(source.Query)[parameter] is { } key && VoucherKey.IsMatch(key);
    }

    private static bool IsCadoozDelivery(Uri address) => address is { Scheme: "https" } && IsPostVideoAddress(address, Cadooz);

    private Task<HttpResponseMessage> ReadCadooz(Uri address, CancellationToken token, Action<HttpRequestMessage, Uri> range = null) =>
        GetFollowing(address, token, (request, target) =>
        {
            if (!IsCadoozDelivery(target)) throw new InvalidDataException("The voucher redirected outside Cadooz.");
            range?.Invoke(request, target);
        });

    private async Task<Package> DiscoverCadooz(Uri source, string destination, CancellationToken token)
    {
        if (!IsCadoozVoucher(source)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var response = await ReadCadooz(address, token);
        if (!response.IsSuccessStatusCode) return null;
        var package = new Package { Source = address, Destination = destination, Name = "Cadooz voucher" };
        string media = response.Content.Headers.ContentType?.MediaType;
        if (media == "application/pdf")
        {
            AddDirect(package, address, "Cadooz voucher.pdf", response.Content.Headers.ContentLength);
            return package;
        }
        if (media != "text/html") return null;
        string html = await ReadText(response.Content, token);
        var page = response.RequestMessage.RequestUri;
        var seen = new HashSet<Uri>();
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string attributes = anchor.Groups["attributes"].Value;
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
            string description = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "title"));
            if (!Uri.TryCreate(page, href, out var file) || !IsCadoozDelivery(file) || file == page ||
                !(description.IndexOf("PDF", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    file.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
                    IsCadoozVoucher(file) && file.AbsolutePath == "/frontend/barcode.do") || !seen.Add(file)) continue;
            string name = package.Files.Count == 0 ? "Cadooz voucher.pdf" : $"Cadooz voucher ({package.Files.Count + 1}).pdf";
            AddDirect(package, file, name, null);
        }
        if (package.Files.Count == 0 && VoucherCodeMarkup.IsMatch(html))
            AddDirect(package, address, "Cadooz voucher.html", null);
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenCadooz(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await ReadCadooz(file.Url, token, range);
        string expected = FileNames.Extension(file.Name).Equals(".html", StringComparison.OrdinalIgnoreCase) ? "text/html" : "application/pdf";
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType != expected)
        {
            using (response) throw new IOException("Cadooz no longer returned the saved voucher.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedCadooz(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        var original = IsCadoozVoucher(saved.Url) ? saved.Url :
            IsCadoozDelivery(saved.Url) && IsCadoozVoucher(source) ? source : null;
        if (original == null || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var package = await DiscoverCadooz(original, destination, token);
        string extension = FileNames.Extension(saved.Name);
        var candidates = package?.Files.Where(file =>
            FileNames.Extension(file.Name).Equals(extension, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates is not { Length: > 0 }) return null;
        var candidate = candidates.FirstOrDefault(file => file.Url == saved.Url);
        if (candidate == null && candidates.Length == 1) candidate = candidates[0];
        if (candidate == null) return null;

        using var response = await OpenCadooz(candidate, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        var headers = response.Content.Headers;
        long? size = response.StatusCode switch
        {
            HttpStatusCode.PartialContent when headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
            HttpStatusCode.OK => headers.ContentLength,
            _ => null
        };
        if (size != saved.Size || headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))) return null;
        candidate.Size = size;
        candidate.Name = saved.Name;
        candidate.Checksum = ReadQueuedChecksum(saved);
        return candidate;
    }
}
