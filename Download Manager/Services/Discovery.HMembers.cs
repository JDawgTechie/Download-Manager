using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Foundry = "hentai-foundry.com";
    internal const string Hypnotube = "hypnotube.com";
    internal const string Shesfreaky = "shesfreaky.com";
    private static readonly Regex FoundryWork = new(@"\A/(?:pictures/user/[a-z0-9_-]+/[0-9]+(?:/[a-z0-9_-]+)?|stories/user/[a-z0-9_-]+/[0-9]+/[a-z0-9_-]+\.pdf)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FoundryGallery = new(@"\A/(?:pictures/user/[a-z0-9_-]+(?:/scraps)?(?:/[0-9]+)?|user/[a-z0-9_-]+/(?:profile|faves/pictures))/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FoundryPicture = new("""["'](?<value>(?:https:)?//pictures\.hentai-foundry\.com/[^"'<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HypnotubeVideo = new(@"\A/(?:embed/(?<id>[0-9]+)|video/[a-z0-9-]*-(?<id>[0-9]+)\.html)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HypnotubeQuality = new("""\bsizes\s*=\s*["'](?<value>[0-9]{2,5})""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsHypnotube(Uri address) =>
        (IsPostVideoAddress(address, Hypnotube) || IsPostVideoAddress(address, Shesfreaky)) && HypnotubeVideo.IsMatch(address.AbsolutePath);

    internal static bool IsHypnotubeAccountFor(Uri source, string provider) => (provider is Hypnotube or Shesfreaky) &&
        IsHypnotube(source) && IsPostVideoAddress(source, provider);

    private static Uri FoundryPage(Uri source)
    {
        var query = System.Web.HttpUtility.ParseQueryString(source.Query);
        query["enterAgree"] = "1";
        query["size"] = "0";
        return new UriBuilder(source) { Host = "www." + Foundry, Scheme = "https", Port = -1, Query = query.ToString(), Fragment = "" }.Uri;
    }

    private async Task<CookieContainer> OpenHMember(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Foundry or Hypnotube or Shesfreaky })
            throw new IOException("Select an enabled account for this site.");
        var jar = new CookieContainer();
        string site = account.Provider;
        var origin = new Uri("https://www." + site + "/");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter an account password or session cookies.");
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, origin, secret, site);
        else
        {
            var login = new Uri(origin, site == Foundry ? "site/login?enterAgree=1&size=0" : "login");
            var (page, html) = await ReadScopedMemberPage(origin, login, jar, token, siteName: site);
            var (action, fields) = ReadRegionalForm(origin, page, html, (_, form) =>
                form.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0);
            if (action == null) throw new IOException($"Sign in to {site} in your browser and enter the session cookies.");
            if (site == Foundry)
            {
                fields["LoginForm[username]"] = account.Name;
                fields["LoginForm[password]"] = secret;
                fields["LoginForm[rememberMe]"] = "1";
            }
            else
            {
                bool alternate = html.IndexOf("ahd_username", StringComparison.OrdinalIgnoreCase) >= 0;
                fields[alternate ? "ahd_username" : "name"] = account.Name;
                fields[alternate ? "ahd_password" : "password"] = secret;
            }
            await ReadScopedMemberPage(origin, action, jar, token, fields, site);
        }
        var (_, profile) = await ReadScopedMemberPage(origin, origin, jar, token, siteName: site);
        if (profile.IndexOf(site == Foundry ? "/site/logout" : "/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException($"{site} did not accept the saved account.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverFoundry(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Foundry) || account != null && account.Provider != Foundry) return null;
        var start = FoundryPage(source);
        bool single = FoundryWork.IsMatch(start.AbsolutePath);
        if (!single && (!expand || !FoundryGallery.IsMatch(start.AbsolutePath))) return null;
        var jar = account == null ? new CookieContainer() : await OpenHMember(account, token);
        var (page, html) = await ReadScopedMemberPage(start, start, jar, token, siteName: Foundry);
        string title = EGalleryTitle(page, html);
        var result = new Package { Source = source, Destination = destination, Name = title, Account = account };
        if (single) AddWork(start, page.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? ".pdf" : ".jpg", title);
        else
        {
            var seen = new HashSet<Uri>();
            var pages = new HashSet<Uri> { page };
            for (int index = 0; index < 100; index++)
            {
                Uri next = null;
                foreach (Match tag in AlphaEpisodeAnchors.Matches(html))
                {
                    string attrs = tag.Groups["attributes"].Value;
                    var link = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                    if (!IsPostVideoAddress(link, Foundry)) continue;
                    if (FoundryWork.IsMatch(link.AbsolutePath) && seen.Add(link))
                        AddWork(FoundryPage(link), link.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? ".pdf" : ".jpg",
                            ReadHtmlAttribute(attrs, "title"));
                    else if (next == null && link.AbsolutePath == start.AbsolutePath &&
                        (ReadHtmlAttribute(attrs, "rel").Equals("next", StringComparison.OrdinalIgnoreCase) ||
                         AlphaMarkupTags.Replace(tag.Groups["label"].Value, "").Trim().Equals("Next", StringComparison.OrdinalIgnoreCase)))
                        next = FoundryPage(link);
                }
                if (next == null || !pages.Add(next)) break;
                (page, html) = await ReadScopedMemberPage(start, next, jar, token, siteName: Foundry);
            }
        }
        return result.Files.Count > 0 ? result : null;

        void AddWork(Uri link, string extension, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(link.Segments.Last().Trim('/'));
            if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name += extension;
            AddEGalleryFile(result, link, name);
            var entry = result.Files.Last();
            entry.FFilePage = new PublishedFilePage(Foundry, link, account?.Name, null);
            entry.RequiresAccount = account != null;
        }
    }

    private async Task<Uri> ResolveFoundry(Uri source, CookieContainer jar, CancellationToken token)
    {
        if (!FoundryWork.IsMatch(source.AbsolutePath)) return null;
        if (source.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return FoundryPage(source);
        var (page, html) = await ReadScopedMemberPage(source, FoundryPage(source), jar, token, siteName: Foundry);
        var image = ReadMediaLink(page, FilePageValue(FoundryPicture, html));
        return image?.Host == "pictures.hentai-foundry.com" ? image : null;
    }

    private async Task<(Uri Page, string Title, Uri Media)> ReadHypnotube(Uri source, CookieContainer jar, CancellationToken token)
    {
        var match = HypnotubeVideo.Match(source.AbsolutePath);
        if (!match.Success) return default;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (start.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase))
            start = new Uri(start, "/video/-" + match.Groups["id"].Value + ".html");
        var (page, html) = await ReadScopedMemberPage(start, start, jar, token, siteName: Hypnotube);
        var selected = PostMediaTags.Matches(html).Cast<Match>().Where(tag => tag.Groups["tag"].Value.Equals("source", StringComparison.OrdinalIgnoreCase))
            .Select(tag => (Address: ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attributes"].Value, "src")),
                Size: int.TryParse(FilePageValue(HypnotubeQuality, tag.Groups["attributes"].Value), out int size) ? size : 0))
            .Where(item => item.Address != null && FileNames.Extension(item.Address.AbsolutePath).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(item => item.Size).Select(item => item.Address).FirstOrDefault();
        return (page, EGalleryTitle(page, html), selected);
    }

    private async Task<Package> DiscoverHypnotube(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsHypnotube(source) || account != null && !IsHypnotubeAccountFor(source, account.Provider)) return null;
        var jar = account == null ? new CookieContainer() : await OpenHMember(account, token);
        var watch = account != null ? new UriBuilder(source) { Scheme = "https", Host = "www." + account.Provider, Port = -1 }.Uri : source;
        var (page, title, media) = await ReadHypnotube(watch, jar, token);
        if (media == null) return null;
        string site = IsHost(page, Hypnotube) ? Hypnotube : Shesfreaky;
        var package = new Package { Source = source, Destination = destination, Name = title, Account = account };
        AddEGalleryFile(package, page, title.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? title : title + ".mp4");
        var file = package.Files[0];
        file.FFilePage = new PublishedFilePage(site, page, account?.Name, null);
        file.RequiresAccount = account != null;
        file.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        return package;
    }
}
