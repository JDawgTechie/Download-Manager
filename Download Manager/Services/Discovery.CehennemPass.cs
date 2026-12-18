using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string CehennemPass = "cehennempass.pw";
    private static readonly Regex CehennemPath = new(
        @"\A/download/(?<id>[a-zA-Z0-9]{12,100})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CehennemTitle = new(@"<h[45]\b[^>]*>\s*(?<title>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex CehennemLink = new(
        """(?<link>/download-redirect/[^"'<>\s]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex CehennemQuality = new(
        """\bdata-quality\s*=\s*["'](?<quality>[a-zA-Z0-9]{1,20})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex CehennemPassword = new(
        """<input\b[^>]*\bname\s*=\s*["']password["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string CehennemId(Uri source) => IsPostVideoAddress(source, CehennemPass) ?
        CehennemPath.Match(source.AbsolutePath).Groups["id"].Value : "";

    private static bool IsCehennemDelivery(Uri target) => target is { Scheme: "https" } && IsPostVideoAddress(target, CehennemPass);

    private async Task<Package> DiscoverCehennem(Uri source, string destination, CancellationToken token, bool allowBrowser = true)
    {
        string id = CehennemId(source);
        if (id.Length == 0) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, CehennemPass, token);
        if (html == null) return null;
        if (CehennemPassword.IsMatch(html))
        {
            if (!allowBrowser) return null;
            var selection = await SelectCehennemFile(page, destination, token);
            if (selection?.Files.SingleOrDefault() is { } file) BindCehennemDelivery(file, address, file.Url);
            return selection;
        }
        string title = WebUtility.HtmlDecode(CehennemTitle.Match(html).Groups["title"].Value).Trim();
        if (title.Length == 0 || !(CehennemLink.IsMatch(html) || CehennemQuality.IsMatch(html))) return null;
        string name = FileNames.Safe(title);
        if (FileNames.Extension(name).Length == 0) name += ".mp4";
        var package = new Package { Source = page, Destination = destination, Name = name };
        package.Files.Add(new DownloadFile { Url = page, Name = name, Category = FileNames.Category(name) });
        return package;
    }

    private async Task<Package> SelectCehennemFile(Uri page, string destination, CancellationToken token)
    {
        if (RequestBrowserLink == null) return null;
        var (selected, _) = await RequestBrowserLink(page, token);
        token.ThrowIfCancellationRequested();
        return IsCehennemDelivery(selected) && CehennemId(selected).Length == 0 ?
            await DiscoverHttpAttachment(page, selected, destination, token, IsCehennemDelivery,
                getOnUnsupportedHead: true, allowInline: true) : null;
    }

    private static void BindCehennemDelivery(DownloadFile file, Uri page, Uri delivery)
    {
        file.Url = page;
        file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
        file.HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0);
    }

    private async Task<HttpResponseMessage> OpenCehennem(DownloadFile file, string id, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var cached) &&
            IsCehennemDelivery(cached) && CehennemId(cached).Length == 0)
        {
            var reuse = await OpenCehennemDelivery(file, cached, file.Url, range, token);
            if (reuse.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone))
                return reuse;
            reuse.Dispose();
        }
        var (page, html) = await ReadPublicVideoPost(file.Url, CehennemPass, token);
        if (html == null || CehennemId(page) != id) throw new IOException("CehennemPass did not return the saved download page.");
        if (CehennemPassword.IsMatch(html))
        {
            if (allowBrowser && file.Size is long expected)
            {
                var selection = await SelectCehennemFile(page, "", token);
                if (selection?.Files.SingleOrDefault() is { } candidate && candidate.Size == expected &&
                    string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase))
                {
                    var renewed = await OpenCehennemDelivery(file, candidate.Url, page, range, token);
                    if (renewed.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(candidate.Url.AbsoluteUri);
                    return renewed;
                }
            }
            throw new IOException("Select the original file on the password-protected page to continue the download.");
        }
        string link = WebUtility.HtmlDecode(CehennemLink.Match(html).Groups["link"].Value);
        if (link.Length == 0 && CehennemQuality.Match(html) is { Success: true } quality)
        {
            var endpoint = new Uri(page, "/process_quality_selection.php");
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Referrer = page;
            request.Headers.Accept.ParseAdd("application/json");
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["video_id"] = id, ["selected_quality"] = quality.Groups["quality"].Value
            });
            using var selection = await SendForHeaders(request, token);
            if (selection.IsSuccessStatusCode && selection.Content.Headers.ContentType?.MediaType == "application/json")
                link = Get(Parse(await ReadText(selection.Content, token)), "download_link");
        }
        if (string.IsNullOrWhiteSpace(link) || !Uri.TryCreate(page, link, out var address) || !IsCehennemDelivery(address) || address == page)
            throw new IOException("CehennemPass did not publish a valid download URL.");
        return await OpenCehennemDelivery(file, address, page, range, token);
    }

    private async Task<HttpResponseMessage> OpenCehennemDelivery(DownloadFile file, Uri address, Uri page,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsCehennemDelivery(target)) throw new InvalidDataException("The file redirected outside CehennemPass.");
            request.Headers.Referrer = page;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            file.Size is long length && (response.Content.Headers.ContentRange?.Length ??
                response.Content.Headers.ContentLength) is long size && size != length))
        {
            using (response) throw new IOException("CehennemPass returned a page instead of the saved file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedCehennem(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        var properties = ReadQueuedProperties(saved);
        var original = new[] { "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER" }
            .Select(key => Uri.TryCreate(Get(properties, key), UriKind.Absolute, out var address) ? address : null)
            .Prepend(source).Prepend(saved.Url).FirstOrDefault(address => CehennemId(address).Length > 0);
        if (original == null || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var direct = DirectHttpAddress(saved.Url?.OriginalString);
        if (IsCehennemDelivery(direct) && CehennemId(direct).Length == 0 &&
            await DiscoverHttpAttachment(original, direct, destination, token, IsCehennemDelivery,
                getOnUnsupportedHead: true, allowInline: true) is { } cached && cached.Files.SingleOrDefault() is { } recovered &&
            recovered.Size == saved.Size && string.Equals(recovered.Name, saved.Name, StringComparison.OrdinalIgnoreCase))
        {
            BindCehennemDelivery(recovered, new UriBuilder(original) { Scheme = "https", Port = -1, Fragment = "" }.Uri, direct);
            return RestoreIdentifiedQueuedFile(saved, recovered, ReadQueuedChecksum(saved));
        }
        var package = await DiscoverCehennem(original, destination, token, allowBrowser: false);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        using var response = await OpenCehennem(candidate, CehennemId(original), (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token, allowBrowser: false);
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.PartialContent || headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range ||
            range.Length != saved.Size || headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return null;
        candidate.Size = range.Length;
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }
}
