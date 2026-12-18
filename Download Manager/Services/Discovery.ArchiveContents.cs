using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private async Task<Package> ReadArchiveContents(Uri source, string destination, SavedAccount account,
        string desiredMember, CancellationToken token)
    {
        var package = new Package { Source = source, Name = "Archive contents", Destination = destination, Account = account };
        Uri listing = source;
        Uri archiveAddress = source.AbsolutePath.StartsWith("/download/", StringComparison.Ordinal) ? source : null;
        if (source.AbsolutePath.EndsWith("/view_archive.php", StringComparison.OrdinalIgnoreCase))
        {
            var query = ArchiveQuery(source);
            var archivePaths = query["archive"].Take(2).ToArray();
            var memberPaths = query["file"].Take(2).ToArray();
            if (archivePaths.Length != 1 || memberPaths.Length > 1) return package;
            string archive = archivePaths[0];
            desiredMember ??= memberPaths.FirstOrDefault();
            archiveAddress = ArchiveViewerContainer(source, archive);
            package.Name = string.IsNullOrWhiteSpace(archive) ? package.Name : archive.TrimEnd('/').Split('/').Last();
            listing = new UriBuilder(source)
            {
                Query = string.Join("&", query.Where(group => group.Key != "file")
                    .SelectMany(group => group.Select(value => Uri.EscapeDataString(group.Key) + "=" + Uri.EscapeDataString(value))))
            }.Uri;
        }
        else
        {
            package.Name = Uri.UnescapeDataString(source.AbsolutePath.TrimEnd('/').Split('/').Last());
        }

        bool folder = desiredMember?.EndsWith("/", StringComparison.Ordinal) == true;
        if (desiredMember != null && (!desiredMember.TrimEnd('/').Split('/').All(IsArchiveFileSegment) ||
            folder && archiveAddress == null)) return package;
        ArchiveSession session = account == null ? null : await ArchiveAccount(account, token);
        using var response = await GetFollowing(listing, token, (request, uri) =>
        {
            if (!IsHost(uri, Archive) || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                listing.Scheme == Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("Archive.org redirected outside its archive listing service.");
            AddArchiveCookies(request, uri, session);
        });
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new InvalidDataException("Archive.org requires an account with access to this archive.");
        response.EnsureSuccessStatusCode();
        string contentType = response.Content.Headers.ContentType?.MediaType;
        if (contentType is not ("text/html" or "application/xhtml+xml"))
        {
            if (desiredMember == null)
                AddDirect(package, listing, package.Name, response.Content.Headers.ContentLength);
            return package;
        }

        string html = await ReadText(response.Content, token);
        string archivePath = archiveAddress == null ? null : Uri.UnescapeDataString(archiveAddress.AbsolutePath).TrimEnd('/') + "/";
        var seen = new HashSet<Uri>();
        foreach (Match row in Regex.Matches(html, @"<tr\b[^>]*>.*?</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var href = Regex.Match(row.Value, "href\\s*=\\s*['\"](?<url>[^'\"]+)['\"]", RegexOptions.IgnoreCase);
            if (!href.Success || !Uri.TryCreate(ArchiveOrigin, WebUtility.HtmlDecode(href.Groups["url"].Value), out Uri fileUrl) ||
                fileUrl.Scheme != "https" || !fileUrl.IsDefaultPort || fileUrl.UserInfo.Length != 0 || !IsHost(fileUrl, Archive) ||
                !fileUrl.AbsolutePath.StartsWith("/download/", StringComparison.OrdinalIgnoreCase)) continue;
            string path = Uri.UnescapeDataString(fileUrl.AbsolutePath);
            if (archivePath != null && !path.StartsWith(archivePath, StringComparison.Ordinal)) continue;
            string member = archivePath == null ? path.Split('/').Last() : path.Substring(archivePath.Length);
            string[] segments = member.Split('/');
            if (segments.Any(segment => !IsArchiveFileSegment(segment))) continue;
            if (desiredMember != null && !(folder ? member.StartsWith(desiredMember, StringComparison.Ordinal) :
                string.Equals(member, desiredMember, StringComparison.Ordinal))) continue;
            if (!seen.Add(fileUrl)) continue;
            string name = segments.Last();
            var size = Regex.Match(row.Value, "id\\s*=\\s*['\"]size['\"]\\s*>\\s*(\\d+)", RegexOptions.IgnoreCase);
            package.Files.Add(new DownloadFile
            {
                Url = fileUrl, Name = name, Category = FileNames.Category(name),
                Size = long.TryParse(size.Groups[1].Value, out long bytes) ? Length(bytes) : null,
                RelativeFolder = segments.Length > 1 ? Path.Combine(segments.Take(segments.Length - 1).Select(FileNames.Safe).ToArray()) : null
            });
        }
        if (desiredMember != null && !folder && package.Files.Count > 1) package.Files.Clear();
        return package;
    }

    private static Uri ArchiveViewerContainer(Uri viewer, string path) => path?.StartsWith("/", StringComparison.Ordinal) == true
        ? ArchiveStorageLink(new UriBuilder(viewer) { Path = path, Query = "", Fragment = "" }.Uri) : null;

    private static Uri ArchiveViewerMember(Uri viewer)
    {
        var query = ArchiveQuery(viewer);
        var archives = query["archive"].Take(2).ToArray();
        var files = query["file"].Take(2).ToArray();
        if (archives.Length != 1 || files.Length != 1 || !files[0].Split('/').All(IsArchiveFileSegment) ||
            ArchiveViewerContainer(viewer, archives[0]) is not { } archive) return null;
        return new Uri(archive.AbsoluteUri.TrimEnd('/') + "/" + string.Join("/", files[0].Split('/').Select(Uri.EscapeDataString)));
    }

    private static Dictionary<string, object> ArchiveMemberContainer(Dictionary<string, object> metadata, string path) =>
        metadata == null ? null : ArchiveMetadataFiles(metadata).Where(row => Number(row, "filecount") > 0)
            .Where(row => Get(row, "name") is { Length: > 0 } name && name.Split('/').All(IsArchiveFileSegment) &&
                path.StartsWith(name + "/", StringComparison.Ordinal))
            .OrderByDescending(row => Get(row, "name").Length).FirstOrDefault();

    private static Uri ArchiveMemberListing(string identifier, string container) => new(ArchiveOrigin,
        "download/" + Uri.EscapeDataString(identifier) + "/" + string.Join("/", container.Split('/').Select(Uri.EscapeDataString)) + "/");

    private static void AddArchiveCookies(HttpRequestMessage request, Uri url, ArchiveSession session)
    {
        if (session == null || url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort ||
            url.UserInfo.Length != 0 || !IsHost(url, Archive)) return;
        string cookies = session.Cookies.GetCookieHeader(url);
        if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
    }
}
