using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string BoxCa = "boxca.com";
    private static readonly Uri BoxCaOrigin = new("https://www.boxca.com/");
    private static readonly Regex BoxCaShare = new(
        @"\A/(?<id>[a-zA-Z0-9]{12})(?:/[^/]+)?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex BoxCaTitle = new(
        """<td\b[^>]*\bclass\s*=\s*["'][^"']*\bdetail-name\b[^"']*["'][^>]*>\s*<a\b[^>]*>(?<title>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string BoxCaId(Uri address) =>
        IsPostVideoAddress(address, BoxCa) ? BoxCaShare.Match(address.AbsolutePath).Groups["id"].Value : "";

    private async Task<Package> DiscoverBoxCa(Uri source, string destination, CancellationToken token)
    {
        string id = BoxCaId(source);
        if (id.Length == 0) return null;
        var share = new Uri(BoxCaOrigin, id);
        var (_, html) = await ReadPublicVideoPost(share, BoxCa, token);
        if (html == null) return null;
        string title = WebUtility.HtmlDecode(BoxCaTitle.Match(html).Groups["title"].Value).Trim();
        if (title.Length == 0) return null;
        string name = FileNames.Safe(title);
        var package = new Package { Source = share, Name = name, Destination = destination };
        package.Files.Add(new DownloadFile
        {
            Url = share, Name = name, Category = FileNames.Category(name),
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
        });
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedBoxCa(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        var share = BoxCaId(file.Url).Length > 0 ? file.Url :
            IsPostVideoAddress(file.Url, BoxCa) && BoxCaId(source).Length > 0 ? source : null;
        if (share == null) return null;
        var package = await DiscoverBoxCa(share, destination, token);
        var replacement = package?.Files.SingleOrDefault();
        if (replacement == null || !string.Equals(replacement.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
        replacement.Size = file.Size;
        replacement.HasEstimatedSize = file.HasEstimatedSize;
        replacement.Checksum = ReadQueuedChecksum(file);
        return replacement;
    }

    private async Task<HttpResponseMessage> OpenBoxCa(DownloadFile file, string id, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var cookies = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(BoxCaOrigin, new Uri(BoxCaOrigin, id), cookies, token, siteName: BoxCa);
        string title = WebUtility.HtmlDecode(BoxCaTitle.Match(html).Groups["title"].Value).Trim();
        string csrf = cookies.GetCookies(BoxCaOrigin)["csrftoken"]?.Value;
        if (title.Length == 0 || !string.Equals(FileNames.Safe(title), file.Name, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(csrf)) throw new IOException("BoxCa did not return the saved file and a download session.");

        string downloadId = Guid.NewGuid().ToString("N").Substring(0, 12);
        var endpoint = new Uri(BoxCaOrigin, "create_dw_link/");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Referrer = page;
        request.Headers.TryAddWithoutValidation("Cookie", cookies.GetCookieHeader(endpoint));
        request.Headers.TryAddWithoutValidation("X-CSRFToken", csrf);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("Origin", BoxCaOrigin.GetLeftPart(UriPartial.Authority));
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["dw_id"] = downloadId, ["file_code"] = id });
        using var ticket = await SendForHeaders(request, token);
        if (!ticket.IsSuccessStatusCode || ticket.Content.Headers.ContentType?.MediaType != "application/json")
            throw new IOException($"BoxCa did not issue a download link (HTTP {(int)ticket.StatusCode}).");
        var address = new Uri(BoxCaOrigin, "download/" + downloadId + "/" + Uri.EscapeDataString(title));
        var response = await GetFollowing(address, token, (transfer, target) =>
        {
            if (target.Scheme != "https" || !IsPostVideoAddress(target, BoxCa))
                throw new InvalidDataException("The file redirected outside BoxCa.");
            if (target.Host == BoxCaOrigin.Host)
            {
                string cookie = cookies.GetCookieHeader(target);
                if (cookie.Length > 0) transfer.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            transfer.Headers.Referrer = page;
            range(transfer, target);
        });
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            !file.HasEstimatedSize && file.Size is long expected &&
            (response.Content.Headers.ContentRange?.Length ?? response.Content.Headers.ContentLength) is long actual && expected != actual))
        {
            using (response) throw new IOException("BoxCa did not return a file matching the saved download.");
        }
        return response;
    }
}
