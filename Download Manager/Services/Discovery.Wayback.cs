using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string WaybackHost = "web.archive.org";
    private static readonly Regex WaybackPath = new(
        @"\A/web/([0-9]{4,14})(id_|if_|im_|oe_)?/(https?://.+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex WaybackTimeline = new(@"\A/web/(?<date>[0-9]{0,14})\*/(?<url>https?://.+)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private sealed record WaybackLink(string Timestamp, string Mode, Uri Original)
    {
        internal Uri Replay => new($"https://{WaybackHost}/web/{Timestamp}{Mode}/{Original.GetLeftPart(UriPartial.Query)}");
    }

    private static bool IsWaybackLink(Uri address, out WaybackLink capture)
    {
        capture = null;
        if (address == null || !IsWeb(address) || address.Host != WaybackHost || !address.IsDefaultPort || address.UserInfo.Length != 0)
            return false;
        var path = WaybackPath.Match(address.PathAndQuery);
        if (!path.Success || !Uri.TryCreate(path.Groups[3].Value, UriKind.Absolute, out var original) ||
            !IsWeb(original) || original.UserInfo.Length != 0)
            return false;
        capture = new WaybackLink(path.Groups[1].Value, path.Groups[2].Success ? path.Groups[2].Value : "id_", original);
        return true;
    }

    private async Task<Package> DiscoverWaybackTimeline(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, WaybackHost) || source.Host != WaybackHost) return null;
        var selection = WaybackTimeline.Match(source.PathAndQuery);
        if (!selection.Success) return null;
        string pattern = selection.Groups["url"].Value;
        bool prefix = pattern.EndsWith("*", StringComparison.Ordinal);
        if (prefix) pattern = pattern.Substring(0, pattern.Length - 1);
        if (!Uri.TryCreate(pattern, UriKind.Absolute, out var original) || !IsDebridPublicLink(original)) return null;
        var query = HttpUtility.ParseQueryString("");
        query["url"] = original.GetLeftPart(UriPartial.Query);
        query["matchType"] = prefix ? "prefix" : "exact";
        query["output"] = "json";
        query["fl"] = "timestamp,original,mimetype";
        query["filter"] = "statuscode:200";
        query["collapse"] = prefix ? "urlkey" : "digest";
        query["limit"] = "500";
        string date = selection.Groups["date"].Value;
        if (date.Length > 0) query["from"] = query["to"] = date;
        var endpoint = new UriBuilder("https://web.archive.org/cdx/search/cdx") { Query = query.ToString() }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"The Wayback Machine returned HTTP {(int)response.StatusCode} for the capture list.");
        var records = ParseSProviderBody(await ReadText(response.Content, token)) as System.Collections.IList;
        var package = new Package { Source = source, Destination = destination, Name = original.Host + " archived captures" };
        var seen = new HashSet<Uri>();
        if (records != null)
            foreach (var record in records.Cast<object>().Skip(1).OfType<System.Collections.IList>().Take(500))
            {
                token.ThrowIfCancellationRequested();
                if (record.Count != 3 || record[0] is not string timestamp || timestamp.Length != 14 || !timestamp.All(char.IsDigit) ||
                    !timestamp.StartsWith(date, StringComparison.Ordinal) ||
                    record[1] is not string url || !Uri.TryCreate(url, UriKind.Absolute, out var item) || !IsDebridPublicLink(item) ||
                    item.Host != original.Host || !(prefix ? item.PathAndQuery.StartsWith(original.PathAndQuery, StringComparison.Ordinal) :
                        item.PathAndQuery == original.PathAndQuery)) continue;
                string mime = record[2] as string;
                if (prefix && mime is ("text/html" or "application/xhtml+xml" or "warc/revisit")) continue;
                var replay = new WaybackLink(timestamp, "id_", item).Replay;
                if (!seen.Add(replay)) continue;
                string name = WaybackFileName(item);
                if (string.IsNullOrEmpty(name)) name = original.Host;
                if (mime is "text/html" or "application/xhtml+xml" && !name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) name += ".html";
                AddDirect(package, replay, prefix ? name : timestamp + " - " + name, null);
                package.Files.Last().WaybackCapture = true;
            }
        if (package.Files.Count == 0) throw new FileNotFoundException("The Wayback Machine found no downloadable captures for this address.");
        return package;
    }

    private async Task<Package> DiscoverWaybackVideo(Uri source, WaybackLink capture, string destination, CancellationToken token)
    {
        string id = YoutubeMediaId(capture.Original);
        if (id == null) return null;
        var index = new Uri($"https://{WaybackHost}/web/2oe_/http://wayback-fakeurl.archive.org/yt/{id}");
        using var request = new HttpRequestMessage(HttpMethod.Get, index);
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location ||
            !Uri.TryCreate(index, location.OriginalString, out var replay) || !IsWaybackLink(replay, out var movie)) return null;
        try
        {
            var result = await DiscoverWaybackCapture(source, movie, destination, token, includePageLinks: false);
            return result.Files.Count == 1 && result.Files[0].Category == FileCategory.Video ? result : null;
        }
        catch (FileNotFoundException) { return null; }
        catch (InvalidDataException) { return null; }
    }

    private Task<HttpResponseMessage> OpenWaybackCapture(Uri address, Action<HttpRequestMessage, Uri> headers,
        CancellationToken token, bool exactReplay = false)
    {
        IsWaybackLink(address, out var selected);
        return GetFollowing(address, token, (request, uri) =>
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !IsWaybackLink(uri, out var replay))
                throw new InvalidDataException("The Wayback Machine redirected outside its replay service.");
            if (exactReplay && selected != null && selected.Timestamp.Length == 14 &&
                (replay.Original != selected.Original || replay.Timestamp != selected.Timestamp))
                throw new InvalidDataException("The Wayback Machine redirected to a different archived capture.");
            headers?.Invoke(request, uri);
            if (request.Headers.AcceptEncoding.Count == 0) request.Headers.AcceptEncoding.ParseAdd("identity");
        });
    }

    private async Task<Package> DiscoverWaybackCapture(Uri source, WaybackLink capture, string destination,
        CancellationToken token, bool includePageLinks = true)
    {
        using var response = await OpenWaybackCapture(capture.Replay, null, token, exactReplay: !includePageLinks);
        if (response.StatusCode == HttpStatusCode.NotFound || response.StatusCode == HttpStatusCode.Gone)
            throw new FileNotFoundException("The Wayback Machine could not find this capture.");
        response.EnsureSuccessStatusCode();
        var replay = response.RequestMessage.RequestUri;
        if (!IsWaybackLink(replay, out var resolved)) throw new InvalidDataException("The Wayback Machine returned an invalid capture.");
        var package = new Package { Source = source, Destination = destination, Name = resolved.Original.Host };
        var headers = response.Content.Headers;
        string media = headers.ContentType?.MediaType;
        string name = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"');
        bool markup = media is "text/html" or "application/xhtml+xml";
        if (!markup && (media != null || name != null) ||
            markup && string.Equals(headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase) &&
            FileNames.Extension(name ?? "").ToLowerInvariant() is (".htm" or ".html" or ".xhtml"))
        {
            AddDirect(package, replay, name ?? WaybackFileName(resolved.Original), headers.ContentLength);
            package.Files[0].WaybackCapture = true;
            return package;
        }

        if (!markup || !includePageLinks)
            throw new InvalidDataException("The capture did not return a downloadable file.");
        string html = await ReadText(response.Content, token);
        var title = Regex.Match(html, @"<title\b[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (title.Success) package.Name = WebUtility.HtmlDecode(title.Groups[1].Value).Trim();
        var seen = new HashSet<Uri>();
        const string attribute = @"\b(?:href|src)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))";
        foreach (Match match in Regex.Matches(html, @"<(?:a|img|audio|video|source|track|iframe|embed)\b[^>]*?" + attribute,
            RegexOptions.IgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            string value = AttributeValue(match);
            Uri relativeTo = value.StartsWith("/web/", StringComparison.Ordinal) ? replay : resolved.Original;
            if (!Uri.TryCreate(relativeTo, value, out var target) || !IsWeb(target) || target.UserInfo.Length != 0) continue;
            if (!IsWaybackLink(target, out var linked))
            {
                if (target.Host == WaybackHost) continue;
                linked = new WaybackLink(resolved.Timestamp, "id_", target);
            }
            string fileName = WaybackFileName(linked.Original);
            string extension = FileNames.Extension(fileName).ToLowerInvariant();
            if (FileNames.Category(fileName) == FileCategory.Other &&
                extension is not (".exe" or ".bin" or ".iso" or ".dmg" or ".torrent" or ".json")) continue;
            var download = linked.Replay;
            if (!seen.Add(download)) continue;
            package.Files.Add(new DownloadFile
            {
                Name = fileName, Url = download, Category = FileNames.Category(fileName), WaybackCapture = true
            });
        }
        if (package.Files.Count == 0) throw new InvalidDataException("The archived page contains no recognized downloadable files.");
        return package;
    }

    private static string WaybackFileName(Uri original) =>
        Uri.UnescapeDataString(original.Segments.Last().Trim('/'));
}
