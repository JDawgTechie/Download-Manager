using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri KoofrOrigin = new("https://app.koofr.net/");
    private static readonly Regex KoofrShare = new(
        @"\A/links/(?<id>[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex KoofrShort = new(@"\A/[a-z0-9]{2,120}/?\z", RegexOptions.IgnoreCase);

    private static bool IsKoofrHost(Uri address) => IsPostVideoAddress(address, "koofr.net") ||
        IsPostVideoAddress(address, "koofr.eu") || IsPostVideoAddress(address, "k00.fr");

    private static string KoofrId(Uri address) =>
        IsKoofrHost(address) ? KoofrShare.Match(address.AbsolutePath).Groups["id"].Value : "";

    private static string KoofrPath(Uri address) => HttpUtility.ParseQueryString(address.Query)["path"] ?? "/";

    private static bool IsKoofrPath(string path) => path != null && path.StartsWith("/", StringComparison.Ordinal) &&
        !path.Contains('\\') && !path.Contains('\0') && !path.Split('/').Any(part => part is "." or "..");

    private static bool IsKoofrFile(Uri address)
    {
        if (KoofrId(address).Length == 0) return false;
        string path = KoofrPath(address);
        return path.Length > 1 && IsKoofrPath(path);
    }

    private async Task<Package> DiscoverKoofr(Uri source, string destination, bool expand, CancellationToken token,
        bool allowPrompt = true)
    {
        if (!IsKoofrHost(source)) return null;
        var start = JPublicAddress(source);
        string id = KoofrId(start);
        if (id.Length == 0)
        {
            if (!KoofrShort.IsMatch(start.AbsolutePath) || start.AbsolutePath.Trim('/') is
                ("about" or "login" or "signup" or "tos" or "support" or "pricing")) return null;
            using var redirected = await GetFollowing(start, token, (_, address) =>
            {
                if (address.Scheme != "https" || !IsKoofrHost(address))
                    throw new InvalidDataException("The short link redirected outside Koofr.");
            });
            if (!redirected.IsSuccessStatusCode) return null;
            start = redirected.RequestMessage.RequestUri;
            id = KoofrId(start);
        }
        if (id.Length == 0) return null;
        string path = KoofrPath(start);
        if (!IsKoofrPath(path)) return null;
        path = path.TrimEnd('/');
        if (path.Length == 0) path = "/";
        string endpoint = "api/v2/public/links/" + id;
        string password = null;
        (HttpStatusCode Status, Dictionary<string, object> Body) share = await ReadKoofrJson(endpoint + "?password=", token);
        if (share.Status == HttpStatusCode.Unauthorized)
        {
            if (!allowPrompt) return null;
            password = await ReadDropCollectionPassword(id, token);
            share = await ReadKoofrJson(endpoint + "?password=" + Uri.EscapeDataString(password), token);
            if (share.Status == HttpStatusCode.Unauthorized) throw new IOException("Koofr did not accept the share password.");
        }
        if (share.Body == null || Get(share.Body, "isOnline")?.Equals("true", StringComparison.OrdinalIgnoreCase) != true) return null;
        string name = Get(share.Body, "name") ?? id;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        if (expand)
        {
            var folders = new Queue<(string Path, string Relative)>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            folders.Enqueue((path, ""));
            while (folders.Count > 0)
            {
                var (current, relative) = folders.Dequeue();
                if (!visited.Add(current)) continue;
                var listing = await ReadKoofrJson(endpoint + "/bundle?path=" + Uri.EscapeDataString(current) +
                    "&password=" + Uri.EscapeDataString(password ?? ""), token);
                foreach (var entry in ArdObjects(listing.Body, "files"))
                {
                    string label = Get(entry, "name");
                    if (string.IsNullOrWhiteSpace(label) || label.Contains('/') || label.Contains('\\') || label is "." or "..") continue;
                    string child = current.TrimEnd('/') + "/" + label;
                    if (string.Equals(Get(entry, "type"), "dir", StringComparison.OrdinalIgnoreCase))
                    {
                        folders.Enqueue((child, Path.Combine(relative, FileNames.Safe(label))));
                        continue;
                    }
                    var address = KoofrEntry(id, child);
                    AddEGalleryFile(package, address, label, Number(entry, "size"));
                    var file = package.Files.Last();
                    file.RelativeFolder = relative;
                    file.Checksum = ReadHexDigest(entry, "hash", 32);
                }
            }
        }
        if (package.Files.Count > 0) return package;
        string leaf = path == "/" ? name : path.Split('/').Last();
        if (string.IsNullOrWhiteSpace(leaf) || leaf.Contains('/') || leaf.Contains('\\')) return null;
        var fileAddress = KoofrEntry(id, path == "/" ? "/" + leaf : path);
        using var response = await RequestKoofrFile(fileAddress, password, HttpMethod.Head, null, token);
        if (!response.IsSuccessStatusCode || !HasAnonymousAttachment(response)) return null;
        AddEGalleryFile(package, fileAddress, leaf, response.Content.Headers.ContentLength);
        if (response.Headers.TryGetValues("x-file-info", out var values) && values.FirstOrDefault() is { } metadata &&
            metadata.TrimStart().StartsWith("{", StringComparison.Ordinal))
            package.Files[0].Checksum = ReadHexDigest(Parse(metadata), "hash", 32);
        return package;
    }

    private static Uri KoofrEntry(string id, string path) => new(KoofrOrigin, "links/" + id + "?path=" + Uri.EscapeDataString(path));

    private async Task<(HttpStatusCode Status, Dictionary<string, object> Body)> ReadKoofrJson(string route, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(KoofrOrigin, route));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return (response.StatusCode, null);
        string content = await ReadText(response.Content, token);
        return (response.StatusCode, content.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(content) : null);
    }

    private Task<HttpResponseMessage> RequestKoofrFile(Uri address, string password, HttpMethod method,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string id = KoofrId(address);
        string path = KoofrPath(address);
        var endpoint = new Uri(KoofrOrigin, "content/links/" + id + "/files/get/" + Uri.EscapeDataString(path.Split('/').Last()) +
            "?path=" + Uri.EscapeDataString(path) + (password == null ? "" : "&password=" + Uri.EscapeDataString(password)));
        return GetFollowing(endpoint, token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsKoofrHost(target))
                throw new InvalidDataException("The file redirected outside Koofr.");
            request.Headers.Referrer = new Uri(KoofrOrigin, "links/" + id);
            range?.Invoke(request, target);
        }, method);
    }

    private async Task<HttpResponseMessage> OpenKoofrFile(Uri address, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await RequestKoofrFile(address, null, HttpMethod.Get, range, token);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            string password = await ReadDropCollectionPassword(KoofrId(address), token);
            response = await RequestKoofrFile(address, password, HttpMethod.Get, range, token);
        }
        if (response.IsSuccessStatusCode && !HasAnonymousAttachment(response))
        {
            using (response) throw new IOException("Koofr returned a page instead of the requested file.");
        }
        return response;
    }
}
