using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Vipissy = "vipissy.com";
    internal const string Viz = "viz.com";
    private static readonly Uri VipissyMembers = new("https://members.vipissy.com/");
    private static readonly Uri VizWeb = new("https://www.viz.com/");
    private static readonly string[] ViperHosts = { "vipergirls.to", "viper.to" };
    private static readonly Regex ViperSecure = Route(@"/secure/[a-fA-F0-9]+");
    private static readonly Regex ViperThread = Route(@"/threads/(?<thread>[0-9]+)[a-zA-Z0-9-]+(?:/page[0-9]+)?");
    private static readonly Regex ViperPost = new("""<li\b[^>]*\bid\s*=\s*["']post_[^"']+["'][^>]*>(?<value>[\s\S]*?)(?=<li\b[^>]*\bid\s*=\s*["']post_|</ol\s*>|$)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex ViperRedirect = new("""\b(?:window\.)?location(?:\.href)?\s*=\s*["'](?<value>https://[^"']+)["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VipissyPage = Route(@"/(?:updates/)?video-[^/]+");
    private static readonly Regex VipissyMenu = new("""\bclass\s*=\s*["'][^"']*\bmembers_menu\b[^"']*["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VipissyVideoList = new("""<ul\b[^>]*\bclass=["'][^"']*\bcon_video_list\b[^"']*["'][^>]*>(?<value>[\s\S]*?)</ul\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VipissyTitle = new("""\bclass=["'][^"']*\bupdate_title\b[^"']*["'][^>]*>\s*<h1\b[^>]*>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static bool IsVipissySource(Uri source) => IsTakefileOrigin(VipissyMembers, source) && VipissyPage.IsMatch(source.AbsolutePath);

    private static string ViperProvider(Uri source) => ViperHosts.FirstOrDefault(host => IsPostVideoAddress(source, host));

    private static bool IsViperSecure(Uri link) => ViperProvider(link) != null && ViperSecure.IsMatch(link.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverViper(Uri source, string destination, bool expand, CancellationToken token,
        bool allowBrowser = true)
    {
        string host = ViperProvider(source);
        if (host == null) return null;
        bool secure = ViperSecure.IsMatch(source.AbsolutePath);
        var selection = ViperThread.Match(source.AbsolutePath);
        if (!secure && (!expand || !selection.Success)) return null;
        var address = JPublicAddress(source);
        var (page, html) = await ReadPublicVideoPost(address, host, token);
        if (html == null) return null;
        if (secure)
        {
            var target = ShareChallenge.IsMatch(html) ? null : ReadMediaLink(page, FilePageValue(ViperRedirect, html));
            if (target == null && expand && allowBrowser && RequestBrowserLink != null)
                (target, _) = await RequestBrowserLink(page, token);
            if (!IsPublishedFileDelivery(target) || ViperProvider(target) != null) return null;
            return await DiscoverBundleTargets(new List<Uri> { target }, destination, token);
        }

        string thread = selection.Groups["thread"].Value;
        var links = new HashSet<Uri>();
        var visited = new HashSet<Uri>();
        while (html != null && page != null && visited.Count < 50 && visited.Add(page) && !ShareChallenge.IsMatch(html))
        {
            var entries = ViperPost.Matches(html).Cast<Match>().Select(post => post.Groups["value"].Value);
            foreach (string post in entries)
                foreach (var item in SPageLinks(page, post).Where(IsPublishedFileDelivery))
                    if (IsViperSecure(item) || ViperProvider(item) == null &&
                        (AnonymousShareProvider(item) != null || IsSMediaDelivery(item, true, true) ||
                         VPublicProvider(item) != null || IsVikingSource(item) || VimeoCanonical(item) != null))
                        links.Add(item);
            if (links.Count >= 500) break;
            var next = SPageLinks(page, html).FirstOrDefault(link => IsPublishedFileDelivery(link) && ViperProvider(link) == host &&
                ViperThread.Match(link.AbsolutePath).Groups["thread"].Value == thread &&
                link.AbsolutePath.IndexOf("/page", StringComparison.Ordinal) >= 0 && !visited.Contains(link));
            if (next == null) break;
            (page, html) = await ReadPublicVideoPost(next, host, token);
        }
        return links.Count == 0 ? null : await DiscoverBundleTargets(links.Take(500).ToList(), destination, token);
    }

    private async Task<DownloadFile> ResolveQueuedViper(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || !IsPublishedFileDelivery(saved.Url) || ViperProvider(source) == null) return null;
        var packages = await DiscoverViper(source, destination, true, token, allowBrowser: false);
        return await MatchQueuedSCollection(saved, source, packages, probeDirect: false, token);
    }

    private async Task<CookieContainer> OpenVipissySession(SavedAccount account, CancellationToken token)
    {
        var jar = SCookies(account, VipissyMembers, Vipissy);
        if (jar.Count == 0) throw new IOException("Sign in to the VIPissy member site and enter the resulting browser cookies.");
        var (_, html) = await ReadScopedMemberPage(VipissyMembers, new Uri(VipissyMembers, "profile/"), jar, token, siteName: Vipissy);
        if (!VipissyMenu.IsMatch(html) || ShareChallenge.IsMatch(html))
            throw new IOException("VIPissy did not accept the saved session.");
        account.EngineStatus = "Member session";
        return jar;
    }

    private async Task<(Uri Page, Uri Asset, string Title)> ReadVipissy(Uri source, SavedAccount account, CancellationToken token)
    {
        if (!IsVipissySource(source) || account is not { Enabled: true, Provider: Vipissy }) return default;
        var session = await OpenVipissySession(account, token);
        var (page, html) = await ReadScopedMemberPage(VipissyMembers, source, session, token, siteName: Vipissy);
        if (!IsVipissySource(page) || !VipissyMenu.IsMatch(html) || ShareChallenge.IsMatch(html)) return default;
        string title = FilePageValue(VipissyTitle, html);
        var options = VipissyVideoList.Matches(html).Cast<Match>().SelectMany(group => SPageLinks(page, group.Groups["value"].Value))
            .Where(link => IsPublishedFileDelivery(link) && IsHost(link, Vipissy) &&
                FileNames.Extension(link.AbsolutePath).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(link => SMediaHeight(link.AbsolutePath));
        return (page, options.FirstOrDefault(), title.Length == 0 ? EGalleryTitle(page, html) : title);
    }

    private async Task<Package> DiscoverVipissy(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var (page, asset, title) = await ReadVipissy(source, account, token);
        if (asset == null) return null;
        var package = new Package { Source = page, Name = FileNames.Safe(title), Destination = destination, Account = account };
        AddEGalleryFile(package, page, title.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? title : title + ".mp4");
        BindFileToAccount(package.Files[0], account);
        return package;
    }

    private async Task<HttpResponseMessage> OpenVipissy(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false) throw new IOException("Select the saved member account for this video.");
        var (page, asset, _) = await ReadVipissy(file.Url, account, token);
        if (asset == null) throw new IOException("Select the saved member account for this video.");
        return await OpenAdditionalUFile(file, page, asset, link =>
            IsPublishedFileDelivery(link) && IsHost(link, Vipissy), range, token);
    }

    private async Task CheckVizAccount(SavedAccount account, CancellationToken token)
    {
        var session = SCookies(account, VizWeb, Viz);
        if (session.Count == 0) throw new IOException("Sign in to VIZ and enter the resulting browser cookies.");
        var (_, profile) = await ReadScopedMemberPage(VizWeb, new Uri(VizWeb, "account"), session, token, siteName: Viz);
        if (!VideoMemberSignOut.IsMatch(profile) && profile.IndexOf("/account/manage_membership", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("VIZ did not confirm the saved browser session.");
        account.EngineStatus = "Signed in";
    }
}
