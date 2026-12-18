using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string DepositFiles = "depositfiles.com";
    private const string DesiUpload = "desiupload.co";
    private const string Devdrive = "devdrive.cloud";
    private static readonly string[] DepositDomains = { DepositFiles, "depositfiles.org", "dfiles.eu", "dfiles.ru", "dfiles.com" };
    private static readonly Uri DepositOrigin = new("https://depositfiles.com/");
    private static readonly Regex DepositFilePath = new(
        @"\A/(?:[a-z]{1,3}/)?files/(?<id>[a-z0-9_]{1,80})/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DepositFolderPath = new(
        @"\A/(?:[a-z]{1,3}/)?folders/(?<id>[a-z0-9_-]{1,150})/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DevdrivePath = new(
        @"\A/(?!folder|shared|account|upgrade|faq|register|login|search|terms|privacy|contact)[a-z0-9]+(?:/[^/]+)?/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DepositGold = new(
        """\bGold\s+(?:access|membership|status)\b[^<]{0,25}(?:<b[^>]*>\s*)?(?:until|expires|active|[0-9])""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DepositLogout = new(
        """\bhref\s*=\s*["'][^"']*/logout\.php(?:\?[^"']*)?["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsDepositShare(Uri source) =>
        DepositDomains.Any(site => IsPostVideoAddress(source, site)) &&
        (DepositFilePath.IsMatch(source.AbsolutePath) || DepositFolderPath.IsMatch(source.AbsolutePath));

    internal static bool IsDepositHost(string host) => DepositDomains.Contains(host, StringComparer.OrdinalIgnoreCase);

    private static Uri DepositCanonical(Uri source)
    {
        var file = DepositFilePath.Match(source.AbsolutePath);
        return file.Success ? new Uri(DepositOrigin, "files/" + file.Groups["id"].Value) :
            new Uri(DepositOrigin, "folders/" + DepositFolderPath.Match(source.AbsolutePath).Groups["id"].Value);
    }

    private async Task<DownloadFile> ResolveQueuedDeposit(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize ||
            (saved.RequiresAccount || account != null) && account is not { Enabled: true, Provider: DepositFiles } ||
            saved.FileAccount?.Matches(account) == false)
            return null;
        var properties = ReadQueuedProperties(saved);
        bool IsFilePage(Uri address) => IsDepositShare(address) && DepositFilePath.IsMatch(address.AbsolutePath);
        var shares = ReadQueuedStreamPages(saved, source, IsFilePage)
            .Append(DirectHttpAddress(Get(properties, "mainlink"))).Where(IsFilePage)
            .Select(DepositCanonical).Distinct().Take(2).ToArray();
        if (shares.Length != 1) return null;
        var page = shares[0];
        var cachedKeys = account == null ? new[] { "free_directurl" } :
            new[] { "account_ PREMIUM_directurl", "account_ FREE_directurl", "account_ LIFETIME_directurl" };
        bool IsDelivery(Uri address) => IsAnonymousDelivery(address, DepositFiles) && !IsDepositShare(address);
        var cached = cachedKeys.Select(key => DirectHttpAddress(Get(properties, key)))
            .Prepend(DirectHttpAddress(saved.Url?.OriginalString))
            .Prepend(DirectHttpAddress(SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery)))
            .Where(IsDelivery).Distinct();
        foreach (var delivery in cached)
        {
            Package probe;
            try
            {
                probe = await DiscoverHttpAttachment(page, delivery, destination, token, IsDelivery, getOnUnsupportedHead: true);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or HttpRequestException)
            {
                continue;
            }
            var file = probe?.Files.SingleOrDefault();
            if (file?.Size == saved.Size && string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase))
            {
                file.Url = page;
                file.AnonymousShare = true;
                file.HttpPolicy = SharePolicy(DepositFiles, account);
                file.RequiresAccount = account != null;
                if (account != null) file.FileAccount = new DownloadAccount(DepositFiles, account.Name);
                file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
                file.RelativeFolder = saved.RelativeFolder;
                return RestoreIdentifiedQueuedFile(saved, file, ReadQueuedChecksum(saved));
            }
        }
        var current = (await DiscoverAnonymousShare(page, destination, account, token, allowBrowser: false))?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<CookieContainer> OpenDepositSession(SavedAccount account, CancellationToken token)
    {
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the DepositFiles password or session cookies.");
        var jar = new CookieContainer();
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, DepositOrigin, secret, DepositFiles);
        else
        {
            var (page, html) = await ReadScopedMemberPage(DepositOrigin, new Uri(DepositOrigin, "login.php?return=%2F"),
                jar, token, siteName: "DepositFiles");
            if (ShareChallenge.IsMatch(html)) throw new IOException("Sign in to DepositFiles in your browser and enter the session cookies.");
            var (action, fields) = TakefileLoginForm(DepositOrigin, page, html, account.Name, secret,
                exactLoginPath: "/api/user/login");
            if (action == null)
                (action, fields) = TakefileLoginForm(DepositOrigin, page, html, account.Name, secret, exactLoginPath: "/login.php");
            if (action == null) throw new IOException("DepositFiles did not publish a supported sign-in form.");
            await ReadScopedMemberPage(DepositOrigin, action, jar, token, fields, "DepositFiles");
        }
        var (_, profile) = await ReadScopedMemberPage(DepositOrigin, new Uri(DepositOrigin, "gold/profile.php"),
            jar, token, siteName: "DepositFiles");
        if (string.IsNullOrWhiteSpace(jar.GetCookies(DepositOrigin)["autologin"]?.Value) || !DepositLogout.IsMatch(profile))
            throw new IOException("DepositFiles did not accept the saved account.");
        account.EngineStatus = DepositGold.IsMatch(profile) ? "Signed in (Premium)" : "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverDepositFolder(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!DepositDomains.Any(site => IsPostVideoAddress(source, site)) || !DepositFolderPath.IsMatch(source.AbsolutePath) ||
            account != null && (account.Provider != DepositFiles || !IsShareSiteAccount(account))) return null;
        var start = DepositCanonical(source);
        var session = account == null ? new CookieContainer() : await OpenDepositSession(account, token);
        var package = new Package { Source = start, Destination = destination, Account = account };
        var files = new HashSet<Uri>();
        var pages = new HashSet<int>();
        var pending = new SortedSet<int> { 1 };
        while (pending.Count > 0 && pages.Count < 500)
        {
            int number = pending.Min;
            pending.Remove(number);
            if (!pages.Add(number)) continue;
            var current = number == 1 ? start : new UriBuilder(start) { Query = "page=" + number }.Uri;
            var (page, html) = await ReadScopedMemberPage(DepositOrigin, current, session, token, siteName: "DepositFiles");
            if (package.Name == null)
                package.Name = FileNames.Safe(WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim());
            foreach (Match item in AlphaEpisodeAnchors.Matches(html))
            {
                string attributes = item.Groups["attributes"].Value;
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
                if (!Uri.TryCreate(page, href, out var link) || !DepositDomains.Any(site => IsPostVideoAddress(link, site))) continue;
                if (DepositFolderPath.IsMatch(link.AbsolutePath) && DepositCanonical(link) == start &&
                    int.TryParse(HttpUtility.ParseQueryString(link.Query)["page"], out int next) && next > 1 && !pages.Contains(next))
                    pending.Add(next);
                if (!DepositFilePath.IsMatch(link.AbsolutePath) || !files.Add(DepositCanonical(link))) continue;
                string title = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(item.Groups["label"].Value, "")).Trim();
                if (title.Length == 0 || title.Equals("Download", StringComparison.OrdinalIgnoreCase))
                    title = DepositFilePath.Match(link.AbsolutePath).Groups["id"].Value;
                string name = FileNames.Safe(title);
                package.Files.Add(new DownloadFile
                {
                    Name = name, Url = DepositCanonical(link), Category = FileNames.Category(name),
                    AnonymousShare = true, RequiresAccount = account != null, HttpPolicy = SharePolicy(DepositFiles, account),
                    FileAccount = account == null ? null : new DownloadAccount(account.Provider, account.Name)
                });
            }
        }
        return package.Files.Count == 0 ? null : package;
    }
}
