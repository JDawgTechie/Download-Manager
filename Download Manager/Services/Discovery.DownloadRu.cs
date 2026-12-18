using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string DownloadRu = "download.ru";
    private static readonly Uri DownloadRuOrigin = new("https://download.ru/");
    private static readonly Regex DownloadRuPath = new(
        @"\A/(?<kind>files|folders)/(?<id>[a-zA-Z0-9]{8})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DownloadRuId = new(@"\A[a-zA-Z0-9]{8}\z", RegexOptions.CultureInvariant);

    private static Match DownloadRuSelection(Uri address) =>
        IsPostVideoAddress(address, DownloadRu) && address.Host is (DownloadRu or "www.download.ru") ?
            DownloadRuPath.Match(address.AbsolutePath) : Match.Empty;

    private async Task<Dictionary<string, object>> ReadDownloadRu(Uri page, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DownloadRuOrigin, page.AbsolutePath.Trim('/') + ".json"));
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new IOException("Download.Ru does not allow access to this share.");
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return Parse(await ReadText(response.Content, token));
    }

    private static DownloadFile DownloadRuEntry(Uri address, Dictionary<string, object> item, string folderId, string relativeFolder)
    {
        if (item == null || ArdFlag(item, "is_dir")) return null;
        string id = DownloadRuSelection(address).Groups["id"].Value;
        if (Get(item, "id") is { } publishedId && !string.Equals(id, publishedId, StringComparison.Ordinal)) return null;
        string name = FileNames.Safe(Get(item, "name") ?? id);
        string checksum = Get(item, "sha1");
        return new DownloadFile
        {
            Url = address, Name = name, Category = FileNames.Category(name), Size = Number(item, "size"),
            Checksum = checksum is { Length: 40 } && checksum.All(Uri.IsHexDigit) ? checksum : null,
            RelativeFolder = relativeFolder, DownloadRuFolderId = folderId
        };
    }

    private async Task<Package> DiscoverDownloadRu(Uri source, string destination, bool expand, CancellationToken token)
    {
        var selection = DownloadRuSelection(source);
        if (!selection.Success) return null;
        var address = new Uri(DownloadRuOrigin, source.AbsolutePath.Trim('/'));
        var package = new Package { Source = address, Destination = destination };
        if (selection.Groups["kind"].Value == "files")
        {
            var file = DownloadRuEntry(address, Map(await ReadDownloadRu(address, token), "object"), null, null);
            if (file == null) return null;
            package.Name = file.Name;
            package.Files.Add(file);
            return package;
        }
        if (!expand) return null;
        var pending = new Queue<(Uri Address, string Relative)>();
        var visited = new HashSet<Uri>();
        pending.Enqueue((address, null));
        while (pending.Count > 0)
        {
            var folder = pending.Dequeue();
            if (!visited.Add(folder.Address)) continue;
            var data = await ReadDownloadRu(folder.Address, token);
            if (data == null) continue;
            var metadata = Map(data, "object");
            string folderId = DownloadRuSelection(folder.Address).Groups["id"].Value;
            if (Get(metadata, "id") is { } publishedId && publishedId != folderId) continue;
            package.Name ??= FileNames.Safe(Get(metadata, "name") ?? folderId);
            foreach (var item in ArdObjects(data, "contents"))
            {
                string id = Get(item, "id");
                if (id == null || !DownloadRuId.IsMatch(id)) continue;
                if (ArdFlag(item, "is_dir"))
                {
                    string name = FileNames.Safe(Get(item, "name") ?? id);
                    pending.Enqueue((new Uri(DownloadRuOrigin, "folders/" + id), Path.Combine(folder.Relative ?? "", name)));
                }
                else if (DownloadRuEntry(new Uri(DownloadRuOrigin, "files/" + id), item, folderId, folder.Relative) is { } file)
                    package.Files.Add(file);
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<Dictionary<string, object>> ResolveDownloadRuEntry(Uri address, string folderId, CancellationToken token)
    {
        if (folderId == null) return Map(await ReadDownloadRu(address, token), "object");
        if (!DownloadRuId.IsMatch(folderId)) return null;
        string id = DownloadRuSelection(address).Groups["id"].Value;
        var folder = new Uri(DownloadRuOrigin, "folders/" + folderId);
        var listing = await ReadDownloadRu(folder, token);
        if (Get(Map(listing, "object"), "id") is { } returnedId && returnedId != folderId) return null;
        return ArdObjects(listing, "contents")
            .FirstOrDefault(item => !ArdFlag(item, "is_dir") && Get(item, "id") == id);
    }

    private async Task<HttpResponseMessage> OpenDownloadRu(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var page = new Uri(DownloadRuOrigin, file.Url.AbsolutePath.Trim('/'));
        var item = await ResolveDownloadRuEntry(page, file.DownloadRuFolderId, token);
        var current = DownloadRuEntry(page, item, file.DownloadRuFolderId, null);
        if (RestoreIdentifiedQueuedFile(file, current, file.Checksum) == null)
            throw new IOException("Download.Ru did not return the saved file version.");
        string secure = Get(item, "secure_url");
        if (string.IsNullOrWhiteSpace(secure) || !Uri.TryCreate(page, secure, out var original) ||
            original.Scheme != "https" || !IsPostVideoAddress(original, DownloadRu))
            throw new InvalidDataException("Download.Ru did not return a secure download URL.");
        var target = new UriBuilder(original);
        var query = HttpUtility.ParseQueryString(original.Query);
        if (query["inline"] == null)
            target.Query = original.Query.TrimStart('?') + (original.Query.Length > 0 ? "&" : "") +
                "inline=" + (ArdFlag(item, "inline") ? "true" : "false");
        var response = await GetFollowing(target.Uri, token, (request, address) =>
        {
            if (address.Scheme != "https" || !IsPostVideoAddress(address, DownloadRu))
                throw new InvalidDataException("Download.Ru redirected outside its HTTPS download service.");
            range(request, address);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Download.Ru returned a page instead of the saved file.");
        }
        return RequireSavedDeliverySize(response, file, "Download.Ru");
    }

    private async Task<DownloadFile> ResolveQueuedDownloadRu(DownloadFile file, Uri source, CancellationToken token)
    {
        if (file.RequiresAccount) return null;
        var properties = ReadQueuedProperties(file);
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        string checksum = QueuedChecksum(file, properties);
        if ((file.Size is not > 0 || file.HasEstimatedSize) && checksum == null) return null;
        var locations = ReadQueuedStreamPages(file, source, address => DownloadRuSelection(address).Success)
            .Append(DirectHttpAddress(Get(properties, "mainlink")))
            .Append(DirectHttpAddress(Get(descriptor, "mainlink")))
            .Select(DownloadRuSelection).Where(match => match.Success).ToArray();
        var entries = locations.Where(match => match.Groups["kind"].Value == "files")
            .Select(match => match.Groups["id"].Value).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (entries.Length != 1) return null;
        var ancestors = locations.Where(match => match.Groups["kind"].Value == "folders")
            .Select(match => match.Groups["id"].Value).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        string folderId = file.DownloadRuFolderId ?? Get(properties, "folder_id") ?? Get(descriptor, "folder_id");
        if (folderId == null && ancestors.Length > 1) return null;
        folderId ??= ancestors.SingleOrDefault();
        var page = new Uri(DownloadRuOrigin, "files/" + entries[0]);
        var current = DownloadRuEntry(page, await ResolveDownloadRuEntry(page, folderId, token), folderId, file.RelativeFolder);
        if (current != null && !string.Equals(file.Name, current.Name, StringComparison.OrdinalIgnoreCase)) return null;
        return RestoreIdentifiedQueuedFile(file, current, checksum);
    }
}
