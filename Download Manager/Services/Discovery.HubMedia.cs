using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string HubMedia = "pornhub.com";
    private static readonly string[] HubDomains = { HubMedia, "pornhub.org", "pornhubpremium.com", "pornhubpremium.org" };
    private static readonly Regex HubViewKey = new(@"\A(?:ph)?[a-f0-9]{1,100}\z", RegexOptions.IgnoreCase);
    private static readonly Regex HubEmbed = Route(@"/(?:embed|shorties)/(?<value>(?:ph)?[a-f0-9]+)");
    private static readonly Regex HubImage = Route(@"/(?:photo|(?:embed)?gif)/(?<value>[0-9]+)");
    private static readonly Regex HubList = Route(
        @"/(?:album/[0-9]+|playlist/[0-9]+|(?:users|model|pornstar|channels)/[a-z0-9_-]+(?:/(?:videos|gifs|photos)(?:/(?:upload|public|favorites|video|from_videos))?)?)");
    private static readonly Regex HubManifest = new("""["']?mediaDefinitions["']?\s*:\s*(?<value>\[)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HubHighQualityGif = new("""\bdata-(?:webm|gif)\s*=\s*["'](?<value>[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HubSection = new("""<div\b[^>]*\bid=["']photoImageSection["'][^>]*>(?<value>.*?)</div>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex HubListNext = new("""\bclass=["'][^"']*\bpage_next\b[^"']*["'][^>]*>\s*<a\b[^>]*\bhref=["'](?<value>[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HubAsset = new(@"\A#media=(?<value>[a-z0-9-]+)\z", RegexOptions.IgnoreCase);
    private sealed record HubItem(Uri Address, string Key, int Height);

    private static string HubDomain(Uri source) => HubDomains.FirstOrDefault(site => IsPostVideoAddress(source, site));

    private static string HubVideoId(Uri source)
    {
        string id = HttpUtility.ParseQueryString(source.Query)["viewkey"];
        if (HubViewKey.IsMatch(id ?? "")) return id;
        if (source.AbsolutePath == "/embed_player.php")
        {
            id = HttpUtility.ParseQueryString(source.Query)["id"];
            return PixivId.IsMatch(id ?? "") ? id : null;
        }
        var embed = HubEmbed.Match(source.AbsolutePath);
        return embed.Success ? embed.Groups["value"].Value : null;
    }

    internal static bool IsHubSource(Uri source) => HubDomain(source) != null &&
        (HubVideoId(source) != null || HubImage.IsMatch(source.AbsolutePath) || HubList.IsMatch(source.AbsolutePath));

    private static Uri HubOrigin(Uri source) => new("https://www." + HubDomain(source) + "/");

    private static CookieContainer HubSession(Uri origin, SavedAccount account)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true, Provider: HubMedia }) return jar;
        string secret = account.Secret() ?? "";
        if (!IsAbbyWintersCookie(secret) && !secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            throw new IOException("Save the browser session from a signed-in account.");
        ImportTakefileSession(jar, origin, secret, HubDomain(origin));
        return jar;
    }

    private async Task CheckHubMedia(SavedAccount account, CancellationToken token)
    {
        var origin = new Uri("https://www." + HubMedia + "/");
        var (_, html) = await ReadScopedMemberPage(origin, origin, HubSession(origin, account), token, siteName: HubMedia);
        if (html.IndexOf("/user/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("The provider did not accept the saved browser session.");
        account.EngineStatus = "Signed in";
    }

    private static string ReadHubArray(string html, int start)
    {
        int depth = 0;
        char quote = '\0';
        for (int index = start; index < html.Length && index - start < 256 * 1024; index++)
        {
            char value = html[index];
            if (quote != '\0')
            {
                if (value == '\\') index++;
                else if (value == quote) quote = '\0';
                continue;
            }
            if (value is '\'' or '"') quote = value;
            else if (value == '[') depth++;
            else if (value == ']' && --depth == 0) return html.Substring(start, index - start + 1);
        }
        return null;
    }

    private async Task<(Uri Page, string Title, HubItem[] Items)> ReadHubItem(Uri source, CookieContainer jar, CancellationToken token)
    {
        var origin = HubOrigin(source);
        var address = new Uri(origin, source.PathAndQuery);
        var (page, html) = await ReadScopedMemberPage(origin, address, jar, token, siteName: HubMedia);
        string title = WebUtilityTitle(html, "Video " + (HubVideoId(source) ?? FilePageValue(HubImage, source.AbsolutePath)));
        var items = new List<HubItem>();
        if (HubImage.IsMatch(source.AbsolutePath))
        {
            foreach (Match match in HubHighQualityGif.Matches(html)) Add(page, match.Groups["value"].Value, null);
            string section = HubSection.Match(html).Groups["value"].Value;
            foreach (Match tag in ImageAssetTag.Matches(section))
                Add(page, ReadHtmlAttribute(tag.Groups["attrs"].Value, "src"), null);
        }
        else
        {
            foreach (Match manifest in HubManifest.Matches(html).Cast<Match>().Take(10))
            foreach (var media in PSourceRows(ReadHubArray(html, manifest.Groups["value"].Index)))
            {
                string value = Get(media, "videoUrl");
                string quality = Get(media, "height") ?? Get(media, "quality");
                var uri = ReadMediaLink(page, value);
                if (!IsPublishedFileDelivery(uri)) continue;
                if (string.Equals(Get(media, "format"), "mp4", StringComparison.OrdinalIgnoreCase) &&
                    !FileNames.Extension(uri.AbsolutePath).Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
                    (HubDomain(uri) != null || IsHost(uri, "phncdn.com")))
                {
                    var payload = await ReadHubDeliveryList(uri, origin, jar, page, token);
                    foreach (var item in PSourceRows(payload)) Add(page, Get(item, "videoUrl"), Get(item, "quality"));
                }
                else Add(page, value, quality);
            }
        }
        foreach (var published in HPublishedVideo(page, html)) Add(page, published.AbsoluteUri, null);
        foreach (Match tag in ImageAssetTag.Matches(html))
        {
            string kind = tag.Groups["tag"].Value.ToLowerInvariant();
            string attrs = tag.Groups["attrs"].Value;
            if (kind is "video" or "source") Add(page, ReadHtmlAttribute(attrs, "src"), ReadHtmlAttribute(attrs, "label"));
            if (HubImage.IsMatch(source.AbsolutePath) && kind == "meta" && ReadHtmlAttribute(attrs, "property") == "og:image")
                Add(page, ReadHtmlAttribute(attrs, "content"), null);
        }
        return (page, title, items.OrderByDescending(item => item.Height).ToArray());

        void Add(Uri referrer, string value, string quality)
        {
            var target = ReadMediaLink(referrer, value);
            if (!IsPublishedFileDelivery(target) || items.Any(item => item.Address == target)) return;
            string extension = FileNames.Extension(target.AbsolutePath).ToLowerInvariant();
            if (extension is not (".mp4" or ".m3u8" or ".webm" or ".gif" or ".jpg" or ".jpeg" or ".png" or ".webp")) return;
            if (!HubImage.IsMatch(source.AbsolutePath) && FileNames.Category(target.AbsolutePath) == FileCategory.Images) return;
            int height = int.TryParse(FilePageValue(PHeight, quality ?? ""), out int parsed) ? parsed : EMediaQuality(target);
            string key = extension.Substring(1) + "-" + height;
            if (items.Any(item => item.Key == key)) return;
            items.Add(new HubItem(target, key, height));
        }
    }

    private async Task<string> ReadHubDeliveryList(Uri address, Uri origin, CookieContainer jar, Uri referrer, CancellationToken token)
    {
        using var response = await GetFollowing(address, token, (request, next) =>
        {
            if (!IsPublishedFileDelivery(next) || HubDomain(next) == null && !IsHost(next, "phncdn.com"))
                throw new InvalidDataException("The player redirected outside its media service.");
            request.Headers.Referrer = referrer;
            if (IsTakefileOrigin(origin, next))
            {
                string cookie = jar.GetCookieHeader(next);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
        });
        return response.IsSuccessStatusCode ? await ReadText(response.Content, token) : null;
    }

    private async Task<Package> DiscoverHubSource(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsHubSource(source) || account != null && account.Provider != HubMedia) return null;
        var origin = HubOrigin(source);
        var jar = HubSession(origin, account);
        var package = new Package { Name = "Media", Source = source, Destination = destination, Account = account };
        if (HubVideoId(source) != null || HubImage.IsMatch(source.AbsolutePath)) await AddItem(source, true);
        else if (expand)
        {
            var pending = new Queue<Uri>();
            var visited = new HashSet<Uri>();
            var found = new HashSet<string>();
            pending.Enqueue(new Uri(origin, source.PathAndQuery));
            while (pending.Count > 0 && visited.Count < 100 && found.Count < 10000)
            {
                var address = pending.Dequeue();
                if (!visited.Add(address)) continue;
                var (page, html) = await ReadScopedMemberPage(origin, address, jar, token, siteName: HubMedia);
                if (visited.Count == 1) package.Name = WebUtilityTitle(html, "Media collection");
                foreach (Match link in AlphaEpisodeAnchors.Matches(html))
                {
                    var target = ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                    if (!IsTakefileOrigin(origin, target)) continue;
                    string id = HubVideoId(target);
                    if (id == null && HubImage.IsMatch(target.AbsolutePath)) id = target.AbsolutePath;
                    if (id == null || !found.Add(id)) continue;
                    try { await AddItem(target, false); }
                    catch (IOException) { }
                }
                var next = ReadMediaLink(page, FilePageValue(HubListNext, html));
                if (IsTakefileOrigin(origin, next) && HubList.IsMatch(next.AbsolutePath) && !visited.Contains(next))
                    pending.Enqueue(next);
            }
        }
        return package.Files.Count == 0 ? null : package;

        async Task AddItem(Uri address, bool primary)
        {
            var (page, title, items) = await ReadHubItem(address, jar, token);
            if (primary) package.Name = title;
            foreach (var item in items)
            {
                var selected = new UriBuilder(page) { Fragment = "media=" + item.Key }.Uri;
                string name = item.Height > 0 ? title + " - " + item.Height + "p" : title;
                if (IsPlaylist(item.Address))
                {
                    var stream = await DiscoverHlsPackage(selected, item.Address, name, destination, token, page);
                    if (stream == null) continue;
                    foreach (var file in stream.Files) BindFileToAccount(file, account);
                    package.Files.AddRange(stream.Files);
                }
                else
                {
                    AddEGalleryFile(package, selected, name + FileNames.Extension(item.Address.AbsolutePath));
                    BindFileToAccount(package.Files.Last(), account);
                }
            }
        }
    }

    private async Task<DownloadFile> ResolveQueuedHub(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != HubMedia) return null;
        bool IsItem(Uri address) => IsHubSource(address) && (HubVideoId(address) != null || HubImage.IsMatch(address.AbsolutePath));
        var page = IsItem(saved.Url) ? saved.Url : IsItem(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverHubSource(page, destination, account, false, token);
        return await ResolveQueuedPVariant(saved, package, HubAsset.IsMatch(page.Fragment) ? page.Fragment : null,
            !IsItem(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null,
            (file, cancellation) => RenewHubItem(file, account, cancellation), token);
    }

    private async Task<Uri> RenewHubItem(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, HubMedia);
        var source = file.Url;
        string key = FilePageValue(HubAsset, source.Fragment);
        var (_, _, items) = await ReadHubItem(source, HubSession(HubOrigin(source), account), token);
        return items.FirstOrDefault(item => item.Key == key)?.Address ??
            throw new IOException("The provider no longer publishes the saved media quality.");
    }
}
