using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Uploadg = "uploadg.com";
    private const string Uplodash = "uplodash.com";
    private const string Uupload = "uupload.ir";
    private const string Upskirt = "upskirt.tv";
    private static readonly Uri UploadgOrigin = new("https://uploadg.com/");
    private static readonly Uri UplodashOrigin = new("https://uplodash.com/");
    private static readonly Uri UuploadOrigin = new("https://uupload.ir/");
    private static readonly Regex UploadgPath = Route(@"/drive/s/[a-zA-Z0-9]{30}");
    private static readonly Regex UploadgState = new(
        @"\bwindow\.bootstrapData\s*=\s*(?<value>\{.*?\})\s*;\s*(?:</script>|[\w$])",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly Regex UplodashPath = Route(@"/(?<value>[a-zA-Z0-9]{4,128})");
    private static readonly Regex UuploadPath = Route(@"/view/[^/]+");
    private static readonly Regex UpskirtPath = Route(@"/play/(?<id>[0-9]+)(?:/(?<slug>[a-zA-Z0-9-]+))?");
    private static readonly Regex UpskirtResolution = new(@"\b(?<value>[0-9]{2,4})p\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex PublicShareIdentifier = new(@"\A[a-zA-Z0-9_-]{1,512}\z", RegexOptions.CultureInvariant);
    private static readonly Regex UuploadName = new("""<h1\b[^>]*>\s*<b\b[^>]*>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex UuploadSize = new("""File Size:\s*<br\s*/?>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex UuploadKey = new("""["']filename["']\s*:\s*["'](?<value>[^"'<>]+)["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex UuploadDelivery = new("""(?<value>https?://[a-zA-Z0-9.-]+/filelink/[^"'<>\s]+)""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsUploadg(Uri address) => IsPostVideoAddress(address, Uploadg) && UploadgPath.IsMatch(address.AbsolutePath);
    private static bool IsUplodash(Uri address) => (IsPostVideoAddress(address, Uplodash) ||
        IsPostVideoAddress(address, "uploda.sh")) && UplodashPath.IsMatch(address.AbsolutePath);
    private static bool IsUupload(Uri address) => IsPostVideoAddress(address, Uupload) && UuploadPath.IsMatch(address.AbsolutePath);

    private static bool IsUpskirt(Uri address) => IsPostVideoAddress(address, Upskirt) && UpskirtPath.IsMatch(address.AbsolutePath);

    private async Task<Package> DiscoverUpskirt(Uri source, string destination, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Upskirt, token);
        if (html == null || !IsUpskirt(page) || ShareChallenge.IsMatch(html)) return null;
        var match = UpskirtPath.Match(page.AbsolutePath);
        string title = match.Groups["slug"].Success ? match.Groups["slug"].Value.Replace('-', ' ') : match.Groups["id"].Value;
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(title) };
        AddEGalleryFile(package, page, title + ".mp4");
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, true, 0);
        return package;
    }

    private async Task<HttpResponseMessage> OpenUpskirt(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string id = UpskirtPath.Match(file.Url.AbsolutePath).Groups["id"].Value;
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.upskirt.tv/hls");
        request.Headers.Referrer = file.Url;
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["id"] = id });
        using var response = await SendForHeaders(request, token);
        response.EnsureSuccessStatusCode();
        var variants = ArdObjects(ReadProviderJsonObject(await ReadText(response.Content, token)), "mp4");
        var delivery = variants.Select(item => (Link: ReadMediaLink(file.Url, Get(item, "src")),
                Title: Get(item, "title")))
            .Where(item => item.Link != null)
            .OrderByDescending(item => int.TryParse(FilePageValue(UpskirtResolution, item.Title ?? item.Link.AbsolutePath),
                out int height) ? height : 0)
            .Select(item => item.Link).FirstOrDefault();
        if (delivery == null) throw new IOException("The player did not publish a downloadable MP4.");
        return await OpenKFileDelivery(file, delivery, range, token, file.Url);
    }

    private sealed record UploadgItem(string Id, string Name, long? Size, Uri Delivery);

    private static UploadgItem ReadUploadgItem(Dictionary<string, object> item, Uri page)
    {
        string id = Get(item, "hash");
        string name = Get(item, "name");
        if (!PublicShareIdentifier.IsMatch(id ?? "") || string.IsNullOrWhiteSpace(name) ||
            !string.IsNullOrEmpty(Get(item, "deleted_at"))) return null;
        var delivery = ReadMediaLink(page, Get(item, "download_url"));
        return new UploadgItem(id, name, Number(item, "file_size"), IsUploadgFileUrl(delivery, id) ? delivery : null);
    }

    private static bool IsUploadgFileUrl(Uri address, string id) => IsPublishedFileDelivery(address) && IsHost(address, Uploadg) &&
        address.AbsolutePath == "/api/v1/file-entries/download/" + id;

    private async Task<(Uri Page, string Name, Dictionary<string, UploadgItem> Items)> ReadUploadgShare(Uri source,
        bool expand, CancellationToken token)
    {
        var jar = new CookieContainer();
        var address = new Uri(UploadgOrigin, source.AbsolutePath);
        var (page, html) = await ReadScopedMemberPage(UploadgOrigin, address, jar, token, siteName: Uploadg);
        if (!IsUploadg(page)) return default;
        string serialized = UploadgState.Match(html).Groups["value"].Value;
        if (serialized.Length == 0) return default;
        var state = Map(Map(ReadProviderJsonObject(serialized), "loaders"), "shareableLinkPage");
        var link = Map(state, "link");
        var entry = Map(link, "entry");
        string name = Get(entry, "name");
        if (string.IsNullOrWhiteSpace(name) || !string.IsNullOrEmpty(Get(entry, "deleted_at"))) return default;
        var items = new Dictionary<string, UploadgItem>(StringComparer.Ordinal);
        var listing = Map(state, "folderChildren");
        if (listing == null)
        {
            var item = ReadUploadgItem(entry, page);
            if (item != null) items.Add(item.Id, item);
            return (page, name, items);
        }
        if (!expand) return (page, name, items);
        string share = Get(link, "hash");
        string xsrf = jar.GetCookies(page)["XSRF-TOKEN"]?.Value;
        for (int number = 1; number <= 1000; number++)
        {
            int count = items.Count;
            foreach (var row in ArdObjects(listing, "data"))
            {
                var item = ReadUploadgItem(row, page);
                if (item != null && !items.ContainsKey(item.Id)) items.Add(item.Id, item);
            }
            if (number >= (Number(listing, "last_page") ?? number) ||
                (Number(listing, "total") is long total && items.Count >= total)) return (page, name, items);
            if (count == items.Count || !PublicShareIdentifier.IsMatch(share ?? "") || string.IsNullOrEmpty(xsrf)) break;
            var next = new Uri(UploadgOrigin, "api/v1/shareable-links/" + share +
                "?loader=shareableLinkPage&page=" + (number + 1).ToString(CultureInfo.InvariantCulture) + "&order=updated_at:desc");
            var (_, json) = await ReadScopedMemberPage(UploadgOrigin, next, jar, token, siteName: Uploadg, headers: request =>
            {
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.Referrer = page;
                request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", Uri.UnescapeDataString(xsrf));
            });
            listing = Map(ReadProviderJsonObject(json), "folderChildren");
            if (listing == null) break;
        }
        throw new IOException("Uploadg did not return the complete share listing.");
    }

    private async Task<Package> DiscoverUploadg(Uri source, string destination, bool expand, CancellationToken token)
    {
        var (page, name, items) = await ReadUploadgShare(source, expand, token);
        if (items == null || items.Count == 0) return null;
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(name) };
        foreach (var item in items.Values)
        {
            var selection = new UriBuilder(page) { Fragment = item.Id }.Uri;
            AddEGalleryFile(package, selection, item.Name, item.Size);
            package.Files.Last().HttpPolicy = new SavedHttpPolicy(true, true, 0);
        }
        return package;
    }

    private async Task<HttpResponseMessage> OpenUploadg(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var (page, _, items) = await ReadUploadgShare(file.Url, expand: true, token);
        string id = file.Url.Fragment.TrimStart('#');
        if (items == null || !items.TryGetValue(id, out var item) || FileNames.Safe(item.Name) != file.Name ||
            file.Size.HasValue && item.Size != file.Size)
            throw new IOException("Uploadg no longer lists the selected file with matching details.");
        var asset = item.Delivery;
        if (asset == null && RequestBrowserLink != null)
            (asset, _) = await RequestBrowserLink(page, token);
        if (!IsUploadgFileUrl(asset, item.Id)) throw new IOException("Complete the download steps on Uploadg and provide the selected file link.");
        return await OpenAdditionalUFile(file, page, asset, address => IsUploadgFileUrl(address, item.Id), range, token);
    }

    private async Task<Package> DiscoverAdditionalUShare(Uri source, string destination, CancellationToken token)
    {
        Uri page;
        string name;
        long? size;
        if (IsUplodash(source)) (page, name, size, _) = await ReadUplodash(source, token);
        else (page, name, size, _) = await ReadUupload(source, false, token);
        if (page == null || string.IsNullOrWhiteSpace(name)) return null;
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(name) };
        AddEGalleryFile(package, page, name, size);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, true, 0);
        return package;
    }

    private async Task<HttpResponseMessage> OpenAdditionalUShare(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (IsUupload(file.Url))
        {
            var (page, name, size, asset) = await ReadUupload(file.Url, true, token);
            if (asset == null || FileNames.Safe(name) != file.Name || file.Size.HasValue && size != file.Size)
                throw new IOException("Uupload did not return a matching downloadable file.");
            return await OpenAdditionalUFile(file, page, asset, IsUuploadDelivery, range, token);
        }

        var (share, title, bytes, ticket) = await ReadUplodash(file.Url, token);
        if (!PublicShareIdentifier.IsMatch(ticket ?? "") || FileNames.Safe(title) != file.Name ||
            file.Size.HasValue && bytes != file.Size)
            throw new IOException("Uplodash did not return a matching downloadable file.");
        string path = "/download/" + ticket;
        string[] hosts = { "dl1.uplodash.com", "dl2.uplodash.com", "dl3.uplodash.com", "dl4.uplodash.com" };
        for (int index = 0; index < hosts.Length; index++)
        {
            var asset = new Uri("https://" + hosts[index] + path);
            var response = await OpenAdditionalUFile(file, share, asset,
                address => IsPublishedFileDelivery(address) && hosts.Contains(address.Host) && address.AbsolutePath == path, range, token);
            if (index == hosts.Length - 1 || response.StatusCode != HttpStatusCode.NotFound &&
                (int)response.StatusCode < 500) return response;
            response.Dispose();
        }
        throw new IOException("Uplodash did not provide a working delivery server.");
    }

    private async Task<HttpResponseMessage> OpenAdditionalUFile(DownloadFile file, Uri page, Uri asset,
        Predicate<Uri> isDelivery, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await GetFollowing(asset, token, (request, address) =>
        {
            if (!isDelivery(address)) throw new InvalidDataException("The file redirected outside the selected provider.");
            if (address.Host == asset.Host) request.Headers.Referrer = page;
            range?.Invoke(request, address);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The provider returned a page instead of the file.");
        }
        return response;
    }

    private async Task<Dictionary<string, object>> ReadUplodashJson(Uri page, Uri address, CancellationToken token)
    {
        using var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsTakefileOrigin(UplodashOrigin, target)) throw new InvalidDataException("Uplodash redirected outside its file service.");
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Referrer = page;
        });
        if (!response.IsSuccessStatusCode) return null;
        return ReadProviderJsonObject(await ReadText(response.Content, token));
    }

    private async Task<(Uri Page, string Name, long? Size, string Ticket)> ReadUplodash(Uri source, CancellationToken token)
    {
        string id = FilePageValue(UplodashPath, source.AbsolutePath);
        var page = new Uri(UplodashOrigin, id);
        var approval = await ReadUplodashJson(page, new Uri(UplodashOrigin, "token/" + id), token);
        string key = Get(approval, "token");
        if (string.IsNullOrWhiteSpace(key)) return default;
        var file = await ReadUplodashJson(page, new Uri(UplodashOrigin, "d/" + id + "?token=" + Uri.EscapeDataString(key)), token);
        return (page, Get(file, "name"), Number(file, "size"), Get(file, "directToken"));
    }

    private static bool IsUuploadDelivery(Uri address) => IsPublishedFileDelivery(address) && IsHost(address, Uupload) &&
        address.AbsolutePath.StartsWith("/filelink/", StringComparison.Ordinal);

    private async Task<(Uri Page, string Name, long? Size, Uri Asset)> ReadUupload(Uri source, bool open, CancellationToken token)
    {
        var session = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(UuploadOrigin, new Uri(UuploadOrigin, source.PathAndQuery), session,
            token, siteName: Uupload);
        string name = FilePageValue(UuploadName, html).Trim();
        const string downloadPrefix = "دانلود ";
        if (name.StartsWith(downloadPrefix, StringComparison.Ordinal)) name = name.Substring(downloadPrefix.Length).Trim();
        string key = FilePageValue(UuploadKey, html);
        if (!IsUupload(page) || name.Length == 0 || key.Length == 0 || ShareChallenge.IsMatch(html)) return default;
        Uri asset = null;
        if (open)
        {
            var (_, result) = await ReadScopedMemberPage(UuploadOrigin, new Uri(UuploadOrigin, "linkbuild.php"),
                session, token, new Dictionary<string, string> { ["filename"] = key }, Uupload, request =>
                {
                    request.Headers.Referrer = page;
                    request.Headers.TryAddWithoutValidation("Origin", UuploadOrigin.GetLeftPart(UriPartial.Authority));
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                });
            asset = ReadMediaLink(page, FilePageValue(UuploadDelivery, result));
            if (!IsUuploadDelivery(asset)) asset = null;
        }
        return (page, name, ReadPublishedSize(FilePageValue(UuploadSize, html)), asset);
    }
}
