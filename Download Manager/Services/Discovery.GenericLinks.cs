using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string UploadOnAll = "uploadonall.com";
    private static readonly Regex BundleUrl = new("""(?:https?|ftp)://[^\s"'<>]+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Base64Tail = new(@"\A(?<value>[a-zA-Z0-9+/_-]+={1,2})[a-zA-Z0-9+/_-]+\z", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex EncodedAnalyzePath = new(@"\A/[0-9a-f]{32}/analyze/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex UploadOnAllId = new(@"\A[a-z0-9]{8}\z", RegexOptions.IgnoreCase);
    private static readonly Regex UploadOnAllRedirect = new(@"\A/(?:redirect|r|rd|dl|mirror)/[a-z0-9]+/[a-z0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex DirectoryIndexTitle = new("""<(?:title|h1)\b[^>]*>\s*Index\s+of\s+[^<]+</(?:title|h1)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsEncodedLinkInput(Uri source) => source is { IsAbsoluteUri: true, Scheme: "encodedlinks" };

    internal static bool TryParseEncodedLinkInput(string value, out Uri address)
    {
        address = null;
        return ReadEncodedLinks(value).Count > 0 && Uri.TryCreate("encodedlinks:" + value, UriKind.Absolute, out address);
    }

    private static IReadOnlyList<Uri> ReadEncodedLinks(string data)
    {
        if (string.IsNullOrWhiteSpace(data) || data.Length > MaximumCnlPayload) return Array.Empty<Uri>();
        string value = WebUtility.HtmlDecode(data).Trim().Replace(' ', '+');
        for (int step = 0; step < 20 && value.Length > 0; step++)
        {
            string encoded = Base64Tail.Match(value).Groups["value"].Value;
            if (encoded.Length > 0) value = encoded;
            try
            {
                value = new UTF8Encoding(false, true).GetString(DecodeBundleBase64(value)).Trim();
                if (value.IndexOf('%') >= 0 && !BundleUrl.IsMatch(value)) value = Uri.UnescapeDataString(value);
            }
            catch (Exception error) when (error is FormatException or DecoderFallbackException) { return Array.Empty<Uri>(); }

            if (BundleUrl.IsMatch(value))
                return BundleUrl.Matches(WebUtility.HtmlDecode(value)).Cast<Match>()
                    .Select(match => Uri.TryCreate(match.Value, UriKind.Absolute, out var address) ? address : null)
                    .Where(IsPublicBundleTarget).Distinct().Take(250).ToArray();
        }
        return Array.Empty<Uri>();
    }

    private static bool IsPublicBundleTarget(Uri address) => IsDebridPublicLink(address) ||
        address is { Scheme: "ftp", UserInfo.Length: 0, IsDefaultPort: true } &&
        IsDebridPublicLink(new UriBuilder(address) { Scheme = "https", Port = -1 }.Uri);

    private static string EncodedLinkValue(Uri source)
    {
        if (IsEncodedLinkInput(source)) return source.OriginalString.Substring("encodedlinks:".Length);
        if (!IsWeb(source)) return null;
        string path = source.AbsolutePath.ToLowerInvariant();
        var query = HttpUtility.ParseQueryString(source.Query);
        if (path == "/engine/go.php" && (IsPostVideoAddress(source, "bookgn.com") || IsPostVideoAddress(source, "psdkeys.com"))) return query["url"];
        if (IsPostVideoAddress(source, "noriskdomain.com") && EncodedAnalyzePath.IsMatch(path)) return query["u"];
        if (IsPostVideoAddress(source, "yourporntube.com") && path == "/video/") return query["id"];
        if (IsPostVideoAddress(source, "djurl.com") && path == "/") return query["r"];
        if (IsPostVideoAddress(source, "hbrowse.com") && path.StartsWith("/redirect/", StringComparison.Ordinal))
            return Uri.UnescapeDataString(source.AbsolutePath.Substring("/redirect/".Length));
        if (IsPostVideoAddress(source, "vip-files.net") && path == "/download.php") return query["e"];
        if (IsPostVideoAddress(source, "hovatek.com") && path == "/redirectcode.php") return query["link"];
        return IsPostVideoAddress(source, "ctvout.buzz") && path == "/" ? Uri.UnescapeDataString(source.Fragment.TrimStart('#')) : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverEncodedLinks(Uri source, string destination, CancellationToken token)
    {
        string value = EncodedLinkValue(source);
        if (value == null) return null;
        var targets = ReadEncodedLinks(value);
        if (targets.Count == 0) return null;
        var result = (await DiscoverBundleTargets(targets, destination, token)).ToList();
        foreach (var ftp in targets.Where(target => target.Scheme == "ftp"))
        {
            try { result.Add(await Discover(ftp, destination, null, token)); }
            catch (Exception error) when (!token.IsCancellationRequested && error is IOException or InvalidDataException or WebException) { }
        }
        return result;
    }

    private async Task<Package> DiscoverRamPlaylist(Uri source, string destination, CancellationToken token)
    {
        if (!IsDebridPublicLink(source) || !source.AbsolutePath.EndsWith(".ram", StringComparison.OrdinalIgnoreCase)) return null;
        using var response = await GetFollowing(source, token, (_, target) =>
        {
            if (!IsDebridPublicLink(target) || source.Scheme == "https" && target.Scheme != "https")
                throw new InvalidDataException("The RAM playlist redirected to an invalid address.");
        });
        if (!response.IsSuccessStatusCode) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(Path.GetFileNameWithoutExtension(source.AbsolutePath)) };
        foreach (var address in BundleUrl.Matches(await ReadText(response.Content, token)).Cast<Match>()
            .Select(match => Uri.TryCreate(match.Value, UriKind.Absolute, out var target) ? target : null)
            .Where(target => IsDebridPublicLink(target) && FileNames.Extension(target.AbsolutePath).ToLowerInvariant() is ".rm" or ".ra" or ".rmvb")
            .Distinct().Take(250))
        {
            AddEGalleryFile(package, address);
            package.Files.Last().ProtectedHttpHeaders = ProtectSavedHttpRequest(address, new Dictionary<string, string> { ["Referer"] = source.AbsoluteUri }, null);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<IReadOnlyList<Package>> DiscoverUploadOnAll(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, UploadOnAll)) return null;
        string[] parts = source.AbsolutePath.Trim('/').Split('/');
        string id = parts.Length == 2 && parts[0] is "download" or "files" ? parts[1] :
            source.AbsolutePath == "/download.php" ? HttpUtility.ParseQueryString(source.Query)["uid"] : null;
        if (!UploadOnAllId.IsMatch(id ?? "")) return null;
        var origin = new UriBuilder(source) { Scheme = "https", Port = -1, Path = "/", Query = "", Fragment = "" }.Uri;
        var jar = new CookieContainer();
        var (page, status) = await ReadScopedMemberPage(origin, new Uri(origin, "/status.php?uid=" + id), jar, token, siteName: UploadOnAll);
        var links = new HashSet<Uri>();
        void Add(string markup, Uri context)
        {
            foreach (Match link in AlphaEpisodeAnchors.Matches(markup))
                if (Uri.TryCreate(context, WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href")), out var address) &&
                    IsDebridPublicLink(address) && (!IsHost(address, UploadOnAll) || IsTakefileOrigin(origin, address) &&
                        UploadOnAllRedirect.IsMatch(address.AbsolutePath)))
                    links.Add(address);
        }

        if (status.TrimStart().StartsWith("[", StringComparison.Ordinal))
        {
            if (new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(status) is IEnumerable entries)
                foreach (var entry in entries.OfType<Dictionary<string, object>>())
                    if (Get(entry, "status")?.ToLowerInvariant() is "ok" or "checking") Add(Get(entry, "link") ?? "", page);
        }
        else Add(status, page);

        var targets = new HashSet<Uri>(links.Where(address => !IsHost(address, UploadOnAll)));
        foreach (var redirect in links.Where(address => IsHost(address, UploadOnAll)).Take(50).ToArray())
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, redirect);
            request.Headers.Referrer = page;
            string cookies = jar.GetCookieHeader(redirect);
            if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                var address = new Uri(redirect, location);
                if (IsDebridPublicLink(address) && !IsHost(address, UploadOnAll)) targets.Add(address);
            }
            else if (response.IsSuccessStatusCode)
            {
                string body = await ReadText(response.Content, token);
                if (ShareChallenge.IsMatch(body) && RequestBrowserLink != null)
                {
                    var (address, _) = await RequestBrowserLink(redirect, token);
                    if (IsDebridPublicLink(address) && !IsHost(address, UploadOnAll)) targets.Add(address);
                }
                else
                {
                    Add(body, redirect);
                    targets.UnionWith(links.Where(address => !IsHost(address, UploadOnAll)));
                }
            }
        }
        return await DiscoverBundleTargets(targets, destination, token);
    }

    internal static bool TryParseDirectoryIndexInput(string value, out Uri address)
    {
        address = null;
        const string prefix = "jd://directoryindex://";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        string target = value.Substring(prefix.Length);
        return Uri.TryCreate(target, UriKind.Absolute, out var direct) && IsDebridPublicLink(direct) &&
            Uri.TryCreate("directoryindex:" + target, UriKind.Absolute, out address);
    }

    internal static bool IsDirectoryIndexInput(Uri source) => source is { IsAbsoluteUri: true, Scheme: "directoryindex" };

    private async Task<Package> DiscoverDirectoryIndex(Uri wrapper, string destination, CancellationToken token)
    {
        if (!Uri.TryCreate(wrapper.OriginalString.Substring("directoryindex:".Length), UriKind.Absolute, out var start) ||
            !IsDebridPublicLink(start)) throw new InvalidDataException("Enter a public HTTP directory address.");
        return await ReadPublicDirectory(start, destination, true, token);
    }

    private async Task<Package> TryPublicDirectory(Uri start, string destination, CancellationToken token)
    {
        try { return await ReadPublicDirectory(start, destination, false, token); }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or InvalidDataException)
        {
            return null;
        }
    }

    private async Task<Package> ReadPublicDirectory(Uri start, string destination, bool explicitIndex, CancellationToken token)
    {
        if (!IsDebridPublicLink(start) || !start.AbsolutePath.EndsWith("/", StringComparison.Ordinal)) return null;
        using var response = await GetFollowing(start, token, (_, candidate) =>
        {
            if (!IsDebridPublicLink(candidate) || !SameDirectoryServer(start, candidate))
                throw new InvalidDataException("The directory redirected outside its server.");
        });
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType is not ("text/html" or "application/xhtml+xml")) return null;
        var page = response.RequestMessage.RequestUri;
        var package = new Package { Source = start, Destination = destination, Name = FileNames.Safe(Uri.UnescapeDataString(page.AbsolutePath.Trim('/').Split('/').LastOrDefault()) ?? page.Host) };
        await ReadDirectoryIndex(package, page, await ReadText(response.Content, token), explicitIndex, token);
        return package.Files.Count == 0 ? null : package;
    }

    private static bool SameDirectoryServer(Uri root, Uri child) =>
        root.Host == child.Host && child.IsDefaultPort && child.UserInfo.Length == 0 &&
        (root.Scheme == child.Scheme || root.Scheme == "http" && child.Scheme == "https");

    private async Task<bool> ReadDirectoryIndex(Package package, Uri start, string initial, bool explicitIndex, CancellationToken token)
    {
        if (!IsDebridPublicLink(start) || !start.AbsolutePath.EndsWith("/", StringComparison.Ordinal) ||
            !explicitIndex && !DirectoryIndexTitle.IsMatch(initial)) return false;
        var folders = new Queue<(Uri Address, string Relative)>();
        var seen = new HashSet<Uri> { start };
        AddEntries(start, initial, null);
        for (int index = 0; index < 250 && folders.Count > 0 && package.Files.Count < 20000; index++)
        {
            var entry = folders.Dequeue();
            try
            {
                using var response = await GetFollowing(entry.Address, token, (_, candidate) =>
                {
                    if (!IsDirectoryChild(start, candidate))
                        throw new InvalidDataException("The directory redirected outside the selected tree.");
                });
                if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml")
                    AddEntries(response.RequestMessage.RequestUri, await ReadText(response.Content, token), entry.Relative);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException) { }
        }
        return true;

        void AddEntries(Uri folder, string html, string relative)
        {
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                token.ThrowIfCancellationRequested();
                if (package.Files.Count >= 20000 || seen.Count >= 24000) break;
                string raw = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (!Uri.TryCreate(folder, raw, out var child) || !IsDirectoryChild(folder, child) || !seen.Add(child)) continue;
                string component = Uri.UnescapeDataString(child.AbsolutePath.Substring(folder.AbsolutePath.Length).TrimEnd('/'));
                if (component.Length == 0 || component.IndexOfAny(new[] { '/', '\\', '\0' }) >= 0 || component is "." or "..") continue;
                string name = FileNames.Safe(component);
                if (child.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
                    folders.Enqueue((child, relative == null ? name : Path.Combine(relative, name)));
                else
                {
                    AddEGalleryFile(package, child, name);
                    package.Files.Last().RelativeFolder = relative;
                }
            }
        }
    }

    private static bool IsDirectoryChild(Uri folder, Uri address) => SameDirectoryServer(folder, address) &&
        address.Query.Length == 0 && address.Fragment.Length == 0 && address.AbsolutePath.Length > folder.AbsolutePath.Length &&
        address.AbsolutePath.StartsWith(folder.AbsolutePath, StringComparison.Ordinal);
}
