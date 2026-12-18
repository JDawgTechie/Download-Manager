using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Cloudup = "cloudup.com";
    private static readonly Uri CloudupOrigin = new("https://cloudup.com/");
    private static readonly Regex CloudupPath = new(@"\A/(?<id>[ic][a-zA-Z0-9_-]{10})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CloudupDownloadPath = new(@"\A/files/(?<id>i[a-zA-Z0-9_-]{10})/download/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CloudupBootstrap = new(
        """JSON\.parse\s*\(\s*decodeURIComponent\s*\(\s*["'](?<json>[^"']+)["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex CloudupSession = new(
        """\b(?<name>csrfToken|mydb_socket_id)\s*=\s*["'](?<value>[a-zA-Z0-9_:.=+/-]{1,512})["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string CloudupId(Uri source) =>
        IsPostVideoAddress(source, Cloudup) ? CloudupPath.Match(source.AbsolutePath).Groups["id"].Value : "";

    private async Task<(Dictionary<string, object> Listing, string Html)> ReadCloudupPage(Uri page, CancellationToken token)
    {
        var (_, html) = await ReadPublicVideoPost(page, Cloudup, token);
        if (html == null) return default;
        string encoded = CloudupBootstrap.Match(html).Groups["json"].Value;
        if (encoded.Length == 0) return default;
        return (Parse(Uri.UnescapeDataString(WebUtility.HtmlDecode(encoded))), html);
    }

    private async Task<Dictionary<string, object>> ReadCloudupFile(string id, Uri page, string html, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(CloudupOrigin, $"files/{id}?mydb=1"));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = page;
        foreach (Match variable in CloudupSession.Matches(html))
        {
            string header = variable.Groups["name"].Value == "csrfToken" ? "X-CSRF-Token" : "X-MyDB-SocketId";
            request.Headers.TryAddWithoutValidation(header, variable.Groups["value"].Value);
        }
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        var data = Parse(await ReadText(response.Content, token));
        return Get(data, "type") == "file" && !ArdFlag(data, "removed") && !ArdFlag(data, "downloadDisabled") &&
            Get(data, "downloadable") != "False" ? data : null;
    }

    private async Task<Package> DiscoverCloudup(Uri source, string destination, CancellationToken token)
    {
        string root = CloudupId(source);
        if (root.Length == 0) return null;
        var package = new Package { Source = new Uri(CloudupOrigin, root), Destination = destination };
        var pending = new Queue<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue(root);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            string id = pending.Dequeue();
            if (!seen.Add(id)) continue;
            var page = new Uri(CloudupOrigin, id);
            var (listing, html) = await ReadCloudupPage(page, token);
            if (listing == null || ArdFlag(listing, "removed") || ArdFlag(listing, "downloadDisabled")) continue;
            package.Name ??= FileNames.Safe(Get(listing, "title") ?? id);
            if (id[0] == 'c')
            {
                if (listing.TryGetValue("items", out var entries) && entries is IList items)
                    foreach (var item in items)
                    {
                        string child = item is Dictionary<string, object> row ? Get(row, "id") : item as string;
                        if (child != null && CloudupPath.IsMatch("/" + child)) pending.Enqueue(child);
                    }
                continue;
            }
            var metadata = await ReadCloudupFile(id, page, html, token);
            string label = Get(metadata, "filename");
            if (string.IsNullOrWhiteSpace(label)) continue;
            string name = FileNames.Safe(label);
            package.Files.Add(new DownloadFile { Url = page, Name = name, Category = FileNames.Category(name), Size = Number(metadata, "size") });
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenCloudup(DownloadFile file, string id, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var (_, html) = await ReadCloudupPage(file.Url, token);
        var info = html == null ? null : await ReadCloudupFile(id, file.Url, html, token);
        string name = Get(info, "filename");
        if (string.IsNullOrWhiteSpace(name) || !string.Equals(FileNames.Safe(name), file.Name, StringComparison.OrdinalIgnoreCase) ||
            file.Size is long size && Number(info, "size") != size)
            throw new IOException("Cloudup did not return a downloadable file matching the saved item.");
        var delivery = new Uri(CloudupOrigin, $"files/{id}/download");
        var response = await GetFollowing(delivery, token, (request, target) =>
        {
            if (target.Scheme != "https" || !(IsPostVideoAddress(target, Cloudup) || IsPostVideoAddress(target, "cldup.com")))
                throw new InvalidDataException("The file redirected outside Cloudup.");
            if (IsPostVideoAddress(target, Cloudup)) request.Headers.Referrer = file.Url;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Cloudup returned a page instead of the file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedCloudup(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        string id = CloudupId(saved.Url);
        if (id.Length == 0 && IsPostVideoAddress(saved.Url, Cloudup))
            id = CloudupDownloadPath.Match(saved.Url.AbsolutePath).Groups["id"].Value;
        var original = id.Length > 0 ? new Uri(CloudupOrigin, id) :
            IsPostVideoAddress(saved.Url, "cldup.com") || IsPostVideoAddress(saved.Url, Cloudup) ? source : null;
        var package = await DiscoverCloudup(original, destination, token);
        var matches = package?.Files.Where(item => item.Size == saved.Size && string.Equals(item.Name, saved.Name, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        return matches?.Length == 1 ? RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved)) : null;
    }
}
