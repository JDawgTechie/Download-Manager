using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Easyupload = "easyupload.us";
    private static readonly Regex EasyuploadPage = new(@"\A/(?<id>[A-Za-z0-9]{10,128})/(?:file|preview)/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex EasyuploadMeta = new(@"<meta\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsEasyuploadDelivery(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) && IsHost(address, Easyupload);

    private async Task<(Uri Address, CookieContainer Session)> ReadEasyuploadDelivery(Uri source, bool browser, CancellationToken token)
    {
        string id = EasyuploadPage.Match(source.AbsolutePath).Groups["id"].Value;
        var origin = new Uri(source.GetLeftPart(UriPartial.Authority) + "/");
        var session = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, source, session, token, siteName: "EasyUpload");
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            var attributes = link.Groups["attributes"].Value;
            if (!ReadHtmlAttribute(attributes, "class").Split(' ').Contains("download-link")) continue;
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
            if (Uri.TryCreate(page, href, out var selected) && selected != page && IsEasyuploadDelivery(selected)) return (selected, session);
        }
        if (!ShareChallenge.IsMatch(html) && !Regex.IsMatch(html, """\btype\s*=\s*["']password["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
        {
            string csrf = EasyuploadMeta.Matches(html).Cast<Match>().Select(match => match.Groups["attrs"].Value)
                .Where(attrs => ReadHtmlAttribute(attrs, "name") == "csrf-token").Select(attrs => ReadHtmlAttribute(attrs, "content")).FirstOrDefault();
            if (!string.IsNullOrEmpty(csrf) && csrf.Length <= 1024 && !csrf.Any(char.IsControl))
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                var (_, body) = await ReadScopedMemberPage(origin, new Uri(origin, $"{id}/download/create"), session, token,
                    new Dictionary<string, string>(), "EasyUpload", request =>
                    {
                        request.Headers.Referrer = page;
                        request.Headers.Accept.ParseAdd("application/json");
                        request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrf);
                    });
                var data = Parse(body);
                if (Get(data, "type") == "success" && Uri.TryCreate(Get(data, "download_link"), UriKind.Absolute, out var link) && IsEasyuploadDelivery(link))
                    return (link, session);
            }
        }
        if (browser && RequestBrowserLink != null)
        {
            var (chosen, _) = await RequestBrowserLink(page, token);
            if (IsEasyuploadDelivery(chosen) && chosen != page) return (chosen, session);
        }
        return default;
    }

    private Task<HttpResponseMessage> RequestEasyuploadFile(Uri address, Uri page, CookieContainer session, HttpMethod method,
        Action<HttpRequestMessage, Uri> range, CancellationToken token) => GetFollowing(address, token, (request, target) =>
        {
            if (!IsEasyuploadDelivery(target)) throw new InvalidDataException("EasyUpload redirected outside its file service.");
            if (target.Host == page.Host)
            {
                request.Headers.Referrer = page;
                string cookie = session.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range?.Invoke(request, target);
        }, method);

    private async Task<Package> DiscoverEasyupload(Uri source, string destination, CancellationToken token, bool allowBrowser = true)
    {
        if (!IsPostVideoAddress(source, Easyupload) || !EasyuploadPage.IsMatch(source.AbsolutePath)) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (address, session) = await ReadEasyuploadDelivery(page, allowBrowser, token);
        if (address == null) return null;
        using var head = await RequestEasyuploadFile(address, page, session, HttpMethod.Head, null, token);
        using var fallback = (int)head.StatusCode is 403 or 405 or 501 ?
            await RequestEasyuploadFile(address, page, session, HttpMethod.Get, null, token) : null;
        var response = fallback ?? head;
        if (!HasAnonymousAttachment(response)) return null;
        var (_, name, size) = AnonymousAttachment(response);
        var package = new Package { Source = page, Destination = destination, Name = name };
        package.Files.Add(new DownloadFile { Url = page, Name = name, Size = size, Category = FileNames.Category(name),
            EasyuploadShare = true, HttpPolicy = new SavedHttpPolicy(true, false, 0) });
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedEasyupload(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool IsPage(Uri address) => IsPostVideoAddress(address, Easyupload) && EasyuploadPage.IsMatch(address.AbsolutePath);
        var page = IsPage(saved.Url) ? saved.Url : IsEasyuploadDelivery(saved.Url) && IsPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverEasyupload(page, destination, token, allowBrowser: false);
        var current = package?.Files.SingleOrDefault();
        return current != null && string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)
            ? RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved)) : null;
    }

    private async Task<HttpResponseMessage> OpenEasyupload(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (!IsEasyuploadDelivery(file.Url) || !EasyuploadPage.IsMatch(file.Url.AbsolutePath)) throw new InvalidDataException("The saved EasyUpload share is invalid.");
        var (address, session) = await ReadEasyuploadDelivery(file.Url, true, token);
        if (address == null) throw new IOException("The EasyUpload share did not return a file.");
        var response = await RequestEasyuploadFile(address, file.Url, session, HttpMethod.Get, range, token);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("EasyUpload returned a page instead of the file.");
        }
        return RequireSavedDeliverySize(response, file, "EasyUpload");
    }
}
