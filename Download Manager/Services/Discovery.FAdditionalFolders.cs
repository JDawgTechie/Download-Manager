using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string FreeTransfert = "transfert.free.fr";
    private static readonly Uri FreeTransfertApi = new("https://api.scw.iliad.fr/freetransfert/v2/");
    private const string Fotograf = "fotograf.de";
    private static readonly Regex FreeTransfertPath = new(@"\A/(?<id>[a-z0-9]{2,200})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FotografOverview = new("""["'](?<url>/funnel/overview/[0-9]{1,20})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FotografPhoto = new("""["'](?<url>/shop/photo/[a-f0-9-]{1,100})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FotografData = new(@"Photo\.setData\(\s*(?<json>\[.*?\])\s*\);", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex FourSharedPath = new(@"\A/(?:dir|folder|minifolder)/[a-z0-9_-]{1,200}(?:/[^/]+){0,2}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FourShareVnPath = new(@"\A/(?:d|dlist)/[a-f0-9]{16}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FourSharedFile = new(@"\A/(?:file|video|photo|music|office|zip|archive|rar|document)/[a-z0-9_-]{1,180}(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FourShareVnFile = new(@"\A/f/[a-f0-9]{16}(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);

    private async Task<Dictionary<string, object>> ReadFreeTransfert(string route, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(FreeTransfertApi, route));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        string body = (await ReadText(response.Content, token)).TrimStart();
        return body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
    }

    private async Task<Package> DiscoverFreeTransfert(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, FreeTransfert)) return null;
        var match = FreeTransfertPath.Match(source.AbsolutePath);
        if (!match.Success) return null;
        string id = match.Groups["id"].Value;
        if (id.All(character => character is >= 'a' and <= 'z')) return null;
        var data = await ReadFreeTransfert("transfers/" + id, token);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(Get(data, "name") ?? id) };
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in ArdObjects(data, "files"))
        {
            string path = Get(entry, "path");
            if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || !paths.Add(path)) continue;
            string[] parts = path.Split('/');
            if (parts.Any(segment => string.IsNullOrWhiteSpace(segment) || segment is "." or "..")) continue;
            Uri address = new("https://" + FreeTransfert + "/" + id + "?item=" + Uri.EscapeDataString(path));
            AddEGalleryFile(package, address, parts[parts.Length - 1], Number(entry, "size"));
            var file = package.Files[package.Files.Count - 1];
            if (parts.Length > 1) file.RelativeFolder = Path.Combine(parts.Take(parts.Length - 1).Select(FileNames.Safe).ToArray());
            file.FFilePage = new PublishedFilePage(FreeTransfert, address, null, null);
            file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedFreeTransfert(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool IsTransfer(Uri uri) => IsPostVideoAddress(uri, FreeTransfert) && FreeTransfertPath.IsMatch(uri.AbsolutePath);
        if (saved.RequiresAccount) return null;
        var original = IsTransfer(saved.Url) ? saved.Url : IsTransfer(source) ? source : null;
        if (original == null || IsTransfer(source) && original.AbsolutePath.TrimEnd('/') != source.AbsolutePath.TrimEnd('/')) return null;
        string item = HttpUtility.ParseQueryString(original.Query)["item"];
        if (item == null && (saved.Size is not > 0 || saved.HasEstimatedSize)) return null;
        var package = await DiscoverFreeTransfert(original, destination, token);
        var matches = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (item == null ? file.Size == saved.Size : HttpUtility.ParseQueryString(file.Url.Query)["item"] == item)).Take(2).ToArray();
        return matches?.Length == 1 ? RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved)) : null;
    }

    private async Task<Uri> ResolveFreeTransfert(Uri page, CancellationToken token)
    {
        if (!IsPostVideoAddress(page, FreeTransfert) || !FreeTransfertPath.IsMatch(page.AbsolutePath)) return null;
        string path = HttpUtility.ParseQueryString(page.Query)["item"];
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096) return null;
        string id = FreeTransfertPath.Match(page.AbsolutePath).Groups["id"].Value;
        var result = await ReadFreeTransfert("files?transferKey=" + id + "&path=" + Uri.EscapeDataString(path), token);
        return Uri.TryCreate(Get(result, "url"), UriKind.Absolute, out var direct) && IsPublishedFileDelivery(direct) ? direct : null;
    }

    private static bool IsFotografGallery(Uri source) => IsPostVideoAddress(source, Fotograf) &&
        source.Host is not (Fotograf or "www.fotograf.de") && source.Segments.Length >= 2;

    private async Task<Package> DiscoverFotograf(Uri source, string destination, CancellationToken token,
        bool allowPrompt = true, string savedPasscode = null)
    {
        if (!IsFotografGallery(source)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var cookies = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(start, start, cookies, token, siteName: Fotograf);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var (action, fields) = ReadRegionalForm(start, page, html, (endpoint, markup) =>
                (endpoint.AbsolutePath.StartsWith("/login", StringComparison.OrdinalIgnoreCase) || endpoint.AbsolutePath == page.AbsolutePath) &&
                markup.IndexOf("GuestAccess", StringComparison.OrdinalIgnoreCase) >= 0);
            if (action == null) break;
            if (!allowPrompt && (attempt > 0 || savedPasscode == null)) return null;
            string password = savedPasscode ?? await ReadDropCollectionPassword(source.Host, token);
            fields["data[GuestAccess][code][]"] = password;
            (page, html) = await ReadScopedMemberPage(start, action, cookies, token, fields, Fotograf);
        }
        string path = FotografOverview.Match(html).Groups["url"].Value;
        if (path.Length > 0)
            (page, html) = await ReadScopedMemberPage(start, new Uri(page, path), cookies, token, siteName: Fotograf);

        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        if (!FotografData.IsMatch(html))
        {
            var photoPaths = FotografPhoto.Matches(html).Cast<Match>().Select(match => match.Groups["url"].Value)
                .Distinct().Take(12).ToArray();
            foreach (string photoPath in photoPaths)
            {
                var (photoPage, detail) = await ReadScopedMemberPage(start, new Uri(page, photoPath), cookies, token,
                    siteName: Fotograf, allowMissing: true);
                if (detail == null || !FotografData.IsMatch(detail)) continue;
                page = photoPage;
                html = detail;
                break;
            }
        }
        string list = FotografData.Match(html).Groups["json"].Value;
        if (list.Length == 0 || new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(list) is not object[] items)
            return null;
        var known = new HashSet<Uri>();
        foreach (var photo in items.OfType<Dictionary<string, object>>())
        {
            string raw = Get(photo, "photoUrlXL") ?? Get(photo, "photoUrlL");
            if (!Uri.TryCreate(page, raw, out var asset) || !IsPublishedFileDelivery(asset) || !known.Add(asset) ||
                FileNames.Category(asset.AbsolutePath) != FileCategory.Images) continue;
            string name = Get(photo, "photoName") ?? Uri.UnescapeDataString(asset.Segments.Last());
            if (FileNames.Extension(name).Length == 0) name += FileNames.Extension(asset.AbsolutePath);
            AddEGalleryFile(package, asset, name);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedFotograf(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.RequiresAccount ||
            !IsPublishedFileDelivery(saved.Url) || FileNames.Category(saved.Url.AbsolutePath) != FileCategory.Images)
            return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var candidates = ReadQueuedStreamPages(saved, source, IsFotografGallery)
            .Concat(ReadQueuedDescriptorPages(saved, IsFotografGallery))
            .Append(DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink")))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")))
            .Where(IsFotografGallery).Distinct().Take(4).ToArray();
        if (candidates.Select(uri => uri.Host).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any()) return null;
        string passcode = Get(properties, "downloadPassword") ?? Get(descriptor, "downloadPassword");
        if (passcode is not { Length: > 0 and <= 1024 }) passcode = null;
        foreach (var gallery in candidates)
        {
            var package = await DiscoverFotograf(gallery, destination, token, allowPrompt: false, savedPasscode: passcode);
            if (await MatchQueuedPublishedMedia(saved, package, uri => uri.Host == saved.Url.Host &&
                uri.AbsolutePath == saved.Url.AbsolutePath, token, requireName: true, allowUnknownSize: true) is { } match) return match;
        }
        return null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverFourShareFolders(Uri source, string destination, CancellationToken token)
    {
        bool vn = IsPostVideoAddress(source, "4share.vn") && FourShareVnPath.IsMatch(source.AbsolutePath);
        bool global = (IsPostVideoAddress(source, "4shared.com") || IsPostVideoAddress(source, "4shared-china.com") ||
            IsPostVideoAddress(source, "4s.io")) && FourSharedPath.IsMatch(source.AbsolutePath);
        if (!vn && !global) return null;
        var start = new UriBuilder(source) { Scheme = "https", Host = vn ? "up.4share.vn" : "www.4shared.com", Port = -1, Fragment = "" }.Uri;
        var pending = new Queue<(Uri Url, string Path)>();
        var visited = new HashSet<Uri>();
        var files = new HashSet<Uri>();
        var output = new Package { Source = source, Destination = destination };
        var cookies = new CookieContainer();
        pending.Enqueue((start, null));
        while (pending.Count > 0 && visited.Count < 150)
        {
            var folder = pending.Dequeue();
            if (!visited.Add(folder.Url)) continue;
            var (page, html) = await ReadScopedMemberPage(start, folder.Url, cookies, token, siteName: start.Host);
            if (folder.Url == start) output.Name = EGalleryTitle(page, html);
            var (action, fields) = ReadRegionalForm(start, page, html, (_, markup) => Regex.IsMatch(markup,
                """type\s*=\s*["']password["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)));
            if (action != null && action.AbsolutePath == page.AbsolutePath)
            {
                var password = TakefileInputs.Matches(html).Cast<Match>().Select(input => input.Groups["attributes"].Value)
                    .Where(attrs => ReadHtmlAttribute(attrs, "type").Equals("password", StringComparison.OrdinalIgnoreCase))
                    .Select(attrs => ReadHtmlAttribute(attrs, "name")).FirstOrDefault(value => value.Length > 0);
                if (password != null)
                {
                    fields[password] = await ReadDropCollectionPassword(page.AbsolutePath, token);
                    (page, html) = await ReadScopedMemberPage(start, action, cookies, token, fields, start.Host);
                }
            }
            foreach (Match row in AlphaEpisodeAnchors.Matches(html))
            {
                string raw = ReadHtmlAttribute(row.Groups["attributes"].Value, "href");
                if (!Uri.TryCreate(page, WebUtility.HtmlDecode(raw), out var link) || !IsTakefileOrigin(start, link)) continue;
                string name = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(row.Groups["label"].Value, "")).Trim();
                if (name.Length == 0) name = Uri.UnescapeDataString(link.Segments.Last().Trim('/'));
                if ((vn ? FourShareVnPath : FourSharedPath).IsMatch(link.AbsolutePath) && !visited.Contains(link) &&
                    !pending.Any(entry => entry.Url == link))
                {
                    bool pagination = link.AbsolutePath.StartsWith(page.AbsolutePath.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);
                    pending.Enqueue((link, pagination ? folder.Path : folder.Path == null ? FileNames.Safe(name) : Path.Combine(folder.Path, FileNames.Safe(name))));
                }
                else if ((vn ? FourShareVnFile : FourSharedFile).IsMatch(link.AbsolutePath) && files.Add(link))
                {
                    AddEGalleryFile(output, link, name);
                    var file = output.Files[output.Files.Count - 1];
                    file.RelativeFolder = folder.Path;
                    file.FFilePage = new PublishedFilePage(start.Host, link, null, null);
                    file.HttpPolicy = new SavedHttpPolicy(true, false, 0);
                }
            }
        }
        return output.Files.Count == 0 ? null : new[] { output };
    }

    private async Task<Uri> ResolveFourShareItem(PublishedFilePage saved, CancellationToken token)
    {
        var (page, html) = await ReadScopedMemberPage(saved.Page, saved.Page, new CookieContainer(), token, siteName: saved.Provider);
        return FourSharePublishedLink(page, html);
    }

    private static Uri FourSharePublishedLink(Uri page, string html)
    {
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = link.Groups["attributes"].Value;
            string label = AlphaMarkupTags.Replace(link.Groups["label"].Value, "").Trim();
            if (!label.StartsWith("Download", StringComparison.OrdinalIgnoreCase) &&
                !label.StartsWith("Tải xuống", StringComparison.OrdinalIgnoreCase) && ReadHtmlAttribute(attrs, "download").Length == 0) continue;
            if (Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href")), out var address) &&
                IsPublishedFileDelivery(address) && address != page && !FourSharedFile.IsMatch(address.AbsolutePath) &&
                !FourShareVnFile.IsMatch(address.AbsolutePath)) return address;
        }
        return null;
    }
}
