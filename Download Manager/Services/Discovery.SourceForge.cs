using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string SourceForge = "sourceforge.net";
    private static readonly Uri SourceForgeSite = new("https://sourceforge.net/");
    private static readonly Uri SourceForgeMirrors = new("https://downloads.sourceforge.net/");

    private static bool IsSourceForgeSite(Uri source) =>
        IsWeb(source) && source.Host is (SourceForge or "www.sourceforge.net") &&
        source.IsDefaultPort && source.UserInfo.Length == 0;

    private Task<Package> DiscoverSourceForgeFile(Uri source, string destination, CancellationToken token)
    {
        if (!IsSourceForgeSite(source))
            return Task.FromResult<Package>(null);

        string[] segments = source.AbsolutePath.Trim('/').Split('/');
        if (segments.Length < 5 || segments[0] != "projects" || segments[2] != "files" ||
            segments.Last() != "download" || segments.Any(string.IsNullOrEmpty))
            return Task.FromResult<Package>(null);

        bool latest = segments.Length == 5 && segments[3] == "latest";
        var address = new UriBuilder(source) { Scheme = Uri.UriSchemeHttps, Port = -1, Fragment = "" };
        if (!latest)
        {
            address.Host = "downloads.sourceforge.net";
            address.Path = "/project/" + segments[1] + "/" + string.Join("/", segments.Skip(3).Take(segments.Length - 4));
        }
        return DiscoverHttpAttachment(source, address.Uri, destination, token);
    }

    private static bool TrySourceForgePath(Uri source, out string project, out string[] path, bool stripDownload = true)
    {
        project = null;
        path = null;
        if (!IsSourceForgeSite(source)) return false;
        string[] segments = source.AbsolutePath.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        if (segments.Length == 2 && segments[0] == "settings" && segments[1] == "mirror_choices")
        {
            var query = HttpUtility.ParseQueryString(source.Query);
            project = query["projectname"];
            path = query["filename"]?.Trim('/').Split('/');
        }
        else if (segments.Length >= 3 && segments[0] == "projects" && segments[2] == "files")
        {
            project = segments[1];
            path = segments.Skip(3).ToArray();
            if (stripDownload && path.Length > 1 && path.Last() == "download" && !source.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
                path = path.Take(path.Length - 1).ToArray();
        }
        return project != null && Regex.IsMatch(project, @"\A[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant) &&
            path != null && path.All(IsSourceForgeEntryName);
    }

    private static bool IsSourceForgeEntryName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") &&
        !name.Contains('/') && !name.Contains('\\') && !name.Any(char.IsControl);

    private static Uri SourceForgeAddress(string project, IEnumerable<string> path, bool mirror)
    {
        string prefix = mirror ? $"project/{project}" : $"projects/{project}/files";
        string suffix = string.Join("/", path.Select(Uri.EscapeDataString));
        return new Uri(mirror ? SourceForgeMirrors : SourceForgeSite, prefix + "/" + suffix);
    }

    private async Task<Package> DiscoverSourceForgeListing(Uri source, string destination, CancellationToken token,
        string savedChecksum = null)
    {
        if (!TrySourceForgePath(source, out string project, out string[] path) ||
            path.Length == 1 && path[0] == "latest") return null;

        var package = new Package { Source = source, Destination = destination, Name = path.LastOrDefault() ?? project };
        bool explicitFile = source.AbsolutePath.EndsWith("/download", StringComparison.Ordinal) ||
            source.AbsolutePath == "/settings/mirror_choices";
        if (!explicitFile)
        {
            var directory = await GetSourceForgeListing(project, path, token);
            if (directory != null)
            {
                var pending = new Queue<(string[] Path, string Folder, Dictionary<string, object> Listing)>();
                pending.Enqueue((path, null, directory));
                while (pending.Count > 0)
                {
                    token.ThrowIfCancellationRequested();
                    var (current, folder, listing) = pending.Dequeue();
                    listing ??= await GetSourceForgeListing(project, current, token)
                        ?? throw new InvalidDataException("SourceForge did not return a complete folder listing.");
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (object item in listing.Values)
                    {
                        var entry = item as Dictionary<string, object>;
                        string name = Get(entry, "name");
                        if (!IsSourceForgeEntryName(name) || !seen.Add(name))
                            throw new InvalidDataException("SourceForge returned a duplicate or invalid file name.");
                        string[] child = current.Append(name).ToArray();
                        if (!IsSourceForgeChild(entry, project, child))
                            throw new InvalidDataException("SourceForge returned a listing entry outside the requested folder.");
                        string kind = Get(entry, "type");
                        if (kind == "d" || kind == null && entry.TryGetValue("downloadable", out object downloadable) && downloadable is false)
                            pending.Enqueue((child, Path.Combine(folder ?? "", FileNames.Safe(name)), null));
                        else if (SourceForgeListedFile(project, child, folder, entry) is { } file)
                            package.Files.Add(file);
                    }
                }
                return package.Files.Count == 0 ? null : package;
            }
        }

        if (path.Length == 0) return null;
        var parent = await GetSourceForgeListing(project, path.Take(path.Length - 1).ToArray(), token);
        var selected = parent?.Values.OfType<Dictionary<string, object>>()
            .SingleOrDefault(entry => Get(entry, "name") == path.Last());
        if (selected == null || !IsSourceForgeChild(selected, project, path) ||
            SourceForgeListedFile(project, path, null, selected, savedChecksum) is not { } result)
            return null;
        package.Files.Add(result);
        return package;
    }

    private async Task<Dictionary<string, object>> GetSourceForgeListing(string project, string[] path, CancellationToken token)
    {
        using var response = await GetFollowing(SourceForgeAddress(project, path, false), token);
        var address = response.RequestMessage.RequestUri;
        if (!response.IsSuccessStatusCode || !TrySourceForgePath(address, out string resolved, out string[] current, stripDownload: false) ||
            address.Scheme != Uri.UriSchemeHttps || resolved != project || !current.SequenceEqual(path))
            return null;
        string html = await ReadText(response.Content, token);
        var start = Regex.Match(html, @"\bnet\s*\.\s*sf\s*\.\s*files\s*=\s*\{", RegexOptions.CultureInvariant);
        if (!start.Success) return null;
        int begin = start.Index + start.Length - 1;
        int depth = 0;
        bool quoted = false;
        for (int index = begin; index < html.Length; index++)
        {
            char character = html[index];
            if (quoted && character == '\\') { index++; continue; }
            if (character == '"') quoted = !quoted;
            if (quoted) continue;
            if (character == '{') depth++;
            if (character == '}' && --depth == 0)
                return Parse(html.Substring(begin, index - begin + 1));
        }
        throw new InvalidDataException("SourceForge returned an incomplete file index.");
    }

    private static bool IsSourceForgeChild(Dictionary<string, object> entry, string project, string[] path) =>
        Uri.TryCreate(SourceForgeSite, Get(entry, "url"), out var address) &&
        TrySourceForgePath(address, out string owner, out string[] listed, stripDownload: false) && owner == project && listed.SequenceEqual(path);

    private static DownloadFile SourceForgeListedFile(string project, string[] path, string folder,
        Dictionary<string, object> entry, string savedChecksum = null)
    {
        if (!entry.TryGetValue("downloadable", out object downloadable) || downloadable is not true ||
            Get(entry, "vscan")?.ToLowerInvariant() is "infected" or "malware" or "virus")
            return null;
        string name = path.Last();
        return new DownloadFile
        {
            Name = name, Url = SourceForgeAddress(project, path, true), Category = FileNames.Category(name),
            Size = Number(entry, "size"), RelativeFolder = folder,
            Checksum = PreferredQueuedDigest(savedChecksum, ReadHexDigest(entry, "sha1", 40), ReadHexDigest(entry, "md5", 32))
        };
    }

    private async Task<DownloadFile> ResolveQueuedSourceForgeFile(DownloadFile file, string destination, CancellationToken token)
    {
        var source = file.Url;
        if (IsWeb(source) && source.Host is ("sourceforgedecrypted.net" or "www.sourceforgedecrypted.net") && source.UserInfo.Length == 0)
            source = new UriBuilder(source) { Scheme = Uri.UriSchemeHttps, Host = SourceForge, Port = -1 }.Uri;
        if (!TrySourceForgePath(source, out string project, out string[] path) || path.Length == 0 || path.Last() == "latest")
            return null;
        var download = new Uri(SourceForgeAddress(project, path, false).AbsoluteUri + "/download");
        string checksum = ReadQueuedChecksum(file);
        var package = await DiscoverSourceForgeListing(download, destination, token, checksum);
        var candidate = package?.Files.SingleOrDefault();
        return RestoreIdentifiedQueuedFile(file, candidate, checksum);
    }
}
