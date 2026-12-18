using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string FileMirage = "filemirage.com";
    private const string FileShareRo = "fileshare.ro";
    private const string FileSkachat = "fileskachat.com";
    private const string TwoBay = "2bay.org";
    private static readonly string[] TwoBayDomains = { TwoBay, "byt.su", "fil.su", "2bay.ru" };
    private static readonly Regex MiragePath = new(@"\A/file/[a-z0-9]{8}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FileShareRoPath = new(@"\A/e[0-9]{1,20}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FileSkachatPath = new(@"\A/file/(?<id>[0-9]+_[a-f0-9]{32})\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex TwoBayPath = new(@"\A/(?:db/[0-9]+/files/[^/]+|/?[a-f0-9]{4,160}|v/[a-z0-9]{1,160})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MirageName = new("""\bclass\s*=\s*["']d-block["'][^>]*>(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MirageSize = new("""\bclass\s*=\s*["']d-block\s+mt-4["'][^>]*>\s*\((?<value>[^()]+)\)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MirageDelivery = new("""["'](?<url>/file/direct/[a-f0-9-]{1,160})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileShareRoName = new(@"<title>\s*FileShare Download\s+(?<value>[^<]+)</title>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileShareRoDelivery = new("""["'](?<url>/download/[^"'<>\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileSkachatName = new(@"Файл\s*:\s*</td>\s*<td[^>]*>\s*(?<value>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileSkachatSize = new(@"Размер\s*:\s*</td>\s*<td[^>]*>\s*(?<value>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TwoBayShell = new("""["'](?<url>/intersheel\.php\?id=[a-z0-9]{1,160})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TwoBayRedirect = new("""\bwindow\.document\.location\s*=\s*["'](?<url>https?://[^'"<>\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsTwoBay(Uri source) => TwoBayDomains.Any(host => IsPostVideoAddress(source, host)) &&
        (TwoBayPath.IsMatch(source.AbsolutePath) ||
            source.AbsolutePath == "/" && Regex.IsMatch(source.Query, @"\A\?[a-f0-9]{4,160}\z", RegexOptions.IgnoreCase));

    private static string LegacyFileSite(Uri address) =>
        IsPostVideoAddress(address, FileMirage) && MiragePath.IsMatch(address.AbsolutePath) ? FileMirage :
        IsPostVideoAddress(address, FileShareRo) && FileShareRoPath.IsMatch(address.AbsolutePath) ? FileShareRo :
        IsPostVideoAddress(address, FileSkachat) && FileSkachatPath.IsMatch(address.AbsolutePath) ? FileSkachat :
        IsTwoBay(address) ? TwoBay : null;

    private static readonly Uri TwoBayOrigin = new("https://2bay.org/");
    private static readonly Regex TwoBaySignedIn = new("""\bhref\s*=\s*["'][^"']*(?:logout|signout)[^"']*["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task CheckTwoBayAccount(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, TwoBayOrigin, TwoBay);
        if (cookies.Count == 0) throw new IOException("Enter a saved 2bay browser session.");
        var (_, html) = await ReadScopedMemberPage(TwoBayOrigin, TwoBayOrigin, cookies, token, siteName: TwoBay);
        if (!TwoBaySignedIn.IsMatch(html)) throw new IOException("2bay did not confirm the saved browser session.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Package> DiscoverLegacyFilePage(Uri source, string destination, CancellationToken token, SavedAccount account = null)
    {
        string site = LegacyFileSite(source);
        if (site == null || account != null && (site != TwoBay || account is not { Enabled: true, Provider: TwoBay })) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var jar = account == null ? new CookieContainer() : SCookies(account, TwoBayOrigin, TwoBay);
        var (page, html) = await ReadScopedMemberPage(start, start, jar, token, siteName: site);
        string name = site switch
        {
            FileMirage => FilePageValue(MirageName, html), FileShareRo => FilePageValue(FileShareRoName, html),
            FileSkachat => FilePageValue(FileSkachatName, html), _ => EGalleryTitle(page, html)
        };
        if (name.Length == 0) name = EGalleryTitle(page, html);
        string sizeLabel = site switch
        {
            FileMirage => FilePageValue(MirageSize, html),
            FileSkachat => FilePageValue(FileSkachatSize, html),
            _ => ""
        };
        long? size = ParseDataHuSize(sizeLabel);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name), Account = account };
        AddEGalleryFile(package, start, name, size);
        var file = package.Files[0];
        file.HasEstimatedSize = size.HasValue && IsFFileSizeEstimate(sizeLabel);
        file.FFilePage = new PublishedFilePage(site, start, account?.Name, null);
        file.RequiresAccount = account != null;
        file.HttpPolicy = new SavedHttpPolicy(site != FileShareRo, site == FileMirage, 0, MaximumActiveFiles: site == FileShareRo ? 1 : 0);
        return package;
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveLegacyFilePage(Uri source, CancellationToken token, SavedAccount account = null)
    {
        string site = LegacyFileSite(source);
        if (site == null) throw new InvalidDataException("The saved file link is invalid.");
        var jar = account == null ? new CookieContainer() : SCookies(account, TwoBayOrigin, TwoBay);
        if (site == FileSkachat)
            return (new Uri(source, "/getfile/" + FileSkachatPath.Match(source.AbsolutePath).Groups["id"].Value), jar);
        var (page, html) = await ReadScopedMemberPage(source, source, jar, token, siteName: site);
        string raw;
        if (site == TwoBay)
        {
            raw = TwoBayRedirect.Match(html).Groups["url"].Value;
            if (Uri.TryCreate(raw, UriKind.Absolute, out var redirect) && IsTwoBay(redirect))
            {
                var corrected = new UriBuilder(redirect) { Scheme = "https", Port = -1 }.Uri;
                (page, html) = await ReadScopedMemberPage(corrected, corrected, jar, token, siteName: site);
            }
            raw = TwoBayShell.Match(html).Groups["url"].Value;
            if (raw.Length == 0 || ShareChallenge.IsMatch(html)) return (null, jar);
            (page, html) = await ReadScopedMemberPage(page, new Uri(page, raw), jar, token, siteName: site);
            raw = TakefileInputs.Matches(html).Cast<Match>().Select(input => input.Groups["attributes"].Value)
                .Where(attrs => ReadHtmlAttribute(attrs, "name") == "urlfile")
                .Select(attrs => WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"))).FirstOrDefault();
            if (!string.IsNullOrEmpty(raw) && raw.IndexOf("://", StringComparison.Ordinal) < 0 && raw[0] != '/')
                raw = "https://" + raw;
        }
        else raw = (site == FileMirage ? MirageDelivery : FileShareRoDelivery).Match(html).Groups["url"].Value;
        return (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(page, raw, out var address) || !IsPublishedFileDelivery(address) ? null : address, jar);
    }
}
