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
    private static readonly string[] KemonoDomains =
        { "kemono.cr", "kemono.su", "kemono.party", "coomer.st", "coomer.su", "coomer.party", "pawchive.pw", "pawchive.st" };
    private static readonly Regex KemonoPost = new(
        @"\A/(?<service>[a-z0-9_-]+)/user/(?<user>[\w.-]+)(?:/post/(?<post>(?:p-)?[a-z0-9]+)(?:/revision/(?<revision>[0-9]+))?)?/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex KemonoResource = new(
        @"\A/(?:thumbnail/)?data/(?:[a-z0-9_-]+/)*[a-z0-9_%+().,-]+\.[a-z0-9]{1,10}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex KemonoHash = new(
        @"\A(?<hash>[0-9a-f]{64})\.[^.]+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex KemonoLegacyAssetId = new(
        @"\Akemonocoomer://filehash_sha256/(?<hash>[0-9a-f]{64})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex KemonoPostSections = new(
        """<div\b[^>]*class\s*=\s*["'][^"']*\bpost__content\b[^"']*["'][^>]*>(?<body>.*?)</div>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static string KemonoSite(Uri address) => KemonoDomains.FirstOrDefault(domain => IsPostVideoAddress(address, domain));

    private static bool IsKemonoResource(Uri address, string site) => address is { Scheme: "https" } &&
        IsPostVideoAddress(address, site) && KemonoResource.IsMatch(address.AbsolutePath);

    private static bool IsKemonoPostText(Uri address) => KemonoSite(address) != null && address.Fragment == "#post-text" &&
        KemonoPost.Match(address.AbsolutePath).Groups["post"].Success;

    internal static bool IsSavedKemonoText(DownloadFile file) => IsKemonoPostText(file.Url) &&
        file.FFilePage is { ProtectedPassword.Length: > 0 } snapshot &&
        snapshot.Page?.AbsoluteUri == file.Url.AbsoluteUri && snapshot.Provider == KemonoSite(file.Url);

    private async Task<DownloadFile> ResolveQueuedKemono(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var address = saved.Url;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        string checksum = ReadQueuedChecksum(saved);
        string text = Get(properties, "text") ?? Get(descriptor, "text");
        if (string.IsNullOrEmpty(text) && IsSavedKemonoText(saved))
            text = SavedAccount.ReadProtectedValue(saved.FFilePage.ProtectedPassword);
        bool IsPost(Uri page) => KemonoSite(page) != null && KemonoPost.Match(page.AbsolutePath).Groups["post"].Success;
        var original = DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"));
        var pages = ReadQueuedStreamPages(saved, source, IsPost).Concat(ReadQueuedDescriptorPages(saved, IsPost))
            .Prepend(saved.FFilePage?.Page)
            .Where(IsPost).Distinct().ToArray();
        var keys = new[] { "portal", "userid", "postid", "revisionid" };
        var fields = keys.Select(key => new[] { Get(properties, key), Get(descriptor, key) }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray()).ToArray();
        if (fields.Any(values => values.Length > 1)) return null;
        string[] identity = fields.Select(values => values.SingleOrDefault()).ToArray();
        if (pages.Length == 0 && identity.Take(3).All(value => value is { Length: > 0 and <= 160 } && value is not ("." or "..")))
        {
            var sites = new[] { address, original, source }.Select(KemonoSite)
                .Append(KemonoDomains.FirstOrDefault(domain => domain == saved.EngineHost))
                .Where(site => site != null).Distinct(StringComparer.Ordinal).Take(2).ToArray();
            if (sites.Length == 1)
            {
                string path = Uri.EscapeDataString(identity[0]) + "/user/" + Uri.EscapeDataString(identity[1]) +
                    "/post/" + Uri.EscapeDataString(identity[2]);
                if (identity[3] != null) path += "/revision/" + Uri.EscapeDataString(identity[3]);
                var post = new Uri("https://" + sites[0] + "/" + path);
                if (IsPost(post)) pages = new[] { post };
            }
        }
        var groups = new[] { "service", "user", "post", "revision" };
        if (pages.Any(page =>
        {
            var post = KemonoPost.Match(page.AbsolutePath);
            return groups.Where((group, index) => identity[index] != null && identity[index] != post.Groups[group].Value).Any();
        })) return null;
        var retainedPosts = pages.GroupBy(page => (Provider: KemonoSite(page).Split('.')[0], Path: page.AbsolutePath.TrimEnd('/')))
            .Take(2).ToArray();
        string storedAssetHash = LegacyAssetHash(Get(properties, "last_known_fid"));
        string descriptorAssetHash = LegacyAssetHash(Get(descriptor, "last_known_fid"));
        if (IsKemonoPostText(address) || FileNames.Extension(saved.Name).Equals(".txt", StringComparison.OrdinalIgnoreCase) &&
            (!string.IsNullOrEmpty(text) || checksum is { Length: 64 } && retainedPosts.Length == 1 &&
                storedAssetHash == null && descriptorAssetHash == null &&
                !IsKemonoResource(address, KemonoSite(address)) && !IsKemonoResource(original, KemonoSite(original))))
        {
            if (string.IsNullOrEmpty(text) && checksum == null) return null;
            if (retainedPosts.Length != 1) return null;
            var postAddress = new UriBuilder(JPublicAddress(retainedPosts[0].First())) { Fragment = "post-text" }.Uri;
            if (string.IsNullOrEmpty(text))
            {
                using var response = await OpenKemonoText(new DownloadFile { Url = postAddress }, token);
                text = await response.Content.ReadAsStringAsync();
            }
            var bytes = Encoding.UTF8.GetByteCount(text);
            if (bytes == 0 || saved.Size.HasValue && !saved.HasEstimatedSize && saved.Size != bytes)
                return null;
            var file = CreateKemonoText(postAddress, saved.Name, text, bytes);
            file.RelativeFolder = saved.RelativeFolder;
            return RestoreIdentifiedQueuedFile(saved, file, checksum);
        }
        bool exactSize = saved.Size is > 0 && !saved.HasEstimatedSize;
        string site = KemonoSite(address);
        var originalSite = KemonoSite(original);
        if (!IsKemonoResource(address, site) && originalSite != null && IsKemonoResource(JPublicAddress(original), originalSite))
        {
            address = original;
            site = originalSite;
        }
        var referrer = retainedPosts.Length == 1 ? JPublicAddress(retainedPosts[0].First()) : null;
        bool hasOriginalAsset = site != null && IsKemonoResource(JPublicAddress(address), site);
        var hashes = new[]
        {
            hasOriginalAsset ? KemonoAssetHash(address) : null,
            checksum is { Length: 64 } ? checksum : null,
            storedAssetHash,
            descriptorAssetHash
        }.Where(value => value != null).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (hashes.Length > 1) return null;
        string retainedHash = hashes.SingleOrDefault();
        bool canRecoverSize = retainedHash != null && (checksum == null || checksum.Length == 64);
        if (!exactSize && !canRecoverSize) return null;
        if (hasOriginalAsset && (exactSize || retainedHash.Equals(KemonoAssetHash(address), StringComparison.OrdinalIgnoreCase)))
        {
            address = JPublicAddress(address);
            var packages = await DiscoverKemono(address, destination, false, token);
            var current = packages?.SingleOrDefault()?.Files.SingleOrDefault();
            if (current != null && current.Url.Host == address.Host && current.Url.AbsolutePath == address.AbsolutePath &&
                (retainedHash != null || string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)))
            {
                current.Name = saved.Name;
                current.Category = saved.Category;
                current.RelativeFolder = saved.RelativeFolder;
                if (referrer != null && KemonoSite(referrer) == site)
                    current.SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = referrer.AbsoluteUri };
                if (current.Size is > 0 && !current.HasEstimatedSize &&
                    RestoreIdentifiedQueuedFile(saved, current, checksum ?? retainedHash) is { } restored) return restored;
            }
        }
        if (referrer == null || retainedHash == null) return null;
        var published = await DiscoverKemono(referrer, destination, false, token);
        var replacements = published?.SelectMany(package => package.Files)
            .Where(file => IsKemonoResource(file.Url, KemonoSite(referrer)) &&
                string.Equals(KemonoAssetHash(file.Url), retainedHash, StringComparison.OrdinalIgnoreCase))
            .GroupBy(file => file.Url.AbsoluteUri, StringComparer.Ordinal).Take(2).ToArray();
        if (replacements?.Length != 1) return null;
        var replacement = replacements[0].First();
        replacement.Name = saved.Name;
        replacement.Category = saved.Category;
        replacement.RelativeFolder = saved.RelativeFolder;
        var restoredFile = await RestorePublicListedFile(saved, replacement, referrer, target => target == replacement.Url, token,
            allowUnknownSize: canRecoverSize);
        if (restoredFile != null) restoredFile.Checksum ??= retainedHash;
        return restoredFile;

        static string LegacyAssetHash(string id)
        {
            if (id == null) return null;
            var match = KemonoLegacyAssetId.Match(id);
            return match.Success ? match.Groups["hash"].Value : null;
        }
    }

    private async Task<IReadOnlyList<Package>> DiscoverKemono(Uri source, string destination, bool expand, CancellationToken token)
    {
        string site = KemonoSite(source);
        if (site == null) return null;
        var start = JPublicAddress(source);
        if (IsKemonoResource(start, site))
        {
            var package = await DiscoverHttpAttachment(start, start, destination, token, candidate => IsKemonoResource(candidate, site),
                getOnUnsupportedHead: true, allowInline: true);
            if (package == null) return null;
            var file = package.Files[0];
            string supplied = HttpUtility.ParseQueryString(start.Query)["f"];
            if (!string.IsNullOrWhiteSpace(supplied))
            {
                file.Name = FileNames.Safe(supplied);
                file.Category = FileNames.Category(file.Name);
            }
            file.Checksum = KemonoAssetHash(start);
            return new[] { package };
        }
        var route = KemonoPost.Match(start.AbsolutePath);
        if (!route.Success) return null;
        var result = new List<Package>();
        if (route.Groups["post"].Success)
        {
            var body = await ReadKemonoApi(start, site, token);
            await AddPost(start, Map(body, "post") ?? body);
        }
        else if (expand)
        {
            const int pageSize = 50;
            var known = new HashSet<string>(StringComparer.Ordinal);
            var query = HttpUtility.ParseQueryString(start.Query);
            for (int offset = 0; ; offset += pageSize)
            {
                query["o"] = offset.ToString(CultureInfo.InvariantCulture);
                var next = new UriBuilder(start) { Path = start.AbsolutePath.TrimEnd('/') + "/posts", Query = query.ToString() }.Uri;
                var catalog = await ReadKemonoApi(next, site, token);
                var posts = ArdObjects(catalog, "items");
                int before = known.Count;
                foreach (var post in posts)
                {
                    string id = Get(post, "id");
                    if (id == null) continue;
                    var page = new Uri(start, start.AbsolutePath.TrimEnd('/') + "/post/" + Uri.EscapeDataString(id));
                    if (!KemonoPost.Match(page.AbsolutePath).Groups["post"].Success || !known.Add(id)) continue;
                    await AddPost(page, post);
                }
                if (posts.Length < pageSize || known.Count == before) break;
            }
        }
        return result.Count > 0 ? result : null;

        async Task AddPost(Uri page, Dictionary<string, object> data)
        {
            string title = FileNames.Safe(Get(data, "title") ?? Uri.UnescapeDataString(page.Segments.Last().Trim('/')));
            var package = new Package { Source = page, Destination = destination, Name = title };
            var known = new HashSet<Uri>();
            var attachments = ArdObjects(data, "attachments");
            string postText = Get(data, "content");
            bool hasOnlyPreview = string.Equals(Get(data, "has_full"), "false", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(Get(data, "preview_state"), "scraped", StringComparison.OrdinalIgnoreCase);
            foreach (var file in new[] { Map(data, "file") }.Concat(attachments))
            {
                string path = Get(file, "path");
                if (string.IsNullOrWhiteSpace(path) || !path.StartsWith("/", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
                    continue;
                bool preview = hasOnlyPreview || KFileTrue(file, "preview_only");
                string domain = preview ? "img." + site : site.StartsWith("pawchive.", StringComparison.Ordinal) ? "file." + site : site;
                var asset = ReadMediaLink(page, "https://" + domain + (preview ? "/thumbnail/data" : "/data") + path);
                if (!IsKemonoResource(asset, site) || !known.Add(asset)) continue;
                string fileName = Get(file, "name") ?? Uri.UnescapeDataString(asset.Segments.Last());
                if (preview && FileNames.Category(fileName) != FileCategory.Images) continue;
                AddEGalleryFile(package, asset, (preview ? "thumb_" : "") + fileName, Number(file, "size"));
                package.Files.Last().Checksum = KemonoAssetHash(asset);
                SetReferrer(package.Files.Last(), page);
            }
            if (data == null || attachments.Any(item => KFileTrue(item, "deferred")))
            {
                var (_, html) = await ReadPublicVideoPost(page, site, token);
                if (html != null)
                {
                    postText ??= KemonoPostSections.Match(html).Groups["body"].Value;
                    foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
                    {
                        string attrs = anchor.Groups["attributes"].Value;
                        if (!ReadHtmlAttribute(attrs, "class").Split(' ').Any(name => name == "fileThumb" || name == "post__attachment-link"))
                            continue;
                        var asset = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                        if (!IsKemonoResource(asset, site) || !known.Add(asset)) continue;
                        AddEGalleryFile(package, asset, HttpUtility.ParseQueryString(asset.Query)["f"]);
                        package.Files.Last().Checksum = KemonoAssetHash(asset);
                        SetReferrer(package.Files.Last(), page);
                    }
                }
            }
            if (expand && !string.IsNullOrWhiteSpace(postText))
            {
                var external = LinkListAddresses.Matches(WebUtility.HtmlDecode(postText)).Cast<Match>()
                    .Select(match => ReadMediaLink(page, match.Value))
                    .Where(address => address != null && KemonoSite(address) == null && known.Add(address));
                var resolved = await DiscoverBundleTargets(external, destination, token);
                result.AddRange(resolved);
            }
            if (package.Files.Count == 0 && !string.IsNullOrWhiteSpace(postText))
            {
                Uri address = new UriBuilder(page) { Fragment = "post-text" }.Uri;
                package.Files.Add(CreateKemonoText(address, title + ".txt", postText, Encoding.UTF8.GetByteCount(postText)));
            }
            if (package.Files.Count > 0) result.Add(package);
        }

        static void SetReferrer(DownloadFile file, Uri page) =>
            file.SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
    }

    private static string KemonoAssetHash(Uri address)
    {
        if (address.AbsolutePath.StartsWith("/thumbnail/", StringComparison.OrdinalIgnoreCase)) return null;
        var hash = KemonoHash.Match(address.Segments.Last());
        return hash.Success ? hash.Groups["hash"].Value : null;
    }

    private async Task<Dictionary<string, object>> ReadKemonoApi(Uri page, string site, CancellationToken token)
    {
        var route = new UriBuilder(page) { Path = "/api/v1" + page.AbsolutePath.TrimEnd('/'), Fragment = "" }.Uri;
        using var response = await GetFollowing(route, token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsPostVideoAddress(target, site) ||
                !target.AbsolutePath.StartsWith("/api/v1/", StringComparison.Ordinal))
                throw new InvalidDataException("The post catalog redirected outside its provider.");
            request.Headers.Accept.ParseAdd("application/json");
        });
        if (!response.IsSuccessStatusCode) return null;
        string body = (await ReadText(response.Content, token)).TrimStart();
        if (body.StartsWith("[", StringComparison.Ordinal)) return Parse("{\"items\":" + body + "}");
        return body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
    }

    private static DownloadFile CreateKemonoText(Uri address, string name, string text, int bytes) =>
        new()
        {
            Url = address, Name = name, Size = bytes, Category = FileNames.Category(name), Checksum = MediaIdentity(text),
            FFilePage = new PublishedFilePage(KemonoSite(address), address, null, SavedAccount.ProtectValue(text)),
            HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1)
        };

    private async Task<HttpResponseMessage> OpenKemonoText(DownloadFile file, CancellationToken token)
    {
        var page = JPublicAddress(file.Url);
        string body;
        if (IsSavedKemonoText(file)) body = SavedAccount.ReadProtectedValue(file.FFilePage.ProtectedPassword);
        else
        {
            string site = KemonoSite(file.Url);
            var data = await ReadKemonoApi(page, site, token);
            body = Get(Map(data, "post") ?? data, "content");
            if (string.IsNullOrWhiteSpace(body))
            {
                var (_, html) = await ReadPublicVideoPost(page, site, token);
                body = html == null ? null : KemonoPostSections.Match(html).Groups["body"].Value;
            }
        }
        if (string.IsNullOrEmpty(body)) throw new IOException("The post no longer exposes the saved text.");
        var result = new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, page),
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body))
        };
        result.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain") { CharSet = "utf-8" };
        return result;
    }
}
