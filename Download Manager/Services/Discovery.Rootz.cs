using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Rootz = "rootz.so";
    private static readonly Uri RootzOrigin = new("https://www.rootz.so/");
    private static readonly Regex RootzFile = Route(@"/d/(?<value>[a-z0-9]+)");
    private static readonly Regex RootzFolder = Route(@"/folder/(?<value>[a-z0-9]+)");
    private static readonly Regex RootzToken = new(
        """["']pageToken["']\s*:\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RootzFileKey = new(@"\A[a-z0-9_-]{1,100}\z", RegexOptions.IgnoreCase);
    private static readonly SavedHttpPolicy RootzPolicy = new(true, true, 0, MaximumActiveFiles: 1, MaximumChunks: 5);
    private sealed record RootzItem(string Name, string Key, long? Size, string Token);

    private static bool IsRootzFile(Uri address) => IsPostVideoAddress(address, Rootz) && RootzFile.IsMatch(address.AbsolutePath);

    private async Task<Dictionary<string, object>> ReadRootzApi(string relative, string pageToken, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(RootzOrigin, relative));
        if (pageToken != null) request.Headers.TryAddWithoutValidation("X-Page-Token", pageToken);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        var result = ReadProviderJsonObject(await ReadText(response.Content, token));
        return result == null || !ArdFlag(result, "success") ? null : Map(result, "data");
    }

    private async Task<RootzItem> ReadRootzItem(Uri page, CancellationToken token)
    {
        string shortcode = FilePageValue(RootzFile, page.AbsolutePath);
        var (_, html) = await ReadPublicVideoPost(page, Rootz, token);
        if (html == null) return null;
        string pageToken = FilePageValue(RootzToken, html.Replace("\\\"", "\""));
        if (!ValidPortalToken(pageToken)) return null;
        var data = await ReadRootzApi("api/files/download-by-short/" + shortcode, pageToken, token);
        string key = Get(data, "fileId");
        string name = Get(data, "fileName");
        return key != null && RootzFileKey.IsMatch(key) && !string.IsNullOrWhiteSpace(name) && Get(data, "status") != "deleted"
            ? new(name, key, Number(data, "size"), pageToken) : null;
    }

    private async Task<Package> DiscoverRootz(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Rootz)) return null;
        var page = new Uri(RootzOrigin, source.PathAndQuery);
        var package = new Package { Source = page, Destination = destination };
        string folder = FilePageValue(RootzFolder, page.AbsolutePath);
        if (folder.Length > 0)
        {
            if (!expand) return null;
            var data = await ReadRootzApi("api/folders/share/" + folder, null, token);
            if (data == null) return null;
            package.Name = Get(Map(data, "folder"), "name") ?? folder;
            foreach (var row in AlfafileRows(data, "files"))
            {
                string id = Get(row, "short_id");
                string name = Get(row, "name");
                if (id == null || !RootzFileKey.IsMatch(id) || string.IsNullOrWhiteSpace(name)) continue;
                var file = new Uri(RootzOrigin, "d/" + id);
                if (IsRootzFile(file)) AddEGalleryFile(package, file, name, Number(row, "size"));
            }
        }
        else if (IsRootzFile(source))
        {
            var item = await ReadRootzItem(page, token);
            if (item == null) return null;
            package.Name = item.Name;
            AddEGalleryFile(package, page, item.Name, item.Size);
        }
        foreach (var file in package.Files) file.HttpPolicy = RootzPolicy;
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenRootz(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var page = new Uri(RootzOrigin, file.Url.PathAndQuery);
        var item = await ReadRootzItem(page, token);
        if (item == null || file.Size.HasValue && item.Size.HasValue && file.Size != item.Size)
            throw new IOException("Rootz did not renew the matching file.");
        var media = new Uri(RootzOrigin, "api/files/proxy-download/" + item.Key);
        return await OpenKFileDelivery(file, media, (request, address) =>
        {
            if (IsTakefileOrigin(RootzOrigin, address)) request.Headers.TryAddWithoutValidation("X-Page-Token", item.Token);
            range(request, address);
        }, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedRootz(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = IsRootzFile(saved.Url) ? saved.Url : IsRootzFile(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverRootz(page, destination, false, token);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        if (IsRootzFile(saved.Url) && current.Size.HasValue)
        {
            current.RelativeFolder = saved.RelativeFolder;
            return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        }
        return await ProbeQueuedFile(saved, current, OpenRootz, token,
            !IsRootzFile(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}
