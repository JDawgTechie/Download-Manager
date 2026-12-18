using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex GoogleDriveFolderPath = new(
        @"\A/drive/(?:u/[0-9]+/)?folders/([A-Za-z0-9_-]+)/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex GoogleDriveFolderAnchor = new(
        @"<a\b(?<attributes>[^>]*)>(?<body>.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline,
        TimeSpan.FromSeconds(1));
    private static readonly Regex GoogleDriveEntryTitle = new(
        @"<(?:div|span)\b[^>]*\bclass\s*=\s*[""'][^""']*\bflip-entry-title\b[^""']*[""'][^>]*>(?<name>.*?)</(?:div|span)\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static (string Id, string ResourceKey) GoogleDriveFolderIdentity(Uri source)
    {
        if (source == null || !IsWeb(source) || source.Host != GoogleDrive || !source.IsDefaultPort || source.UserInfo.Length != 0)
            return default;
        var query = HttpUtility.ParseQueryString(source.Query);
        var match = GoogleDriveFolderPath.Match(source.AbsolutePath);
        string id = match.Success ? match.Groups[1].Value :
            source.AbsolutePath.TrimEnd('/') is "/folderview" or "/embeddedfolderview" ? query["id"] : null;
        string key = query["resourcekey"];
        return GoogleDriveToken(id) && (key == null || GoogleDriveToken(key)) ? (id, key) : default;
    }

    private async Task<Package> DiscoverGoogleDriveFolder(Uri source, string destination, CancellationToken token)
    {
        var (id, key) = GoogleDriveFolderIdentity(source);
        if (id == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = "Google Drive Folder" };
        try
        {
            bool complete = await ReadGoogleDriveFolder(package, id, key, "", 0, new HashSet<string>(StringComparer.Ordinal), token);
            return complete && package.Files.Count != 0 ? package : null;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or
            InvalidDataException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private async Task<bool> ReadGoogleDriveFolder(Package package, string id, string key, string relative, int depth,
        HashSet<string> visited, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!visited.Add(id)) return true;
        if (depth > 64) return false;
        var address = new Uri("https://drive.google.com/embeddedfolderview?id=" + id +
            (key == null ? "" : "&resourcekey=" + key));
        using var response = await GetFollowing(address, token, (_, uri) =>
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Host != GoogleDrive)
                throw new InvalidDataException("Google Drive redirected outside its public folder service.");
        });
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return false;
        string html = await ReadText(response.Content, token);
        var titles = GoogleDriveEntryTitle.Matches(html);
        if (titles.Count >= 500 || Regex.IsMatch(html, @"\brel\s*=\s*[""']next[""']", RegexOptions.IgnoreCase))
            return false;
        if (depth == 0)
        {
            string title = Regex.Match(html, @"<title>\s*([^<]+?)\s*</title>", RegexOptions.IgnoreCase).Groups[1].Value;
            title = WebUtility.HtmlDecode(title).Trim();
            const string suffix = " - Google Drive";
            if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) title = title.Substring(0, title.Length - suffix.Length);
            if (!string.IsNullOrWhiteSpace(title) && !title.Equals("Google Drive", StringComparison.OrdinalIgnoreCase))
            {
                package.Name = title;
                package.UseSubfolder = true;
            }
        }

        int parsedTitles = 0;
        var seen = new HashSet<Uri>();
        foreach (Match anchor in GoogleDriveFolderAnchor.Matches(html))
        {
            var title = GoogleDriveEntryTitle.Match(anchor.Groups["body"].Value);
            if (!title.Success) continue;
            parsedTitles++;
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            string name = WebUtility.HtmlDecode(Regex.Replace(title.Groups["name"].Value, "<[^>]*>", "")).Trim();
            if (!Uri.TryCreate(address, href, out var link) || string.IsNullOrWhiteSpace(name)) return false;

            var (childId, childKey) = GoogleDriveFolderIdentity(link);
            if (childId != null)
            {
                if (!await ReadGoogleDriveFolder(package, childId, childKey, Path.Combine(relative, FileNames.Safe(name)),
                    depth + 1, visited, token))
                    return false;
                continue;
            }

            var workspace = GoogleWorkspaceExport(link);
            var fileAddress = workspace?.Address ?? GoogleDriveDownloadAddress(link);
            if (fileAddress == null) return false;
            if (!seen.Add(fileAddress)) continue;
            if (workspace != null) name = GoogleWorkspaceFileName(name, workspace);
            package.Files.Add(new DownloadFile
            {
                Name = name, Url = fileAddress, Category = FileNames.Category(name), RelativeFolder = relative
            });
        }
        return parsedTitles == titles.Count && (parsedTitles > 0 ||
            Regex.IsMatch(html, @"<div\b[^>]*\bclass\s*=\s*[""']flip-entries[""'][^>]*>\s*</div\s*>",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)));
    }
}
