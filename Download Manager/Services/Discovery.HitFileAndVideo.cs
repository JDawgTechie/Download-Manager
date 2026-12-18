using System.IO;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string HitFile = "hitfile.net";
    private static readonly Uri HitFileOrigin = new("https://hitfile.net/");
    private static readonly Regex HitFilePath = new(@"\A/(?:download/free/)?(?<value>(?!(?:abuse|faq|files|impressum|linkchecker|premium|reseller|rules|rulesdownload|favicon|locale|login|reg|upload)/?\z)[a-z0-9]{2,120})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HitFileDelivery = new(@"\A/+download/redirect/[a-z0-9]+/[a-z0-9]+", RegexOptions.IgnoreCase);
    private static readonly Regex HitFileMirror = new("""["'](?<value>(?:https://[^/"'<>\s]+)?/+download/redirect/[^"'<>\s]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HitFileName = new("""<h1\b[^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly string[] HighPornHosts = { "highporn.net", "tanix.net", "japanhub.net", "thatav.net", "javhub.net" };
    private static readonly Regex HighPornWatch = new(@"\A/video/[0-9]{1,18}(?:/[a-z0-9-]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex JavhubWatch = new(@"\A/play/[a-z0-9_-]{1,100}(?:/[a-z0-9-]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HighPornSource = new("""\bdata-src\s*=\s*["'](?<value>[^"'<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private const string HighPornAlphabet = "789ABCDEFGHJKLNMPQRSTUVWX23456YZabcdefghijkmnopqrstuvwxyz1";
    private const string JavhubResponseAlphabet = "efghijkmnopqrstuvwxyz1789ABCDEFGHJKLNMPQRSTUVWX23456YZabcd";
    private const string JavhubRequestAlphabet = "JKLNMPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz123456789ABCDEFGH";

    private static bool IsHitFilePage(Uri source) => IsPostVideoAddress(source, HitFile) &&
        (HitFilePath.IsMatch(source.AbsolutePath) || HitFileDelivery.IsMatch(source.AbsolutePath));

    private async Task<CookieContainer> OpenHitFileAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: HitFile }) throw new IOException("Select an enabled HitFile account.");
        string secret = account.Secret();
        if (string.IsNullOrEmpty(secret)) throw new IOException("Enter a HitFile password or session cookies.");
        var jar = new CookieContainer();
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, HitFileOrigin, secret, HitFile);
        else
        {
            var (page, markup) = await ReadScopedMemberPage(HitFileOrigin, HitFileOrigin, jar, token, siteName: HitFile);
            var (action, fields) = ReadRegionalForm(HitFileOrigin, page, markup, (address, _) =>
                address.AbsolutePath.Equals("/user/login", StringComparison.OrdinalIgnoreCase));
            if (action == null) throw new IOException("Sign in to HitFile in your browser and enter the session cookies.");
            fields["user[login]"] = account.Name;
            fields["user[pass]"] = secret.Length > 15 ? secret.Substring(0, 15) : secret;
            await ReadScopedMemberPage(HitFileOrigin, action, jar, token, fields, HitFile);
        }
        var (_, profile) = await ReadScopedMemberPage(HitFileOrigin, HitFileOrigin, jar, token, siteName: HitFile);
        if (profile.IndexOf("/user/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("HitFile did not accept the saved account.");
        account.EngineStatus = ShareAccountStatus(profile);
        return jar;
    }

    private async Task<Package> DiscoverHitFile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsHitFilePage(source) || account != null && account.Provider != HitFile) return null;
        var start = new Uri(HitFileOrigin, source.PathAndQuery.TrimStart('/'));
        var jar = account == null ? new CookieContainer() : await OpenHitFileAccount(account, token);
        string name = FilePageValue(HitFilePath, start.AbsolutePath);
        if (!HitFileDelivery.IsMatch(start.AbsolutePath))
        {
            var (page, markup) = await ReadScopedMemberPage(HitFileOrigin, start, jar, token, siteName: HitFile);
            start = page;
            string label = WebUtility.HtmlDecode(FilePageValue(HitFileName, markup)).Trim();
            if (label.Length > 0) name = label;
        }
        var package = new Package { Source = source, Destination = destination, Account = account, Name = name };
        AddEGalleryFile(package, start, name);
        var file = package.Files[0];
        file.FFilePage = new PublishedFilePage(HitFile, start, account?.Name, null);
        file.RequiresAccount = account != null;
        bool premium = account?.EngineStatus == "Signed in (Premium)" || HitFileDelivery.IsMatch(start.AbsolutePath);
        file.HttpPolicy = new SavedHttpPolicy(true, premium, 0, MaximumActiveFiles: premium ? 0 : 1, MaximumChunks: premium ? 0 : 1);
        return package;
    }

    private async Task<(Uri Address, CookieContainer Jar)> ResolveHitFile(Uri source, SavedAccount account, CancellationToken token,
        bool allowBrowser = true)
    {
        var jar = account == null ? new CookieContainer() : await OpenHitFileAccount(account, token);
        if (HitFileDelivery.IsMatch(source.AbsolutePath)) return (source, jar);
        var (page, markup) = await ReadScopedMemberPage(HitFileOrigin, source, jar, token, siteName: HitFile);
        var mirror = HitFileMirror.Matches(markup).Cast<Match>().Select(match => ReadMediaLink(page, match.Groups["value"].Value))
            .FirstOrDefault(candidate => IsPostVideoAddress(candidate, HitFile) && HitFileDelivery.IsMatch(candidate.AbsolutePath));
        if (mirror != null) return (mirror, jar);
        if (allowBrowser && RequestBrowserLink != null)
        {
            var (address, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(address) && address != page) return (address, jar);
        }
        throw new IOException("Open the HitFile page in your browser to complete its download steps.");
    }

    private static string HighPornSite(Uri uri) => HighPornHosts.FirstOrDefault(site => IsPostVideoAddress(uri, site) &&
        (site == "javhub.net" ? JavhubWatch : HighPornWatch).IsMatch(uri.AbsolutePath));

    private async Task<Package> DiscoverHighPorn(Uri source, string destination, CancellationToken token)
    {
        string site = HighPornSite(source);
        if (site == null) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;
        string title = EGalleryTitle(page, html);
        var package = new Package { Source = source, Destination = destination, Name = title };
        var items = HighPornSource.Matches(html).Cast<Match>().Select(tag => WebUtility.HtmlDecode(tag.Groups["value"].Value))
            .Where(value => IsHighPornPlayerValue(value, site)).Distinct().Take(100).ToArray();
        int index = 0;
        foreach (string item in items)
        {
            var entry = new UriBuilder(page) { Fragment = "video=" + Uri.EscapeDataString(item) }.Uri;
            AddItem(entry, items.Length > 1 ? title + " " + (++index).ToString("D2") : title);
        }
        if (items.Length == 0 && HPublishedVideo(page, html).Any()) AddItem(page, title);
        return package.Files.Count == 0 ? null : package;

        void AddItem(Uri link, string name)
        {
            AddEGalleryFile(package, link, name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? name : name + ".mp4");
            var file = package.Files.Last();
            file.FFilePage = new PublishedFilePage(site, link, null, null);
            file.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 1, MaximumChunks: 1, ProbeRanges: false);
        }
    }

    private static bool IsHighPornPlayerValue(string value, string site)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096) return false;
        if (Uri.TryCreate(value, UriKind.Absolute, out var address) && IsPublishedFileDelivery(address))
            return FileNames.Category(address.AbsolutePath) == FileCategory.Video || site != "javhub.net";
        return site == "javhub.net" ? value.All(character => JavhubResponseAlphabet.IndexOf(character) >= 0) :
            value.All(character => character is >= '0' and <= '9');
    }

    private async Task<Uri> ResolveHighPorn(Uri source, string site, CancellationToken token)
    {
        var start = new UriBuilder(source) { Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;
        if (!source.Fragment.StartsWith("#video=", StringComparison.Ordinal)) return HPublishedVideo(page, html).FirstOrDefault();
        string selection = Uri.UnescapeDataString(source.Fragment.Substring(7));
        if (!IsHighPornPlayerValue(selection, site)) return null;
        var active = HighPornSource.Matches(html).Cast<Match>().Select(tag => WebUtility.HtmlDecode(tag.Groups["value"].Value)).ToArray();
        if (!active.Contains(selection))
        {
            if (ReadMediaLink(page, selection) is { } prior)
                return active.Select(value => ReadMediaLink(page, value)).FirstOrDefault(candidate => candidate != null &&
                    candidate.Host == prior.Host && candidate.AbsolutePath == prior.AbsolutePath);
            return null;
        }
        if (Uri.TryCreate(selection, UriKind.Absolute, out var published) && IsPublishedFileDelivery(published)) return published;
        bool javhub = site == "javhub.net";
        var endpoint = javhub ? new Uri(page, "/playapi") : new Uri("https://play.openhub.tv/playurl");
        var fields = javhub ? new Dictionary<string, string>
        {
            ["data"] = EncodeHPlayer(DecodeHPlayer(selection, JavhubResponseAlphabet), JavhubRequestAlphabet)
        } : new Dictionary<string, string> { ["v"] = selection, ["s"] = "highporn" };
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Referrer = page;
        if (javhub) request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        string encoded = (await ReadText(response.Content, token)).Trim();
        if (javhub) encoded = Get(Parse(encoded), "playurl");
        return string.IsNullOrEmpty(encoded) ? null : ReadMediaLink(page,
            Encoding.UTF8.GetString(DecodeHPlayer(encoded, javhub ? JavhubResponseAlphabet : HighPornAlphabet)));
    }

    private static byte[] DecodeHPlayer(string value, string alphabet)
    {
        if (value.Length > 4096) throw new InvalidDataException("The video service returned an oversized delivery value.");
        BigInteger result = BigInteger.Zero;
        foreach (char symbol in value)
        {
            int number = alphabet.IndexOf(symbol);
            if (number < 0) throw new InvalidDataException("The video service returned an invalid delivery value.");
            result = result * alphabet.Length + number;
        }
        return result.ToByteArray().Reverse().SkipWhile(number => number == 0).ToArray();
    }

    private static string EncodeHPlayer(byte[] data, string alphabet)
    {
        var value = new BigInteger(data.Reverse().Concat(new byte[] { 0 }).ToArray());
        var output = new StringBuilder();
        while (value > BigInteger.Zero)
        {
            value = BigInteger.DivRem(value, alphabet.Length, out BigInteger digit);
            output.Append(alphabet[(int)digit]);
        }
        return new string(output.ToString().Reverse().ToArray());
    }
}
