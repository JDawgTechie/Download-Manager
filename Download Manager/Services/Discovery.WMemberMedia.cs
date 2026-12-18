using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string WhatBoysWant = "whatboyswant.com";
    private const string XFreeHd = "xfreehd.com";
    private const string WorldSex = "worldsex.com";
    internal const string Whoreshub = "whoreshub.com";
    private static readonly Regex WhatBoysWantPage = Route(@"/(?:(?:babes|car|movies)/show/[0-9]+|babes/[a-z0-9_-]+/[0-9]+|videos/[a-z0-9_-]+/[a-z0-9_-]+-[0-9]+)");
    private static readonly Regex WorldSexPage = Route(@"/videos/[a-z0-9_-]+-[0-9]+(?:\.html)?");
    private static readonly Regex WhoreshubPage = Route(@"/(?:videos?/[0-9]+(?:/[^/]+)?|embed/[0-9]+)");
    private static readonly Regex WMemberSignOut = new("""\b(?:href|action)\s*=\s*["'][^"']*(?:/logout|/log-out|\?action=logout)/?["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static string WMemberProvider(Uri source)
    {
        if (IsPostVideoAddress(source, WhatBoysWant) && WhatBoysWantPage.IsMatch(source.AbsolutePath)) return WhatBoysWant;
        if (IsPostVideoAddress(source, Whoreshub) && WhoreshubPage.IsMatch(source.AbsolutePath)) return Whoreshub;
        if (IsPostVideoAddress(source, XFreeHd) && WhoreshubPage.IsMatch(source.AbsolutePath)) return XFreeHd;
        if (IsPostVideoAddress(source, WorldSex) && WorldSexPage.IsMatch(source.AbsolutePath)) return WorldSex;
        return null;
    }

    private async Task<CookieContainer> OpenWMemberAccount(SavedAccount account, CancellationToken token)
    {
        var origin = new Uri("https://" + account.Provider + "/");
        var cookies = SCookies(account, origin, account.Provider);
        if (cookies.Count == 0)
        {
            if (account.Provider == WorldSex) throw new IOException("Sign in to WorldSex in your browser and provide the saved session cookies.");
            var (page, markup) = await ReadScopedMemberPage(origin, new Uri(origin, "login/"), cookies, token, siteName: account.Provider);
            string username = account.Provider == WhatBoysWant ? "data[User][username]" : "username";
            string password = account.Provider == WhatBoysWant ? "data[User][password]" :
                account.Provider == XFreeHd && HasPublishedFormField(markup, "password") ? "password" : "pass";
            var (endpoint, fields) = ReadRegionalForm(origin, page, markup,
                (_, body) => HasPublishedFormField(body, username) && HasPublishedFormField(body, password));
            if (endpoint == null) throw new IOException($"Sign in on {account.Provider} in your browser and provide the saved session cookies.");
            fields[username] = account.Name;
            fields[password] = account.Secret();
            await ReadScopedMemberPage(origin, endpoint, cookies, token, fields, account.Provider);
        }
        string profilePath = account.Provider == WhatBoysWant ? "credits" : account.Provider is WorldSex or XFreeHd ? "" : "my/";
        var (profile, html) = await ReadScopedMemberPage(origin, new Uri(origin, profilePath), cookies, token, siteName: account.Provider);
        if (profile.AbsolutePath.TrimEnd('/') != ("/" + profilePath).TrimEnd('/') ||
            !WMemberSignOut.IsMatch(html) && !MemberLogoutLink.IsMatch(html))
            throw new IOException($"{account.Provider} did not accept the saved member session.");
        account.EngineStatus = ShareAccountStatus(html);
        return cookies;
    }

    private async Task<(Uri Page, Uri Asset, string Title)> ReadWMemberMedia(Uri source, string provider, SavedAccount account, CancellationToken token)
    {
        var origin = new Uri("https://" + provider + "/");
        var cookies = account == null ? new CookieContainer() : await OpenWMemberAccount(account, token);
        var (page, markup) = await ReadScopedMemberPage(origin, new Uri(origin, source.PathAndQuery), cookies, token, siteName: provider);
        if (WMemberProvider(page) != provider || ShareChallenge.IsMatch(markup)) return default;
        bool picture = provider == WhatBoysWant && (page.AbsolutePath.StartsWith("/babes/", StringComparison.OrdinalIgnoreCase) ||
            page.AbsolutePath.StartsWith("/car/", StringComparison.OrdinalIgnoreCase));
        var asset = SMediaCandidates(page, markup, picture, false).Where(item =>
            !picture || FileNames.Extension(item.Address.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp")
            .OrderByDescending(item => item.Height).Select(item => item.Address).FirstOrDefault();
        return asset == null ? default : (page, asset, EGalleryTitle(page, markup));
    }

    private async Task<Package> DiscoverWMemberMedia(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string provider = WMemberProvider(source);
        if (provider == null || account != null && (!account.Enabled || account.Provider != provider)) return null;
        var (page, asset, title) = await ReadWMemberMedia(source, provider, account, token);
        if (asset == null) return null;
        if (IsPlaylist(asset))
        {
            var stream = await DiscoverHlsPackage(page, asset, title, destination, token, page);
            if (stream == null) return null;
            stream.Account = account;
            foreach (var file in stream.Files) BindFileToAccount(file, account);
            return stream;
        }
        string extension = FileNames.Extension(asset.AbsolutePath);
        var package = new Package { Source = page, Name = FileNames.Safe(title), Destination = destination, Account = account };
        AddEGalleryFile(package, page, title.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? title : title + extension);
        var fileItem = package.Files.Last();
        BindFileToAccount(fileItem, account);
        if (provider == Whoreshub) fileItem.HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumChunks: 2, MaximumActiveFiles: 5);
        return package;
    }

    private async Task<(Uri Page, Uri Asset)> RenewWMemberMedia(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        string provider = WMemberProvider(file.Url);
        if (file.FileAccount?.Matches(account) == false ||
            file.RequiresAccount && (account is not { Enabled: true } || account.Provider != provider))
            throw new IOException($"Select the saved {provider} account for this file.");
        var (page, asset, _) = await ReadWMemberMedia(file.Url, provider, file.RequiresAccount ? account : null, token);
        if (asset == null || (file.Hls != null) != IsPlaylist(asset) || file.Hls == null &&
            !string.Equals(FileNames.Extension(file.Name), FileNames.Extension(asset.AbsolutePath), StringComparison.OrdinalIgnoreCase))
            throw new IOException($"{provider} did not renew the selected media format.");
        return (page, asset);
    }

    private async Task<HttpResponseMessage> OpenWMemberMedia(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var (page, asset) = await RenewWMemberMedia(file, account, token);
        return await OpenKFileDelivery(file, asset, range, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedWMemberMedia(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount &&
            (account is not { Enabled: true } || account.Provider != file.EngineHost) ||
            file.Dash != null || file.Hds != null) return null;
        var page = WMemberProvider(file.Url) == file.EngineHost ? file.Url : WMemberProvider(source) == file.EngineHost ? source : null;
        if (page == null) return null;
        var package = await DiscoverWMemberMedia(page, destination, account, token);
        if (file.Hls != null || file.Size is not > 0 && package?.Files.Any(item => item.Hls != null) == true)
            return MatchQueuedHlsVariant(file, package);
        var current = package?.Files.SingleOrDefault(item => !item.HasSegmentedMedia);
        if (current == null) return null;
        if (page == file.Url && string.Equals(current.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
            RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file)) is { } restored)
        {
            restored.RelativeFolder = file.RelativeFolder;
            return restored;
        }
        return await ProbeQueuedFile(file, current, (item, range, cancel) => OpenWMemberMedia(item, account, range, cancel), token,
            page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
    }
}
