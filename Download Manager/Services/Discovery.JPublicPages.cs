using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Jumpshare = "jumpshare.com";
    private static readonly Regex JVideoWatch = new(@"\A/(?:video/[0-9]+/[a-z0-9-]+|embed/[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex JumpshareFilePath = new(@"\A/(?:share|s|v)/(?<id>[a-z0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex JumpshareFolderPath = new(@"\A/(?:b|folder)/(?<root>[a-z0-9]+)(?:/(?<sub>[a-z0-9]+))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex JumpshareItem = new("""<li\b(?<attrs>[^>]*\bdata-id\s*=[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JumpshareDelivery = new("""["'](?<url>https://[^/"' ]+\.jumpshare\.com/download/[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JFolderId = new(@"\A[a-z0-9]+\z", RegexOptions.IgnoreCase);
    private static readonly Regex JizzbunkerPath = new(@"\A/(?:[a-z]{2}/)?[0-9]+/[a-z0-9-]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex JavClId = new("""<[^>]+\bid\s*=\s*["']?videoPlayer\b(?<attrs>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JavClButtons = new("""<button\b(?<attrs>[^>]*player-ep[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JoyReactorPath = new(@"\A/post/[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex JoyReactorAssets = new("""(?:(?:https:)?//[^/"'\s]+/pics/post/[^"'\s]+?\.(?:jpe?g|png|gif|webp|webm)|\bdata-src\s*=\s*["'](?<data>https://[^"']+)["'])""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JustPastePath = new(@"\A/[a-z0-9][a-z0-9_-]{1,100}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex JustPasteArticle = new("""<div\b[^>]*\bid\s*=\s*["']articleContent["'][^>]*>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JustPasteDiv = new("""<(?<end>/)?div\b[^>]*>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JustPasteNonContent = new(
        """<!--.*?-->|<(?<tag>script|style|template)\b[^>]*>.*?</\k<tag>\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static Uri JPublicAddress(Uri source) => new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;

    private static string JumpshareFileId(Uri address) => IsPostVideoAddress(address, Jumpshare)
        ? JumpshareFilePath.Match(address.AbsolutePath).Groups["id"].Value : "";

    private static bool IsJumpshareDelivery(Uri address) => address.Scheme == "https" &&
        IsPostVideoAddress(address, Jumpshare) && address.AbsolutePath.StartsWith("/download/", StringComparison.Ordinal);

    private async Task<Package> DiscoverJumpshare(Uri source, string destination, bool expandFolder, CancellationToken token)
    {
        bool shortLink = IsPostVideoAddress(source, "jmp.sh") && JFolderId.IsMatch(source.AbsolutePath.Trim('/'));
        if (!shortLink && !IsPostVideoAddress(source, Jumpshare)) return null;
        var start = JPublicAddress(source);
        if (shortLink)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, start);
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location == null ||
                !Uri.TryCreate(start, response.Headers.Location, out var redirected) || !IsPostVideoAddress(redirected, Jumpshare)) return null;
            start = JPublicAddress(redirected);
        }
        string id = JumpshareFileId(start);
        var folder = JumpshareFolderPath.Match(start.AbsolutePath);
        if (id.Length == 0 && (!expandFolder || !folder.Success)) return null;
        var (page, html) = await ReadPublicVideoPost(start, Jumpshare, token);
        if (html == null) return null;
        var package = new Package { Source = source, Name = EGalleryTitle(page, html), Destination = destination };
        if (id.Length > 0)
        {
            string attrs = JumpshareItem.Matches(html).Cast<Match>().Select(item => item.Groups["attrs"].Value)
                .FirstOrDefault(value => ReadHtmlAttribute(value, "data-id") == id);
            if (ReadMediaLink(page, JumpshareDelivery.Match(html).Groups["url"].Value) is not { } delivery || !IsJumpshareDelivery(delivery))
                return null;
            AddJumpshareFile(package, page, attrs, id, "");
            return package;
        }
        await ReadJumpshareFolder(package, page, html, folder.Groups["root"].Value, "", new HashSet<string>(StringComparer.Ordinal), token);
        return package.Files.Count == 0 ? null : package;
    }

    private async Task ReadJumpshareFolder(Package package, Uri folder, string html, string root, string relative,
        HashSet<string> visited, CancellationToken token)
    {
        if (visited.Count >= 500 || !visited.Add(folder.AbsolutePath)) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var subfolders = new List<(Uri Address, string Relative)>();
        for (int number = 1; !string.IsNullOrEmpty(html); number++)
        {
            int items = 0;
            foreach (Match item in JumpshareItem.Matches(html))
            {
                string attrs = item.Groups["attrs"].Value;
                string id = ReadHtmlAttribute(attrs, "data-id");
                if (!JFolderId.IsMatch(id) || !seen.Add(id)) continue;
                items++;
                string type = ReadHtmlAttribute(attrs, "data-type");
                if (type is "folder" or "bucket")
                {
                    string name = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "data-gridname")).Trim();
                    subfolders.Add((new Uri(folder, "/folder/" + root + "/" + id),
                        Path.Combine(relative, FileNames.Safe(name.Length > 0 ? name : id))));
                }
                else
                {
                    var file = new Uri(folder, "/share/" + id + "?b=" + Uri.EscapeDataString(folder.AbsolutePath.TrimStart('/')));
                    AddJumpshareFile(package, file, attrs, id, relative);
                }
            }
            if (items < 100) break;
            var next = new UriBuilder(folder) { Query = "page=" + (number + 1).ToString(CultureInfo.InvariantCulture) }.Uri;
            using var response = await GetFollowing(next, token, (request, address) =>
            {
                if (address.Scheme != "https" || !IsPostVideoAddress(address, Jumpshare))
                    throw new InvalidDataException("The folder redirected outside Jumpshare.");
                request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            });
            if (!response.IsSuccessStatusCode) break;
            var listing = Parse(await ReadText(response.Content, token));
            html = Number(listing, "status") == 1 ? Get(listing, "items") : null;
        }
        foreach (var subfolder in subfolders)
        {
            if (visited.Contains(subfolder.Address.AbsolutePath)) continue;
            var (page, markup) = await ReadPublicVideoPost(subfolder.Address, Jumpshare, token);
            if (markup != null) await ReadJumpshareFolder(package, page, markup, root, subfolder.Relative, visited, token);
        }
    }

    private static void AddJumpshareFile(Package package, Uri page, string attrs, string id, string relative)
    {
        string name = attrs == null ? "" : WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "data-gridname")).Trim();
        long? size = attrs != null && ReadHtmlAttribute(attrs, "data-download-status") == "enabled" &&
            long.TryParse(ReadHtmlAttribute(attrs, "data-size"), NumberStyles.None, CultureInfo.InvariantCulture, out long count) ? count : null;
        AddEGalleryFile(package, page, name.Length == 0 ? id : name, size);
        package.Files.Last().RelativeFolder = relative;
    }

    private async Task<HttpResponseMessage> OpenJumpshareFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(file.Url), Jumpshare, token);
        var delivery = html == null ? null : ReadMediaLink(page, JumpshareDelivery.Match(html).Groups["url"].Value);
        if (delivery == null || !IsJumpshareDelivery(delivery)) throw new IOException("Jumpshare did not publish a download for this file.");
        return await GetFollowing(delivery, token, (request, address) =>
        {
            if (!IsJumpshareDelivery(address)) throw new InvalidDataException("The file redirected outside Jumpshare.");
            request.Headers.Referrer = page;
            range(request, address);
        });
    }

    private async Task<Package> DiscoverJPublishedVideo(Uri source, string destination, CancellationToken token)
    {
        const string domain = "jizzbunker.com";
        if (!IsPostVideoAddress(source, domain) || !JizzbunkerPath.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), domain, token);
        if (html == null) return null;
        foreach (Uri target in HPublishedVideo(page, html).Where(link => FileNames.Extension(link.AbsolutePath) != ".m3u8"))
        {
            var headers = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
            var package = await DiscoverHttpAttachment(page, target, destination, token, IsPublishedFileDelivery,
                savedHeaders: headers, getOnUnsupportedHead: true, allowInline: true);
            if (package != null) return package;
        }
        return null;
    }

    private static string JoyReactorSite(Uri source) => new[] { "reactor.cc", "joyreactor.cc", "joyreactor.com" }
        .FirstOrDefault(site => IsPostVideoAddress(source, site));

    private static bool IsJustPastePost(Uri source) => (IsPostVideoAddress(source, "justpaste.it") ||
        IsPostVideoAddress(source, "jpst.it")) && JustPastePath.IsMatch(source.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverJPublicLinks(Uri source, string destination, CancellationToken token,
        bool followMirrors = true, Uri savedTarget = null, bool allowRefreshedTarget = false)
    {
        string joy = JoyReactorSite(source);
        string site = joy != null && JoyReactorPath.IsMatch(source.AbsolutePath) ? joy :
            IsPostVideoAddress(source, "javcl.com") && JustPastePath.IsMatch(source.AbsolutePath) ? "javcl.com" :
            IsPostVideoAddress(source, "justpaste.it") && JustPastePath.IsMatch(source.AbsolutePath) ? "justpaste.it" :
            IsPostVideoAddress(source, "jpst.it") && JustPastePath.IsMatch(source.AbsolutePath) ? "jpst.it" : null;
        if (site == null) return null;
        using var response = await GetFollowing(JPublicAddress(source), token, (_, address) =>
        {
            if (address.Scheme != "https" || !IsPostVideoAddress(address, site) && !(site == "jpst.it" && IsPostVideoAddress(address, "justpaste.it")))
                throw new InvalidDataException("The page redirected outside its provider.");
        });
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return null;
        var page = response.RequestMessage.RequestUri;
        string html = await ReadText(response.Content, token);
        if (site == joy) return await ReadJoyReactorPost(page, html, destination, token, followMirrors);
        if (!followMirrors) return null;
        if (site == "javcl.com") return await DiscoverBundleTargets(ReadJavClLinks(page, html), destination, token);
        string article = ReadJustPasteArticle(html);
        var published = LinkListAddresses.Matches(WebUtility.HtmlDecode(article)).Cast<Match>()
            .Select(match => ReadMediaLink(page, match.Value))
            .Concat(AlphaEpisodeAnchors.Matches(article).Cast<Match>().Select(anchor =>
                ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"))))
            .Where(IsJustPasteTarget).GroupBy(address => address.AbsoluteUri, StringComparer.Ordinal).Select(group => group.First());
        if (savedTarget != null)
        {
            var retained = published.FirstOrDefault(address => address.AbsoluteUri == savedTarget.AbsoluteUri);
            if (retained == null && allowRefreshedTarget)
            {
                var refreshed = published.Where(address => address.GetLeftPart(UriPartial.Path) == savedTarget.GetLeftPart(UriPartial.Path) &&
                    address.Fragment == savedTarget.Fragment).Take(2).ToArray();
                if (refreshed.Length == 1) retained = refreshed[0];
            }
            return retained == null ? null : await DiscoverBundleTargets(new[] { retained }, destination, token);
        }
        var targets = published.Take(150).ToList();
        if (targets.Count == 0 && RequestBrowserLink != null &&
            (ShareChallenge.IsMatch(html) || Regex.IsMatch(html, @"[""'](?:isCaptchaRequired|isPasswordProtected)[""']\s*:\s*true",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))))
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsJustPasteTarget(selected)) targets.Add(selected);
        }
        return await DiscoverBundleTargets(targets, destination, token);
    }

    private static bool IsJustPasteTarget(Uri address) => IsDebridPublicLink(address) &&
        !IsHost(address, "jpst.it") && !IsHost(address, "justpaste.it");

    private static string ReadJustPasteArticle(string html)
    {
        html = JustPasteNonContent.Replace(html, "");
        var opening = JustPasteArticle.Match(html);
        if (!opening.Success) return "";
        int start = opening.Index + opening.Length;
        int depth = 1;
        for (var tag = JustPasteDiv.Match(html, start); tag.Success; tag = tag.NextMatch())
        {
            depth += tag.Groups["end"].Success ? -1 : 1;
            if (depth == 0) return html.Substring(start, tag.Index - start);
        }
        return "";
    }

    private async Task<DownloadFile> ResolveQueuedJustPaste(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.FileAccount != null || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var deliveries = new[] { saved.Url?.OriginalString, Get(descriptor, "URL"), Get(properties, "URL"),
            Get(properties, "directurl"), Get(descriptor, "directurl") }.Select(DirectHttpAddress).Where(IsJustPasteTarget)
            .GroupBy(address => (Path: address.GetLeftPart(UriPartial.Path), address.Fragment)).Take(2).ToArray();
        if (deliveries.Length != 1) return null;
        var target = deliveries[0].First();
        var pages = ReadQueuedStreamPages(saved, source, IsJustPastePost)
            .Concat(ReadQueuedDescriptorPages(saved, IsJustPastePost))
            .Append(DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink")))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"))).Where(IsJustPastePost).Distinct().ToArray();
        string checksum = ReadQueuedChecksum(saved);
        if (pages.Length == 0) return null;
        foreach (var page in pages.Take(2))
        {
            var packages = await DiscoverJPublicLinks(page, destination, token, savedTarget: target,
                allowRefreshedTarget: checksum != null);
            var matches = packages?.SelectMany(package => package.Files).Where(file => !file.RequiresAccount &&
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) && file.Size == saved.Size &&
                !file.HasEstimatedSize).Take(2).ToArray();
            if (matches?.Length != 1) continue;
            matches[0].RelativeFolder = saved.RelativeFolder ?? matches[0].RelativeFolder;
            return RestoreIdentifiedQueuedFile(saved, matches[0], checksum);
        }
        if (checksum == null || !IsPublishedFileDelivery(target)) return null;
        foreach (var retained in deliveries[0].Where(IsPublishedFileDelivery).Distinct())
        {
            var attachment = await DiscoverHttpAttachment(pages[0], retained, destination, token,
                address => IsPublishedFileDelivery(address) && IsJustPasteTarget(address) &&
                    address.GetLeftPart(UriPartial.Path) == retained.GetLeftPart(UriPartial.Path),
                getOnUnsupportedHead: true, allowInline: true);
            var file = attachment?.Files.SingleOrDefault();
            if (file?.Size != saved.Size || !string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) continue;
            file.RelativeFolder = saved.RelativeFolder;
            return RestoreIdentifiedQueuedFile(saved, file, checksum);
        }
        return null;
    }

    private async Task<IReadOnlyList<Package>> ReadJoyReactorPost(Uri page, string html, string destination,
        CancellationToken token, bool followMirrors)
    {
        var package = new Package { Source = page, Name = EGalleryTitle(page, html), Destination = destination };
        var files = new HashSet<Uri>();
        foreach (Match match in JoyReactorAssets.Matches(html))
        {
            var address = ReadMediaLink(page, match.Groups["data"].Success ? match.Groups["data"].Value : match.Value);
            if (address == null || FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".mp4" or ".webm"))
                continue;
            files.Add(address);
            string alternate = address.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ?
                Regex.Replace(address.AbsolutePath.Replace("/mp4/", "/webm/"), @"\.mp4\z", ".webm", RegexOptions.IgnoreCase) :
                Regex.Replace(address.AbsolutePath.Replace("/webm/", "/mp4/"), @"\.webm\z", ".mp4", RegexOptions.IgnoreCase);
            if (address.AbsolutePath.Contains("/mp4/") || address.AbsolutePath.Contains("/webm/"))
                files.Add(new UriBuilder(address) { Path = alternate }.Uri);
        }
        foreach (var address in files)
        {
            AddEGalleryFile(package, address);
            package.Files.Last().SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
        }
        if (package.Files.Count > 0) return new[] { package };
        if (!followMirrors) return null;
        var embeds = HMediaTag.Matches(html).Cast<Match>()
            .Where(tag => tag.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase) &&
                ReadHtmlAttribute(tag.Groups["attrs"].Value, "role") == "img")
            .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attrs"].Value, "src")))
            .Where(address => address != null && JoyReactorSite(address) == null);
        return await DiscoverBundleTargets(embeds.Take(10), destination, token);
    }

    private static IEnumerable<Uri> ReadJavClLinks(Uri page, string html)
    {
        string id = ReadHtmlAttribute(JavClId.Match(html).Groups["attrs"].Value, "data-id");
        if (id.Length == 0 || id.Any(character => character < '0' || character > '9')) yield break;
        const string suffix = "RUR3JyscVV0ABVJYBQYAAigAW1sqBBxhA213Ak5SBnQ=";
        byte[] key = Encoding.ASCII.GetBytes(Convert.ToBase64String(Encoding.ASCII.GetBytes(id + suffix)));
        foreach (Match button in JavClButtons.Matches(html))
        {
            Uri target;
            try
            {
                byte[] payload = Convert.FromBase64String(ReadHtmlAttribute(button.Groups["attrs"].Value, "value"));
                for (int index = 0; index < payload.Length; index++)
                    payload[index] ^= key[key.Length - 1 - index % key.Length];
                target = ReadMediaLink(page, Encoding.UTF8.GetString(Convert.FromBase64String(Encoding.ASCII.GetString(payload))));
            }
            catch (FormatException) { continue; }
            if (target != null && !IsHost(target, "javcl.com")) yield return target;
        }
    }
}
