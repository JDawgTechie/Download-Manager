using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string MailCloud = "cloud.mail.ru";
    private const string MailCloudArchiveFragment = "#download-manager-folder-zip";
    private static readonly Uri MailCloudOrigin = new("https://cloud.mail.ru/");
    private static readonly Regex MailShareId = new(
        @"\A[a-zA-Z0-9]{1,64}/[a-zA-Z0-9]{1,64}(?:/[^/]+)*\z", RegexOptions.CultureInvariant);
    private static readonly Regex MailCloudPageId = new(
        """"(?:x-page-id|pageId)"\s*:\s*"(?<id>[a-zA-Z0-9_.-]{1,256})"""", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string MailCloudShare(Uri address)
    {
        if (!IsPostVideoAddress(address, MailCloud)) return null;
        string path = Uri.UnescapeDataString(address.AbsolutePath);
        if (!path.StartsWith("/public/", StringComparison.Ordinal)) return null;
        string id = path.Substring(8).TrimEnd('/');
        return IsMailCloudShareId(id) ? id : null;
    }

    private static bool IsMailCloudShareId(string value) => value != null && MailShareId.IsMatch(value) &&
        !value.Split('/').Any(part => part is "." or ".." || part.Contains("\\"));

    private static Uri MailCloudPage(string id) => new(MailCloudOrigin, "public/" + EncodeMailCloudId(id));
    private static string EncodeMailCloudId(string id) => string.Join("/", id.Split('/').Select(Uri.EscapeDataString));
    internal static bool IsMailCloudArchive(Uri address) =>
        address is { IsAbsoluteUri: true, Fragment: MailCloudArchiveFragment } && MailCloudShare(address) != null;

    private static bool IsMailCloudDelivery(Uri target) => target is { Scheme: "https" } &&
        (IsPostVideoAddress(target, MailCloud) || IsPostVideoAddress(target, "datacloudmail.ru"));

    private async Task<Dictionary<string, object>> ReadMailCloud(string path, Uri referrer, CancellationToken token,
        Dictionary<string, string> fields = null)
    {
        using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, new Uri(MailCloudOrigin, "api/v2/" + path));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = referrer;
        if (fields != null) request.Content = new FormUrlEncodedContent(fields);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        var data = Parse(await ReadText(response.Content, token));
        return Number(data, "status") is null or 200 ? Map(data, "body") : null;
    }

    private Task<Dictionary<string, object>> ReadMailCloudFolder(string id, int offset, CancellationToken token) =>
        ReadMailCloud("folder?weblink=" + Uri.EscapeDataString(id) + "&api=2&limit=200&offset=" + offset.ToString(CultureInfo.InvariantCulture),
            MailCloudPage(id), token);

    private async Task<Package> DiscoverMailCloud(Uri source, string destination, CancellationToken token, bool allowBrowser = true)
    {
        if (MailCloudShare(source) is not { } share)
        {
            if (!IsMailCloudDelivery(source) || !IsPostVideoAddress(source, "datacloudmail.ru") ||
                !source.AbsolutePath.StartsWith("/weblink/", StringComparison.Ordinal)) return null;
            return await DiscoverHttpAttachment(source, source, destination, token, IsMailCloudDelivery, getOnUnsupportedHead: true, allowInline: true);
        }
        var package = new Package { Source = MailCloudPage(share), Destination = destination };
        var folders = new Queue<(string Id, string Path)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var known = new HashSet<string>(StringComparer.Ordinal);
        folders.Enqueue((share, ""));
        while (folders.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var folder = folders.Dequeue();
            if (!visited.Add(folder.Id)) continue;
            for (int offset = 0; ; offset += 200)
            {
                var metadata = await ReadMailCloudFolder(folder.Id, offset, token);
                if (metadata == null) break;
                package.Name ??= FileNames.Safe(Get(metadata, "name") ?? folder.Id.Split('/').Last());
                var entries = ArdObjects(metadata, "list");
                if (entries.Length == 0 && Get(metadata, "kind") == "file") entries = new[] { metadata };
                int previous = known.Count;
                foreach (var row in entries)
                {
                    string id = Get(row, "weblink") ?? folder.Id;
                    string name = Get(row, "name");
                    if (!IsMailCloudShareId(id) || !(id == share || id.StartsWith(share + "/", StringComparison.Ordinal)) ||
                        string.IsNullOrWhiteSpace(name) || !known.Add(id)) continue;
                    if (Get(row, "kind") == "folder")
                        folders.Enqueue((id, Path.Combine(folder.Path, FileNames.Safe(name))));
                    else if (Get(row, "uflr") != "illegal")
                        package.Files.Add(new DownloadFile
                        {
                            Url = MailCloudPage(id), Name = FileNames.Safe(name), RelativeFolder = folder.Path,
                            Category = FileNames.Category(name), Size = Number(row, "size")
                        });
                }
                if (entries.Length < 200 || previous == known.Count) break;
            }
        }
        if (package.Files.Count > 0) return package;
        if (!allowBrowser || RequestBrowserLink == null) return null;
        var (selected, _) = await RequestBrowserLink(package.Source, token);
        token.ThrowIfCancellationRequested();
        return IsMailCloudDelivery(selected) && MailCloudShare(selected) == null ? await DiscoverHttpAttachment(package.Source, selected,
            destination, token, IsMailCloudDelivery, getOnUnsupportedHead: true, allowInline: true) : null;
    }

    private async Task<Uri> ResolveMailCloudFile(Uri page, string id, CancellationToken token)
    {
        var metadata = await ReadMailCloudFolder(id, 0, token);
        var item = Get(metadata, "kind") == "file" ? metadata :
            ArdObjects(metadata, "list").FirstOrDefault(row => Get(row, "weblink") == id && Get(row, "kind") == "file");
        if (item == null || Get(item, "uflr") == "illegal") return null;
        string get = Get(Map(item, "url"), "get");
        if (!string.IsNullOrWhiteSpace(get) && Uri.TryCreate(page, get, out var published) &&
            IsMailCloudDelivery(published) && MailCloudShare(published) == null) return published;
        var (_, html) = await ReadPublicVideoPost(page, MailCloud, token);
        if (html == null) return null;
        string pageId = MailCloudPageId.Match(WebUtility.HtmlDecode(html)).Groups["id"].Value;
        if (pageId.Length == 0) return null;
        var fields = new Dictionary<string, string> { ["api"] = "2", ["x-page-id"] = pageId, ["email"] = "anonym" };
        var authorized = await ReadMailCloud("tokens/download", page, token, fields);
        string key = Get(authorized, "token");
        if (string.IsNullOrWhiteSpace(key)) return null;
        var servers = await ReadMailCloud("dispatcher?api=2&x-page-id=" + Uri.EscapeDataString(pageId) + "&email=anonym", page, token);
        string delivery = Get(ArdObjects(servers, "weblink_get").FirstOrDefault(), "url");
        if (!Uri.TryCreate(delivery, UriKind.Absolute, out var server) || !IsMailCloudDelivery(server)) return null;
        return new Uri(server.AbsoluteUri.TrimEnd('/') + "/" + EncodeMailCloudId(id) + "?key=" + Uri.EscapeDataString(key));
    }

    private async Task<HttpResponseMessage> OpenMailCloud(DownloadFile file, string id, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var address = IsMailCloudArchive(file.Url) ? await ResolveMailCloudArchive(file, id, token) :
            await ResolveMailCloudFile(file.Url, id, token);
        if (address == null && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(file.Url, token);
            token.ThrowIfCancellationRequested();
            if (IsMailCloudDelivery(selected) && MailCloudShare(selected) == null) address = selected;
        }
        if (address == null) throw new IOException("Mail Cloud did not authorize the file. Open its share link in a browser to continue.");
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsMailCloudDelivery(target)) throw new InvalidDataException("The file redirected outside Mail Cloud.");
            request.Headers.Referrer = new Uri(MailCloudOrigin.GetLeftPart(UriPartial.Authority));
            range(request, target);
        });
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            file.Size is long expected && (response.Content.Headers.ContentRange?.Length ??
                response.Content.Headers.ContentLength) is long size && size != expected))
        {
            using (response) throw new IOException("Mail Cloud did not return the saved file.");
        }
        return response;
    }

    private async Task<Uri> ResolveMailCloudArchive(DownloadFile file, string id, CancellationToken token)
    {
        var page = MailCloudPage(id);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(MailCloudOrigin, "api/v2/zip"));
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["weblink_list"] = new JavaScriptSerializer().Serialize(new[] { id }),
            ["name"] = Path.GetFileNameWithoutExtension(file.Name), ["cp866"] = "false", ["api"] = "2"
        });
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        var result = ReadProviderJsonObject(await ReadText(response.Content, token));
        return Number(result, "status") is null or 200 &&
            Uri.TryCreate(page, Get(result, "body"), out var address) && IsMailCloudDelivery(address) &&
            MailCloudShare(address) == null && address != page ? address : null;
    }

    private async Task<DownloadFile> ResolveQueuedMailCloud(DownloadFile saved, Uri source, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var properties = ReadQueuedProperties(saved);
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        string selected = MailCloudShare(saved.Url);
        var sources = ReadQueuedStreamPages(saved, source, address => MailCloudShare(address) != null)
            .Concat(ReadQueuedDescriptorPages(saved, address => MailCloudShare(address) != null))
            .Select(MailCloudShare).Where(id => id != selected).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (sources.Length > 1) return null;
        string original = MailCloudShare(source) ?? MailCloudShare(DirectHttpAddress(Get(properties, "mainlink"))) ??
            (sources.Length == 1 ? sources[0] : null);
        string legacyId = Get(properties, "cloudmailru_weblink") ?? Get(descriptor, "cloudmailru_weblink") ??
            Get(properties, "plain_request_id");
        if (IsMailCloudShareId(legacyId) && (selected == null || legacyId.StartsWith(selected + "/", StringComparison.Ordinal)))
            selected = legacyId;
        var direct = DirectHttpAddress(saved.Url?.OriginalString);
        if (selected == null)
        {
            const string deliveryPrefix = "/weblink/";
            if (IsMailCloudDelivery(direct) && direct.AbsolutePath.StartsWith(deliveryPrefix, StringComparison.Ordinal))
            {
                string id = Uri.UnescapeDataString(direct.AbsolutePath.Substring(deliveryPrefix.Length)).TrimEnd('/');
                if (!id.StartsWith("view/", StringComparison.Ordinal) && !id.StartsWith("get/", StringComparison.Ordinal) &&
                    IsMailCloudShareId(id)) selected = id;
            }
        }
        if (selected != null && original != null && selected != original && !selected.StartsWith(original + "/", StringComparison.Ordinal))
            return null;
        var share = selected ?? original;
        if (IsMailCloudArchive(saved.Url) || ArdFlag(properties, "complete_folder") || ArdFlag(descriptor, "complete_folder"))
        {
            if (!FileNames.Extension(saved.Name).Equals(".zip", StringComparison.OrdinalIgnoreCase) || share == null ||
                Get(await ReadMailCloudFolder(share, 0, token), "kind") != "folder") return null;
            return new DownloadFile
            {
                Name = saved.Name, Url = new UriBuilder(MailCloudPage(share)) { Fragment = MailCloudArchiveFragment.Substring(1) }.Uri,
                RelativeFolder = saved.RelativeFolder, Category = FileCategory.Archives, Checksum = ReadQueuedChecksum(saved),
                HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false)
            };
        }
        var package = share == null ? null : await DiscoverMailCloud(MailCloudPage(share), null, token, allowBrowser: false);
        long? expectedSize = saved.Size is > 0 && !saved.HasEstimatedSize ? saved.Size : null;
        var matches = package?.Files.Where(file => (expectedSize.HasValue ? file.Size == expectedSize :
                selected != null && selected == MailCloudShare(file.Url) && file.Size is > 0) &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(saved.RelativeFolder) || selected == MailCloudShare(file.Url) ||
                string.Equals(file.RelativeFolder?.Replace('\\', '/'), saved.RelativeFolder.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)))
            .Take(2).ToArray();
        if (matches?.Length == 1)
        {
            matches[0].RelativeFolder = saved.RelativeFolder ?? matches[0].RelativeFolder;
            return RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved));
        }
        if (!expectedSize.HasValue || !IsMailCloudDelivery(direct) || !IsPostVideoAddress(direct, "datacloudmail.ru") ||
            !direct.AbsolutePath.StartsWith("/weblink/", StringComparison.Ordinal)) return null;
        var cached = await DiscoverHttpAttachment(share == null ? direct : MailCloudPage(share), direct, "", token,
            IsMailCloudDelivery, getOnUnsupportedHead: true, allowInline: true);
        var file = cached?.Files.SingleOrDefault();
        if (file != null) file.RelativeFolder = saved.RelativeFolder;
        return file?.Size == saved.Size && string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)
            ? RestoreIdentifiedQueuedFile(saved, file, ReadQueuedChecksum(saved)) : null;
    }
}
