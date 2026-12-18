using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Filester = "filester.me";
    private static readonly string[] FilesterHosts = { Filester, "filester.si", "filester.sh", "filester.gg" };
    private static readonly Regex FilesterFile = new(@"\A/d/(?<id>[a-z0-9]{2,160})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FilesterFolder = new(@"\A/f/(?<id>[a-f0-9]{16})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FilesterName = new("""\bwindow\.fileName\s*=\s*"(?<value>[^"]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilesterSize = new(@"Size\s*</span[^>]*>\s*<span[^>]*>(?<value>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilesterItem = new("""\bdownloadFile\(\s*['"](?<id>[a-z0-9]{2,160})['"]\s*\)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilesterDataName = new("""\bdata-name\s*=\s*(?<q>['"])(?<value>.*?)\k<q>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilesterDataSize = new("""\bdata-size\s*=\s*['"](?<value>[0-9]+)['"]""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsFilester(Uri address) => FilesterHosts.Any(host => IsPostVideoAddress(address, host));

    private async Task<(Uri Page, string Html, string Password)> ReadFilester(Uri address, CookieContainer jar, string password,
        bool prompt, CancellationToken token)
    {
        var (page, html) = await ReadScopedMemberPage(address, address, jar, token, siteName: Filester);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var (endpoint, fields) = ReadFFileForm(address, page, html, address.AbsolutePath, names => names.ContainsKey("nonce"));
            if (endpoint == null) return (page, html, password);
            if (endpoint.AbsolutePath != address.AbsolutePath) throw new InvalidDataException("Filester changed the password form destination.");
            if (password == null && prompt) password = await ReadDropCollectionPassword(address.Segments.Last().Trim('/'), token);
            if (password == null) throw new IOException("A password is required for this Filester share.");
            string payload = password + "|" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + fields["nonce"];
            fields["password"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
            (page, html) = await ReadScopedMemberPage(address, endpoint, jar, token, fields, Filester);
            if (ReadFFileForm(address, page, html, address.AbsolutePath, names => names.ContainsKey("nonce")).Endpoint == null)
                return (page, html, password);
            if (!prompt) break;
            password = null;
        }
        throw new IOException("Filester did not accept the share password.");
    }

    private async Task<Package> DiscoverFilester(Uri source, string destination, bool expand, CancellationToken token,
        string protectedPassword = null, bool allowPrompt = true)
    {
        if (!IsFilester(source)) return null;
        bool isFolder = expand && FilesterFolder.IsMatch(source.AbsolutePath);
        var direct = FilesterFile.Match(source.AbsolutePath);
        if (!isFolder && !direct.Success) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var package = new Package { Source = source, Destination = destination };
        var jar = new CookieContainer();
        if (direct.Success)
        {
            string storedPassword = protectedPassword == null ? null : SavedAccount.ReadProtectedValue(protectedPassword);
            if (protectedPassword != null && storedPassword == null) return null;
            var (page, html, password) = await ReadFilester(start, jar, storedPassword, allowPrompt, token);
            string name = FilePageValue(FilesterName, html);
            if (name.Length == 0) name = EGalleryTitle(page, html);
            package.Name = FileNames.Safe(name);
            string size = FilePageValue(FilesterSize, html);
            AddFile(page, name, ParseDataHuSize(size), null, password, IsFFileSizeEstimate(size));
            return package;
        }

        var pending = new Queue<(Uri Address, string Path, string Password)>();
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Enqueue((start, null, null));
        while (pending.Count > 0 && folders.Count < 150)
        {
            var folder = pending.Dequeue();
            if (!folders.Add(FilesterFolder.Match(folder.Address.AbsolutePath).Groups["id"].Value)) continue;
            var (page, html, password) = await ReadFilester(folder.Address, jar, folder.Password, true, token);
            if (folder.Address == start) package.Name = EGalleryTitle(page, html);
            for (int number = 1; number <= 100; number++)
            {
                int previous = files.Count + pending.Count;
                var items = FilesterItem.Matches(html);
                var names = FilesterDataName.Matches(html);
                var sizes = FilesterDataSize.Matches(html);
                for (int index = 0; index < items.Count; index++)
                {
                    string id = items[index].Groups["id"].Value;
                    if (!files.Add(id)) continue;
                    string name = names.Count == items.Count ? WebUtility.HtmlDecode(names[index].Groups["value"].Value) : id;
                    long? size = sizes.Count == items.Count && long.TryParse(sizes[index].Groups["value"].Value, out long bytes) ? bytes : null;
                    AddFile(new Uri(page, "/d/" + id), name, size, folder.Path, password);
                }
                foreach (Match link in AlphaEpisodeAnchors.Matches(html))
                {
                    string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                    if (!Uri.TryCreate(page, href, out var item) || !IsTakefileOrigin(start, item)) continue;
                    var sub = FilesterFolder.Match(item.AbsolutePath);
                    if (!sub.Success || folders.Contains(sub.Groups["id"].Value)) continue;
                    string title = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
                    title = FileNames.Safe(title.Length == 0 ? sub.Groups["id"].Value : title);
                    pending.Enqueue((item, folder.Path == null ? title : Path.Combine(folder.Path, title), password));
                }
                if (files.Count + pending.Count == previous || html.IndexOf("page=" + (number + 1), StringComparison.OrdinalIgnoreCase) < 0) break;
                var next = new UriBuilder(folder.Address) { Query = "page=" + (number + 1) }.Uri;
                (page, html) = await ReadScopedMemberPage(folder.Address, next, jar, token, siteName: Filester);
            }
        }
        return package.Files.Count == 0 ? null : package;

        void AddFile(Uri page, string name, long? size, string folder, string password, bool estimated = false)
        {
            AddEGalleryFile(package, page, name, size);
            var file = package.Files[package.Files.Count - 1];
            file.RelativeFolder = folder;
            file.HasEstimatedSize = size.HasValue && estimated;
            file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
            file.FFilePage = new PublishedFilePage(Filester, page, null, password == null ? null : SavedAccount.ProtectValue(password));
        }
    }

    private async Task<Uri> ResolveFilester(PublishedFilePage saved, CancellationToken token)
    {
        var page = saved.Page;
        var match = FilesterFile.Match(page.AbsolutePath);
        if (!IsFilester(page) || !match.Success) throw new InvalidDataException("The saved Filester address is invalid.");
        var jar = new CookieContainer();
        string password = saved.ProtectedPassword == null ? null : SavedAccount.ReadProtectedValue(saved.ProtectedPassword);
        var (effective, _, _) = await ReadFilester(page, jar, password, false, token);
        var endpoint = new Uri(effective, "/v2/api/public/download");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(new JavaScriptSerializer().Serialize(new { file_slug = match.Groups["id"].Value }), Encoding.UTF8, "application/json")
        };
        request.Headers.Referrer = effective;
        string cookie = jar.GetCookieHeader(endpoint);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        var data = Parse(await ReadText(response.Content, token));
        string name = Get(data, "name"), internalName = Get(data, "file"), key = Get(data, "token");
        if (string.IsNullOrWhiteSpace(internalName) || string.IsNullOrWhiteSpace(key) || internalName.IndexOf('/') >= 0 ||
            internalName is "." or ".." || !Uri.TryCreate(Get(data, "server"), UriKind.Absolute, out var server) || !IsPublishedFileDelivery(server))
            return null;
        return new Uri(server, "/v2/" + Uri.EscapeDataString(internalName) + "?token=" +
            Uri.EscapeDataString(key) + "&download=true&n=" + Uri.EscapeDataString(name ?? internalName));
    }
}
