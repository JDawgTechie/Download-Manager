using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Paheal = "rule34.paheal.net";
    private const string RuleUs = "rule34.us";
    private const string RuleXxx = "rule34.xxx";
    private static readonly Regex PahealPost = Route(@"/post/view/(?<value>[0-9]+)");
    private static readonly Regex PahealListing = Route(@"/post/list/(?<tag>[^/]+)/[0-9]+");
    private static readonly Regex PahealBareAsset = new(@"/[a-f0-9]{2}/[a-f0-9]{2}/[a-f0-9]{32}$", RegexOptions.IgnoreCase);
    private static readonly Regex RuleVideoListing = Route(@"/(?:playlists/[0-9]+/[^/]+|models/[^/]+)");
    private static readonly Regex RulePlaylistPage = new(@"\bfrom\s*:\s*0*(?<value>[0-9]+)\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RuleUsOriginal = new(
        """<a\b[^>]*href\s*=\s*["'](?<value>[^"']+)["'][^>]*>\s*<li\b[^>]*class\s*=\s*["'][^"']*character-tag""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RuleUsCdn = new("""["'](?<value>https?://img[0-9]+\.[^"'<>/]+/images/[^"'<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RuleOriginal = new(
        """<a\b[^>]*href\s*=\s*["'](?<value>[^"']+)["'][^>]*>\s*(?:Original(?: image)?|Image|Download image)\s*</a>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsRuleUsPost(Uri source) => IsPostVideoAddress(source, RuleUs) && source.AbsolutePath == "/index.php" &&
        HttpUtility.ParseQueryString(source.Query) is { } query && query["r"] == "posts/view" && PixivId.IsMatch(query["id"] ?? "");

    private static bool IsRuleXxxSource(Uri source) => IsPostVideoAddress(source, RuleXxx) && source.AbsolutePath == "/index.php" &&
        HttpUtility.ParseQueryString(source.Query) is { } query && query["page"] == "post" &&
        (query["s"] == "view" && PixivId.IsMatch(query["id"] ?? "") || query["s"] == "list" && !string.IsNullOrWhiteSpace(query["tags"]));

    private static bool IsPahealAsset(Uri media) => IsPublishedFileDelivery(media) &&
        (IsPostVideoAddress(media, "paheal.net") || IsPostVideoAddress(media, "paheal-cdn.net"));

    private async Task<(Uri Page, Uri Media, string Name)> ReadRuleUs(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), RuleUs, token);
        if (html == null) return default;
        var original = ReadMediaLink(page, FilePageValue(RuleUsOriginal, html));
        if (!IsPublishedFileDelivery(original))
            original = ReadMediaLink(page, FilePageValue(RuleUsCdn, html));
        return IsPublishedFileDelivery(original) ? (page, original, EGalleryTitle(page, html)) : default;
    }

    private async Task<Package> DiscoverRuleUs(Uri source, string destination, CancellationToken token)
    {
        if (!IsRuleUsPost(source)) return null;
        var (page, media, title) = await ReadRuleUs(source, token);
        if (media == null) return null;
        var package = new Package { Source = page, Destination = destination, Name = title };
        string name = Uri.UnescapeDataString(media.Segments.Last());
        AddEGalleryFile(package, page, name);
        return package;
    }

    private async Task<HttpResponseMessage> OpenRuleUs(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _) = await ReadRuleUs(file.Url, token);
        if (media == null) throw new IOException("Rule34.us did not publish a matching file.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedRuleUs(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia) return null;
        var page = IsRuleUsPost(saved.Url) ? saved.Url : IsRuleUsPost(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverRuleUs(page, destination, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), OpenRuleUs, token,
            !IsRuleUsPost(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<Package> DiscoverPaheal(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Paheal)) return null;
        var listing = PahealListing.Match(source.AbsolutePath);
        if (!PahealPost.IsMatch(source.AbsolutePath) && (!listing.Success || !expand)) return null;
        var first = JPublicAddress(source);
        var package = new Package { Source = first, Destination = destination, Name = Uri.UnescapeDataString(first.AbsolutePath.Trim('/')) };
        var seen = new HashSet<Uri>();
        var pages = new HashSet<Uri>();
        if (!listing.Success) await ReadPost(first);
        else
            for (var cursor = first; cursor != null && pages.Add(cursor);)
            {
                var (page, html) = await ReadPublicVideoPost(cursor, Paheal, token);
                if (html == null) break;
                cursor = null;
                foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
                {
                    var target = ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
                    if (!IsPostVideoAddress(target, Paheal)) continue;
                    if (PahealPost.IsMatch(target.AbsolutePath) && seen.Add(target)) await ReadPost(target);
                    if (PahealListing.Match(target.AbsolutePath).Groups["tag"].Value == listing.Groups["tag"].Value &&
                        WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim().Equals("Next", StringComparison.OrdinalIgnoreCase))
                        cursor = target;
                }
            }
        return package.Files.Count > 0 ? package : null;

        async Task ReadPost(Uri address)
        {
            var (page, html) = await ReadPublicVideoPost(address, Paheal, token);
            if (html == null) return;
            Add(ReadMediaLink(page, FilePageValue(RuleOriginal, html)), FilePageValue(PahealPost, page.AbsolutePath));
            foreach (Match tag in ImageAssetTag.Matches(html))
            {
                string attrs = tag.Groups["attrs"].Value;
                var media = ReadMediaLink(page, ReadHtmlAttribute(attrs, "src"));
                if (media == null || !media.AbsolutePath.Contains("/_images/") && !PahealBareAsset.IsMatch(media.AbsolutePath)) continue;
                Add(media, FilePageValue(PahealPost, page.AbsolutePath));
            }
        }

        void Add(Uri media, string id)
        {
            if (!IsPahealAsset(media) || !seen.Add(media)) return;
            string extension = FileNames.Extension(media.AbsolutePath);
            string name = extension.Length > 0 ? Uri.UnescapeDataString(media.Segments.Last()) : id + ".jpg";
            AddEGalleryFile(package, media, name);
        }
    }

    private async Task<Package> DiscoverRuleXxx(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsRuleXxxSource(source)) return null;
        var query = HttpUtility.ParseQueryString(source.Query);
        bool single = query["s"] == "view";
        if (!single && !expand) return null;
        var page = JPublicAddress(source);
        var package = new Package { Source = page, Destination = destination, Name = single ? query["id"] : query["tags"] };
        var seen = new HashSet<Uri>();
        var displayPages = new HashSet<Uri>();
        for (int index = 0; ; index++)
        {
            var fields = HttpUtility.ParseQueryString("page=dapi&s=post&q=index&json=1&limit=100");
            if (single) fields["id"] = query["id"];
            else
            {
                fields["tags"] = query["tags"];
                fields["pid"] = index.ToString(CultureInfo.InvariantCulture);
            }
            var uri = new Uri("https://api.rule34.xxx/index.php?" + fields);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) break;
            object payload;
            try { payload = new JavaScriptSerializer().DeserializeObject(await ReadText(response.Content, token)); }
            catch (ArgumentException) { break; }
            if (payload is not IList rows) break;
            int before = package.Files.Count;
            foreach (var row in rows.OfType<Dictionary<string, object>>())
            {
                var media = ReadMediaLink(page, Get(row, "file_url"));
                if (!IsPublishedFileDelivery(media) || !seen.Add(media)) continue;
                string name = Get(row, "image");
                AddEGalleryFile(package, media, string.IsNullOrWhiteSpace(name) ? null : name);
                string hash = Get(row, "hash");
                if (hash?.Length == 32 && hash.All(Uri.IsHexDigit)) package.Files.Last().Checksum = hash;
            }
            if (single || rows.Count < 100 || package.Files.Count == before) break;
        }
        if (package.Files.Count > 0) return package;
        for (var cursor = page; cursor != null && displayPages.Add(cursor);)
        {
            var (address, html) = await ReadPublicVideoPost(cursor, RuleXxx, token);
            if (html == null) break;
            cursor = null;
            if (single) AddOriginal(address, html);
            else
                foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
                {
                    string attrs = anchor.Groups["attributes"].Value;
                    var link = ReadMediaLink(address, ReadHtmlAttribute(attrs, "href"));
                    if (!IsRuleXxxSource(link)) continue;
                    var next = HttpUtility.ParseQueryString(link.Query);
                    if (next["s"] == "view" && displayPages.Add(link))
                    {
                        var (post, content) = await ReadPublicVideoPost(link, RuleXxx, token);
                        if (content != null) AddOriginal(post, content);
                    }
                    else if (next["s"] == "list" && next["tags"] == query["tags"] && ReadHtmlAttribute(attrs, "rel") == "next") cursor = link;
                }
        }
        return package.Files.Count > 0 ? package : null;

        void AddOriginal(Uri address, string html)
        {
            var media = ReadMediaLink(address, FilePageValue(RuleOriginal, html));
            if (!IsPublishedFileDelivery(media)) return;
            if (seen.Add(media)) AddEGalleryFile(package, media);
        }
    }

    private async Task<Package> DiscoverRuleVideoListing(Uri source, string destination, CancellationToken token)
    {
        string site = RuleVideoDomains.FirstOrDefault(host => IsPostVideoAddress(source, host));
        if (site == null || !RuleVideoListing.IsMatch(source.AbsolutePath)) return null;
        var page = JPublicAddress(source);
        var package = new Package { Source = page, Destination = destination };
        var seen = new HashSet<Uri>();
        var offsets = new HashSet<int>();
        bool model = page.AbsolutePath.StartsWith("/models/", StringComparison.OrdinalIgnoreCase);
        for (var cursor = page; cursor != null;)
        {
            var (address, html) = await ReadPublicVideoPost(cursor, site, token);
            if (html == null) break;
            package.Name ??= EGalleryTitle(address, html);
            foreach (Match tag in TrexPlaylistItem.Matches(html)) await Add(tag.Groups["value"].Value);
            cursor = null;
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = link.Groups["attributes"].Value;
                string href = ReadHtmlAttribute(attrs, "href");
                if (model) await Add(href);
                var next = ReadMediaLink(address, href);
                if (ReadHtmlAttribute(attrs, "rel") == "next" && IsPostVideoAddress(next, site) && next.AbsolutePath == page.AbsolutePath &&
                    seen.Add(next)) cursor = next;
            }
            if (!model && cursor == null)
            {
                int next = RulePlaylistPage.Matches(html).Cast<Match>()
                    .Select(match => int.TryParse(match.Groups["value"].Value, out int value) ? value : 0)
                    .Where(value => value > 1 && !offsets.Contains(value)).DefaultIfEmpty(0).Min();
                if (next > 1 && offsets.Add(next))
                    cursor = new UriBuilder(page)
                    {
                        Query = "mode=async&function=get_block&block_id=playlist_view_playlist_view&sort_by=added2fav_date&from=" +
                            next.ToString(CultureInfo.InvariantCulture)
                    }.Uri;
            }

            async Task Add(string href)
            {
                var target = ReadMediaLink(address, href);
                if (!IsPostVideoAddress(target, site) || PublicKvsRoute(target) == null || !seen.Add(target)) return;
                var files = await DiscoverKvsPublicSite(target, destination, null, false, token);
                foreach (var item in files ?? Array.Empty<Package>()) package.Files.AddRange(item.Files);
            }
        }
        return package.Files.Count > 0 ? package : null;
    }
}
