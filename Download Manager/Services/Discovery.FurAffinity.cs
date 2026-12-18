using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string FurAffinity = "furaffinity.net";
    private static readonly Uri FurAffinityOrigin = new("https://www.furaffinity.net/");
    private static readonly Regex FurAffinityPost = new(@"\A/(?:view|full)/(?<id>[0-9]{1,20})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FurAffinityGallery = new(@"\A/(?:gallery|scraps|user)/[a-z0-9_.~-]{1,150}(?:/folder/[0-9]+(?:/[^/]+)?|/[0-9]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FurAffinitySubmissionData = new("""\bid\s*=\s*["']js-submissionData["'][^>]*>\s*(?<value>\{.*?\})\s*</script>""", RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<CookieContainer> OpenFurAffinityAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: FurAffinity }) throw new IOException("Select an enabled Fur Affinity account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the signed-in Fur Affinity browser cookies.");
        var jar = new CookieContainer();
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, FurAffinityOrigin, secret, FurAffinity);
        else
        {
            var (page, html) = await ReadScopedMemberPage(FurAffinityOrigin, new Uri(FurAffinityOrigin, "login"), jar, token, siteName: FurAffinity);
            var (action, fields) = ReadRegionalForm(FurAffinityOrigin, page, html, (uri, form) =>
                uri.AbsolutePath == "/login" && form.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0);
            if (action == null) throw new IOException("Complete Fur Affinity sign-in in your browser and enter the session cookies.");
            fields["name"] = account.Name;
            fields["pass"] = secret;
            await ReadScopedMemberPage(FurAffinityOrigin, action, jar, token, fields, FurAffinity);
        }
        var (_, profile) = await ReadScopedMemberPage(FurAffinityOrigin, FurAffinityOrigin, jar, token, siteName: FurAffinity);
        if (profile.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("Fur Affinity did not confirm the saved session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private static bool FurAffinityAsset(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (IsHost(address, FurAffinity) || IsHost(address, "facdn.net"));

    private static Uri FindFurAffinityMedia(Uri page, string html)
    {
        foreach (Match match in AlphaEpisodeAnchors.Matches(html))
        {
            string attributes = match.Groups["attributes"].Value;
            string label = AlphaMarkupTags.Replace(match.Groups["label"].Value, "").Trim();
            if (!label.Equals("Download", StringComparison.OrdinalIgnoreCase) &&
                ReadHtmlAttribute(attributes, "download").Length == 0 &&
                ReadHtmlAttribute(attributes, "class").IndexOf("fullsize", StringComparison.OrdinalIgnoreCase) < 0) continue;
            if (TryAsset(ReadHtmlAttribute(attributes, "href"), out var full)) return full;
        }
        foreach (Match element in FlickrTags.Matches(html).Cast<Match>().Concat(FPublishedTags.Matches(html).Cast<Match>()))
        {
            string attrs = element.Groups["attrs"].Value;
            string source = ReadHtmlAttribute(attrs, "data-fullview-src");
            if (source.Length == 0 && ReadHtmlAttribute(attrs, "property") is "og:image" or "og:video")
                source = ReadHtmlAttribute(attrs, "content");
            if (source.Length == 0 && ReadHtmlAttribute(attrs, "id") == "submissionImg") source = ReadHtmlAttribute(attrs, "src");
            if (TryAsset(source, out var target)) return target;
        }
        return null;

        bool TryAsset(string raw, out Uri destination)
        {
            destination = null;
            return !string.IsNullOrWhiteSpace(raw) && Uri.TryCreate(page, WebUtility.HtmlDecode(raw), out destination) &&
                FurAffinityAsset(destination) &&
                (IsHost(destination, "facdn.net") || destination.AbsolutePath.StartsWith("/download/", StringComparison.Ordinal));
        }
    }

    private async Task<Package> DiscoverFurAffinity(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, FurAffinity) || account != null && (account.Provider != FurAffinity || !account.Enabled)) return null;
        var single = FurAffinityPost.Match(source.AbsolutePath);
        if (!single.Success && (!expand || !FurAffinityGallery.IsMatch(source.AbsolutePath))) return null;
        var start = new Uri(FurAffinityOrigin, source.PathAndQuery);
        var jar = account == null ? new CookieContainer() : await OpenFurAffinityAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(FurAffinityOrigin, start, jar, token, siteName: FurAffinity);
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html), Account = account };
        if (single.Success)
        {
            AddPost(page, html);
            return package.Files.Count == 0 ? null : package;
        }
        var visited = new HashSet<Uri>();
        var posts = new HashSet<string>(StringComparer.Ordinal);
        for (int step = 0; step < 100 && visited.Add(page); step++)
        {
            Uri next = null;
            var targets = new HashSet<Uri>();
            foreach (Match item in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = item.Groups["attributes"].Value;
                var address = PublicPostMediaLink(page, ReadHtmlAttribute(attrs, "href"), FurAffinity);
                if (address == null || !IsTakefileOrigin(FurAffinityOrigin, address)) continue;
                if (FurAffinityPost.IsMatch(address.AbsolutePath)) targets.Add(address);
                else if (FurAffinityGallery.IsMatch(address.AbsolutePath) && !visited.Contains(address) &&
                    (ReadHtmlAttribute(attrs, "rel") == "next" || AlphaMarkupTags.Replace(item.Groups["label"].Value, "").Trim().Equals("Next", StringComparison.OrdinalIgnoreCase)))
                    next = address;
            }
            string data = FurAffinitySubmissionData.Match(html).Groups["value"].Value;
            if (data.Length > 0)
                foreach (string id in Parse(data).Keys)
                    if (long.TryParse(id, out _)) targets.Add(new Uri(FurAffinityOrigin, "view/" + id + "/"));
            foreach (var address in targets)
            {
                string id = FurAffinityPost.Match(address.AbsolutePath).Groups["id"].Value;
                if (posts.Count >= 3000 || !posts.Add(id)) continue;
                var (entry, markup) = await ReadScopedMemberPage(FurAffinityOrigin, address, jar, token, siteName: FurAffinity);
                AddPost(entry, markup);
            }
            if (next == null) break;
            (page, html) = await ReadScopedMemberPage(FurAffinityOrigin, next, jar, token, siteName: FurAffinity);
        }
        return package.Files.Count == 0 ? null : package;

        void AddPost(Uri address, string markup)
        {
            var media = FindFurAffinityMedia(address, markup);
            if (media == null) return;
            string title = EGalleryTitle(address, markup);
            string extension = FileNames.Extension(media.AbsolutePath);
            if (extension.Length > 0 && !title.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) title += extension;
            AddEGalleryFile(package, address, title);
            var file = package.Files[package.Files.Count - 1];
            file.FFilePage = new PublishedFilePage(FurAffinity, address, account?.Name, null);
            file.RequiresAccount = account != null;
            file.HttpPolicy = new SavedHttpPolicy(true, true, 250);
        }
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveFurAffinity(PublishedFilePage saved, SavedAccount account, CancellationToken token)
    {
        if (!IsTakefileOrigin(FurAffinityOrigin, saved.Page) || !FurAffinityPost.IsMatch(saved.Page.AbsolutePath)) return default;
        var jar = account == null ? new CookieContainer() : await OpenFurAffinityAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(FurAffinityOrigin, saved.Page, jar, token, siteName: FurAffinity);
        return (FindFurAffinityMedia(page, html), jar);
    }
}
