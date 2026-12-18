using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string F95Zone = "f95zone.to";
    private static readonly Uri F95Origin = new("https://f95zone.to/");
    private static readonly Regex F95Thread = new(@"\A/threads/(?:[^/]+\.)?[0-9]{1,18}(?:/(?:page|post)-[0-9]{1,18})?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex F95Post = new(@"\A/posts/(?<id>[0-9]{1,18})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex F95PostReference = new(@"(?:\A#post-|/post-)(?<id>[0-9]{1,18})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex F95Article = new(@"<article\b(?<attributes>[^>]*)>(?<body>.*?)</article\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static bool IsF95Masked(Uri address) => IsPostVideoAddress(address, F95Zone) &&
        address.AbsolutePath.StartsWith("/masked/", StringComparison.Ordinal) && address.AbsolutePath.Length > 8;

    private async Task<CookieContainer> OpenF95Account(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: F95Zone }) throw new IOException("Select an enabled F95Zone account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the F95Zone password or saved session cookies.");
        var jar = new CookieContainer();
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, F95Origin, secret, F95Zone);
        else
        {
            var (login, html) = await ReadScopedMemberPage(F95Origin, new Uri(F95Origin, "login/"), jar, token, siteName: "F95Zone");
            if (ShareChallenge.IsMatch(html)) throw new IOException("Complete F95Zone sign-in in your browser and enter the session cookies.");
            var (submit, fields) = TakefileLoginForm(F95Origin, login, html, account.Name, secret, exactLoginPath: "/login/login");
            if (submit == null) throw new IOException("F95Zone did not publish a supported sign-in form.");
            fields["remember"] = "1";
            var (result, _) = await ReadScopedMemberPage(F95Origin, submit, jar, token, fields, "F95Zone");
            if (result.AbsolutePath.StartsWith("/login/two-step", StringComparison.Ordinal))
                throw new IOException("Complete F95Zone two-factor sign-in in your browser and enter the session cookies.");
        }
        var (_, profile) = await ReadScopedMemberPage(F95Origin, F95Origin, jar, token, siteName: "F95Zone");
        if (!MemberLogoutLink.IsMatch(profile)) throw new IOException("F95Zone did not confirm the saved session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<IReadOnlyList<Package>> DiscoverF95Zone(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, F95Zone) || account != null && account is not { Enabled: true, Provider: F95Zone }) return null;
        var post = F95Post.Match(source.AbsolutePath);
        if (!IsF95Masked(source) && !F95Thread.IsMatch(source.AbsolutePath) && !post.Success) return null;
        var address = new Uri(F95Origin, source.PathAndQuery);
        if (IsF95Masked(address))
        {
            var chosen = await ReadF95Masked(address, token);
            return chosen == null ? Array.Empty<Package>() : await DiscoverBundleTargets(new[] { chosen }, destination, token);
        }
        var jar = account == null ? new CookieContainer() : await OpenF95Account(account, token);
        var (page, content) = await ReadScopedMemberPage(F95Origin, address, jar, token, siteName: "F95Zone");
        if (!F95Thread.IsMatch(page.AbsolutePath) && !F95Post.IsMatch(page.AbsolutePath)) return Array.Empty<Package>();
        string id = post.Success ? post.Groups["id"].Value : F95PostReference.Match(source.Fragment).Groups["id"].Value;
        if (id.Length == 0) id = F95PostReference.Match(source.AbsolutePath).Groups["id"].Value;
        if (id.Length > 0)
        {
            content = F95Article.Matches(content).Cast<Match>()
                .FirstOrDefault(article => ReadHtmlAttribute(article.Groups["attributes"].Value, "id") == "js-post-" + id ||
                    ReadHtmlAttribute(article.Groups["attributes"].Value, "id") == "post-" + id)?.Groups["body"].Value;
            if (content == null) return Array.Empty<Package>();
        }
        var links = new HashSet<Uri>();
        var masked = new HashSet<Uri>();
        foreach (Match match in AlphaEpisodeAnchors.Matches(content))
        {
            string attributes = match.Groups["attributes"].Value;
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
            if (href.Length == 0 || !Uri.TryCreate(page, href, out var target) || !IsDebridPublicLink(target)) continue;
            if (IsF95Masked(target)) masked.Add(target);
            else if (!IsHost(target, F95Zone) && ReadHtmlAttribute(attributes, "class").Split(' ').Contains("link--external")) links.Add(target);
        }
        foreach (var item in masked.Take(64))
            if (await ReadF95Masked(item, token) is { } link) links.Add(link);
        return await DiscoverBundleTargets(links, destination, token);
    }

    private async Task<Uri> ReadF95Masked(Uri address, CancellationToken token)
    {
        if (RequestBrowserLink == null) return null;
        var (chosen, _) = await RequestBrowserLink(address, token);
        return IsDebridPublicLink(chosen) && !IsHost(chosen, F95Zone) ? chosen : null;
    }
}
