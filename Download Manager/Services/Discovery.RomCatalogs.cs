using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string RomHustler = "romhustler.org";
    private const string Romulation = "romulation.org";
    private const string RomGames = "romsgames.net";
    private static readonly Regex RomHustlerPage = Route(@"/rom/[^/]+/[^/]+(?:/[^/]+)?");
    private static readonly Regex RomulationPage = Route(@"/rom/[^/]+/[^/]+");
    private static readonly Regex RomGamesPage = Route(@"/(?:download/)?(?<value>[a-z0-9]+(?:-[a-z0-9]+)+)");
    private static readonly Regex RomPartsPath = Route(@"/roms/(?:file|download|newdownload)(?:/[^/]+){2,6}");
    private static readonly Regex RomParts = new(@"\A#part-(?<value>[0-9]+)\z", RegexOptions.CultureInvariant);
    private static readonly Regex RomGamesId = new("""\b(?:dlid|data-media-id)\s*=\s*["'](?<value>[0-9]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RomPublishedFile = new(
        """["'](?<value>https?://[^"']+/files/[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RomPublishedWait = new("""\bstart\s*=\s*["'](?<value>[0-9]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private sealed record RomItem(Uri Address, string Name, Uri Referrer);
    private sealed record RomList(Uri Page, string Title, CookieContainer Cookies, List<RomItem> Items);

    private static string RomProvider(Uri source)
    {
        if ((IsPostVideoAddress(source, RomHustler) || IsPostVideoAddress(source, "romhustler.net")) && RomHustlerPage.IsMatch(source.AbsolutePath)) return RomHustler;
        if ((IsPostVideoAddress(source, Romulation) || IsPostVideoAddress(source, "romulation.net")) && RomulationPage.IsMatch(source.AbsolutePath)) return Romulation;
        return IsPostVideoAddress(source, RomGames) && RomGamesPage.IsMatch(source.AbsolutePath) ? RomGames : null;
    }

    internal static bool IsRomAccountSource(Uri source, string provider) =>
        (provider is RomHustler or Romulation) && RomProvider(source) == provider;

    private static Uri RomOrigin(string provider) => new("https://www." + provider + "/");

    private async Task<CookieContainer> OpenRomAccount(SavedAccount account, Uri origin, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account == null) return jar;
        string secret = PremiumPassword(account);
        if (ReadSiteCookieHeader(secret, account.Provider, origin.Host) is { } cookie)
            ImportTakefileSession(jar, origin, cookie, account.Provider);
        else
        {
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "user/login"), jar, token, siteName: account.Provider);
            var (endpoint, fields) = ReadRegionalForm(origin, page, html, (_, form) =>
                HasPublishedFormField(form, "login") && HasPublishedFormField(form, "password"));
            if (endpoint == null) throw new IOException($"{account.Provider} did not publish its login form.");
            fields["login"] = account.Name;
            fields["password"] = secret;
            fields["remember"] = "1";
            await ReadScopedMemberPage(origin, endpoint, jar, token, fields, account.Provider);
        }
        var (_, profile) = await ReadScopedMemberPage(origin, new Uri(origin, "user"), jar, token, siteName: account.Provider);
        if (profile.IndexOf("/user/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException($"{account.Provider} did not authorize the saved account.");
        account.EngineStatus = profile.IndexOf("Premium status: active", StringComparison.OrdinalIgnoreCase) >= 0
            ? "Signed in (Premium)" : "Signed in";
        return jar;
    }

    private async Task CheckRomAccount(SavedAccount account, CancellationToken token) =>
        await OpenRomAccount(account, RomOrigin(account.Provider), token);

    private async Task<RomList> ReadRomCatalog(Uri source, string provider, SavedAccount account, CancellationToken token)
    {
        var origin = RomOrigin(provider);
        var jar = await OpenRomAccount(account, origin, token);
        var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, source.PathAndQuery), jar, token, siteName: provider);
        var result = new RomList(page, EGalleryTitle(page, html), jar, new List<RomItem>());
        var seen = new HashSet<Uri>();
        if (provider == RomGames)
        {
            string id = FilePageValue(RomGamesId, html);
            var (action, fields) = ReadRegionalForm(origin, page, html, (_, form) =>
                HasPublishedFormField(form, "mediaId") || form.IndexOf("download", StringComparison.OrdinalIgnoreCase) >= 0);
            if (action != null && id.Length > 0)
            {
                fields["mediaId"] = id;
                if (action.AbsolutePath.EndsWith("/", StringComparison.Ordinal) && string.IsNullOrEmpty(action.Query))
                    action = new UriBuilder(action) { Query = "download" }.Uri;
                var (_, body) = await ReadScopedMemberPage(origin, action, jar, token, fields, provider,
                    request => request.Headers.Accept.ParseAdd("application/json"));
                Add(page, Get(ReadProviderJsonObject(body), "downloadUrl"), "");
            }
            return result;
        }
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string href = ReadHtmlAttribute(link.Groups["attributes"].Value, "href");
            var part = ReadMediaLink(page, href);
            if (!IsTakefileOrigin(origin, part) || !RomPartsPath.IsMatch(part.AbsolutePath) || !seen.Add(part)) continue;
            var (overview, markup) = await ReadScopedMemberPage(origin, part, jar, token, siteName: provider);
            if (markup.IndexOf("game is restricted", StringComparison.OrdinalIgnoreCase) >= 0 ||
                markup.IndexOf("guest download limit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                markup.IndexOf("file too big for guests", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new IOException($"{provider} reports that the download is unavailable for this account.");
            if (int.TryParse(FilePageValue(RomPublishedWait, markup), out int seconds) && seconds > 0)
            {
                if (seconds > 120) throw new IOException($"{provider} is applying a download waiting period. Try again later.");
                await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            }
            foreach (Match file in AlphaEpisodeAnchors.Matches(markup))
            {
                string raw = ReadHtmlAttribute(file.Groups["attributes"].Value, "href");
                var media = ReadMediaLink(overview, raw);
                if (media == null || !media.AbsolutePath.StartsWith("/files/", StringComparison.Ordinal)) continue;
                string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(file.Groups["label"].Value, "")).Trim();
                Add(overview, raw, label.Split(new[] { " - (" }, StringSplitOptions.None)[0]);
            }
            foreach (Match file in RomPublishedFile.Matches(markup)) Add(overview, file.Groups["value"].Value, "");
        }
        return result;

        void Add(Uri parent, string raw, string name)
        {
            var address = ReadMediaLink(parent, raw);
            if (!IsPublishedFileDelivery(address) || !seen.Add(address)) return;
            if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(address.Segments.Last());
            if (FileNames.Extension(name).Length == 0)
            {
                string extension = FileNames.Extension(address.AbsolutePath);
                name += extension.Length > 0 ? extension : ".zip";
            }
            result.Items.Add(new(address, FileNames.Safe(name), parent));
        }
    }

    private async Task<Package> DiscoverRomCatalog(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string provider = RomProvider(source);
        if (provider == null || account != null && (!account.Enabled || !IsRomAccountSource(source, account.Provider))) return null;
        var catalog = await ReadRomCatalog(source, provider, account, token);
        var package = new Package { Source = catalog.Page, Destination = destination, Name = catalog.Title, Account = account };
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        for (int index = 0; index < catalog.Items.Count; index++)
        {
            AddEGalleryFile(package, new UriBuilder(catalog.Page) { Fragment = "part-" + index.ToString(CultureInfo.InvariantCulture) }.Uri,
                catalog.Items[index].Name);
            var file = package.Files.Last();
            BindFileToAccount(file, account);
            file.HttpPolicy = new SavedHttpPolicy(true, premium || provider == RomGames, 0,
                MaximumActiveFiles: provider == Romulation && !premium ? 1 : 0,
                MaximumChunks: provider == RomHustler ? premium ? 10 : 1 : premium || provider == RomGames ? 0 : 1);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<DownloadFile> ResolveQueuedRomCatalog(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        string provider = saved.EngineHost switch
        {
            "romhustlercrawler" => RomHustler,
            "romsgamesnet" => RomGames,
            _ => saved.EngineHost
        };
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != provider ||
            saved.HasSegmentedMedia) return null;
        bool IsPage(Uri address) => RomProvider(address) == provider;
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverRomCatalog(page, destination, account, token);
        var items = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (!RomParts.IsMatch(page.Fragment) || page.Fragment == file.Url.Fragment)).Take(2).ToArray();
        if (items?.Length != 1) return null;
        return await ProbeQueuedFile(saved, items[0],
            (file, range, cancel) => OpenRomCatalog(file, provider, account, range, cancel), token,
            !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenRomCatalog(DownloadFile file, string provider, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && (account is not { Enabled: true } || account.Provider != provider))
            throw new IOException("Select the saved account for this download.");
        var matches = await ReadRomCatalog(file.Url, provider, file.RequiresAccount ? account : null, token);
        if (!int.TryParse(FilePageValue(RomParts, file.Url.Fragment), out int selection) ||
            selection < 0 || selection >= matches.Items.Count || matches.Items[selection].Name != file.Name)
            throw new IOException("The library did not renew the selected file.");
        var item = matches.Items[selection];
        var origin = RomOrigin(provider);
        return await OpenKFileDelivery(file, item.Address, (request, address) =>
        {
            if (IsTakefileOrigin(origin, address))
            {
                string cookie = matches.Cookies.GetCookieHeader(address);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range(request, address);
        }, token, item.Referrer);
    }
}
