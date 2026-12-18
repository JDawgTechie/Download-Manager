using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Gigafile = "gigafile.nu";
    private static readonly Regex GigafilePath = new(@"\A/(?<value>[0-9]+-[a-z0-9]{1,100})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GigafileShareId = new(@"\A[a-z0-9_-]{1,120}\z", RegexOptions.IgnoreCase);
    private static readonly Regex GigafileList = new("""\bvar\s+files\s*=\s*(?<json>\[[\s\S]*?\])\s*;""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GigafilePrimary = new("""\bvar\s+file\s*=\s*["'](?<value>[a-z0-9_-]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GigafileSize = new(@"\bvar\s+size\s*=\s*(?<value>[0-9]+)\s*;", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GigafileVisibleName = new("""\bclass\s*=\s*["'][^"']*\bmatomete_file_name\b[^"']*["'][^>]*>(?:\s*<span[^>]*>[^<]*</span>)?\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GigafileZipName = new("""\bclass\s*=\s*["'][^"']*\bmatomete_zip_filename\b[^"']*["'][^>]*>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GigafileFileName = new("""\bdownload\s*\(\s*["'](?<id>[a-z0-9_-]+)["'][^>]*>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool GigafilePage(Uri source) => IsPostVideoAddress(source, Gigafile) &&
        source.Host != Gigafile && source.Host.Substring(0, source.Host.Length - Gigafile.Length - 1).All(char.IsDigit) &&
        GigafilePath.IsMatch(source.AbsolutePath);

    private async Task<Package> DiscoverGigafile(Uri source, string destination, CancellationToken token, bool includeArchive = false)
    {
        if (!GigafilePage(source)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, Gigafile, token);
        if (html == null || !GigafilePage(page)) return null;
        var package = new Package { Source = source, Destination = destination, Name = FilePageValue(GigafilePath, page.AbsolutePath) };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = GigafileVisibleName.Matches(html).Cast<Match>().Select(match => WebUtility.HtmlDecode(match.Groups["value"].Value).Trim()).ToArray();
        var namedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in GigafileFileName.Matches(html))
            namedFiles[match.Groups["id"].Value] = WebUtility.HtmlDecode(match.Groups["value"].Value).Trim();
        var items = GigafileList.Match(html);
        if (items.Success)
        {
            var entries = ArdObjects(Parse("{\"files\":" + items.Groups["json"].Value + "}"), "files");
            for (int index = 0; index < entries.Length; index++)
            {
                var entry = entries[index];
                string id = Get(entry, "file");
                if (id == null || !GigafileShareId.IsMatch(id) || !seen.Add(id)) continue;
                string name = Get(entry, "name") ?? (names.Length == entries.Length ? names[index] : null);
                if (string.IsNullOrWhiteSpace(name)) namedFiles.TryGetValue(id, out name);
                AddTransfer(id, name ?? id, Number(entry, "size"), false);
            }
        }
        bool noFiles = package.Files.Count == 0;
        if (noFiles || includeArchive)
        {
            string id = FilePageValue(GigafilePrimary, html);
            if (!GigafileShareId.IsMatch(id)) return noFiles ? null : package;
            bool archive = Regex.IsMatch(html, """\bdownload_zip\s*\(\s*['"]""" + Regex.Escape(id) + """['"]""",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            if (!noFiles && !archive) return package;
            string name = archive ? FilePageValue(GigafileZipName, html) : null;
            if (string.IsNullOrWhiteSpace(name)) namedFiles.TryGetValue(id, out name);
            if (string.IsNullOrWhiteSpace(name)) name = id + (archive ? ".zip" : "");
            AddTransfer(id, name, long.TryParse(FilePageValue(GigafileSize, html), out long size) ? size : (long?)null, archive);
        }
        return package;

        void AddTransfer(string id, string name, long? size, bool archive)
        {
            var address = new Uri(page, (archive ? "/dl_zip.php" : "/download.php") + "?file=" + Uri.EscapeDataString(id));
            AddEGalleryFile(package, address, name, size);
            var file = package.Files.Last();
            file.FFilePage = new PublishedFilePage(Gigafile, page, null, null);
            file.HasEstimatedSize = archive && size.HasValue;
            file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
        }
    }

    private async Task<DownloadFile> ResolveQueuedGigafile(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var page = GigafilePage(saved.FFilePage?.Page) ? saved.FFilePage.Page :
            GigafilePage(saved.Url) ? saved.Url : GigafilePage(source) ? source : null;
        if (page == null) return null;
        bool hasDelivery = IsPostVideoAddress(saved.Url, Gigafile) &&
            saved.Url.AbsolutePath is "/dl_zip.php" or "/download.php";
        string id = hasDelivery ? HttpUtility.ParseQueryString(saved.Url.Query)["file"] : null;
        if (hasDelivery && (!GigafileShareId.IsMatch(id ?? "") || saved.Url.Host != page.Host)) return null;
        var package = await DiscoverGigafile(page, destination, token,
            includeArchive: saved.Url?.AbsolutePath == "/dl_zip.php" || FileNames.Extension(saved.Name).Equals(".zip", StringComparison.OrdinalIgnoreCase));
        var available = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (!hasDelivery || file.Url.AbsolutePath == saved.Url.AbsolutePath &&
                HttpUtility.ParseQueryString(file.Url.Query)["file"] == id)).Take(2).ToArray();
        if (available?.Length != 1) return null;
        var current = available[0];
        if (saved.Size is > 0 && !saved.HasEstimatedSize && (current.HasEstimatedSize || current.Size != saved.Size))
        {
            current.HasEstimatedSize = true;
            using var probe = await OpenFFilePage(current, null, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token, allowBrowser: false);
            current.Size = probe.StatusCode switch
            {
                HttpStatusCode.PartialContent when probe.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
                HttpStatusCode.OK => probe.Content.Headers.ContentLength,
                _ => null
            };
            current.HasEstimatedSize = false;
        }
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private static Uri ResolveGigafile(DownloadFile file)
    {
        if (!GigafilePage(file.FFilePage.Page) || !IsTakefileOrigin(file.FFilePage.Page, file.Url) ||
            file.Url.AbsolutePath is not ("/dl_zip.php" or "/download.php") ||
            !GigafileShareId.IsMatch(HttpUtility.ParseQueryString(file.Url.Query)["file"] ?? ""))
            throw new InvalidDataException("The saved Gigafile download is invalid.");
        return file.Url;
    }
}
