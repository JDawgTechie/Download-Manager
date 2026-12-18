using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string FileHippo = "filehippo.com";
    private const string FileHorse = "filehorse.com";
    private const string FilehostRo = "filehost.ro";
    private const string FileIm = "fileim.com";
    private const string FileKarelia = "file.karelia.ru";
    private static readonly Regex FileHippoPath = new(@"\A/(?:[a-z]{2}/)?download_[a-z0-9_-]+(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FileHippoListing = new(@"\A/(?:[a-z]{2}/)?update/check/[a-z0-9-]{1,200}/detailed/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FileHorsePath = new(@"\A/download-[a-z0-9-]+(?:/[0-9]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FilehostPath = new(@"\A/[0-9]{1,20}/?\z");
    private static readonly Regex FileImPath = new(@"\A/file/[a-z0-9]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex KareliaPath = new(@"\A/(?<id>[a-z0-9]{1,200})/(?:[0-9]+)?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FileHippoName = new(@"Filename\s*</dt>\s*<dd[^>]*>(?<value>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileHippoSize = new(@"\((?<value>[0-9,]+ bytes)\)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileHorseSize = new("""\bid\s*=\s*["']btn_file_size["'][^>]*>\s*\((?<value>[^()]+)\)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilehostName = new(@"<title>\s*Download\s+(?<value>[^<]+)</title>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FilehostSize = new(@"<br\s*/?>\s*(?<value>[^<>]+),\s*[0-9]+\s+download-uri", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileImName = new("""<title>\s*FileIM Download File\s*:\s*(?<value>[^<]+)</title>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileImSize = new("""\bid\s*=\s*["']FileSize["'][^>]*>(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileCatalogMeta = new(@"<(?:meta|div|a|button|span)\b(?<attrs>[^>]+)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileHostDelivery = new("""["'](?<url>https?://[^/"']+\.filehost\.ro/download/[^"'<>\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileDownloadRefresh = new("""\A[0-9]+\s*;\s*url\s*=\s*(?<url>.+)\z""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string CatalogSite(Uri source) =>
        IsPostVideoAddress(source, FileHippo) && FileHippoPath.IsMatch(source.AbsolutePath) ? FileHippo :
        IsPostVideoAddress(source, FileHorse) && FileHorsePath.IsMatch(source.AbsolutePath) ? FileHorse :
        IsPostVideoAddress(source, FilehostRo) && FilehostPath.IsMatch(source.AbsolutePath) ? FilehostRo :
        IsPostVideoAddress(source, FileIm) && FileImPath.IsMatch(source.AbsolutePath) ? FileIm : null;

    private async Task<Package> DiscoverFileCatalog(Uri source, string destination, CancellationToken token)
    {
        string site = CatalogSite(source);
        if (site == null) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;
        string name = site switch
        {
            FileHippo => FilePageValue(FileHippoName, html),
            FilehostRo => FilePageValue(FilehostName, html),
            FileIm => FilePageValue(FileImName, html),
            _ => EGalleryTitle(page, html).Replace(" Download", "")
        };
        if (site == FileIm && name.Length == 0)
            name = FileCatalogMeta.Matches(html).Cast<Match>().Select(item => item.Groups["attrs"].Value)
                .Where(attrs => ReadHtmlAttribute(attrs, "id") is "download_name" or "FileName")
                .Select(attrs => ReadHtmlAttribute(attrs, "title")).FirstOrDefault(value => value.Length > 0) ?? "";
        if (name.Length == 0) name = EGalleryTitle(page, html);
        string sizeLabel = FilePageValue(site switch
        {
            FileHippo => FileHippoSize, FileHorse => FileHorseSize, FilehostRo => FilehostSize, _ => FileImSize
        }, html);
        var size = ParseDataHuSize(site == FileHippo ? sizeLabel.Replace(",", "") : sizeLabel);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        AddEGalleryFile(package, page, name, size);
        var file = package.Files[0];
        file.HasEstimatedSize = size.HasValue && IsFFileSizeEstimate(sizeLabel);
        file.FFilePage = new PublishedFilePage(site, page, null, null);
        file.HttpPolicy = new SavedHttpPolicy(site != FileIm, site is FileHippo or FileHorse, 0, MaximumActiveFiles: site == FileIm ? 1 : 0);
        return package;
    }

    private async Task<IReadOnlyList<Package>> DiscoverHippoListing(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "update.filehippo.com") || !FileHippoListing.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri, FileHippo, token);
        if (html == null) return null;
        var links = new HashSet<Uri>();
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = link.Groups["attributes"].Value;
            if (ReadHtmlAttribute(attrs, "class").IndexOf("update-download-link", StringComparison.OrdinalIgnoreCase) < 0) continue;
            var target = PublicPostMediaLink(page, ReadHtmlAttribute(attrs, "href"), FileHippo);
            if (target != null && FileHippoPath.IsMatch(target.AbsolutePath)) links.Add(target);
        }
        return links.Count == 0 ? null : await DiscoverBundleTargets(links.Take(200), destination, token);
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveFileCatalog(DownloadFile file, CancellationToken token)
    {
        var start = file.FFilePage.Page;
        string site = CatalogSite(start);
        if (site != file.FFilePage.Provider) throw new InvalidDataException("The saved catalog link is invalid.");
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(start, start, jar, token, siteName: site);
        if (site == FilehostRo)
        {
            string link = FileHostDelivery.Match(html).Groups["url"].Value;
            return (Uri.TryCreate(WebUtility.HtmlDecode(link), UriKind.Absolute, out var address) && address.Scheme == "https" ? address : null, jar);
        }
        if (site == FileIm)
            return (await ResolveFileIm(file, start, page, html, jar, token), jar);

        if (site == FileHorse)
        {
            (page, html) = await ReadScopedMemberPage(start, new Uri(page.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/download/"), jar, token, siteName: site);
            foreach (Match tag in FiledonMeta.Matches(html))
            {
                string attrs = tag.Groups["attrs"].Value;
                if (!ReadHtmlAttribute(attrs, "http-equiv").Equals("refresh", StringComparison.OrdinalIgnoreCase)) continue;
                string raw = FileDownloadRefresh.Match(WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "content"))).Groups["url"].Value.Trim();
                if (Uri.TryCreate(page, raw, out var address) && IsPublishedFileDelivery(address)) return (address, jar);
            }
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = link.Groups["attributes"].Value;
                if (Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href")), out var address) &&
                    IsPublishedFileDelivery(address) && address.AbsolutePath.StartsWith("/download/file/", StringComparison.OrdinalIgnoreCase))
                    return (address, jar);
            }
            return default;
        }

        var visited = new HashSet<Uri>();
        for (int step = 0; step < 4 && visited.Add(page); step++)
        {
            Uri next = null;
            foreach (Match tag in FileCatalogMeta.Matches(html))
            {
                string attrs = tag.Groups["attrs"].Value;
                string type = ReadHtmlAttribute(attrs, "data-dw-type");
                string key = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "data-dw-token"));
                if (type == "internalDownload" && key is { Length: > 0 and <= 2048 })
                    return (new Uri(page, "/download-launch/?token=" + Uri.EscapeDataString(key)), jar);
                if (type is "affiliateDownload" or "buyDownload") continue;
                if (!Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href")), out var target) ||
                    !IsTakefileOrigin(start, target) || visited.Contains(target)) continue;
                if (target.AbsolutePath == "/download-launch/" || target.AbsolutePath.StartsWith("/download/file/", StringComparison.Ordinal))
                    return (target, jar);
                if (target.AbsolutePath.IndexOf("/post_download/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    ReadHtmlAttribute(attrs, "data-meta") is "download-free-version" or "download-latest-version")
                    next = target;
            }
            if (next == null) break;
            (page, html) = await ReadScopedMemberPage(start, next, jar, token, siteName: site);
        }
        return (null, jar);
    }

    private async Task<Uri> ResolveFileIm(DownloadFile file, Uri origin, Uri page, string html, CookieContainer jar, CancellationToken token)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match input in TakefileInputs.Matches(html))
        {
            string attrs = input.Groups["attributes"].Value;
            string name = ReadHtmlAttribute(attrs, "name");
            if (name is "download_mip" or "download_args") values[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"));
        }
        if (!values.TryGetValue("download_mip", out string mip) || !values.TryGetValue("download_args", out string args) || args.Length == 0)
            return null;
        void Ajax(HttpRequestMessage request)
        {
            request.Headers.Referrer = page;
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        }
        var (_, timer) = await ReadScopedMemberPage(origin, new Uri(origin, "/ajax/download/gettimer.ashx"), jar, token, siteName: FileIm, headers: Ajax);
        if (int.TryParse(timer.Trim().Split('_')[0], out int seconds) && seconds > 0)
        {
            if (seconds > 180) return null;
            await Task.Delay(TimeSpan.FromSeconds(seconds), token);
        }
        var (_, serverJson) = await ReadScopedMemberPage(origin, new Uri(origin, "/ajax/download/getdownservers.ashx?type=0"), jar, token, siteName: FileIm, headers: Ajax);
        if (new JavaScriptSerializer().DeserializeObject(WebUtility.HtmlDecode(serverJson)) is not object[] servers) return null;
        string server = servers.OfType<Dictionary<string, object>>().Select(item => Get(item, "domain"))
            .FirstOrDefault(value => !string.IsNullOrEmpty(value));
        if (!Uri.TryCreate("https://" + server + "/", UriKind.Absolute, out var delivery) || !IsPublishedFileDelivery(delivery))
            return null;
        string endpoint = "/ajax/download/setperdown.ashx?mip=" + Uri.EscapeDataString(mip) + "&args=" + Uri.EscapeDataString(args);
        var (_, path) = await ReadScopedMemberPage(origin, new Uri(origin, endpoint), jar, token, siteName: FileIm, headers: Ajax);
        path = path.Trim();
        if (!Regex.IsMatch(path, @"\A[a-zA-Z0-9_-]{1,200}\z")) return null;
        await Task.Delay(TimeSpan.FromSeconds(2), token);
        return new Uri(delivery, "download/" + path + "/" + Uri.EscapeDataString(args) + "/" + Regex.Replace(file.Name, "[^a-zA-Z0-9]", "_"));
    }

    private static bool IsKarelia(Uri address) => IsPostVideoAddress(address, FileKarelia) || IsPostVideoAddress(address, "file.sampo.ru") ||
        IsPostVideoAddress(address, "file.kareliadecrypted.ru");

    private async Task<Package> DiscoverFileKarelia(Uri source, string destination, CancellationToken token)
    {
        if (!IsKarelia(source) || !KareliaPath.IsMatch(source.AbsolutePath)) return null;
        string id = KareliaPath.Match(source.AbsolutePath).Groups["id"].Value;
        Uri start = new("https://" + FileKarelia + "/" + id + "/");
        var (page, html) = await ReadPublicVideoPost(start, FileKarelia, token);
        if (html == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        foreach (var item in KareliaItems(page, html))
        {
            AddEGalleryFile(package, item.Address, item.Name, item.Size);
            var file = package.Files[package.Files.Count - 1];
            file.HasEstimatedSize = item.Estimated;
            file.FFilePage = new PublishedFilePage(FileKarelia, start, null, null);
            file.HttpPolicy = new SavedHttpPolicy(true, false, 0);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static IEnumerable<(Uri Address, string Name, long? Size, bool Estimated)> KareliaItems(Uri page, string html)
    {
        var seen = new HashSet<Uri>();
        foreach (Match item in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = item.Groups["attributes"].Value;
            string value = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "data-href"));
            if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(page, value, out var address) ||
                !IsWebDestination(address) || !address.IsDefaultPort || !IsHost(address, "karelia.ru") && !IsHost(address, "sampo.ru"))
                continue;
            address = new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            if (!seen.Add(address)) continue;
            string name = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "title")).Trim();
            if (name.Length == 0) name = Uri.UnescapeDataString(address.Segments.Last().Trim('/'));
            string size = ReadHtmlAttribute(attrs, "data-filesize");
            yield return (address, FileNames.Safe(name), long.TryParse(size, out long bytes) ? bytes : ParseDataHuSize(size),
                IsFFileSizeEstimate(size));
        }
    }

    private async Task<Uri> ResolveKarelia(DownloadFile file, CancellationToken token)
    {
        Uri start = file.FFilePage.Page;
        if (!IsPostVideoAddress(start, FileKarelia) || start.Scheme != "https" || !KareliaPath.IsMatch(start.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(start, FileKarelia, token);
        if (html == null) return null;
        var items = KareliaItems(page, html)
            .Where(item => !file.Size.HasValue || file.HasEstimatedSize || item.Estimated || item.Size == null || item.Size == file.Size)
            .ToArray();
        var exact = items.FirstOrDefault(item => item.Address == file.Url).Address;
        if (exact != null) return exact;
        var matches = items.Where(item => string.Equals(item.Name, file.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Address : null;
    }
}
