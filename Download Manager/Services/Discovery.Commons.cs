using System.Collections;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string WikiImageQuery = "/w/api.php?action=query&format=json" +
        "&prop=imageinfo&iiprop=url%7Csize%7Csha1";
    private const string CommonsApi = "https://commons.wikimedia.org" + WikiImageQuery;
    private static readonly Regex WikipediaHost = new(@"\A[a-z][a-z0-9-]*\.(?:m\.)?wikipedia\.org\z", RegexOptions.CultureInvariant);

    private static string CommonsFileTitle(Uri url)
    {
        if (url is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } ||
            !IsWeb(url) || url.Host != "commons.wikimedia.org")
            return null;
        string path = Uri.UnescapeDataString(url.AbsolutePath);
        return path.StartsWith("/wiki/File:", StringComparison.OrdinalIgnoreCase) && path.Length > "/wiki/File:".Length
            ? path.Substring("/wiki/".Length) : null;
    }

    private async Task DiscoverCommonsFile(Package package, string title, CancellationToken token)
    {
        var file = await ReadWikimediaOriginal("commons.wikimedia.org", title, token)
            ?? throw new FileNotFoundException("Wikimedia Commons did not provide the original file.");
        package.Name = file.Name;
        package.Files.Add(file);
    }

    private static DownloadFile CommonsOriginal(Dictionary<string, object> page)
    {
        if (page == null || !page.TryGetValue("imageinfo", out var images) || images is not IList versions ||
            versions.Count == 0 || versions[0] is not Dictionary<string, object> original ||
            !Uri.TryCreate(Get(original, "url"), UriKind.Absolute, out var fileUrl) ||
            fileUrl.Scheme != Uri.UriSchemeHttps || fileUrl.Host != "upload.wikimedia.org" ||
            !fileUrl.IsDefaultPort || fileUrl.UserInfo.Length != 0)
            return null;

        string name = FileNames.Safe(Uri.UnescapeDataString(fileUrl.Segments.Last()));
        string checksum = Get(original, "sha1");
        return new DownloadFile
        {
            Name = name,
            Url = fileUrl,
            Size = Number(original, "size"),
            Category = FileNames.Category(name),
            Checksum = checksum?.Length == 40 && checksum.All(Uri.IsHexDigit) ? checksum : null
        };
    }

    private async Task<Package> DiscoverWikipediaMedia(Uri source, string destination, CancellationToken token)
    {
        string title = WikipediaMediaTitle(source);
        if (title == null) return null;

        string host = source.Host.Replace(".m.wikipedia.org", ".wikipedia.org");
        if (await ReadWikimediaOriginal(host, title, token) is not { } file) return null;
        var package = new Package { Source = source, Destination = destination, Name = file.Name };
        package.Files.Add(file);
        return package;
    }

    private static string WikipediaMediaTitle(Uri source)
    {
        if (source is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } || !IsWeb(source) ||
            !WikipediaHost.IsMatch(source.Host) || !source.AbsolutePath.StartsWith("/wiki/", StringComparison.Ordinal))
            return null;

        const string fragmentPrefix = "#/media/";
        const string pathMarker = "/media/";
        string path = source.AbsolutePath.Substring("/wiki/".Length);
        int marker = path.IndexOf(pathMarker, StringComparison.Ordinal);
        string encodedTitle = source.Fragment.StartsWith(fragmentPrefix, StringComparison.Ordinal)
            ? source.Fragment.Substring(fragmentPrefix.Length)
            : marker >= 0 ? path.Substring(marker + pathMarker.Length) : path;
        string title = Uri.UnescapeDataString(encodedTitle);
        return title.IndexOf(':') > 0 && !title.Contains('/') ? title : null;
    }

    private async Task<DownloadFile> ReadWikimediaOriginal(string host, string title, CancellationToken token)
    {
        var endpoint = new Uri("https://" + host + WikiImageQuery + "&redirects=1&titles=" + Uri.EscapeDataString(title));
        var json = await GetJson(endpoint, token);
        var page = Map(Map(json, "query"), "pages")?.Values.OfType<Dictionary<string, object>>().FirstOrDefault();
        return Number(page, "ns") == 6 ? CommonsOriginal(page) : null;
    }

    private async Task<DownloadFile> ResolveQueuedWikimediaFile(DownloadFile file, Uri originalSource, CancellationToken token)
    {
        var source = file.Url;
        if (source == null || file.RequiresAccount) return null;
        string title = CommonsFileTitle(source) ?? WikipediaMediaTitle(source);
        string host = source.Host.Replace(".m.wikipedia.org", ".wikipedia.org");
        if (title == null && source.Host == "upload.wikimedia.org" && source.IsDefaultPort && source.UserInfo.Length == 0)
        {
            title = CommonsFileTitle(originalSource) ?? WikipediaMediaTitle(originalSource);
            if (title != null)
                host = originalSource.Host.Replace(".m.wikipedia.org", ".wikipedia.org");
            else
            {
                string[] parts = source.AbsolutePath.Trim('/').Split('/');
                if (parts.Length != 5 || parts[0] != "wikipedia" || parts[1] != "commons" ||
                    parts[2].Length != 1 || parts[3].Length != 2 || !parts[2].All(Uri.IsHexDigit) || !parts[3].All(Uri.IsHexDigit))
                    return null;
                string name = Uri.UnescapeDataString(parts[4]);
                if (name.Length == 0 || name.IndexOfAny(new[] { '/', '\\' }) >= 0) return null;
                title = "File:" + name;
                host = "commons.wikimedia.org";
            }
        }
        if (title == null) return null;

        var current = await ReadWikimediaOriginal(host, title, token);
        if (source.Host == "upload.wikimedia.org" &&
            (current == null || current.Url.AbsolutePath != source.AbsolutePath)) return null;
        return RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file));
    }

    private async Task<Package> DiscoverCommonsCategory(Uri source, string destination, CancellationToken token)
    {
        if (!IsWeb(source) || source.Host != "commons.wikimedia.org" || !source.IsDefaultPort ||
            source.UserInfo.Length != 0 || source.Query.Length != 0)
            return null;

        const string prefix = "/wiki/Category:";
        string path = Uri.UnescapeDataString(source.AbsolutePath);
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || path.Length == prefix.Length)
            return null;

        string name = path.Substring(prefix.Length);
        var package = new Package { Source = source, Destination = destination, Name = name.Replace('_', ' ') };
        string query = CommonsApi + "&generator=categorymembers&gcmtype=file&gcmlimit=100&iilimit=1&gcmtitle=" +
            Uri.EscapeDataString("Category:" + name);
        string continuation = "";
        var seenContinuations = new HashSet<string>(StringComparer.Ordinal);
        var foundFiles = new HashSet<Uri>();
        while (seenContinuations.Add(continuation))
        {
            token.ThrowIfCancellationRequested();
            var json = await GetJson(new Uri(query + continuation), token);
            if (Map(json, "error") != null)
                throw new InvalidDataException("Wikimedia Commons could not list this category.");

            var pages = Map(Map(json, "query"), "pages");
            if (pages != null)
            {
                foreach (var page in pages.Values.OfType<Dictionary<string, object>>())
                {
                    var file = CommonsOriginal(page);
                    if (file != null && foundFiles.Add(file.Url)) package.Files.Add(file);
                }
            }

            var next = Map(json, "continue");
            if (next == null) return package.Files.Count == 0 ? null : package;
            continuation = "";
            foreach (string key in new[] { "continue", "gcmcontinue", "iicontinue" })
                if (Get(next, key) is { Length: > 0 } value)
                    continuation += "&" + key + "=" + Uri.EscapeDataString(value);
        }
        throw new InvalidDataException("Wikimedia Commons repeated a category page.");
    }
}
