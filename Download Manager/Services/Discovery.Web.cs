using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex DiscoveryMarkup = new(
        """<(?<tag>a|img|audio|video|source|track|base)\b(?<attributes>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
    private static readonly Regex DiscoveryDownload = new(
        """(?:^|\s)download(?=\s|=|$)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<HttpResponseMessage> OpenDiscoveryPage(Uri address, CookieContainer cookies, CancellationToken token)
    {
        var response = await GetFollowing(address, token, cookies: cookies);
        var retryAfter = response.Headers.RetryAfter;
        TimeSpan? delay = retryAfter?.Delta;
        if (retryAfter?.Date is { } date) delay = date - DateTimeOffset.UtcNow;
        int status = (int)response.StatusCode;
        if (status is 502 or 503 or 504 && delay == null) delay = TimeSpan.FromMilliseconds(500);
        if (status is not (429 or 502 or 503 or 504) || delay == null || delay > TimeSpan.FromSeconds(2)) return response;

        response.Dispose();
        if (delay > TimeSpan.Zero) await Task.Delay(delay.Value, token);
        return await GetFollowing(address, token, cookies: cookies);
    }

    private static void EnsureDiscoveryAvailable(HttpResponseMessage response)
    {
        switch ((int)response.StatusCode)
        {
            case 404 or 410:
                throw new FileNotFoundException("The server could not find this link.");
            case 401:
                throw new IOException("The server requires sign-in to find files for this link.");
            case 403:
                throw new IOException("The server denied access to this link.");
            case 429:
                throw new IOException("The server is limiting requests. Try finding files again later.");
            case 502 or 503 or 504:
                throw new IOException("The server is temporarily unavailable. Try finding files again later.");
            default:
                response.EnsureSuccessStatusCode();
                break;
        }
    }

    private async Task DiscoverWeb(Package package, Uri url, CancellationToken token)
    {
        var cookies = new CookieContainer();
        using var response = await OpenDiscoveryPage(url, cookies, token);
        EnsureDiscoveryAvailable(response);
        Uri page = response.RequestMessage.RequestUri;
        var headers = response.Content.Headers;
        string filename = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"');
        string media = headers.ContentType?.MediaType;
        if (filename != null || media is not ("text/html" or "application/xhtml+xml"))
        {
            AddDirect(package, url, filename ?? Uri.UnescapeDataString(page.Segments.Last().Trim('/')), headers.ContentLength);
            return;
        }

        string html = await ReadText(response.Content, token);
        if (await ReadDirectoryIndex(package, page, html, false, token)) return;
        package.Name = EGalleryTitle(page, html);
        var links = new HashSet<Uri>();
        AddPublishedMedia(package, html, page, links);
        package.Files.RemoveAll(file => !IsDiscoveryDestination(page, file.Url));
        var elements = DiscoveryMarkup.Matches(html).Cast<Match>();
        var baseTag = elements.FirstOrDefault(match => match.Groups["tag"].Value.Equals("base", StringComparison.OrdinalIgnoreCase));
        var baseAddress = baseTag != null &&
            Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(baseTag.Groups["attributes"].Value, "href")), out var parsedBase) &&
            IsDiscoveryDestination(page, parsedBase) ? parsedBase : page;

        foreach (var element in elements)
        {
            token.ThrowIfCancellationRequested();
            if (element.Groups["tag"].Value.Equals("base", StringComparison.OrdinalIgnoreCase)) continue;
            string attributes = element.Groups["attributes"].Value;
            string value = ReadHtmlAttribute(attributes, "href");
            if (value.Length == 0) value = ReadHtmlAttribute(attributes, "src");
            if (value.Length == 0 || !Uri.TryCreate(baseAddress, WebUtility.HtmlDecode(value), out var address) || !IsDiscoveryDestination(page, address)) continue;
            address = new UriBuilder(address) { Fragment = "" }.Uri;
            if (address == page) continue;
            string name = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "download"));
            bool download = element.Groups["tag"].Value.Equals("a", StringComparison.OrdinalIgnoreCase) &&
                DiscoveryDownload.IsMatch(attributes);
            if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(address.Segments.Last().Trim('/'));
            if (!download && FileNames.Category(name) == FileCategory.Other &&
                FileNames.Extension(name).ToLowerInvariant() is not (".exe" or ".bin" or ".iso" or ".torrent" or ".dmg" or ".json")) continue;
            if (links.Add(address)) AddEGalleryFile(package, address, name.Length == 0 ? address.Host : name);
        }

        foreach (var file in package.Files)
        {
            if (file.Url.Scheme != Uri.UriSchemeHttps || !IsDiscoveryDestination(page, file.Url)) continue;
            var referer = new UriBuilder(page) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri;
            if (referer.GetLeftPart(UriPartial.Authority) != file.Url.GetLeftPart(UriPartial.Authority))
                referer = new Uri(referer.GetLeftPart(UriPartial.Authority) + "/");
            var requestHeaders = new Dictionary<string, string> { ["Referer"] = referer.AbsoluteUri };
            string cookie = file.Url.GetLeftPart(UriPartial.Authority) == page.GetLeftPart(UriPartial.Authority)
                ? cookies.GetCookieHeader(file.Url) : "";
            if (IsSupportedSavedHttpHeader("Cookie", cookie, allowCredentials: true))
            {
                requestHeaders["Cookie"] = cookie;
                file.ProtectedHttpHeaders = ProtectSavedHttpRequest(file.Url, requestHeaders, null);
            }
            else file.SavedHttpHeaders = requestHeaders;
        }
    }

    private static bool IsDiscoveryDestination(Uri page, Uri address) => IsWebDestination(address) &&
        (SameDirectoryServer(page, address) || !IsDebridPublicLink(page) || IsDebridPublicLink(address));
}