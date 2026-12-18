using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string OneAndOneCloud = "cloud.1und1.de";
    private static readonly Uri OneAndOneOrigin = new("https://cloud.1und1.de/");
    private static readonly Regex OneAndOneAppVersion = new(
        """"version"\s*:\s*"(?<version>[a-zA-Z0-9_.-]{1,100})"""", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex OneAndOneScript = new(
        """<script\b[^>]+\bsrc\s*=\s*["'](?<path>[^"']*cloud-app[^"']*\.js(?:\?[^"']*)?)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex OneAndOneAppKey = new(
        """["']X-UI-API-KEY["']\s*:\s*(?:[^,;]{1,120}\?\s*)?["'](?<key>[a-zA-Z0-9_+/=.-]{4,512})["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex OneAndOneResource = new(@"\A(?:\.+)?/?(?:resource/)?(?<id>[0-9]{1,20})\z",
        RegexOptions.CultureInvariant);

    internal Func<string, CancellationToken, Task<string>> RequestOneAndOnePin { get; set; }

    private static bool IsOneAndOneShare(Uri source) => IsPostVideoAddress(source, OneAndOneCloud) &&
        source.AbsolutePath.TrimEnd('/') == "/ngcloud/external";

    private async Task<Package> DiscoverOneAndOneCloud(Uri source, string destination, CancellationToken token, bool allowInteraction = true,
        string protectedPin = null)
    {
        if (!IsOneAndOneShare(source)) return null;
        var query = HttpUtility.ParseQueryString(source.Query);
        string share = query["guestToken"];
        string user = query["loginName"];
        if (string.IsNullOrWhiteSpace(share) || share.Length > 512 || share.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 ||
            string.IsNullOrWhiteSpace(user) || user.Length > 256 || user.IndexOfAny(new[] { '/', '\\' }) >= 0 ||
            share is "." or ".." || user is "." or "..") return null;
        var address = new Uri(OneAndOneOrigin, "ngcloud/external" + source.Query);
        var (page, html) = await ReadPublicVideoPost(address, OneAndOneCloud, token);
        if (html == null) return null;
        string version = OneAndOneAppVersion.Match(html).Groups["version"].Value;
        string appKey = null;
        if (Uri.TryCreate(page, WebUtility.HtmlDecode(OneAndOneScript.Match(html).Groups["path"].Value), out var script) &&
            script != page && IsTakefileOrigin(OneAndOneOrigin, script))
        {
            using var definition = await GetFollowing(script, token, (_, target) =>
            {
                if (!IsTakefileOrigin(OneAndOneOrigin, target)) throw new InvalidDataException("The 1&1 app redirected outside its service.");
            });
            if (definition.IsSuccessStatusCode)
                appKey = OneAndOneAppKey.Match(await ReadText(definition.Content, token)).Groups["key"].Value;
        }
        string prefix = $"ngcloud/restfs/guest/{Uri.EscapeDataString(user)}/share/{Uri.EscapeDataString(share)}/";
        string savedPin = SavedAccount.ReadProtectedValue(protectedPin);
        string authorization = string.IsNullOrEmpty(savedPin) ? null : Convert.ToBase64String(Encoding.UTF8.GetBytes(share + ":" + savedPin));
        bool askedForPin = false;
        var package = new Package { Source = address, Destination = destination };
        var queue = new Queue<(string Resource, string Folder)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        queue.Enqueue(("resourceAlias/ROOT", ""));
        while (queue.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var current = queue.Dequeue();
            if (!visited.Add(current.Resource)) continue;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            const int limit = 500;
            for (int offset = 0; ; offset += limit)
            {
                var endpoint = new Uri(OneAndOneOrigin, prefix + current.Resource + "?option=download&option=metadata&option=props&length=" +
                    limit.ToString(CultureInfo.InvariantCulture) + "&offset=" + offset.ToString(CultureInfo.InvariantCulture));
                var (status, info) = await ReadOneAndOneFolder(endpoint, page, version, appKey, authorization, token);
                if (status == HttpStatusCode.Unauthorized && allowInteraction && !askedForPin && RequestOneAndOnePin != null)
                {
                    askedForPin = true;
                    string pin = await RequestOneAndOnePin("Share PIN", token);
                    token.ThrowIfCancellationRequested();
                    if (!string.IsNullOrWhiteSpace(pin))
                    {
                        authorization = Convert.ToBase64String(Encoding.UTF8.GetBytes(share + ":" + pin));
                        (status, info) = await ReadOneAndOneFolder(endpoint, page, version, appKey, authorization, token);
                        if (info != null) protectedPin = SavedAccount.ProtectValue(pin);
                    }
                }
                if (status == HttpStatusCode.Unauthorized)
                {
                    if (!allowInteraction) return null;
                    throw new IOException("1&1 Cloud did not authorize the share.");
                }
                if (info == null) break;
                package.Name ??= FileNames.Safe(Get(info, "name") ?? "1&1 Cloud share");
                var children = ArdObjects(info, "children");
                int before = seen.Count;
                foreach (var row in children)
                {
                    var attributes = Map(row, "ui:fs");
                    string name = Get(attributes, "name");
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (string.Equals(Get(attributes, "resourceType"), "container", StringComparison.OrdinalIgnoreCase))
                    {
                        string resource = OneAndOneResource.Match(Get(attributes, "resourceURI") ?? "").Groups["id"].Value;
                        if (resource.Length > 0 && seen.Add("folder/" + resource))
                            queue.Enqueue(("resource/" + resource, Path.Combine(current.Folder, FileNames.Safe(name))));
                    }
                    else if (Uri.TryCreate(page, Get(Map(row, "ui:link"), "downloadURI"), out var file) &&
                        IsTakefileOrigin(OneAndOneOrigin, file) && file != page && seen.Add(file.AbsoluteUri))
                    {
                        package.Files.Add(new DownloadFile
                        {
                            Url = file, Name = FileNames.Safe(name), Category = FileNames.Category(name),
                            Size = Number(attributes, "size"), RelativeFolder = current.Folder
                        });
                    }
                }
                if (children.Length < limit || seen.Count == before) break;
            }
        }
        if (package.Files.Count > 0)
        {
            foreach (var file in package.Files) BindOneAndOneFile(file, address, protectedPin);
            return package;
        }
        if (!allowInteraction || RequestBrowserLink == null) return null;
        var (selected, _) = await RequestBrowserLink(address, token);
        token.ThrowIfCancellationRequested();
        var attachment = selected != null && IsTakefileOrigin(OneAndOneOrigin, selected) ? await DiscoverHttpAttachment(address, selected, destination, token,
            target => IsTakefileOrigin(OneAndOneOrigin, target), getOnUnsupportedHead: true, allowInline: true) : null;
        if (attachment?.Files.SingleOrDefault() is { } browserFile) BindOneAndOneFile(browserFile, address, protectedPin);
        return attachment;
    }

    private static void BindOneAndOneFile(DownloadFile file, Uri share, string protectedPin)
    {
        file.FFilePage = new PublishedFilePage(OneAndOneCloud, share, null, protectedPin);
        file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(file.Url.AbsoluteUri);
        file.Url = share;
        file.HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0);
    }

    private async Task<HttpResponseMessage> OpenOneAndOneFile(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var share = file.FFilePage;
        if (!IsOneAndOneShare(share.Page) || share.Page != file.Url)
            throw new IOException("The saved 1&1 Cloud share is invalid.");
        Task<HttpResponseMessage> Open(Uri delivery) => GetFollowing(delivery, token, (request, target) =>
        {
            if (!IsTakefileOrigin(OneAndOneOrigin, target) || IsOneAndOneShare(target))
                throw new InvalidDataException("The file redirected outside the 1&1 Cloud delivery service.");
            request.Headers.Referrer = share.Page;
            range(request, target);
        });
        bool IsSavedFile(HttpResponseMessage candidate) => !IsUnexpectedHtml(candidate, file) &&
            (file.Size is not long expected || (candidate.Content.Headers.ContentRange?.Length ??
                candidate.Content.Headers.ContentLength) is not long actual || actual == expected);
        if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var cached) &&
            IsTakefileOrigin(OneAndOneOrigin, cached) && !IsOneAndOneShare(cached))
        {
            var existing = await Open(cached);
            if (existing.IsSuccessStatusCode && IsSavedFile(existing)) return existing;
            existing.Dispose();
        }
        var renewed = await DiscoverOneAndOneCloud(share.Page, "", token, protectedPin: share.ProtectedPassword);
        var matching = MatchingOneAndOneCloudFiles(file, renewed);
        if (matching?.Length != 1 || !Uri.TryCreate(SavedAccount.ReadProtectedValue(matching[0].GeneratedLinkProtectedDelivery),
            UriKind.Absolute, out var delivery) || !IsTakefileOrigin(OneAndOneOrigin, delivery))
            throw new IOException("The 1&1 Cloud share did not return the original file.");
        var response = await Open(delivery);
        if (response.IsSuccessStatusCode)
        {
            if (!IsSavedFile(response))
            {
                response.Dispose();
                throw new IOException("1&1 Cloud did not return the saved file.");
            }
            file.GeneratedLinkProtectedDelivery = matching[0].GeneratedLinkProtectedDelivery;
            file.FFilePage = matching[0].FFilePage;
        }
        return response;
    }

    private static DownloadFile[] MatchingOneAndOneCloudFiles(DownloadFile saved, Package package) =>
        package?.Files.Where(item => item.Size == saved.Size && string.Equals(item.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(saved.RelativeFolder) || string.Equals(item.RelativeFolder?.Replace('\\', '/'),
                saved.RelativeFolder.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)))
            .Take(2).ToArray();

    private async Task<DownloadFile> ResolveQueuedOneAndOneCloud(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var properties = ReadQueuedProperties(saved);
        var share = new[] { "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER" }
            .Select(key => Uri.TryCreate(Get(properties, key), UriKind.Absolute, out var address) ? address : null)
            .Prepend(source).Prepend(saved.Url).FirstOrDefault(IsOneAndOneShare);
        var package = await DiscoverOneAndOneCloud(share, destination, token, allowInteraction: false, protectedPin: saved.FFilePage?.ProtectedPassword);
        var matches = MatchingOneAndOneCloudFiles(saved, package);
        return matches?.Length == 1 ? RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved)) : null;
    }

    private async Task<(HttpStatusCode Status, Dictionary<string, object> Folder)> ReadOneAndOneFolder(Uri endpoint, Uri referrer,
        string version, string appKey, string authorization, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Referrer = referrer;
        request.Headers.Accept.ParseAdd("application/json");
        if (version.Length > 0) request.Headers.TryAddWithoutValidation("X-UI-APP", "1&1access.web.onlinespeichernebula/" + version);
        if (!string.IsNullOrEmpty(appKey)) request.Headers.TryAddWithoutValidation("X-UI-API-KEY", appKey);
        if (authorization != null) request.Headers.Authorization = new AuthenticationHeaderValue("Basic", authorization);
        using var response = await SendForHeaders(request, token);
        return (response.StatusCode, response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json" ?
            Map(Parse(await ReadText(response.Content, token)), "ui:fs") : null);
    }
}
