using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string XVideos = "xvideos.com";
    internal const string Xnxx = "xnxx.com";
    internal const string XnxxGold = "xnxx.gold";
    private static readonly string[] XVideosDomains =
        { XVideos, "xvideos.es", "xvideos2.com", "xvideos2.es", "xvideos3.com", "xvideos3.es", "xvideos4.com", "xvideos5.com", "xvideos.red", "haysex.biz", "xvv1deos.com" };
    private static readonly Regex XVideosPage = Route(@"/(?:video(?:\.[a-z0-9]+|[0-9]+)(?:/[^/]+)?|embedframe/[a-z0-9]+|[a-z0-9-]+/(?:upload|pornstar|model)/[a-z0-9_-]+/[0-9]+/[^/]+|prof-video-click/upload/[a-z0-9_-]+/[a-z0-9-]+/[a-z0-9_-]+)");
    private static readonly Regex XnxxVideo = Route(@"/(?:video-[a-z0-9-]+(?:/[^/]+)?|embedframe/[a-z0-9-]+|prof-video-click/upload/[a-z0-9_-]+/[a-z0-9-]+/[a-z0-9_-]+)");
    private static readonly Regex XnxxSignedIn = new("""(?<![\w-])["']is_logged["']\s*:\s*true\b""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex XnxxPlayerUrl = new(
        """\bhtml5player\.set(?:VideoUrl(?<quality>High|Low)|VideoHLS)\(\s*(?:"(?<double>(?:\\.|[^"\\])*)"|'(?<single>[^']+)')\s*\)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string XVideoSite(Uri source) => IsPostVideoAddress(source, XnxxGold) ? XnxxGold :
        IsPostVideoAddress(source, Xnxx) || IsPostVideoAddress(source, "xnxx.cc") ? Xnxx :
        XVideosDomains.Any(domain => IsPostVideoAddress(source, domain)) ? XVideos : null;

    private static bool IsXVideoPage(Uri source, string provider) => provider != null &&
        (provider == XVideos ? XVideosPage : XnxxVideo).IsMatch(source.AbsolutePath);

    internal static bool IsXVideoForAccount(Uri source, string provider) => (provider is Xnxx or XnxxGold or XVideos) &&
        XVideoSite(source) == provider && (IsXVideoPage(source, provider) || provider == XVideos && IsXVideoCollection(source));

    private async Task<CookieContainer> OpenXVideoAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Xnxx or XnxxGold or XVideos }) throw new IOException("Select a saved account for the site.");
        var origin = new Uri("https://www." + account.Provider + "/");
        var cookies = SCookies(account, origin, account.Provider);
        if (cookies.Count == 0) throw new IOException($"Sign in to {account.Provider} in your browser and provide the saved session cookies.");
        var (_, html) = await ReadScopedMemberPage(origin, origin, cookies, token, siteName: account.Provider);
        if (!XnxxSignedIn.IsMatch(html) && !MemberLogoutLink.IsMatch(html))
            throw new IOException($"{account.Provider} did not confirm the saved session.");
        account.EngineStatus = "Member session";
        return cookies;
    }

    private async Task<(Uri Page, Uri Asset, string Title)> ReadXVideo(Uri source, SavedAccount account, CancellationToken token, CookieContainer verifiedSession = null)
    {
        string site = XVideoSite(source);
        if (!IsXVideoPage(source, site)) return default;
        Uri page;
        string html;
        if (account != null && IsPostVideoAddress(source, site))
        {
            var origin = new Uri("https://www." + site + "/");
            (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, source.PathAndQuery), verifiedSession ?? await OpenXVideoAccount(account, token), token,
                siteName: site);
        }
        else
        {
            string scope = site == XVideos ? XVideosDomains.First(domain => IsPostVideoAddress(source, domain)) :
                IsPostVideoAddress(source, "xnxx.cc") ? "xnxx.cc" : site;
            (page, html) = await ReadPublicVideoPost(JPublicAddress(source), scope, token);
        }
        if (html == null || ShareChallenge.IsMatch(html) || XVideoSite(page) != site || !IsXVideoPage(page, site)) return default;
        var embedded = XnxxPlayerUrl.Matches(html).Cast<Match>().Select(match =>
            (Address: ReadMediaLink(page, SMediaJsValue(match)),
                Height: match.Groups["quality"].Value.Equals("High", StringComparison.OrdinalIgnoreCase) ? 720 :
                    match.Groups["quality"].Success ? 360 : 0))
            .Where(item => IsSMediaDelivery(item.Address, false, false));
        var asset = embedded.Concat(SMediaCandidates(page, html, false, false))
            .OrderByDescending(item => item.Height).ThenBy(item => IsPlaylist(item.Address)).FirstOrDefault().Address;
        return (page, asset, EGalleryTitle(page, html));
    }

    private async Task<Package> DiscoverXVideo(Uri source, string destination, SavedAccount account, CancellationToken token, CookieContainer verifiedSession = null)
    {
        string site = XVideoSite(source);
        if (!IsXVideoPage(source, site) ||
            account != null && (!account.Enabled || account.Provider != site)) return null;
        var (page, asset, title) = await ReadXVideo(source, account, token, verifiedSession);
        if (asset == null) return null;
        Package package;
        if (IsPlaylist(asset)) package = await DiscoverHlsPackage(page, asset, title, destination, token, page);
        else
        {
            string extension = FileNames.Extension(asset.AbsolutePath);
            package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(title) };
            AddEGalleryFile(package, page, title.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? title : title + extension);
        }
        if (package == null) return null;
        account = account != null && IsPostVideoAddress(page, site) ? account : null;
        package.Account = account;
        foreach (var file in package.Files)
        {
            file.RequiresAccount = account != null;
            file.FFilePage = new PublishedFilePage(site, page, account?.Name, null);
        }
        return package;
    }

    private async Task<(Uri Page, Uri Asset)> RenewXVideo(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        string site = XVideoSite(file.Url);
        if (file.RequiresAccount && (account is not { Enabled: true } || account.Provider != site ||
            !string.Equals(file.FFilePage?.AccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved account for this file.");
        var (page, asset, _) = await ReadXVideo(file.Url, file.RequiresAccount ? account : null, token);
        if (asset == null || (file.Hls != null) != IsPlaylist(asset) || file.Hls == null &&
            !string.Equals(FileNames.Extension(asset.AbsolutePath), FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The site did not renew the saved video format.");
        return (page, asset);
    }

    private async Task<HttpResponseMessage> OpenXVideo(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, asset) = await RenewXVideo(file, account, token);
        return await OpenKFileDelivery(file, asset, range, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedXVideo(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        string site = file.EngineHost == "xvideoscomprofile" ? XVideos : file.EngineHost;
        if (file.Dash != null || file.Hds != null || file.RequiresAccount && (account is not { Enabled: true } || account.Provider != site) ||
            file.FFilePage?.AccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        bool IsPage(Uri address) => XVideoSite(address) == site && IsXVideoPage(address, site);
        var original = DirectHttpAddress(Get(ReadQueuedProperties(file), "originalurl"));
        var page = IsPage(file.Url) ? file.Url : IsPage(original) ? original : IsPage(source) ? source : null;
        if (page == null)
        {
            if (file.EngineHost != "xvideoscomprofile" || !IsXVideoCollection(source)) return null;
            var collection = await DiscoverXVideoCollection(source, destination, account, token);
            return await MatchQueuedSCollection(file, source, collection, probeDirect: false, token);
        }
        var package = await DiscoverXVideo(page, destination, account, token);
        if (package == null || file.RequiresAccount && package.Account == null) return null;
        if (file.Hls != null || file.Size is not > 0 && package.Files.Any(item => item.Hls != null))
            return MatchQueuedHlsVariant(file, package);
        var candidate = package.Files.SingleOrDefault(item => !item.HasSegmentedMedia);
        if (candidate == null) return null;
        if (page == file.Url && string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
            RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file)) is { } restored)
        {
            restored.RelativeFolder = file.RelativeFolder;
            return restored;
        }
        return await ProbeQueuedFile(file, candidate, (item, range, cancel) => OpenXVideo(item, account, range, cancel), token,
            page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
    }
}
