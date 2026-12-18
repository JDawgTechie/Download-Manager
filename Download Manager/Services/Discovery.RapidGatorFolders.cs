using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex RapidGatorFolderCells = new(@"<td\b[^>]*>\s*<a\b(?<attributes>[^>]*)>(?<label>.*?)</a\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex RapidGatorFolderAnchors = new(@"<a\b(?<attributes>[^>]*)>",
        RegexOptions.IgnoreCase);
    private static readonly Regex RapidGatorFolderTitle = new(@"Downloading\s*:\s*</strong>(?<label>.*?)</p\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static string RapidGatorFolderId(Uri address)
    {
        if (address == null || !IsWeb(address) || !address.IsDefaultPort || address.UserInfo.Length != 0 || !IsRapidGatorHost(address))
            return null;
        string[] parts = address.AbsolutePath.Trim('/').Split('/');
        return parts.Length is (2 or 3) && parts[0] == "folder" && parts[1].Length is > 0 and <= 20 &&
            parts[1].All(character => character is >= '0' and <= '9') ? parts[1] : null;
    }

    private static int? RapidGatorFolderPage(Uri address)
    {
        var query = HttpUtility.ParseQueryString(address.Query);
        string page = query["page"];
        if (page == null) return 1;
        return int.TryParse(page, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index > 0 ? index : null;
    }

    private static string RapidGatorLabel(string label) => WebUtility.HtmlDecode(Regex.Replace(label, "<[^>]*>", "")).Trim();

    private static bool SuitableRapidGatorName(string name) => !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") &&
        !name.Contains('/') && !name.Contains('\\') && !name.Any(char.IsControl);

    private async Task<Package> DiscoverRapidGatorFolder(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string rootId = RapidGatorFolderId(source);
        if (rootId == null || account?.Provider != RapidGator || !account.Enabled || string.IsNullOrWhiteSpace(account.Name))
            return null;
        var root = new UriBuilder(source) { Scheme = Uri.UriSchemeHttps, Port = -1, Fragment = "" }.Uri;
        var queue = new Queue<(Uri Address, string Id, string Path)>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { rootId };
        var package = new Package { Name = rootId, Source = root, Destination = destination, Account = account };
        queue.Enqueue((root, rootId, ""));

        while (queue.Count > 0)
        {
            var (folder, folderId, relativePath) = queue.Dequeue();
            if (RapidGatorFolderPage(folder) is not int firstPage) continue;
            var pages = new SortedDictionary<int, Uri> { [firstPage] = folder };
            var seenPages = new HashSet<int> { firstPage };
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (pages.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var page = pages.First();
                pages.Remove(page.Key);
                string html;
                Uri address;
                try
                {
                    using var reply = await GetFollowing(page.Value, token, (_, target) =>
                    {
                        if (target.Scheme != Uri.UriSchemeHttps || RapidGatorFolderId(target) != folderId)
                            throw new InvalidDataException("The Rapidgator folder redirected away from the requested folder.");
                    });
                    reply.EnsureSuccessStatusCode();
                    address = reply.RequestMessage.RequestUri;
                    if (RapidGatorFolderPage(address) != page.Key)
                        throw new InvalidDataException("Rapidgator returned a different folder page.");
                    html = await ReadText(reply.Content, token);
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
                {
                    return null;
                }

                if (folderId == rootId && page.Key == firstPage)
                {
                    string title = RapidGatorLabel(RapidGatorFolderTitle.Match(html).Groups["label"].Value);
                    if (!string.IsNullOrWhiteSpace(title)) package.Name = title;
                }

                foreach (Match link in RapidGatorFolderAnchors.Matches(html))
                {
                    string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                    if (Uri.TryCreate(address, href, out var next) && RapidGatorFolderId(next) == folderId &&
                        next.Scheme == Uri.UriSchemeHttps && RapidGatorFolderPage(next) is int number && seenPages.Add(number))
                        pages.Add(number, next);
                }

                foreach (Match cell in RapidGatorFolderCells.Matches(html))
                {
                    string href = WebUtility.HtmlDecode(ReadHtmlAttribute(cell.Groups["attributes"].Value, "href"));
                    if (!Uri.TryCreate(address, href, out var link)) continue;
                    string label = RapidGatorLabel(cell.Groups["label"].Value);
                    if (RapidGatorFileId(link) is { } fileId && seenFiles.Add(fileId))
                    {
                        string name = SuitableRapidGatorName(label) ? label : fileId;
                        package.Files.Add(new DownloadFile
                        {
                            Name = name, Url = new Uri(RapidGatorOrigin, "file/" + fileId), Category = FileNames.Category(name),
                            RelativeFolder = relativePath, RequiresAccount = true,
                            RapidGatorFile = new RapidGatorDownload(fileId, account.Name, name)
                        });
                    }
                    else if (RapidGatorFolderId(link) is { } childId && visited.Add(childId))
                    {
                        var child = new UriBuilder(link) { Scheme = Uri.UriSchemeHttps, Port = -1, Fragment = "", Query = "" }.Uri;
                        string name = SuitableRapidGatorName(label) ? FileNames.Safe(label) : childId;
                        queue.Enqueue((child, childId, Path.Combine(relativePath, name)));
                    }
                }
            }
        }

        return package.Files.Count == 0 ? null : package;
    }

    internal async Task<DownloadFile> ReadRapidGatorFolderFile(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (file.RapidGatorFile is not { ListedName: not null } selected) return file;
        if (account?.Provider != RapidGator || !string.Equals(account.Name, selected.AccountName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Enable the saved Rapidgator account to download this file.");
        var package = await DiscoverRapidGatorFile(file.Url, file.ResumeFolder, account, token);
        var current = package?.Files.SingleOrDefault();
        if (current == null || current.RapidGatorFile.FileId != selected.FileId ||
            !MatchesQueuedMetadata(file, current, file.Checksum))
            throw new InvalidDataException("Rapidgator could not verify the file selected from the folder.");
        return current;
    }
}
