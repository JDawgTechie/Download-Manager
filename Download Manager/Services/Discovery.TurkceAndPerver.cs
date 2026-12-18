using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Turkcealtyazi = "turkcealtyazi.org";
    private static readonly Regex TurkceSubtitlePath = Route(@"/sub/[0-9]+/(?<value>[a-z0-9-]+)\.html");
    private static readonly Regex TurkceSubtitleSize = new("""
        \bBoyut\s*:\s*</div>\s*<div\b[^>]*>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PerverPostPath = Route(@"/(?!(?:advanced-search|contact|wp-admin|privacy-policy)(?:/|$))[a-z0-9_-]+");
    private static readonly Regex PerverIframe = new(@"<iframe\b(?<value>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsTurkceSubtitle(Uri source) =>
        IsPostVideoAddress(source, Turkcealtyazi) && TurkceSubtitlePath.IsMatch(source.AbsolutePath);

    private async Task<(Uri Page, Uri Endpoint, Dictionary<string, string> Fields, string Name, long? Size)>
        ReadTurkceSubtitle(Uri source, CookieContainer jar, CancellationToken token)
    {
        using var response = await GetFollowing(JPublicAddress(source), token, (_, next) =>
        {
            if (!IsTurkceSubtitle(next) || next.Scheme != "https")
                throw new InvalidDataException("The subtitle page redirected outside its service.");
        }, cookies: jar);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return default;
        var page = response.RequestMessage.RequestUri;
        string html = await ReadText(response.Content, token);
        if (ShareChallenge.IsMatch(html)) return default;
        foreach (Match form in TakefileForms.Matches(html))
        {
            string attrs = form.Groups["attributes"].Value;
            var endpoint = ReadMediaLink(page, ReadHtmlAttribute(attrs, "action"));
            if (endpoint == null || !IsTakefileOrigin(page, endpoint) || endpoint.AbsolutePath != "/down.php" ||
                !ReadHtmlAttribute(attrs, "method").Equals("post", StringComparison.OrdinalIgnoreCase)) continue;

            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
            {
                string inputAttrs = input.Groups["attributes"].Value;
                string name = ReadHtmlAttribute(inputAttrs, "name");
                string type = ReadHtmlAttribute(inputAttrs, "type");
                if (name.Length > 0 && type.Equals("hidden", StringComparison.OrdinalIgnoreCase))
                    fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(inputAttrs, "value"));
            }
            string title = EGalleryTitle(page, html);
            if (string.IsNullOrWhiteSpace(title)) title = FilePageValue(TurkceSubtitlePath, page.AbsolutePath);
            return (page, endpoint, fields, title + ".rar", ReadPublishedSize(FilePageValue(TurkceSubtitleSize, html)));
        }
        return default;
    }

    private async Task<Package> DiscoverTurkceSubtitle(Uri source, string destination, CancellationToken token)
    {
        if (!IsTurkceSubtitle(source)) return null;
        var (page, endpoint, _, name, size) = await ReadTurkceSubtitle(source, new CookieContainer(), token);
        if (endpoint == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = name };
        AddEGalleryFile(package, page, name, size);
        return package;
    }

    private async Task<HttpResponseMessage> OpenTurkceSubtitle(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var cookies = new CookieContainer();
        var (page, endpoint, fields, _, _) = await ReadTurkceSubtitle(file.Url, cookies, token);
        if (endpoint == null) throw new IOException("Turkcealtyazi did not publish a download form.");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Referrer = page;
        string cookie = cookies.GetCookieHeader(endpoint);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        range(request, endpoint);
        var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode is 301 or 302 or 303 && response.Headers.Location is { } location)
        {
            var next = new Uri(endpoint, location);
            response.Dispose();
            response = await GetFollowing(next, token, (follow, address) =>
            {
                if (!IsTakefileOrigin(page, address))
                    throw new InvalidDataException("The subtitle file redirected outside its service.");
                follow.Headers.Referrer = page;
                range(follow, address);
            }, cookies: cookies);
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            response.Dispose();
            throw new IOException("Turkcealtyazi returned a page instead of the subtitle file.");
        }
        return response;
    }

    private async Task<IReadOnlyList<Package>> DiscoverPerverPost(Uri source, string destination, CancellationToken token)
    {
        string provider = IsPostVideoAddress(source, "tube.perverzija.com") ? "tube.perverzija.com" :
            IsPostVideoAddress(source, "pervtube.net") ? "pervtube.net" : null;
        if (provider == null || !PerverPostPath.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), provider, token);
        if (html == null || ShareChallenge.IsMatch(html)) return null;

        var targets = PerverIframe.Matches(html).Cast<Match>()
            .Select(frame => ReadMediaLink(page, ReadHtmlAttribute(frame.Groups["value"].Value, "src")))
            .Concat(SPageLinks(page, html).Where(link => IsPostVideoAddress(link, "xtremestream.co")))
            .Where(link => IsPublicRelayTarget(link, provider) && !IsPostVideoAddress(link, "pervtube.net") &&
                !IsPostVideoAddress(link, "tube.perverzija.com")).Distinct().ToList();
        var results = new List<Package>();
        string title = EGalleryTitle(page, html);
        foreach (var media in targets.Where(IsPlaylist))
            if (await DiscoverHlsPackage(media, media, title, destination, token, page) is { } stream) results.Add(stream);
        results.AddRange(await DiscoverBundleTargets(targets.Where(link => !IsPlaylist(link)), destination, token));
        return results.Count > 0 ? results : null;
    }
}
