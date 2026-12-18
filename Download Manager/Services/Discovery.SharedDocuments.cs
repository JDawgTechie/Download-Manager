using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string DocDroid = "docdroid.net";
    private const string DocWorkspace = "docworkspace.com";
    private static readonly Uri DocDroidOrigin = new("https://www.docdroid.net/");
    private static readonly Regex DocDroidPath = new(
        @"\A/(?<id>[a-z0-9-]{3,80})(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DocWorkspacePath = new(
        @"\A/(?:d|l)/(?<id>[a-z0-9]{1,100})/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DocWorkspaceHost = new(
        @"\A[a-z]{2}\.(?:docworkspace\.com|docs\.wps\.com)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DocDroidPageData = new(
        """\bjson\s*=\s*'(?<data>\{.*?\})'""", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex DocWorkspacePageData = new(
        """(?<data>\{\s*"file_info"\s*:.*?\})\s*;""", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static string SharedDocumentSite(Uri address)
    {
        if ((IsPostVideoAddress(address, DocDroid) || IsPostVideoAddress(address, "docdro.id")) &&
            DocDroidPath.IsMatch(address.AbsolutePath) &&
            address.AbsolutePath is not ("/about" or "/login" or "/privacy" or "/terms" or "/signup")) return DocDroid;
        return address is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } && IsWeb(address) &&
            DocWorkspaceHost.IsMatch(address.Host) && DocWorkspacePath.IsMatch(address.AbsolutePath) ? DocWorkspace : null;
    }

    private static bool IsDocDroidDelivery(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        IsHost(address, DocDroid) && address.AbsolutePath.StartsWith("/file/download/", StringComparison.OrdinalIgnoreCase);

    private static bool IsWorkspaceDelivery(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (IsHost(address, DocWorkspace) || IsHost(address, "wps.com") || IsHost(address, "kdocs.cn") || IsHost(address, "wpscdn.cn"));

    private static Dictionary<string, object> DocumentData(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        try { return Parse(WebUtility.HtmlDecode(content)); }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static bool DownloadProhibited(Dictionary<string, object> permissions) =>
        permissions != null && ((permissions.TryGetValue("allow_download", out var allow) && allow is false) ||
        (permissions.TryGetValue("can_download", out var can) && can is false) ||
        ArdFlag(permissions, "disable_download") || ArdFlag(permissions, "needLogin"));

    private async Task<(Uri Address, string Name, long? Size, bool Browser)> ReadSharedDocument(Uri page, string provider,
        bool allowBrowser, CancellationToken token)
    {
        string id = (provider == DocDroid ? DocDroidPath : DocWorkspacePath).Match(page.AbsolutePath).Groups["id"].Value;
        Dictionary<string, object> metadata = null;
        Uri actual = page;
        Uri address = null;
        string name = null;
        long? size = null;
        string html = null;
        if (provider == DocDroid)
        {
            var api = new Uri(DocDroidOrigin, "api/document/" + id);
            using var request = new HttpRequestMessage(HttpMethod.Get, api);
            using var info = await SendForHeaders(request, token);
            if (info.IsSuccessStatusCode && info.Content.Headers.ContentType?.MediaType == "application/json")
                metadata = DocumentData(await ReadText(info.Content, token));
            if (DownloadProhibited(metadata)) throw new IOException("The document owner has restricted downloads.");
            name = Get(metadata, "original_name") ?? Get(metadata, "title");
            size = Number(metadata, "size");
            address = DocDroidDownloadLink(page, metadata, id);
        }
        if (address == null)
        {
            using var response = await GetFollowing(page, token, (_, target) =>
            {
                bool same = provider == DocDroid ? IsHost(target, DocDroid) || IsHost(target, "docdro.id") : DocWorkspaceHost.IsMatch(target.Host);
                if (target.Scheme != "https" || !target.IsDefaultPort || target.UserInfo.Length != 0 || !same)
                    throw new InvalidDataException("The shared document redirected outside its service.");
            });
            if (!response.IsSuccessStatusCode && response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)) return default;
            actual = response.RequestMessage.RequestUri;
            html = await ReadText(response.Content, token);
            var contents = DocumentData((provider == DocDroid ? DocDroidPageData : DocWorkspacePageData).Match(html).Groups["data"].Value);
            var item = provider == DocDroid ? contents : Map(Map(contents, "file_info"), "file");
            if (DownloadProhibited(contents) || DownloadProhibited(item))
                throw new IOException("The document owner has restricted downloads.");
            name ??= Get(item, "name") ?? Get(item, "title");
            size ??= Number(item, "size");
            if (provider == DocDroid) address = DocDroidDownloadLink(actual, item, id);

            foreach (Match row in AlphaEpisodeAnchors.Matches(html))
            {
                if (address != null) break;
                string attrs = row.Groups["attributes"].Value;
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href"));
                string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(row.Groups["label"].Value, "")).Trim();
                if (href.Length == 0 || !Uri.TryCreate(actual, href, out var link)) continue;
                bool download = Regex.IsMatch(attrs, @"\sdownload(?:\s|=|\z)", RegexOptions.IgnoreCase) ||
                    label.Equals("Download", StringComparison.OrdinalIgnoreCase) ||
                    label.Equals("Download file", StringComparison.OrdinalIgnoreCase);
                if (provider == DocDroid ? IsDocDroidDelivery(link) && link.AbsolutePath.StartsWith("/file/download/" + id + "/", StringComparison.Ordinal) :
                    download && IsWorkspaceDelivery(link) && link != actual)
                    address = link;
            }
        }

        bool browser = false;
        if (address == null && allowBrowser && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(actual, token);
            if (provider == DocDroid ? IsDocDroidDelivery(selected) && selected.AbsolutePath.StartsWith("/file/download/" + id + "/", StringComparison.Ordinal) :
                IsWorkspaceDelivery(selected) && SharedDocumentSite(selected) == null)
            {
                address = selected;
                browser = true;
            }
        }
        return (address, name, size, browser);
    }

    private static Uri DocDroidDownloadLink(Uri page, Dictionary<string, object> data, string id)
    {
        foreach (var link in ArdObjects(data, "links"))
        {
            if (Get(link, "rel") != "download" || !Uri.TryCreate(page, Get(link, "uri"), out var address) ||
                !IsDocDroidDelivery(address) || !address.AbsolutePath.StartsWith("/file/download/" + id + "/", StringComparison.Ordinal)) continue;
            return address;
        }
        return null;
    }

    private async Task<Package> DiscoverSharedDocument(Uri source, string destination, CancellationToken token,
        bool allowBrowser = true, Uri expectedDelivery = null)
    {
        string provider = SharedDocumentSite(source);
        if (provider == null) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (address, name, size, browser) = await ReadSharedDocument(page, provider, allowBrowser, token);
        if (address == null || expectedDelivery != null &&
            address.GetLeftPart(UriPartial.Path) != expectedDelivery.GetLeftPart(UriPartial.Path)) return null;
        var package = await DiscoverHttpAttachment(page, address, destination, token,
            target => provider == DocDroid ? IsDocDroidDelivery(target) : IsWorkspaceDelivery(target),
            getOnUnsupportedHead: true, allowInline: true);
        if (package == null) return null;
        var file = package.Files[0];
        file.Url = page;
        file.Size ??= size;
        if (!Path.HasExtension(file.Name) && !string.IsNullOrWhiteSpace(name))
            file.Name = package.Name = FileNames.Safe(name);
        file.Category = FileNames.Category(file.Name);
        file.HttpPolicy = provider == DocDroid ? new SavedHttpPolicy(true, true, 0, MaximumChunks: 2, ProbeRanges: true) :
            new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 20, ProbeRanges: true);
        file.ProtectedDocumentDelivery = browser ? SavedAccount.ProtectValue(address.AbsoluteUri) : null;
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedSharedDocument(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        string provider = saved.EngineHost is "docdroidnet" or "docdro.id" or DocDroid ? DocDroid : DocWorkspace;
        bool SavedDelivery(Uri value) => provider == DocDroid ? IsDocDroidDelivery(value) : IsWorkspaceDelivery(value);
        bool savedPage = SharedDocumentSite(saved.Url) == provider;
        var page = savedPage ? saved.Url : SharedDocumentSite(source) == provider && SavedDelivery(saved.Url) ? source : null;
        if (page == null) return null;
        var package = await DiscoverSharedDocument(page, destination, token, allowBrowser: false,
            expectedDelivery: savedPage ? null : saved.Url);
        var candidate = package?.Files.SingleOrDefault();
        return candidate != null && string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase)
            ? RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved)) : null;
    }

    private async Task<HttpResponseMessage> OpenSharedDocument(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string provider = SharedDocumentSite(file.Url);
        if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.ProtectedDocumentDelivery), UriKind.Absolute, out var saved))
        {
            var response = await SendSharedDocument(file, provider, saved, range, token);
            if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound or HttpStatusCode.Gone))
                return response;
            response.Dispose();
            file.ProtectedDocumentDelivery = null;
        }
        var (address, _, _, browser) = await ReadSharedDocument(file.Url, provider, true, token);
        if (address == null) throw new IOException("The service did not provide the saved document.");
        var current = await SendSharedDocument(file, provider, address, range, token);
        if (browser && current.IsSuccessStatusCode) file.ProtectedDocumentDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
        return current;
    }

    private async Task<HttpResponseMessage> SendSharedDocument(DownloadFile file, string provider, Uri address,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!(provider == DocDroid ? IsDocDroidDelivery(target) : IsWorkspaceDelivery(target)))
                throw new InvalidDataException("The document redirected outside its download service.");
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The document service returned a page instead of the file.");
        }
        return RequireSavedDeliverySize(response, file, provider);
    }
}
