using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string SuicideGirls = "suicidegirls.com";
    internal const string StreamRuby = "streamruby.com";
    internal const string StreamWish = "streamwish.com";
    internal const string Subyshare = "subyshare.com";
    private const string StreamTape = "streamtape.com";
    private static readonly Uri SgOrigin = new("https://www.suicidegirls.com/");
    private static readonly Regex SgAlbum = Route(@"/(?:girls|members)/[a-z0-9_-]+/album/[0-9]+/[a-z0-9_-]+");
    private static readonly Regex SgProfile = Route(@"/(?<value>(?:girls|members)/[a-z0-9_-]+)(?:/photos(?:/view/photosets)?)?");
    private static readonly Regex SgVideo = Route(@"/videos/[0-9]+/[a-z0-9_-]+");
    private static readonly Regex SgThumb = new("""
        <li\b[^>]*\bid\s*=\s*["']thumb-(?<id>[0-9]+)["'][^>]*>\s*<a\b(?<attrs>[^>]*)>
        """, RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex SgPhoto = new(@"\A#photo-(?<value>[0-9]+)\z");
    private static readonly Regex StreamTapePath = Route(@"/[ve]/(?<value>[a-z0-9_-]+)(?:/[^/]+)?");
    private static readonly Regex WishPath = Route(@"/(?:d/[a-z0-9]+|(?:embed-|e/|f/)?[a-z0-9]{12}(?:\.html|/[^/]+)?)");
    private static readonly string[] TapeSites =
    {
        StreamTape, "streamtape.cc", "streamtape.net", "streamtape.to", "tapecontent.net", "strtape.tech", "strcloud.in",
        "strcloud.club", "strcloud.link", "shavetape.cash", "streamta.pe", "strtpe.link", "streamadblocker.xyz",
        "strtape.cloud", "tapeadvertisement.com", "streamta.site", "streamtape.xyz", "watchadsontape.com", "advtpe.com"
    };
    private static readonly string[] WishSites =
    {
        StreamWish, "streamwish.to", "awish.pro", "embedwish.com", "wishembed.pro", "vidcloud.top", "gdplry.online",
        "jwplayerhls.com", "wishonly.site", "dwish.pro", "cloudwish.xyz", "playerwish.com", "rapidplayers.com",
        "streamhg.com", "hlsflex.com", "swiftplayers.com", "ultpreplayer.com", "recordplay.biz", "hgplaycdn.com",
        "hailindihg.com", "auvexiug.com", "davioad.com", "habetar.com", "hglink.to", "kravaxxa.com", "zuvioeb.com",
        "tryzendm.com", "yuguaab.com", "xenolyzb.com", "guxhag.com", "guxhag.hg", "dumbalag.com", "haxloppd.com",
        "medixiru.com", "hgcloud.to", "hgplayer.sbs", "audinifer.com", "vibuxer.com", "hanerix.com", "masukestin.com",
        "playnixes.com", "hglamioz.com", "niramirus.com", "huntrexus.com"
    };

    private static bool IsTapeVideo(Uri source) => source != null && StreamTapePath.IsMatch(source.AbsolutePath) &&
        TapeSites.Any(domain => IsPostVideoAddress(source, domain));

    private static bool IsWishVideo(Uri source) => source != null && WishPath.IsMatch(source.AbsolutePath) &&
        WishSites.Any(domain => IsPostVideoAddress(source, domain));

    private async Task<(Uri Page, Uri Media, string Title)> ReadStreamHostVideo(Uri source, CancellationToken token)
    {
        string domain = FolderDomain(source);
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), domain, token);
        if (html == null || ShareChallenge.IsMatch(html)) return default;
        var candidates = SMediaCandidates(page, html, false, false).OrderByDescending(asset => asset.Height);
        var media = candidates.FirstOrDefault().Address;
        if (media == null && IsTapeVideo(source))
        {
            media = SPageLinks(page, html).FirstOrDefault(link => IsPublishedFileDelivery(link) &&
                TapeSites.Any(host => IsPostVideoAddress(link, host)) && link.AbsolutePath == "/get_video" && link.Query.Length > 1);
        }
        return (page, media, EGalleryTitle(page, html));
    }

    internal static bool IsSuicideGirls(Uri address) => IsPostVideoAddress(address, SuicideGirls) &&
        (SgAlbum.IsMatch(address.AbsolutePath) || SgProfile.IsMatch(address.AbsolutePath) || SgVideo.IsMatch(address.AbsolutePath));

    private static System.Net.CookieContainer SgSession(SavedAccount account)
    {
        var cookies = SCookies(account, SgOrigin, SuicideGirls);
        if (account is not { Provider: SuicideGirls, Enabled: true } || cookies.Count == 0)
            throw new IOException("Enter a signed-in SuicideGirls browser session.");
        return cookies;
    }

    private async Task CheckSuicideGirls(SavedAccount account, CancellationToken token)
    {
        var cookies = SgSession(account);
        var (page, html) = await ReadScopedMemberPage(SgOrigin, new Uri(SgOrigin, "member/account/"), cookies, token, siteName: "SuicideGirls");
        if (page.AbsolutePath.TrimEnd('/') != "/member/account" || html.IndexOf("logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("SuicideGirls did not confirm the signed-in browser session.");
        account.EngineStatus = "Member session";
    }

    private async Task<(Uri Page, string Html)> ReadSgPage(Uri source, SavedAccount account, CancellationToken token)
    {
        if (account == null) return await ReadPublicVideoPost(JPublicAddress(source), SuicideGirls, token);
        return await ReadScopedMemberPage(SgOrigin, new Uri(SgOrigin, source.PathAndQuery), SgSession(account), token, siteName: "SuicideGirls");
    }

    private static IEnumerable<(string Id, Uri Image)> SgPhotos(Uri page, string html)
    {
        foreach (Match thumbnail in SgThumb.Matches(html))
        {
            var image = ReadMediaLink(page, ReadHtmlAttribute(thumbnail.Groups["attrs"].Value, "href"));
            if (IsPublishedFileDelivery(image) && FileNames.Extension(image.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" &&
                image.AbsolutePath.IndexOf("ph-join-sg", StringComparison.OrdinalIgnoreCase) < 0)
                yield return (thumbnail.Groups["id"].Value, image);
        }
    }

    private async Task<IReadOnlyList<Package>> DiscoverSuicideGirls(Uri source, string destination, SavedAccount account, bool expand,
        CancellationToken token)
    {
        if (!IsSuicideGirls(source) || account != null && account.Provider != SuicideGirls) return null;
        var path = source.AbsolutePath;
        var packages = new List<Package>();
        if (SgProfile.IsMatch(path))
        {
            if (!expand) return null;
            string profile = FilePageValue(SgProfile, path);
            var listing = new Uri(SgOrigin, profile + "/photos/view/photosets/");
            var visited = new HashSet<Uri>();
            int offset = 0;
            while (true)
            {
                var (page, html) = await ReadSgPage(listing, account, token);
                if (html == null) break;
                var albums = SPageLinks(page, html).Where(link => IsPostVideoAddress(link, SuicideGirls) &&
                    link.AbsolutePath.StartsWith("/" + profile + "/album/", StringComparison.OrdinalIgnoreCase) &&
                    SgAlbum.IsMatch(link.AbsolutePath)).Select(JPublicAddress).Where(visited.Add).ToArray();
                if (albums.Length == 0) break;
                foreach (var album in albums)
                    if (await ReadLeaf(album) is { Files.Count: > 0 } result) packages.Add(result);
                offset += albums.Length;
                if (html.IndexOf("partial=true", StringComparison.OrdinalIgnoreCase) < 0 &&
                    html.IndexOf("load-more", StringComparison.OrdinalIgnoreCase) < 0) break;
                listing = new Uri(SgOrigin, profile + "/photos/?partial=true&offset=" + offset);
            }
        }
        else if (await ReadLeaf(source) is { Files.Count: > 0 } leaf) packages.Add(leaf);
        return packages;

        async Task<Package> ReadLeaf(Uri leaf)
        {
            var (page, html) = await ReadSgPage(leaf, account, token);
            if (html == null || html.IndexOf("album-join-message", StringComparison.OrdinalIgnoreCase) >= 0) return null;
            string title = EGalleryTitle(page, html);
            var package = new Package { Source = page, Name = title, Destination = destination, Account = account };
            if (SgVideo.IsMatch(leaf.AbsolutePath))
            {
                var media = SMediaCandidates(page, html, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
                if (media == null || account == null) return null;
                if (IsPlaylist(media))
                {
                    var stream = await DiscoverHlsPackage(page, media, title, destination, token, page);
                    if (stream != null)
                    {
                        stream.Account = account;
                        foreach (var file in stream.Files) BindFileToAccount(file, account);
                    }
                    return stream;
                }
                AddEGalleryFile(package, page, title + ".mp4");
                BindFileToAccount(package.Files[0], account);
            }
            else
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (id, image) in SgPhotos(page, html))
                {
                    if (!seen.Add(id)) continue;
                    string extension = FileNames.Extension(image.AbsolutePath);
                    AddEGalleryFile(package, new UriBuilder(page) { Fragment = "photo-" + id }.Uri, title + "_" + id + extension);
                    BindFileToAccount(package.Files.Last(), account);
                }
            }
            return package;
        }
    }

    private async Task<Uri> RenewSgVideo(Uri url, SavedAccount account, CancellationToken token)
    {
        if (account is not { Provider: SuicideGirls, Enabled: true }) throw new IOException("Select the saved SuicideGirls account.");
        var (page, html) = await ReadSgPage(url, account, token);
        return html == null ? null : SMediaCandidates(page, html, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
    }

    private async Task<HttpResponseMessage> OpenSgFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, SuicideGirls);
        Uri asset;
        if (SgVideo.IsMatch(file.Url.AbsolutePath)) asset = await RenewSgVideo(file.Url, account, token);
        else
        {
            var (page, html) = await ReadSgPage(file.Url, account, token);
            string id = FilePageValue(SgPhoto, file.Url.Fragment);
            asset = html == null ? null : SgPhotos(page, html).FirstOrDefault(photo => photo.Id == id).Image;
        }
        if (!IsPublishedFileDelivery(asset) || IsPlaylist(asset)) throw new IOException("The saved media is unavailable.");
        return await GetFollowing(asset, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new IOException("The provider returned an invalid media address.");
            request.Headers.Referrer = JPublicAddress(file.Url);
            if (account != null && IsTakefileOrigin(SgOrigin, target))
                request.Headers.TryAddWithoutValidation("Cookie", SgSession(account).GetCookieHeader(target));
            range(request, target);
        });
    }

    private async Task<DownloadFile> ResolveQueuedSuicideGirls(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != SuicideGirls ||
            saved.Dash != null || saved.Hds != null) return null;
        bool IsItem(Uri address) => IsSuicideGirls(address) &&
            (SgVideo.IsMatch(address.AbsolutePath) || SgAlbum.IsMatch(address.AbsolutePath));
        var page = IsItem(saved.Url) ? saved.Url : IsItem(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverSuicideGirls(page, destination, account, false, token);
        var matches = packages?.SelectMany(package => package.Files).Where(file =>
            (!SgPhoto.IsMatch(page.Fragment) || file.Url.Fragment == page.Fragment) &&
            (saved.Hls?.Variant is { } variant ? file.Hls?.Variant == variant :
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Hls != null)
        {
            current.Checksum = ReadQueuedChecksum(saved);
            return current;
        }
        return await ProbeQueuedFile(saved, current, (file, range, cancel) => OpenSgFile(file, account, range, cancel),
            token, !IsItem(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}

