using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string AndroidFileHost = "androidfilehost.com";
    private static readonly Regex AndroidFileId = new(@"\A[0-9]{1,30}\z", RegexOptions.CultureInvariant);
    private static readonly Regex AndroidFileInput = new(@"<input\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AndroidFileDigest = new(
        @"<h4\b[^>]*>\s*md5\s*</h4>\s*<p\b[^>]*>\s*<code\b[^>]*>\s*(?<hash>[a-f0-9]{32})",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string AndroidShareId(Uri address)
    {
        if (address is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0, AbsolutePath: "/" } ||
            !IsWeb(address) || address.Host is not (AndroidFileHost or "www.androidfilehost.com")) return null;
        string id = HttpUtility.ParseQueryString(address.Query)["fid"];
        return id != null && AndroidFileId.IsMatch(id) ? id : null;
    }

    private static bool AndroidFileMirror(Uri address) => address is
        { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0, Scheme: "https" } && IsHost(address, AndroidFileHost);

    private async Task<(DownloadFile File, CookieContainer Session)> ReadAndroidFile(Uri source, CancellationToken token)
    {
        string id = AndroidShareId(source);
        if (id == null) return default;
        var page = new Uri("https://androidfilehost.com/?fid=" + id);
        var cookieJar = new CookieContainer();
        using var response = await GetFollowing(page, token, (_, address) =>
        {
            if (address.Scheme != "https" || AndroidShareId(address) != id)
                throw new InvalidDataException("Android File Host redirected outside the selected file page.");
        }, cookies: cookieJar);
        if (!response.IsSuccessStatusCode) return default;
        var actual = response.RequestMessage.RequestUri;
        string html = await ReadText(response.Content, token);
        string name = null;
        long? size = null;
        foreach (Match input in AndroidFileInput.Matches(html))
        {
            string attributes = input.Groups["attributes"].Value;
            string field = ReadHtmlAttribute(attributes, "id");
            string value = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "value"));
            if (field == "filename" && !string.IsNullOrWhiteSpace(value)) name = FileNames.Safe(value);
            if (field == "file_size" && long.TryParse(value, out long bytes) && bytes >= 0) size = bytes;
        }
        if (name == null || size == null) return default;
        string digest = AndroidFileDigest.Match(html).Groups["hash"].Value;
        return (new DownloadFile
        {
            Url = actual, Name = name, Size = size, Category = FileNames.Category(name),
            Checksum = digest.Length == 0 ? null : digest,
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
        }, cookieJar);
    }

    private async Task<Package> DiscoverAndroidFileHost(Uri source, string destination, CancellationToken token)
    {
        var (file, _) = await ReadAndroidFile(source, token);
        if (file == null) return null;
        var package = new Package { Source = file.Url, Name = file.Name, Destination = destination };
        package.Files.Add(file);
        return package;
    }

    private async Task<Dictionary<string, object>> AndroidMirrorRequest(Uri page, string path, CookieContainer session,
        Dictionary<string, string> fields, CancellationToken token)
    {
        var address = new Uri(page, path);
        using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("X-MOD-SBB-CTYPE", "xhr");
        string cookies = session.GetCookieHeader(address);
        if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode)
            throw new IOException($"Android File Host did not provide mirrors (HTTP {(int)response.StatusCode}).");
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (string value in values)
                try { session.SetCookies(address, value); }
                catch (CookieException) { }
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<HttpResponseMessage> OpenAndroidFileHost(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        var (current, session) = await ReadAndroidFile(file.Url, token);
        if (current == null || file.Size != null && current.Size != file.Size ||
            file.Checksum?.Length == 32 && !string.Equals(file.Checksum, current.Checksum, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Android File Host no longer reports the same file.");
        var waiting = await AndroidMirrorRequest(current.Url, "/libs/otf/checks.otf.php", session,
            new Dictionary<string, string> { ["w"] = "waitingtime" }, token);
        long? seconds = Number(waiting, "wait") ?? Number(waiting, "waitingtime") ?? Number(waiting, "WAIT");
        if (seconds is > 300) throw new IOException("Android File Host asked for a longer wait. Try again later.");
        if (seconds is > 0) await Task.Delay(TimeSpan.FromSeconds(seconds.Value), token);
        var result = await AndroidMirrorRequest(current.Url, "/libs/otf/mirrors.otf.php", session,
            new Dictionary<string, string> { ["submit"] = "submit", ["action"] = "getdownloadmirrors", ["fid"] = AndroidShareId(current.Url) }, token);
        if (!result.TryGetValue("MIRRORS", out var mirrors) || mirrors is not IList entries)
            throw new IOException("Android File Host did not provide download mirrors.");
        foreach (var item in entries.OfType<Dictionary<string, object>>())
        {
            if (!Uri.TryCreate(Get(item, "url"), UriKind.Absolute, out var address) || !IsWeb(address) ||
                !address.IsDefaultPort || address.UserInfo.Length != 0 || !IsHost(address, AndroidFileHost)) continue;
            var mirror = new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            HttpResponseMessage response;
            try
            {
                response = await GetFollowing(mirror, token, (request, target) =>
                {
                    if (!AndroidFileMirror(target)) throw new InvalidDataException("The mirror redirected outside Android File Host.");
                    setRange(request, target);
                });
            }
            catch (Exception error) when (!token.IsCancellationRequested && current.Checksum != null &&
                error is HttpRequestException or TimeoutException or InvalidDataException)
            {
                continue;
            }
            if ((response.IsSuccessStatusCode && !IsUnexpectedHtml(response, file)) ||
                response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) return response;
            response.Dispose();
            if (current.Checksum == null) break;
        }
        throw new IOException("Android File Host did not return the requested file from its mirrors.");
    }

    private async Task<DownloadFile> ResolveQueuedAndroidFileHost(DownloadFile file, CancellationToken token)
    {
        try
        {
            var (candidate, _) = await ReadAndroidFile(file.Url, token);
            string digest = ReadQueuedChecksum(file);
            if (!MatchesQueuedMetadata(file, candidate, null)) return null;
            bool verifiedMd5 = digest?.Length == 32 && string.Equals(digest, candidate.Checksum, StringComparison.OrdinalIgnoreCase);
            if (digest?.Length == 32 && !verifiedMd5 ||
                !verifiedMd5 && !string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase))
                return null;
            candidate.Name = file.Name;
            candidate.Checksum = digest ?? candidate.Checksum;
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
