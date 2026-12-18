using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] Open3dDomains = { "open3dlab.com", "sfmlab.com", "smutba.se" };
    private static readonly string[] PhotoRelayDomains = { "onlyspanking.org", "onlyspanking.video", "spanking.photos" };
    private static readonly Regex Open3dProject = new(@"\A/project/[a-f0-9-]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex Open3dProfile = new(@"\A/user/[0-9]+/?\z");
    private static readonly Regex Open3dMirror = new(@"\A/project/(?:mirror/download/[a-f0-9-]+|file/download/[0-9]+/\w+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex Open3dRows = new("""<tr\b[^>]*>\s*<td\b[^>]*class=["'][^"']*\bjs-edit-input\b[^"']*["'][^>]*>.*?</tr>\s*<tr\b[^>]*>.*?</tr>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex Open3dFilename = new("""<span\b[^>]*class=["'][^"']*js-edit-input__wrapper[^"']*["'][^>]*>\s*<strong>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex Open3dDownloadName = new("""You are about to download\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex Open3dSize = new(@">\s*(?<value>[0-9.]+\s*(?:TB|GB|MB|KB))\s*<", RegexOptions.IgnoreCase);
    private static readonly Regex Open3dMd5 = new(@"File Checksum:\s*<code>\s*(?<value>[a-f0-9]{32})", RegexOptions.IgnoreCase);
    private static readonly Regex Open3dLocation = new("""(?:window\.)?location(?:\.href)?\s*=\s*["'](?<value>[^"'<>]+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex PhotoRelayPage = new(@"\A/(?:[0-9]+-[a-z0-9_-]+\.html|vfile/[a-z0-9]{12})/?\z", RegexOptions.IgnoreCase);

    private static string Open3dSite(Uri address) => Open3dDomains.FirstOrDefault(site => IsPostVideoAddress(address, site));

    private static IEnumerable<Uri> Open3dAnchors(Uri page, string html) => MirrorAnchors.Matches(html).Cast<Match>()
        .Select(item => ReadMediaLink(page, ReadHtmlAttribute(item.Groups["attrs"].Value, "href")))
        .Where(address => Open3dSite(address) != null);

    private async Task<IReadOnlyList<Package>> DiscoverOpen3d(Uri source, string destination, CancellationToken token)
    {
        string site = Open3dSite(source);
        if (site == null) return null;
        bool mirror = Open3dMirror.IsMatch(source.AbsolutePath);
        bool project = Open3dProject.IsMatch(source.AbsolutePath);
        bool profile = Open3dProfile.IsMatch(source.AbsolutePath);
        if (!mirror && !project && !profile) return null;
        var (page, moved, html) = await ReadPublishedRelay(source, site, token);
        if (mirror && moved != null)
        {
            var direct = await DiscoverHttpAttachment(source, moved, destination, token,
                IsPublishedFileDelivery, getOnUnsupportedHead: true);
            if (direct == null) return null;
            var file = direct.Files.Single();
            file.Url = JPublicAddress(source);
            file.Open3dMirrors = new[] { file.Url };
            return new[] { direct };
        }
        if (html == null) return null;
        if (profile)
        {
            var packages = new List<Package>();
            var profiles = new HashSet<Uri>();
            var visited = new HashSet<Uri>();
            string profilePath = page.AbsolutePath.TrimEnd('/');
            while (profiles.Add(page))
            {
                foreach (var target in Open3dAnchors(page, html).Where(address => Open3dProject.IsMatch(address.AbsolutePath)))
                {
                    if (!visited.Add(target)) continue;
                    var discovered = await DiscoverOpen3d(target, destination, token);
                    if (discovered != null) packages.AddRange(discovered);
                }
                var next = Open3dAnchors(page, html).FirstOrDefault(address => address.Host == page.Host &&
                    address.AbsolutePath.TrimEnd('/') == profilePath &&
                    System.Web.HttpUtility.ParseQueryString(address.Query)["page"] != null && !profiles.Contains(address));
                if (next == null) break;
                (page, html) = await ReadPublicVideoPost(next, site, token);
                if (html == null) break;
            }
            return packages.Count > 0 ? packages : null;
        }

        var package = new Package { Source = page, Name = EGalleryTitle(page, html), Destination = destination };
        if (mirror)
        {
            string name = FilePageValue(Open3dDownloadName, html);
            if (name.Length == 0) name = package.Name;
            AddEGalleryFile(package, page, name, ParseDataHuSize(FilePageValue(Open3dSize, html)));
            string hash = FilePageValue(Open3dMd5, html);
            if (hash.Length == 32) package.Files[0].Checksum = hash;
            package.Files[0].Open3dMirrors = new[] { page };
            return new[] { package };
        }

        var seen = new HashSet<Uri>();
        foreach (Match block in Open3dRows.Matches(html))
        {
            string row = block.Value;
            var mirrors = Open3dAnchors(page, row).Where(address => Open3dMirror.IsMatch(address.AbsolutePath)).Distinct().ToArray();
            if (mirrors.Length == 0 || !seen.Add(mirrors[0])) continue;
            string name = FilePageValue(Open3dFilename, row);
            if (name.Length == 0) name = FilePageValue(Open3dDownloadName, row);
            if (name.Length == 0) continue;
            AddEGalleryFile(package, mirrors[0], name, ParseDataHuSize(FilePageValue(Open3dSize, row)));
            package.Files.Last().Open3dMirrors = mirrors;
        }
        if (package.Files.Count == 0)
        {
            foreach (var link in Open3dAnchors(page, html).Where(address => Open3dMirror.IsMatch(address.AbsolutePath)).Distinct())
            {
                var discovered = await DiscoverOpen3d(link, destination, token);
                if (discovered != null)
                    foreach (var mirrorPackage in discovered) package.Files.AddRange(mirrorPackage.Files);
            }
        }
        return package.Files.Count == 0 ? null : new[] { package };
    }

    private async Task<DownloadFile> ResolveQueuedOpen3d(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool IsMirror(Uri address) => Open3dSite(address) != null && Open3dMirror.IsMatch(address.AbsolutePath);
        bool IsProject(Uri address) => Open3dSite(address) != null && Open3dProject.IsMatch(address.AbsolutePath);
        var page = IsMirror(saved.Url) ? saved.Url : IsProject(source) || IsMirror(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverOpen3d(page, destination, token);
        var files = packages?.SelectMany(package => package.Files).Where(file => file.Open3dMirrors is { Length: > 0 } &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (files?.Length != 1) return null;
        if (IsProject(saved.Url) || IsMirror(saved.Url) || !IsPublishedFileDelivery(saved.Url))
            return await ProbeQueuedFile(saved, files[0], OpenOpen3dFile, token);
        return await ProbeQueuedFile(saved, files[0], OpenOpen3dFile, token, saved.Url);
    }

    private async Task<HttpResponseMessage> OpenOpen3dFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        foreach (var mirror in file.Open3dMirrors)
        {
            string site = Open3dSite(mirror);
            if (site == null || !Open3dMirror.IsMatch(mirror.AbsolutePath)) continue;
            try
            {
                var (page, moved, html) = await ReadPublishedRelay(mirror, site, token);
                string hash = FilePageValue(Open3dMd5, html ?? "");
                if (hash.Length == 32 && file.Checksum?.Length == 32 && !file.Checksum.Equals(hash, StringComparison.OrdinalIgnoreCase)) continue;
                var download = moved ?? ReadMediaLink(page, FilePageValue(Open3dLocation, (html ?? "").Replace(@"\/", "/"))) ??
                    ReadLiteralRedirect(page, html);
                if (!IsPublishedFileDelivery(download)) continue;
                var response = await OpenKFileDelivery(file, download, range, token, page);
                if (response.IsSuccessStatusCode)
                {
                    if (hash.Length == 32) file.Checksum ??= hash;
                    return response;
                }
                response.Dispose();
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException) { }
        }
        throw new IOException("The project mirrors did not provide a matching download.");
    }

    private async Task<IReadOnlyList<Package>> DiscoverPhotoRelay(Uri source, string destination, CancellationToken token)
    {
        string site = PhotoRelayDomains.FirstOrDefault(domain => IsPostVideoAddress(source, domain));
        if (site == null || !PhotoRelayPage.IsMatch(source.AbsolutePath)) return null;
        var (page, moved, html) = await ReadPublishedRelay(source, site, token);
        if (moved != null) return await DiscoverBundleTargets(new[] { moved }, destination, token);
        if (html == null) return null;
        var targets = new List<Uri>();
        if (!ShareChallenge.IsMatch(html) && html.IndexOf("/antibot/", StringComparison.OrdinalIgnoreCase) < 0)
        {
            foreach (Match anchor in MirrorAnchors.Matches(html))
            {
                string attributes = anchor.Groups["attrs"].Value;
                var address = ReadMediaLink(page, ReadHtmlAttribute(attributes, "href"));
                if (address == null || address == page) continue;
                bool relay = IsPostVideoAddress(address, site) && address.AbsolutePath.StartsWith("/vfile/", StringComparison.Ordinal);
                if (relay)
                {
                    var (_, target, _) = await ReadPublishedRelay(address, site, token);
                    if (target != null) targets.Add(target);
                }
                else if (ReadHtmlAttribute(attributes, "target") == "_blank" &&
                    ReadHtmlAttribute(attributes, "rel").Split(' ').Contains("external")) targets.Add(address);
            }
        }
        if (targets.Count == 0 && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(selected) && !PhotoRelayDomains.Any(domain => IsPostVideoAddress(selected, domain)))
                targets.Add(selected);
        }
        return await DiscoverBundleTargets(targets, destination, token);
    }
}
