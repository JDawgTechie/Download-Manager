using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Vk = "vk.ru";
    private const string VkShort = "vk.cc";
    private static readonly string[] VkDomains = { Vk, "vk.com", "vkvideo.ru" };
    private static readonly string[] VkDeliveryDomains = { Vk, "vk.com", "vk.me", "userapi.com", "vkuservideo.net", "vkuseraudio.net", "vkvideo.ru" };
    private static readonly Regex VkItemPath = Route(@"(?:/(?:video|clip|photo|audio|doc)-?[0-9]+_[0-9]+|/s/v1/doc/[a-zA-Z0-9_-]+|/video_ext\.php)");
    private static readonly Regex VkListPath = Route(@"/(?:(?:wall|album|video_playlist)(?<owner>-?[0-9]{1,16})(?:_[0-9]{1,16})?|(?:videos|clips|id|club|public|event|photos|albums|tag)(?<owner>-?[0-9]{1,16})|(?:clips|video)/[a-z0-9_.]{1,100})");
    private static readonly Regex VkRemoteId = new(@"\A-?[0-9]{1,16}\z", RegexOptions.CultureInvariant);
    private static readonly Regex VkShortPath = Route(@"/[a-zA-Z0-9]{1,32}");
    private static readonly Regex VkAccountMarker = new(
        """\bid=["'](?:logout_link_td|top_logout_link|logout_link)["']|\bclass=["'][^"']*\bTopNavBtn__profileImg\b[^"']*["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VkPlayerFile = new("""["'](?:url|mp4_)(?<height>[0-9]{3,4})["']\s*:\s*["'](?<value>[^"']+)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VkPlayerHls = new("""["'](?:hls|hlsManifestUrl)["']\s*:\s*["'](?<value>[^"']+)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VkDocConfig = new(@"\bDocs\.initDoc\s*\(\s*(?<start>\{)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string VkSite(Uri address) => VkDomains.FirstOrDefault(domain => IsPostVideoAddress(address, domain));
    internal static bool IsVkSource(Uri address) => VkSite(address) != null &&
        (VkCanonical(address) != null || IsVkListing(address));

    private static bool IsVkListing(Uri address)
    {
        if (VkSite(address) == null) return false;
        if (VkListPath.IsMatch(address.AbsolutePath)) return true;
        var query = HttpUtility.ParseQueryString(address.Query);
        return address.AbsolutePath switch
        {
            "/docs" => VkRemoteId.IsMatch(query["oid"] ?? ""),
            "/video" => VkRemoteId.IsMatch(query["gid"] ?? "") || query["section"] == "tagged" && VkRemoteId.IsMatch(query["id"] ?? ""),
            _ => false
        };
    }

    private static Uri VkCanonical(Uri address)
    {
        string site = VkSite(address);
        if (site == null) return null;
        if (VkItemPath.IsMatch(address.AbsolutePath))
        {
            if (address.AbsolutePath == "/video_ext.php")
            {
                var values = HttpUtility.ParseQueryString(address.Query);
                if (!VkRemoteId.IsMatch(values["oid"] ?? "") || !VkRemoteId.IsMatch(values["id"] ?? "")) return null;
            }
            return JPublicAddress(address);
        }
        var query = HttpUtility.ParseQueryString(address.Query);
        string embedded = (query["z"] ?? "").Split('/')[0];
        return VkItemPath.IsMatch("/" + embedded)
            ? new UriBuilder(address) { Scheme = "https", Port = -1, Path = "/" + embedded, Query = "", Fragment = "" }.Uri : null;
    }

    private static string VkItemIdentity(Uri address)
    {
        var item = VkCanonical(address);
        if (item == null) return null;
        if (item.AbsolutePath != "/video_ext.php") return item.AbsolutePath.TrimEnd('/');
        var values = HttpUtility.ParseQueryString(item.Query);
        return "/video" + values["oid"] + "_" + values["id"];
    }

    private static bool IsVkAsset(Uri address) => IsPublishedFileDelivery(address) &&
        VkDeliveryDomains.Any(domain => IsHost(address, domain)) && VkCanonical(address) == null &&
        FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is
            ".mp4" or ".webm" or ".m3u8" or ".mp3" or ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".zip" or ".rar" or ".pdf";

    private async Task<Package> DiscoverVSocialAsset(Uri address, string destination, CancellationToken token)
    {
        bool fromVk = IsVkAsset(address);
        if (!fromVk && !IsVscoAsset(address)) return null;
        using var response = await GetFollowing(address, token, (_, target) =>
        {
            if (!(fromVk ? IsVkAsset(target) : IsVscoAsset(target)))
                throw new InvalidDataException("The file redirected outside the media service.");
        }, HttpMethod.Head);
        var headers = response.Content.Headers;
        string type = headers.ContentType?.MediaType;
        if (!response.IsSuccessStatusCode || type is null or "text/html" or "application/xhtml+xml" || IsPlaylist(address))
            return null;
        string name = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"') ??
            Uri.UnescapeDataString(address.Segments.Last());
        var package = new Package { Source = address, Destination = destination, Name = FileNames.Safe(name) };
        AddEGalleryFile(package, address, name, headers.ContentLength);
        return package;
    }

    private async Task CheckVkAccount(SavedAccount account, CancellationToken token)
    {
        var origin = new Uri("https://vk.ru/");
        var jar = SCookies(account, origin, Vk);
        if (jar.Count == 0)
        {
            origin = new Uri("https://vk.com/");
            jar = SCookies(account, origin, Vk);
        }
        if (jar.Count == 0) throw new IOException("Sign in to VK and enter the resulting browser session cookies.");
        var (_, html) = await ReadScopedMemberPage(origin, origin, jar, token, siteName: Vk);
        if (!VkAccountMarker.IsMatch(html) || ShareChallenge.IsMatch(html))
            throw new IOException("VK did not confirm the saved session.");
        account.EngineStatus = "Signed in";
    }

    private async Task<(Uri Page, string Html)> ReadVkPage(Uri address, SavedAccount account, CancellationToken token)
    {
        address = JPublicAddress(address);
        string site = VkSite(address);
        if (site == null || account != null && account is not { Enabled: true, Provider: Vk }) return default;
        var origin = new Uri(address.GetLeftPart(UriPartial.Authority) + "/");
        var jar = account == null ? new CookieContainer() : SCookies(account, origin, Vk);
        if (account != null && jar.Count == 0)
            throw new IOException("Use a browser session saved for this VK website.");
        var (page, html) = await ReadScopedMemberPage(origin, address, jar, token, siteName: Vk);
        return ShareChallenge.IsMatch(html) ? default : (page, html);
    }

    private async Task<(Uri Page, Uri Asset, string Title)> ReadVkMedia(Uri source, SavedAccount account, CancellationToken token)
    {
        var canonical = VkCanonical(source);
        if (canonical == null) return default;
        var (page, html) = await ReadVkPage(canonical, account, token);
        if (page == null) return default;
        string requested = VkItemIdentity(canonical);
        if ((requested.StartsWith("/video", StringComparison.Ordinal) || requested.StartsWith("/clip", StringComparison.Ordinal)) &&
            VkItemIdentity(page) != requested) return default;
        string title = EGalleryTitle(page, html);
        Uri asset = null;
        if (page.AbsolutePath.StartsWith("/doc", StringComparison.Ordinal) || page.AbsolutePath.StartsWith("/s/v1/doc/", StringComparison.Ordinal))
        {
            var data = ReadScriptObject(html, VkDocConfig);
            asset = new[] { "url", "download_url", "src" }.Select(key => ReadMediaLink(page, Get(data, key)))
                .FirstOrDefault(IsVkAsset);
            asset ??= PublishedVideoDownloadLinks(page, html).Select(link => link.Address).FirstOrDefault(IsVkAsset);
        }
        asset ??= VkPlayerFile.Matches(html).Cast<Match>()
            .Select(item => (Asset: ReadMediaLink(page, item.Groups["value"].Value.Replace("\\/", "/")),
                Height: SMediaHeight(item.Groups["height"].Value + "p")))
            .Where(item => IsVkAsset(item.Asset)).OrderByDescending(item => item.Height).Select(item => item.Asset).FirstOrDefault();
        asset ??= VkPlayerHls.Matches(html).Cast<Match>()
            .Select(item => ReadMediaLink(page, item.Groups["value"].Value.Replace("\\/", "/"))).FirstOrDefault(IsVkAsset);
        asset ??= SMediaCandidates(page, html, true, true).Where(item => IsVkAsset(item.Address))
            .OrderByDescending(item => item.Height).Select(item => item.Address).FirstOrDefault();
        return (page, asset, title);
    }

    private async Task<Package> DiscoverVkMedia(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var (page, asset, title) = await ReadVkMedia(source, account, token);
        if (asset == null) return null;
        Package package;
        if (IsPlaylist(asset))
            package = await DiscoverHlsPackage(page, asset, title, destination, token, page);
        else
        {
            package = new Package { Source = page, Name = title, Destination = destination };
            string ext = FileNames.Extension(asset.AbsolutePath);
            AddEGalleryFile(package, page, title.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? title : title + ext);
        }
        if (package != null)
        {
            package.Account = account;
            foreach (var file in package.Files) BindFileToAccount(file, account);
        }
        return package;
    }

    private async Task<IReadOnlyList<Package>> DiscoverVkList(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsVkListing(source) || VkCanonical(source) != null) return null;
        string owner = VkListPath.Match(source.AbsolutePath).Groups["owner"].Value;
        var pending = new Queue<Uri>();
        var visited = new HashSet<Uri>();
        var targets = new Dictionary<string, Uri>(StringComparer.Ordinal);
        pending.Enqueue(JPublicAddress(source));
        while (pending.Count > 0 && visited.Count < 40 && targets.Count < 500)
        {
            var address = pending.Dequeue();
            if (!visited.Add(address)) continue;
            var (page, html) = await ReadVkPage(address, account, token);
            if (!IsVkListing(page) || VkCanonical(page) != null || !SameListing(address, page)) continue;
            foreach (var linked in SPageLinks(page, html).Where(IsPublishedFileDelivery))
            {
                var item = VkCanonical(linked);
                if (item != null)
                {
                    if (targets.Count >= 500) break;
                    string identity = VkItemIdentity(item);
                    if (identity != null && !targets.ContainsKey(identity)) targets.Add(identity, item);
                }
                else if (linked.Host == page.Host && !visited.Contains(linked) && IsVkListing(linked))
                {
                    bool sameListing = SameListing(page, linked) &&
                        VkRemoteId.IsMatch(HttpUtility.ParseQueryString(linked.Query)["offset"] ?? "");
                    bool childAlbum = owner.Length != 0 && VkListPath.Match(linked.AbsolutePath).Groups["owner"].Value == owner &&
                        linked.AbsolutePath.StartsWith("/album", StringComparison.Ordinal) &&
                        !linked.AbsolutePath.StartsWith("/albums", StringComparison.Ordinal) && pending.Count < 40;
                    if (sameListing || childAlbum) pending.Enqueue(JPublicAddress(linked));
                }
            }
        }
        var packages = new List<Package>();
        foreach (var target in targets.Values)
        {
            var package = await DiscoverVkMedia(target, destination, account, token);
            if (package != null) packages.Add(package);
        }
        return packages.Count == 0 ? null : packages;

        static bool SameListing(Uri first, Uri second)
        {
            if (first.AbsolutePath.TrimEnd('/') != second.AbsolutePath.TrimEnd('/')) return false;
            var left = HttpUtility.ParseQueryString(first.Query);
            var right = HttpUtility.ParseQueryString(second.Query);
            return new[] { "oid", "gid", "id", "section" }.All(key => left[key] == right[key]);
        }
    }

    private async Task<IReadOnlyList<Package>> DiscoverVkShort(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, VkShort) || !VkShortPath.IsMatch(source.AbsolutePath)) return null;
        var address = JPublicAddress(source);
        for (int i = 0; i < 8; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using var response = await SendForHeaders(request, token);
            if (response.Headers.Location == null || (int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return null;
            var target = new Uri(address, response.Headers.Location);
            if (!IsPublishedFileDelivery(target)) return null;
            if (IsHost(target, VkShort))
            {
                address = target;
                continue;
            }
            if (VkSite(target) != null && target.AbsolutePath == "/away.php")
                target = ReadMediaLink(target, HttpUtility.ParseQueryString(target.Query)["to"]);
            return IsPublishedFileDelivery(target) ? await DiscoverBundleTargets(new List<Uri> { target }, destination, token) : null;
        }
        return null;
    }

    private async Task<HttpResponseMessage> OpenVkMedia(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (IsVkAsset(file.Url))
            return await OpenAdditionalUFile(file, new Uri("https://vk.ru/"), file.Url, IsVkAsset, range, token);
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account is not { Enabled: true, Provider: Vk })
            throw new IOException("Select the saved VK account for this media.");
        var (page, asset, _) = await ReadVkMedia(file.Url, file.RequiresAccount ? account : null, token);
        if (asset == null || IsPlaylist(asset)) throw new IOException("VK did not renew the selected file.");
        return await OpenAdditionalUFile(file, page, asset, IsVkAsset, range, token);
    }
}
