using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Vsco = "vsco.co";
    private static readonly Uri VscoWeb = new("https://vsco.co/");
    private static readonly Regex VscoProfilePath = Route(@"/(?<user>[a-zA-Z0-9_-]+)(?:/gallery|/grid/[0-9]+|/(?:media|video)/(?<id>[a-fA-F0-9-]{24,64}))?");
    private static readonly Regex VscoGridPath = Route(@"/grid/(?<value>[0-9]+)");
    private static readonly Regex VscoProfileUser = new(@"\A[a-zA-Z0-9_-]{1,64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex VscoState = new(@"\bwindow\.__PRELOADED_STATE__\s*=\s*(?<start>\{)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VscoSignOut = new(@">\s*Sign out\b|\bhref\s*=\s*[""'][^""']*/(?:user/)?logout\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static Uri VscoCanonical(Uri source)
    {
        if (!IsPostVideoAddress(source, Vsco)) return null;
        if (source.Host is Vsco or "www.vsco.co")
        {
            var match = VscoProfilePath.Match(source.AbsolutePath);
            string user = match.Groups["user"].Value;
            if (!match.Success || !VscoProfileUser.IsMatch(user) || user.ToLowerInvariant() is
                "user" or "login" or "signup" or "about" or "features" or "download" or "privacy" or "terms" or "explore" or "search")
                return null;
            return new Uri(VscoWeb, source.AbsolutePath.TrimEnd('/').TrimStart('/'));
        }
        string owner = source.Host.Substring(0, source.Host.Length - Vsco.Length - 1);
        return VscoProfileUser.IsMatch(owner) && VscoGridPath.IsMatch(source.AbsolutePath)
            ? new Uri(VscoWeb, owner + source.AbsolutePath) : null;
    }

    private static bool IsVscoAsset(Uri address) => IsPublishedFileDelivery(address) &&
        (address.Host is "im.vsco.co" or "images.vsco.co" or "video.vsco.co" ||
            IsHost(address, "vsco-cdn.com")) && FileNames.Extension(address.AbsolutePath).Length > 0;

    private async Task<CookieContainer> OpenVscoSession(SavedAccount account, CancellationToken token)
    {
        var jar = SCookies(account, VscoWeb, Vsco);
        if (jar.Count == 0) throw new IOException("Sign in to VSCO and enter the resulting browser session cookies.");
        var (_, page) = await ReadScopedMemberPage(VscoWeb, new Uri(VscoWeb, "user/account"), jar, token, siteName: Vsco);
        if (!VscoSignOut.IsMatch(page) || ShareChallenge.IsMatch(page))
            throw new IOException("VSCO did not confirm the saved browser session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<(Uri Page, string Html, Dictionary<string, object> State)> ReadVscoPage(Uri source, CookieContainer jar, CancellationToken token)
    {
        var canonical = VscoCanonical(source);
        if (canonical == null) return default;
        var (page, html) = await ReadScopedMemberPage(VscoWeb, canonical, jar, token, siteName: Vsco);
        if (VscoCanonical(page) == null || ShareChallenge.IsMatch(html)) return default;
        return (page, html, ReadScriptObject(html, VscoState));
    }

    private static (Uri Asset, long? Size) VscoPublishedMedia(Uri page, Dictionary<string, object> data)
    {
        if (data == null) return default;
        string raw = Get(data, "playbackUrl") ?? (ArdFlag(data, "isVideo") ? Get(data, "videoUrl") : Get(data, "responsiveUrl")) ??
            Get(data, "videoUrl");
        if (string.IsNullOrWhiteSpace(raw)) return default;
        if (!raw.StartsWith("/", StringComparison.Ordinal) && raw.IndexOf("://", StringComparison.Ordinal) < 0) raw = "https://" + raw;
        return (ReadMediaLink(page, raw), Number(Map(data, "imageMeta"), "fileSize"));
    }

    private async Task<(Uri Page, Uri Asset, string Title, long? Size)> ReadVscoItem(Uri source, SavedAccount account,
        CancellationToken token, CookieContainer jar = null)
    {
        var canonical = VscoCanonical(source);
        string id = canonical == null ? "" : VscoProfilePath.Match(canonical.AbsolutePath).Groups["id"].Value;
        if (id.Length == 0 || account != null && account is not { Enabled: true, Provider: Vsco }) return default;
        jar ??= account == null ? new CookieContainer() : await OpenVscoSession(account, token);
        var (page, html, state) = await ReadVscoPage(canonical, jar, token);
        if (page == null) return default;
        var item = Map(Map(Map(Map(state, "medias"), "byId"), id), "media");
        var (asset, size) = VscoPublishedMedia(page, item);
        if (asset == null && item == null)
            asset = SMediaCandidates(page, html, true, false).OrderByDescending(x => x.Height).Select(x => x.Address).FirstOrDefault();
        var user = VscoProfilePath.Match(page.AbsolutePath).Groups["user"].Value;
        return (page, asset, user + "_" + id, size);
    }

    private async Task<Package> DiscoverVscoItem(Uri source, string destination, SavedAccount account, CancellationToken token,
        CookieContainer jar = null)
    {
        var (page, asset, title, size) = await ReadVscoItem(source, account, token, jar);
        if (asset == null) return null;
        Package package;
        if (IsPlaylist(asset)) package = await DiscoverHlsPackage(page, asset, title, destination, token, page);
        else
        {
            package = new Package { Source = page, Destination = destination, Name = title };
            string extension = FileNames.Extension(asset.AbsolutePath);
            AddEGalleryFile(package, page, title + (extension.Length == 0 ? ".jpg" : extension), size);
        }
        if (package == null) return null;
        package.Account = account;
        foreach (var file in package.Files) BindFileToAccount(file, account);
        return package;
    }

    private async Task<IReadOnlyList<Package>> DiscoverVscoProfile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var canonical = VscoCanonical(source);
        if (canonical == null || VscoProfilePath.Match(canonical.AbsolutePath).Groups["id"].Success ||
            account != null && account is not { Enabled: true, Provider: Vsco }) return null;
        var jar = account == null ? new CookieContainer() : await OpenVscoSession(account, token);
        var (page, html, state) = await ReadVscoPage(canonical, jar, token);
        if (page == null) return null;
        string username = VscoProfilePath.Match(page.AbsolutePath).Groups["user"].Value;
        var site = Map(Map(Map(Map(state, "sites"), "siteByUsername"), username), "site");
        string siteId = Get(site, "id");
        var profile = Map(Map(Map(state, "medias"), "bySiteId"), siteId ?? "");
        var entities = Map(state, "entities");
        var first = ArdObjects(profile, "medias").Select(item =>
        {
            string type = Get(item, "type") == "video" ? "video" : "image";
            return Map(Map(entities, type + "s"), Get(item, type) ?? "");
        });
        var entries = new HashSet<Uri>();
        foreach (var item in first)
        {
            var permalink = ReadMediaLink(page, Get(item, "permalink"));
            var target = VscoCanonical(permalink);
            if (target != null && VscoProfilePath.Match(target.AbsolutePath).Groups["id"].Success) entries.Add(target);
        }
        foreach (var item in SPageLinks(page, html).Select(VscoCanonical).Where(item => item != null))
            if (VscoProfilePath.Match(item.AbsolutePath).Groups["id"].Success) entries.Add(item);

        string cursor = Get(profile, "nextCursor");
        string auth = Get(Map(Map(state, "users"), "currentUser"), "tkn");
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (!string.IsNullOrWhiteSpace(siteId) && ValidPortalToken(auth) && !string.IsNullOrWhiteSpace(cursor) &&
            visited.Count < 50 && visited.Add(cursor))
        {
            var endpoint = new Uri(VscoWeb, "api/3.0/medias/profile?site_id=" + Uri.EscapeDataString(siteId) +
                "&limit=14&cursor=" + Uri.EscapeDataString(cursor));
            var (_, payload) = await ReadScopedMemberPage(VscoWeb, endpoint, jar, token, siteName: Vsco, headers: request =>
            {
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + auth);
            });
            var result = ReadProviderJsonObject(payload);
            foreach (var row in ArdObjects(result, "media"))
            {
                string type = Get(row, "type") == "video" ? "video" : "image";
                var target = VscoCanonical(ReadMediaLink(page, Get(Map(row, type), "permalink")));
                if (target != null && VscoProfilePath.Match(target.AbsolutePath).Groups["id"].Success) entries.Add(target);
            }
            cursor = Get(result, "next_cursor");
        }
        var packages = new List<Package>();
        foreach (var item in entries)
        {
            var package = await DiscoverVscoItem(item, destination, account, token, jar);
            if (package != null) packages.Add(package);
        }
        return packages.Count > 0 ? packages : null;
    }

    private async Task<HttpResponseMessage> OpenVscoItem(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (IsVscoAsset(file.Url))
            return await OpenAdditionalUFile(file, VscoWeb, file.Url, IsVscoAsset, range, token);
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account is not { Enabled: true, Provider: Vsco })
            throw new IOException("Select the saved VSCO account for this file.");
        var (page, asset, _, size) = await ReadVscoItem(file.Url, file.RequiresAccount ? account : null, token);
        if (asset == null || IsPlaylist(asset) || file.Size.HasValue && size.HasValue && file.Size != size)
            throw new IOException("VSCO did not renew the selected media file.");
        return await OpenKFileDelivery(file, asset, range, token, page);
    }
}
