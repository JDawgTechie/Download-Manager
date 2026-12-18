using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string LiveDrive = "livedrive.com";
    private static readonly Uri LiveDriveOrigin = new("https://public.livedrive.com/");
    private const string LiveDriveFlags = "includePublicShares=true&includePrivateShares=false";
    private static readonly Regex LiveDriveShare = new(
        @"\A/portal/public-shares/(?<user>[a-z0-9_.-]+)(?:/(?<kind>file/)?\*_(?<id>[a-z0-9_+%/=-]+))?/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex LiveDriveShort = new(@"\A/[a-z0-9_.-]{2,120}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LiveDriveId = new(@"\A[a-z0-9_.:-]{1,180}\z", RegexOptions.IgnoreCase);
    private static readonly Regex LiveDriveDelivery = new(
        @"\A/webservice/accounts/-1/sharing/withme/(?<user>[a-z0-9_.-]+)/content/file/(?<id>[^/]+)/?\z", RegexOptions.IgnoreCase);
    private sealed record LiveDriveFile(string User, string Id);

    private static LiveDriveFile LiveDriveFileRoute(Uri source)
    {
        if (!IsPostVideoAddress(source, LiveDrive)) return null;
        var path = LiveDriveShare.Match(source.AbsolutePath);
        string id = ReadLiveDriveId(path.Groups["id"].Value);
        return path.Groups["kind"].Success && id != null ? new LiveDriveFile(path.Groups["user"].Value, id) : null;
    }

    private static string ReadLiveDriveId(string value)
    {
        if (value.Length == 0) return null;
        string encoded = Uri.UnescapeDataString(value).Replace('-', '+').Replace('_', '/');
        try
        {
            string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')));
            return LiveDriveId.IsMatch(decoded) ? decoded : null;
        }
        catch (FormatException) { return null; }
    }

    private static Uri LiveDriveFileAddress(string user, string id) => new(LiveDriveOrigin, "portal/public-shares/" +
        Uri.EscapeDataString(user) + "/file/*_" + Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(id))));

    private static string LiveDriveApiRoot(string user) => "portal/account/sharing/withme/" + Uri.EscapeDataString(user) + "/";

    private async Task<Dictionary<string, object>> ReadLiveDriveJson(string route, CancellationToken token)
    {
        using var response = await GetFollowing(new Uri(LiveDriveOrigin, route), token, (request, target) =>
        {
            if (!IsTakefileOrigin(LiveDriveOrigin, target)) throw new InvalidDataException("The share redirected outside Livedrive.");
            request.Headers.Accept.ParseAdd("application/json");
        });
        if (!response.IsSuccessStatusCode) return null;
        string text = await ReadText(response.Content, token);
        return text.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(text) : null;
    }

    private async Task<DownloadFile> ResolveQueuedLiveDrive(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var address = saved.Url;
        var location = LiveDriveFileRoute(address);
        if (location == null && IsPostVideoAddress(address, LiveDrive))
        {
            var route = LiveDriveDelivery.Match(address.AbsolutePath);
            string id = Uri.UnescapeDataString(route.Groups["id"].Value);
            if (route.Success && LiveDriveId.IsMatch(id)) location = new LiveDriveFile(route.Groups["user"].Value, id);
        }
        location ??= LiveDriveFileRoute(source);
        if (location == null) return null;
        var share = await DiscoverLiveDrive(LiveDriveFileAddress(location.User, location.Id), destination, false, token);
        var current = share?.Files.SingleOrDefault();
        if (current == null || !string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<Package> DiscoverLiveDrive(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, LiveDrive)) return null;
        var start = JPublicAddress(source);
        var share = LiveDriveShare.Match(start.AbsolutePath);
        if (!share.Success)
        {
            if (!expand || !LiveDriveShort.IsMatch(start.AbsolutePath) ||
                start.AbsolutePath.Trim('/') is "login" or "support" or "about" or "signup" or "download") return null;
            using var response = await GetFollowing(start, token, (_, target) =>
            {
                if (target.Scheme != "https" || !IsPostVideoAddress(target, LiveDrive))
                    throw new InvalidDataException("The public share redirected outside Livedrive.");
            });
            if (!response.IsSuccessStatusCode) return null;
            start = response.RequestMessage.RequestUri;
            share = LiveDriveShare.Match(start.AbsolutePath);
        }
        if (!share.Success) return null;
        string user = share.Groups["user"].Value;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(user) };
        var selected = LiveDriveFileRoute(start);
        string root = LiveDriveApiRoot(user);
        if (selected != null)
        {
            var data = await ReadLiveDriveJson(root + "files/" + Uri.EscapeDataString(selected.Id) + "?" + LiveDriveFlags, token);
            if (data == null || !AddLiveDriveFile(package, user, selected.Id, data, "")) return null;
            package.Name = package.Files[0].Name;
            return package;
        }
        if (!expand || share.Groups["kind"].Success) return null;
        string initialFolder = ReadLiveDriveId(share.Groups["id"].Value);
        if (share.Groups["id"].Success && initialFolder == null) return null;
        var pending = new Queue<(string Id, string Relative)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue((initialFolder, ""));
        while (pending.Count > 0)
        {
            var (folder, relative) = pending.Dequeue();
            if (!visited.Add(folder ?? "")) continue;
            string endpoint = root + (folder == null ? "files" : "directory/" + Uri.EscapeDataString(folder) + "/files");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int page = 1; ; page++)
            {
                var data = await ReadLiveDriveJson(endpoint + "?count=50&page=" + page.ToString(CultureInfo.InvariantCulture) + "&" + LiveDriveFlags, token);
                var items = ArdObjects(data, "resourceList");
                int before = seen.Count;
                foreach (var row in items)
                {
                    string id = Get(row, "fileId");
                    if (id == null || !LiveDriveId.IsMatch(id) || !seen.Add(id) || KFileTrue(row, "deleted")) continue;
                    if (Number(row, "type") == 2)
                        pending.Enqueue((id, Path.Combine(relative, FileNames.Safe(Get(row, "name") ?? id))));
                    else if (Number(row, "type") == 1) AddLiveDriveFile(package, user, id, row, relative);
                }
                if (Number(data, "pageCount") is { } pages && page >= pages || seen.Count == before ||
                    Number(data, "pageCount") == null && items.Length < 50) break;
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static bool AddLiveDriveFile(Package package, string user, string id, Dictionary<string, object> data, string relative)
    {
        string name = Get(data, "name");
        if (string.IsNullOrWhiteSpace(name) || KFileTrue(data, "deleted")) return false;
        AddEGalleryFile(package, LiveDriveFileAddress(user, id), name, Number(data, "size"));
        var file = package.Files.Last();
        file.RelativeFolder = relative;
        file.HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumChunks: 1);
        return true;
    }

    private async Task<HttpResponseMessage> OpenLiveDriveFile(DownloadFile file, LiveDriveFile location, CancellationToken token)
    {
        var endpoint = new Uri(LiveDriveOrigin, "webservice/accounts/-1/sharing/withme/" +
            Uri.EscapeDataString(location.User) + "/content/file/" + Uri.EscapeDataString(location.Id));
        var response = await GetFollowing(endpoint, token, (request, address) =>
        {
            if (address.Scheme != "https" || !IsPostVideoAddress(address, LiveDrive))
                throw new InvalidDataException("The file redirected outside Livedrive.");
            if (address.Host == endpoint.Host) request.Headers.Referrer = file.Url;
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Livedrive returned a page instead of the file.");
        }
        return response;
    }
}
