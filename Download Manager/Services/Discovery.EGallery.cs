using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Efukt = "efukt.com";
    private const string EightMuses = "8muses.com";
    private static readonly Uri EightMusesOrigin = new("https://comics.8muses.com/");
    private static readonly Regex EightMusesAttachment = new(@"\A/forum/(?:data/)?attachments/.+", RegexOptions.IgnoreCase);

    private async Task<CookieContainer> OpenEightMusesAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: EightMuses }) throw new IOException("Select the saved 8muses account.");
        var jar = SCookies(account, EightMusesOrigin, EightMuses);
        if (jar.Count != 0) return jar;
        string password = account.Secret();
        if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(password))
            throw new IOException("Enter the 8muses sign-in or browser session.");
        var (page, html) = await ReadScopedMemberPage(EightMusesOrigin, new Uri(EightMusesOrigin, "forum/login/login"),
            jar, token, siteName: EightMuses);
        var (action, fields) = ReadRegionalForm(EightMusesOrigin, page, html, (target, form) =>
            target.AbsolutePath.TrimEnd('/') == "/forum/login/login" &&
            HasPublishedFormField(form, "login") && HasPublishedFormField(form, "password"));
        if (action == null) throw new IOException("8muses did not publish its sign-in form. Use a browser session.");
        fields["login"] = account.Name;
        fields["password"] = password;
        fields["remember"] = "1";
        await ReadScopedMemberPage(EightMusesOrigin, action, jar, token, fields, EightMuses);
        return jar;
    }

    private async Task CheckEightMusesAccount(SavedAccount account, CancellationToken token)
    {
        var jar = await OpenEightMusesAccount(account, token);
        var (_, html) = await ReadScopedMemberPage(EightMusesOrigin, new Uri(EightMusesOrigin, "forum/"), jar, token, siteName: EightMuses);
        if (!MemberLogoutLink.IsMatch(html))
            throw new IOException("8muses did not confirm the saved session.");
        account.EngineStatus = "Signed in";
    }

    private static void AddEightMusesAsset(Package package, Uri address, SavedAccount account)
    {
        AddEGalleryFile(package, address);
        if (account == null || !IsTakefileOrigin(EightMusesOrigin, address)) return;
        var file = package.Files.Last();
        file.RequiresAccount = true;
        file.FFilePage = new PublishedFilePage(EightMuses, address, account.Name, null);
    }

    private async Task<HttpResponseMessage> OpenEightMusesFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: EightMuses } || !IsTakefileOrigin(EightMusesOrigin, file.Url) ||
            !string.Equals(file.FFilePage?.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved 8muses account for this download.");
        var jar = await OpenEightMusesAccount(account, token);
        return await ReadMemberMediaResponse(file.Url, EightMuses, jar.GetCookieHeader(file.Url), HttpMethod.Get, token, range);
    }

    private async Task<DownloadFile> ResolveQueuedEightMuses(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (file.HasSegmentedMedia || file.RequiresAccount && account is not { Enabled: true, Provider: EightMuses } ||
            file.FFilePage?.AccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase) ||
            file.FileAccount?.Matches(account) == false) return null;
        var asset = file.Url;
        if (!IsPostVideoAddress(asset, EightMuses) || !IsPublishedFileDelivery(asset)) return null;
        Package package;
        if (EightMusesAttachment.IsMatch(asset.AbsolutePath))
            package = await DiscoverEightMuses(asset, destination, token, account);
        else if (IsPostVideoAddress(source, EightMuses))
            package = await DiscoverEightMuses(source, destination, token, account);
        else return null;
        var current = package?.Files.SingleOrDefault(item => item.Url == asset &&
            string.Equals(item.Name, file.Name, StringComparison.OrdinalIgnoreCase));
        if (current == null || file.RequiresAccount && !current.RequiresAccount) return null;
        if (current.RequiresAccount)
            return await ProbeQueuedFile(file, current, (item, range, cancel) => OpenEightMusesFile(item, account, range, cancel), token, asset);
        return await MatchQueuedSCollection(file, package.Source, [package], probeDirect: true, token);
    }
    private const string EliteBabes = "elitebabes.com";
    private static readonly string[] EightChanDomains = { "8chan.moe", "8chan.se", "8chan.ce" };
    private static readonly Regex EightChanPath = new(@"\A/[-_a-zA-Z0-9]+/res/[0-9]{1,18}\.html\z", RegexOptions.CultureInvariant);
    private static readonly Regex EightMusesPath = new(@"\A/(?:(?:comix/|comics/)?(?:index/category/[-_a-z0-9]+|(?:album|picture)(?:/[-_a-z0-9.]+){1,10})|forum/[-_a-z0-9]+/[0-9]+/[-_a-z0-9]+(?:/page-[0-9]+)?)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex EliteBabesPath = new(@"\A/[-a-z0-9]{2,128}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex EliteBabesMedia = new("""https://cdn\.elitebabes\.com/content/[^"'<>\s]+\.(?:jpg|jpeg|png|webp|mp4)(?:\?[^"'<>\s]*)?""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsEfuktPage(Uri source) => IsPostVideoAddress(source, Efukt) &&
        (Regex.IsMatch(source.AbsolutePath, @"\A/[0-9]+[-_a-zA-Z0-9]+\.html\z") ||
        source.AbsolutePath is ("/out.php" or "/view.gif.php") && Regex.IsMatch(source.Query, @"\A\?id=[0-9]+\z"));

    private async Task<IReadOnlyList<Package>> DiscoverEfukt(Uri source, string destination, CancellationToken token, bool expandExternal = true)
    {
        if (!IsEfuktPage(source)) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var visited = new HashSet<Uri>();
        while (visited.Count < 5 && visited.Add(page))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, page);
            using var response = await SendForHeaders(request, token);
            if (page.AbsolutePath == "/view.gif.php" && response.IsSuccessStatusCode &&
                response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
            {
                var (_, name, size) = AnonymousAttachment(response);
                if (FileNames.Category(name) != FileCategory.Images)
                    name = "image-" + System.Web.HttpUtility.ParseQueryString(page.Query)["id"] + ".gif";
                var image = new Package { Source = source, Destination = destination, Name = name };
                AddEGalleryFile(image, page, name, size);
                return new[] { image };
            }
            string html = response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"
                ? await ReadText(response.Content, token) : null;
            Uri redirect = response.Headers.Location == null ? null : new Uri(page, response.Headers.Location);
            if (redirect == null && page.AbsolutePath == "/out.php" && html != null)
                redirect = ReadLiteralRedirect(page, html);
            if (redirect != null)
            {
                if (!IsDebridPublicLink(redirect)) return null;
                if (!IsHost(redirect, Efukt))
                    return expandExternal ? await DiscoverBundleTargets(new[] { redirect }, destination, token) : null;
                if (!IsEfuktPage(redirect)) return null;
                page = new UriBuilder(redirect) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
                continue;
            }
            if (html == null) return null;
            var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
            var known = new HashSet<Uri>();
            await AddPublicPostMedia(package, page, html, Efukt, known, token);
            foreach (var asset in ReadDMediaAddresses(html, page, Efukt))
                if (FileNames.Extension(asset.AbsolutePath) != ".m3u8" && known.Add(asset))
                    AddEGalleryFile(package, asset, package.Name + FileNames.Extension(asset.AbsolutePath));
            foreach (Match match in AlphaEpisodeAnchors.Matches(html).Cast<Match>().Concat(EhTags.Matches(html).Cast<Match>()))
            {
                string attrs = match.Groups["attributes"].Success ? match.Groups["attributes"].Value : match.Groups["attrs"].Value;
                string value = ReadHtmlAttribute(attrs, "href");
                if (value.Length == 0) value = ReadHtmlAttribute(attrs, "src");
                if (!Uri.TryCreate(page, WebUtility.HtmlDecode(value), out var asset) || !IsDMediaDelivery(asset, Efukt) ||
                    !(asset.Host == "media.efukt.com" || asset.AbsolutePath.StartsWith("/content/", StringComparison.Ordinal)) ||
                    FileNames.Category(asset.AbsolutePath) is not (FileCategory.Images or FileCategory.Video) || !known.Add(asset)) continue;
                AddEGalleryFile(package, asset);
            }
            return package.Files.Count > 0 ? new[] { package } : null;
        }
        return null;
    }

    private async Task<DownloadFile> ResolveQueuedEfukt(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = IsEfuktPage(saved.Url) ? saved.Url :
            IsDMediaDelivery(saved.Url, Efukt) && IsEfuktPage(source) ? source : null;
        if (page == null) return null;
        var package = (await DiscoverEfukt(page, destination, token, expandExternal: false))?.SingleOrDefault();
        return await MatchQueuedPublishedMedia(saved, package, candidate => IsDMediaDelivery(candidate, Efukt),
            token, requireName: true);
    }

    private static string EGalleryTitle(Uri page, string html)
    {
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        return FileNames.Safe(title.Length == 0 ? Uri.UnescapeDataString(page.Segments.Last().Trim('/')).Replace('-', ' ') : title);
    }

    private static void AddEGalleryFile(Package package, Uri address, string name = null, long? size = null)
    {
        name = FileNames.Safe(name ?? Uri.UnescapeDataString(address.Segments.Last().Trim('/')));
        package.Files.Add(new DownloadFile { Url = address, Name = name, Category = FileNames.Category(name), Size = size });
    }

    private async Task<Package> DiscoverEightChan(Uri source, string destination, CancellationToken token)
    {
        string domain = EightChanDomains.FirstOrDefault(host => IsPostVideoAddress(source, host));
        if (domain == null || !EightChanPath.IsMatch(source.AbsolutePath)) return null;
        string post = source.Fragment.TrimStart('#');
        if (post.Length > 0 && post[0] is 'q' or 'p') post = post.Substring(1);
        if (post.Length > 0 && !post.All(character => character is >= '0' and <= '9')) return null;
        var data = new UriBuilder(source) { Scheme = "https", Port = -1, Path = Path.ChangeExtension(source.AbsolutePath, ".json"), Fragment = "", Query = "" }.Uri;
        using var response = await GetFollowing(data, token, (_, target) =>
        {
            if (!IsPostVideoAddress(target, domain) || target.Scheme != "https") throw new InvalidDataException("The thread redirected outside its site.");
        });
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType == "text/html") return null;
        var thread = Parse(await ReadText(response.Content, token));
        string number = Path.GetFileNameWithoutExtension(source.AbsolutePath);
        string board = Get(thread, "boardName") ?? source.Segments[1].Trim('/');
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe($"{board} - {number}") };
        var files = post.Length == 0 || post == number ? ArdObjects(thread, "files") : Enumerable.Empty<Dictionary<string, object>>();
        foreach (var reply in ArdObjects(thread, "posts"))
            if (post.Length == 0 || Get(reply, "postId") == post) files = files.Concat(ArdObjects(reply, "files"));
        var known = new HashSet<Uri>();
        foreach (var item in files)
        {
            string path = Get(item, "path");
            if (string.IsNullOrWhiteSpace(path) || !Uri.TryCreate(data, path, out var address) || address.Scheme != "https" ||
                !IsPostVideoAddress(address, domain) || !known.Add(address)) continue;
            AddEGalleryFile(package, address, Get(item, "originalName"), Number(item, "size"));
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<Package> DiscoverEightMuses(Uri source, string destination, CancellationToken token, SavedAccount account = null)
    {
        if (!IsPostVideoAddress(source, EightMuses) || account != null && account is not { Enabled: true, Provider: EightMuses }) return null;
        bool attachment = EightMusesAttachment.IsMatch(source.AbsolutePath);
        if (!attachment && !EightMusesPath.IsMatch(source.AbsolutePath)) return null;
        var first = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (account != null) first = new UriBuilder(first) { Host = EightMusesOrigin.Host }.Uri;
        if (attachment)
        {
            var direct = new Package { Source = source, Destination = destination, Name = FileNames.Safe(Uri.UnescapeDataString(first.Segments.Last())), Account = account };
            AddEightMusesAsset(direct, first, account);
            return direct;
        }
        var jar = account == null ? null : await OpenEightMusesAccount(account, token);
        var galleries = new Queue<Uri>();
        var seen = new HashSet<Uri>();
        var files = new HashSet<Uri>();
        var package = new Package { Source = source, Destination = destination, Account = account };
        galleries.Enqueue(first);
        while (galleries.Count > 0 && seen.Count < 500)
        {
            var next = galleries.Dequeue();
            if (!seen.Add(next)) continue;
            var (page, html) = jar != null && IsTakefileOrigin(EightMusesOrigin, next)
                ? await ReadScopedMemberPage(EightMusesOrigin, next, jar, token, siteName: EightMuses)
                : await ReadPublicVideoPost(next, EightMuses, token);
            if (html == null) continue;
            package.Name ??= EGalleryTitle(page, html);
            bool forum = next.AbsolutePath.StartsWith("/forum/", StringComparison.Ordinal);
            string imageName = null;
            string imageDir = null;
            string imageHost = null;
            foreach (Match entry in TakefileInputs.Matches(html))
            {
                string attrs = entry.Groups["attributes"].Value;
                string value = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"));
                switch (ReadHtmlAttribute(attrs, "id"))
                {
                    case "imageName": imageName = value; break;
                    case "imageDir": imageDir = value; break;
                    case "imageHost": imageHost = value; break;
                }
            }
            if (!string.IsNullOrEmpty(imageName) && !imageName.Contains('/') && !imageName.Contains('\\') &&
                Uri.TryCreate(page, (imageDir?.TrimEnd('/') + "/") is { Length: > 1 } directory
                    ? directory + Uri.EscapeDataString(imageName)
                    : (imageHost ?? "").TrimEnd('/') + "/image/fl/" + Uri.EscapeDataString(imageName), out var asset) &&
                asset.Scheme == "https" && IsPostVideoAddress(asset, EightMuses) && files.Add(asset))
                AddEightMusesAsset(package, asset, account);
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (href.Length == 0 || !Uri.TryCreate(page, href, out var target) || target.Scheme != "https" || !IsPostVideoAddress(target, EightMuses)) continue;
                if (forum && EightMusesAttachment.IsMatch(target.AbsolutePath))
                {
                    if (files.Add(target)) AddEightMusesAsset(package, target, account);
                }
                else if (EightMusesPath.IsMatch(target.AbsolutePath) && !seen.Contains(target) &&
                    (forum ? target.GetLeftPart(UriPartial.Path).StartsWith(Regex.Replace(first.GetLeftPart(UriPartial.Path).TrimEnd('/'), @"/page-[0-9]+$", "") + "/page-", StringComparison.Ordinal) :
                    target.AbsolutePath.IndexOf("/picture/", StringComparison.Ordinal) >= 0 || target.AbsolutePath.StartsWith(page.AbsolutePath.TrimEnd('/') + "/", StringComparison.Ordinal)))
                    galleries.Enqueue(target);
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<Package> DiscoverEliteBabes(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, EliteBabes) || !EliteBabesPath.IsMatch(source.AbsolutePath)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, EliteBabes, token);
        if (html == null) return null;
        var package = new Package { Source = source, Name = EGalleryTitle(page, html), Destination = destination };
        var known = new HashSet<Uri>();
        await AddPublicPostMedia(package, page, html, EliteBabes, known, token);
        var pictures = new List<Uri>();
        foreach (Match match in EhTags.Matches(html))
        {
            string attrs = match.Groups["attrs"].Value;
            string src = ReadHtmlAttribute(attrs, "data-src");
            if (src.Length == 0) src = ReadHtmlAttribute(attrs, "src");
            if (ReadHtmlAttribute(attrs, "data-width").Length != 0 && Uri.TryCreate(page, WebUtility.HtmlDecode(src), out var picture) &&
                picture.Scheme == "https" && IsPostVideoAddress(picture, EliteBabes) && FileNames.Category(picture.AbsolutePath) == FileCategory.Images)
                pictures.Add(picture);
        }
        if (pictures.Count == 0 && package.Files.Count == 0)
            pictures.AddRange(EliteBabesMedia.Matches(html).Cast<Match>()
                .Select(match => Uri.TryCreate(WebUtility.HtmlDecode(match.Value), UriKind.Absolute, out var picture) ? picture : null)
                .Where(picture => picture != null && IsPostVideoAddress(picture, EliteBabes)));
        foreach (var image in pictures)
            if (known.Add(image)) AddEGalleryFile(package, image);
        return package.Files.Count > 0 ? package : null;
    }
}
