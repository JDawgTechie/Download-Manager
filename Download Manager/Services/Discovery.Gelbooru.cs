using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Gelbooru = "gelbooru.com";
    private static readonly Uri GelbooruOrigin = new("https://gelbooru.com/");
    private static readonly Regex GelbooruId = new(@"\A[0-9]{1,18}\z");
    private static readonly Regex GelbooruPostId = new("""\bid\s*=\s*["'][ps](?<id>[0-9]{1,18})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GelbooruSource = new("""<(?:img|source|video)\b(?<attrs>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<CookieContainer> OpenGelbooruAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Gelbooru }) throw new IOException("Select an enabled Gelbooru account.");
        string secret = account.Secret();
        if (!IsAbbyWintersCookie(secret) && secret?.TrimStart().StartsWith("[", StringComparison.Ordinal) != true)
            throw new IOException("Sign in on Gelbooru and enter your browser session cookies.");
        var jar = new CookieContainer();
        ImportTakefileSession(jar, GelbooruOrigin, secret, Gelbooru);
        var (_, html) = await ReadScopedMemberPage(GelbooruOrigin, new Uri(GelbooruOrigin, "index.php?page=account&s=options"), jar, token, siteName: Gelbooru);
        if (!MemberLogoutLink.IsMatch(html) && html.IndexOf("s=logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("Gelbooru did not confirm the saved session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverGelbooru(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Gelbooru) || source.AbsolutePath != "/index.php" ||
            account != null && (!account.Enabled || account.Provider != Gelbooru)) return null;
        var query = System.Web.HttpUtility.ParseQueryString(source.Query);
        string id = query["id"];
        bool listing = expand && query["s"] == "list" && !string.IsNullOrWhiteSpace(query["tags"]);
        if (query["page"] != "post" || !listing && (query["s"] != "view" || !GelbooruId.IsMatch(id ?? ""))) return null;
        var jar = account == null ? new CookieContainer() : await OpenGelbooruAccount(account, token);
        var package = new Package { Source = source, Destination = destination, Name = listing ? FileNames.Safe(query["tags"]) : id, Account = account };
        if (!listing)
        {
            var page = GelbooruPostPage(id);
            var (_, markup) = await ReadScopedMemberPage(GelbooruOrigin, page, jar, token, siteName: Gelbooru);
            Uri media = ReadGelbooruMedia(page, markup);
            if (media == null) return null;
            string name = EGalleryTitle(page, markup);
            int suffix = name.IndexOf(" - Image View", StringComparison.OrdinalIgnoreCase);
            if (suffix >= 0) name = name.Substring(0, suffix);
            string extension = FileNames.Extension(media.AbsolutePath);
            if (extension.Length > 0 && !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name += extension;
            package.Name = FileNames.Safe(name);
            AddPost(id, name);
            return package;
        }

        var seen = new HashSet<string>();
        var visited = new HashSet<Uri>();
        Uri next = new(GelbooruOrigin, source.PathAndQuery);
        for (int index = 0; index < 100 && next != null && visited.Add(next); index++)
        {
            var (page, markup) = await ReadScopedMemberPage(GelbooruOrigin, next, jar, token, siteName: Gelbooru);
            next = null;
            foreach (Match match in GelbooruPostId.Matches(markup))
                RegisterPost(match.Groups["id"].Value);
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(markup))
            {
                string attributes = anchor.Groups["attributes"].Value;
                if (!Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href")), out var address) ||
                    !IsTakefileOrigin(GelbooruOrigin, address) || address.AbsolutePath != "/index.php") continue;
                var parameters = System.Web.HttpUtility.ParseQueryString(address.Query);
                if (parameters["page"] != "post") continue;
                if (parameters["s"] == "view") RegisterPost(parameters["id"]);
                if (parameters["s"] == "list" && parameters["tags"] == query["tags"] && !visited.Contains(address) &&
                    (ReadHtmlAttribute(attributes, "rel") == "next" || ReadHtmlAttribute(attributes, "alt").Equals("next", StringComparison.OrdinalIgnoreCase) ||
                     WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim() is "Next" or "›" or ">"))
                    next = address;
            }
        }
        return package.Files.Count == 0 ? null : package;

        void RegisterPost(string postId)
        {
            if (GelbooruId.IsMatch(postId ?? "") && seen.Add(postId)) AddPost(postId, postId);
        }

        void AddPost(string postId, string name)
        {
            var address = GelbooruPostPage(postId);
            AddEGalleryFile(package, address, name);
            var file = package.Files.Last();
            file.FFilePage = new PublishedFilePage(Gelbooru, address, account?.Name, null);
            file.RequiresAccount = account != null;
            file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
        }
    }

    private static bool IsGelbooruViewingPage(Uri address)
    {
        if (!IsPostVideoAddress(address, Gelbooru) || address.AbsolutePath != "/index.php") return false;
        var query = System.Web.HttpUtility.ParseQueryString(address.Query);
        return query["page"] == "post" && query["s"] == "view" && GelbooruId.IsMatch(query["id"] ?? "");
    }

    private static Uri GelbooruPostPage(string id) => new(GelbooruOrigin, "index.php?page=post&s=view&id=" + id);

    private static Uri ReadGelbooruMedia(Uri page, string markup)
    {
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(markup))
        {
            string label = AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "").Trim();
            if (!label.Equals("Original image", StringComparison.OrdinalIgnoreCase) && !label.Equals("Original video", StringComparison.OrdinalIgnoreCase)) continue;
            var original = ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (original != null && IsHost(original, Gelbooru)) return original;
        }
        foreach (Match tag in GelbooruSource.Matches(markup))
        {
            string attrs = tag.Groups["attrs"].Value;
            if (tag.Value.StartsWith("<img", StringComparison.OrdinalIgnoreCase) && ReadHtmlAttribute(attrs, "id") != "image") continue;
            var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "src"));
            if (address != null && IsHost(address, Gelbooru) && !address.AbsolutePath.StartsWith("/thumbnails/", StringComparison.OrdinalIgnoreCase))
                return address;
        }
        return null;
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveGelbooru(PublishedFilePage saved, SavedAccount account, CancellationToken token)
    {
        if (!IsTakefileOrigin(GelbooruOrigin, saved.Page) || saved.Page.AbsolutePath != "/index.php") return default;
        var jar = account == null ? new CookieContainer() : await OpenGelbooruAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(GelbooruOrigin, saved.Page, jar, token, siteName: Gelbooru);
        return (ReadGelbooruMedia(page, html), jar);
    }
}
