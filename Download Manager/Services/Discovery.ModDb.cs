using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string ModDb = "moddb.com";
    private static readonly Uri ModDbOrigin = new("https://www.moddb.com/");
    private static readonly Regex ModDbItemPath = new(@"\A/(games|mods|engines|groups)/[a-z0-9_-]+/(addons|downloads)/(?!add\z|page\z|feed\z)[a-z0-9_-]+\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ModDbListPath = new(@"\A/(games|mods|engines|groups)/[a-z0-9_-]+(?:/(addons|downloads)(?:/page/[0-9]+)?)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ModDbStartPath = new(@"\A/downloads/start/[0-9]+(?:/all)?\z", RegexOptions.CultureInvariant);

    private static bool IsModDbPage(Uri address) => address != null && IsWeb(address) && address.IsDefaultPort &&
        address.UserInfo.Length == 0 && address.Host is (ModDb or "www.moddb.com");

    internal static bool IsModDbItem(Uri address) => IsModDbPage(address) &&
        (ModDbItemPath.IsMatch(address.AbsolutePath.TrimEnd('/')) || address.AbsolutePath.TrimEnd('/') == "/downloads/download");

    private async Task<Package> DiscoverModDb(Uri source, string destination, CancellationToken token)
    {
        if (!IsModDbPage(source)) return null;
        string path = source.AbsolutePath.TrimEnd('/');
        var package = new Package { Source = source, Destination = destination };
        try
        {
            if (IsModDbItem(source))
            {
                var file = await ReadModDbItem(source, token);
                if (file == null) return null;
                package.Name = file.Name;
                package.Files.Add(file);
                return package;
            }

            if (!ModDbListPath.IsMatch(path)) return null;
            string[] parts = path.Split('/');
            if (parts.Length == 3) path += "/downloads";
            var listing = new Uri(ModDbOrigin, path + source.Query);
            string html = await ReadModDbPage(listing, token);
            string itemPrefix = "/" + parts[1] + "/" + parts[2] + "/";
            package.Name = parts[2].Replace('-', ' ');
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in ModDbLinks(listing, html))
            {
                string item = link.AbsolutePath.TrimEnd('/');
                if (!item.StartsWith(itemPrefix, StringComparison.OrdinalIgnoreCase) || !ModDbItemPath.IsMatch(item) || !seen.Add(item))
                    continue;
                string name = ModDbListingName(link);
                package.Files.Add(new DownloadFile
                {
                    Name = name, Category = FileNames.Category(name), Url = new Uri(ModDbOrigin, item)
                });
            }
            return package.Files.Count == 0 ? null : package;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException)
        {
            return null;
        }
    }

    private static string ModDbListingName(Uri address) => address.AbsolutePath.TrimEnd('/').Split('/').Last().Replace('-', ' ');

    private async Task<DownloadFile> ReadModDbItem(Uri source, CancellationToken token)
    {
        var page = new Uri(ModDbOrigin, source.PathAndQuery);
        string html = await ReadModDbPage(page, token);
        string name = ModDbField(html, "Filename");
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\') ||
            name.Any(char.IsControl))
            return null;

        var start = ModDbLinks(page, html).FirstOrDefault(link => ModDbStartPath.IsMatch(link.AbsolutePath.TrimEnd('/')));
        if (start == null) return null;
        var exactSize = Regex.Match(ModDbField(html, "Size"), @"\b(?<bytes>[0-9][0-9,]*)\s+bytes\b", RegexOptions.IgnoreCase);
        long? size = long.TryParse(exactSize.Groups["bytes"].Value, NumberStyles.AllowThousands,
            CultureInfo.InvariantCulture, out long length) ? length : null;
        string md5 = ModDbField(html, "MD5 Hash");
        return new DownloadFile
        {
            Name = name, Url = page, Category = FileNames.Category(name), Size = size,
            ModDbStart = start, Checksum = md5.Length == 32 && md5.All(Uri.IsHexDigit) ? md5 : null
        };
    }

    private async Task<string> ReadModDbPage(Uri page, CancellationToken token)
    {
        using var response = await GetFollowing(page, token, (_, uri) =>
        {
            if (!IsModDbPage(uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("The ModDB page redirected outside the site.");
        });
        response.EnsureSuccessStatusCode();
        return await ReadText(response.Content, token);
    }

    private static IEnumerable<Uri> ModDbLinks(Uri page, string html)
    {
        foreach (Match anchor in Regex.Matches(html, @"<a\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (Uri.TryCreate(page, href, out var link) && IsModDbPage(link))
                yield return new Uri(ModDbOrigin, link.PathAndQuery);
        }
    }

    private static string ModDbField(string html, string label)
    {
        var field = Regex.Match(html, @"<h5\b[^>]*>\s*" + Regex.Escape(label) +
            @"\s*</h5>\s*<span\b[^>]*>(?<value>.*?)</span>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return WebUtility.HtmlDecode(Regex.Replace(field.Groups["value"].Value, "<[^>]*>", "")).Trim();
    }

    internal async Task<DownloadFile> PrepareModDbDownload(DownloadFile file, CancellationToken token)
    {
        if (file.ModDbStart != null) return file;
        var resolved = await ReadModDbItem(file.Url, token);
        if (resolved == null) throw new InvalidDataException("ModDB did not list a public download for this item.");
        if (!string.Equals(file.Name, ModDbListingName(file.Url), StringComparison.Ordinal)) resolved.Name = file.Name;
        return resolved;
    }

    private async Task<HttpResponseMessage> OpenModDbDownload(DownloadFile file,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var start = file.ModDbStart;
        if (!IsModDbPage(start) || start.Scheme != Uri.UriSchemeHttps || !ModDbStartPath.IsMatch(start.AbsolutePath.TrimEnd('/')))
            throw new InvalidDataException("The saved ModDB download address is invalid.");

        string startPath = start.AbsolutePath.TrimEnd('/');
        var listings = startPath.EndsWith("/all", StringComparison.Ordinal) ? new[] { start } :
            new[] { start, new Uri(ModDbOrigin, startPath + "/all") };
        var seen = new HashSet<Uri>();
        foreach (var listing in listings)
        {
            string html = await ReadModDbPage(listing, token);
            foreach (var mirror in ModDbLinks(listing, html))
            {
                if (!mirror.AbsolutePath.StartsWith("/downloads/mirror/", StringComparison.Ordinal) || !seen.Add(mirror)) continue;
                var response = await GetFollowing(mirror, token, (request, address) =>
                {
                    if (address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort || address.UserInfo.Length != 0 ||
                        address.IsLoopback || address.HostNameType != UriHostNameType.Dns || !address.Host.Contains('.'))
                        throw new InvalidDataException("The ModDB mirror redirected to an unsupported address.");
                    if (IsModDbPage(address)) request.Headers.Referrer = listing;
                    setRange(request, address);
                });
                if (response.IsSuccessStatusCode && !IsUnexpectedHtml(response, file) ||
                    response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    return response;
                response.Dispose();
            }
        }
        throw new InvalidDataException("ModDB did not return the file from its listed mirrors.");
    }

    private async Task<DownloadFile> ResolveQueuedModDb(DownloadFile file, CancellationToken token)
    {
        var source = file.Url;
        if (source != null && IsWeb(source) && source.Host is ("moddbdecrypted.com" or "www.moddbdecrypted.com") &&
            source.IsDefaultPort && source.UserInfo.Length == 0)
            source = new Uri(ModDbOrigin, source.PathAndQuery);
        if (!IsModDbItem(source)) return null;
        try
        {
            var current = await ReadModDbItem(source, token);
            if (current != null) current.RelativeFolder = file.RelativeFolder;
            return RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file));
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException)
        {
            return null;
        }
    }
}
