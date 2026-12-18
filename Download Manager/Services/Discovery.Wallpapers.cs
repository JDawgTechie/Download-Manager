using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Wallhaven = "wallhaven.cc";
    private const string WallpapersCraft = "wallpaperscraft.com";
    private static readonly Uri WallhavenOrigin = new("https://wallhaven.cc/");
    private static readonly Regex WallhavenPage = Route(@"/w/(?<value>[a-z0-9]{6})");
    private static readonly Regex WallhavenShort = Route(@"/(?<value>[a-z0-9]{6})");
    private static readonly Regex WallhavenFull = Route(@"/full/[a-z0-9]{2}/wallhaven-(?<value>[a-z0-9]{6})\.(?:jpe?g|png|webp)");
    private static readonly Regex WallhavenThumb = Route(@"/(?:small|large)/[a-z0-9]{2}/(?<value>[a-z0-9]{6})\.(?:jpe?g|png|webp)");
    private static readonly Regex WallpaperCraftPage = Route(@"/(?:wallpaper/(?<item>[a-z0-9_-]+_[0-9]+)|download/(?<item>[a-z0-9_-]+_[0-9]+)/(?<resolution>[0-9]{2,5}x[0-9]{2,5}))");
    private static readonly Regex WallhavenSignOut = new("""\b(?:href|action)\s*=\s*["'](?:https://wallhaven\.cc)?/auth/logout/?["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string WallhavenId(Uri address)
    {
        if (IsPostVideoAddress(address, "w.wallhaven.cc")) return FilePageValue(WallhavenFull, address.AbsolutePath);
        if (IsPostVideoAddress(address, "th.wallhaven.cc")) return FilePageValue(WallhavenThumb, address.AbsolutePath);
        if (IsPostVideoAddress(address, Wallhaven)) return FilePageValue(WallhavenPage, address.AbsolutePath);
        if (IsPostVideoAddress(address, "whvn.cc")) return FilePageValue(WallhavenShort, address.AbsolutePath);
        return null;
    }

    internal static bool IsWallhavenSource(Uri address) => !string.IsNullOrEmpty(WallhavenId(address));

    private static bool IsWallpaperCraftSource(Uri address) => IsPostVideoAddress(address, WallpapersCraft) &&
        WallpaperCraftPage.IsMatch(address.AbsolutePath);

    private async Task<CookieContainer> OpenWallhavenAccount(SavedAccount account, CancellationToken token)
    {
        if (account == null) return new CookieContainer();
        if (account is not { Enabled: true, Provider: Wallhaven }) throw new IOException("Select a Wallhaven account.");
        var cookies = SCookies(account, WallhavenOrigin, Wallhaven);
        if (cookies.Count == 0)
        {
            var (page, html) = await ReadScopedMemberPage(WallhavenOrigin, new Uri(WallhavenOrigin, "login"), cookies, token, siteName: Wallhaven);
            var (endpoint, fields) = ReadRegionalForm(WallhavenOrigin, page, html, (action, _) => action.AbsolutePath == "/auth/login");
            if (endpoint == null) throw new IOException("Wallhaven sign-in requires a browser session.");
            fields["username"] = account.Name;
            fields["password"] = account.Secret();
            await ReadScopedMemberPage(WallhavenOrigin, endpoint, cookies, token, fields, Wallhaven);
        }
        var (_, profile) = await ReadScopedMemberPage(WallhavenOrigin, WallhavenOrigin, cookies, token, siteName: Wallhaven);
        if (!WallhavenSignOut.IsMatch(profile)) throw new IOException("Wallhaven did not accept the saved sign-in.");
        account.EngineStatus = "Signed in";
        return cookies;
    }

    private static bool IsWallhavenImage(Uri image, string id) => image is { Scheme: "https" } &&
        IsPostVideoAddress(image, "w.wallhaven.cc") && string.Equals(FilePageValue(WallhavenFull, image.AbsolutePath), id, StringComparison.OrdinalIgnoreCase);

    private async Task<(Uri Page, Uri Image, string Markup)> ReadWallpaper(Uri source, SavedAccount account, CancellationToken token)
    {
        string id = WallhavenId(source);
        if (!string.IsNullOrEmpty(id))
        {
            var originPage = new Uri(WallhavenOrigin, "w/" + id);
            if (IsWallhavenImage(source, id)) return (originPage, source, null);
            var (page, markup) = await ReadScopedMemberPage(WallhavenOrigin, originPage, await OpenWallhavenAccount(account, token), token, siteName: Wallhaven);
            foreach (Match match in SMediaTag.Matches(markup))
            {
                string attrs = match.Groups["value"].Value;
                if (ReadHtmlAttribute(attrs, "id") != "wallpaper" || !match.Groups["kind"].Value.Equals("img", StringComparison.OrdinalIgnoreCase)) continue;
                var image = ReadMediaLink(page, ReadHtmlAttribute(attrs, "src"));
                if (IsWallhavenImage(image, id)) return (page, image, null);
            }
            return default;
        }

        if (!IsWallpaperCraftSource(source) || account != null) return default;
        var (craftPage, html) = await ReadPublicVideoPost(JPublicAddress(source), WallpapersCraft, token);
        if (html == null || !IsWallpaperCraftSource(craftPage)) return default;
        var selection = WallpaperCraftPage.Match(craftPage.AbsolutePath);
        foreach (Match match in SMediaTag.Matches(html))
        {
            string attrs = match.Groups["value"].Value;
            if (!match.Groups["kind"].Value.Equals("img", StringComparison.OrdinalIgnoreCase) ||
                !ReadHtmlAttribute(attrs, "class").Split(' ').Contains("wallpaper__image")) continue;
            var image = ReadMediaLink(craftPage, ReadHtmlAttribute(attrs, "src"));
            if (image is not { Scheme: "https" } || !IsPostVideoAddress(image, "wallpaperscraft.com") &&
                !IsPostVideoAddress(image, "wallpaperscraft.ru") ||
                FileNames.Extension(image.AbsolutePath).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".webp")) continue;
            string resolution = selection.Groups["resolution"].Value;
            string name = Path.GetFileNameWithoutExtension(image.AbsolutePath);
            if (resolution.Length == 0 || name.EndsWith("_" + resolution, StringComparison.OrdinalIgnoreCase)) return (craftPage, image, html);
        }
        return default;
    }

    private async Task<Package> DiscoverWallpaper(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsWallhavenSource(source) && !IsWallpaperCraftSource(source) ||
            account != null && (account.Provider != Wallhaven || !IsWallhavenSource(source))) return null;
        var (page, image, html) = await ReadWallpaper(source, account, token);
        if (image == null) return null;
        var package = new Package { Source = source, Destination = destination, Account = account };
        AddWallpaperFile(package, IsWallhavenSource(source) && IsWallhavenImage(source, WallhavenId(source)) ? source : page, image, account);
        package.Name = Path.GetFileNameWithoutExtension(package.Files[0].Name);
        if (!expand || !IsWallpaperCraftSource(source)) return package;

        var requested = WallpaperCraftPage.Match(page.AbsolutePath);
        if (requested.Groups["resolution"].Success) return package;
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { package.Files[0].Name };
        var targets = AlphaEpisodeAnchors.Matches(html).Cast<Match>()
            .Select(match => ReadMediaLink(page, ReadHtmlAttribute(match.Groups["attributes"].Value, "href")))
            .Where(address => IsWallpaperCraftSource(address) && IsTakefileOrigin(page, address) &&
                WallpaperCraftPage.Match(address.AbsolutePath) is { } item &&
                item.Groups["item"].Value == requested.Groups["item"].Value && item.Groups["resolution"].Success)
            .Distinct().Take(40);
        foreach (var target in targets)
        {
            var (variantPage, variant, _) = await ReadWallpaper(target, null, token);
            if (variant != null && seenNames.Add(FileNames.Safe(Uri.UnescapeDataString(variant.Segments.Last()))))
                AddWallpaperFile(package, variantPage, variant, null);
        }
        return package;
    }

    private static void AddWallpaperFile(Package package, Uri source, Uri image, SavedAccount account)
    {
        AddEGalleryFile(package, source, Uri.UnescapeDataString(image.Segments.Last()));
        BindFileToAccount(package.Files.Last(), account);
    }

    private async Task<HttpResponseMessage> OpenWallpaper(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account is not { Enabled: true, Provider: Wallhaven })
            throw new IOException("Select the saved Wallhaven account.");
        var (page, image, _) = await ReadWallpaper(file.Url, file.RequiresAccount ? account : null, token);
        if (image == null || file.Name != FileNames.Safe(Uri.UnescapeDataString(image.Segments.Last())))
            throw new IOException("The page did not renew the selected wallpaper.");
        return await OpenKFileDelivery(file, image, range, token, page);
    }
}
