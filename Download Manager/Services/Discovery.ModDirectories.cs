using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string ModsTo = "mods.to";
    private const string ModTheSims = "modthesims.info";
    private static readonly Uri SimsOrigin = new("https://www.modthesims.info/");
    private static readonly string[] SimsHosts = { ModTheSims, "modthesims.com", "modthesims2.info", "modthesims2.com" };
    private static readonly Regex ModsToRoute = new(@"\A/(?<id>[a-z0-9]{10,})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex ModsToStage = new(@"\A/(?:file|file-download|start)/(?<id>[a-z0-9]{10,})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex ModsToName = new(
        """<h1\b[^>]*class=["'][^"']*\btitle-5\b[^"']*["'][^>]*>(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ModsToSize = new(
        """<span\b[^>]*class=["'][^"']*\btext-1\b[^"']*["'][^>]*>(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SimsArticle = new(@"\A/d/[0-9]+/(?<slug>[\w-]+)\.html\z", RegexOptions.IgnoreCase);

    private static bool IsModsTo(Uri address) => IsPostVideoAddress(address, ModsTo) && ModsToRoute.IsMatch(address.AbsolutePath);
    private static bool IsSimsAddress(Uri address) => SimsHosts.Any(site => IsPostVideoAddress(address, site));
    private static bool IsSimsFile(Uri address) => IsSimsAddress(address) &&
        address.AbsolutePath.Equals("/getfile.php", StringComparison.OrdinalIgnoreCase) &&
        LNumericId.IsMatch(HttpUtility.ParseQueryString(address.Query)["file"] ?? "");

    private async Task<Package> DiscoverModsTo(Uri source, string destination, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), ModsTo, token);
        if (html == null || !IsModsTo(page)) return null;
        string title = FilePageValue(ModsToName, html);
        if (title.Length == 0) title = EGalleryTitle(page, html);
        var package = new Package { Source = source, Destination = destination, Name = title };
        AddEGalleryFile(package, page, title, ParseDataHuSize(FilePageValue(ModsToSize, html)));
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, true, 0);
        return package;
    }

    private static bool IsModsToStage(Uri address, string id) => IsPostVideoAddress(address, ModsTo) &&
        ModsToStage.Match(address.AbsolutePath).Groups["id"].Value.Equals(id, StringComparison.OrdinalIgnoreCase);

    private async Task<DownloadFile> ResolveQueuedModsTo(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = IsModsTo(saved.Url) ? saved.Url : IsModsTo(source) ? source : null;
        if (page == null) return null;
        string id = ModsToRoute.Match(page.AbsolutePath).Groups["id"].Value;
        var package = await DiscoverModsTo(page, destination, token);
        var asset = !IsModsTo(saved.Url) && !IsModsToStage(saved.Url, id) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenModsTo(file, range, cancellation, allowBrowser: false), token, asset);
    }

    private async Task<HttpResponseMessage> OpenModsTo(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowBrowser = true)
    {
        var start = JPublicAddress(file.Url);
        string id = ModsToRoute.Match(start.AbsolutePath).Groups["id"].Value;
        var seen = new HashSet<Uri>();
        var jar = new CookieContainer();
        Uri current = start;
        while (current != null && seen.Count < 6 && seen.Add(current))
        {
            var (page, html) = await ReadScopedMemberPage(new Uri(start.GetLeftPart(UriPartial.Authority)), current, jar, token, siteName: ModsTo);
            if (html == null) break;
            Uri next = null;
            foreach (Match match in MirrorAnchors.Matches(html))
            {
                string attributes = match.Groups["attrs"].Value;
                var address = ReadMediaLink(page, ReadHtmlAttribute(attributes, "href"));
                if (address == null) continue;
                if (ReadHtmlAttribute(attributes, "id") == "download-link" && !IsModsToStage(address, id))
                    return await OpenKFileDelivery(file, address, range, token, page);
                if (IsModsToStage(address, id) && address.Host == start.Host && !seen.Contains(address)) next ??= address;
            }
            if (ShareChallenge.IsMatch(html)) break;
            current = next;
        }

        if (allowBrowser && RequestBrowserLink != null)
        {
            var browser = await RequestBrowserLink(start, token);
            if (IsPublishedFileDelivery(browser.Address) && !IsModsTo(browser.Address) && !IsModsToStage(browser.Address, id))
                return await OpenKFileDelivery(file, browser.Address, range, token, start);
        }
        throw new IOException("Complete the Mods.to download step in your browser and provide the file link.");
    }

    private async Task<CookieContainer> OpenSimsAccount(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account == null) return jar;
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, SimsOrigin, secret, ModTheSims);
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0)
                throw new IOException("Enter the Mod The Sims sign-in.");
            using var md5 = MD5.Create();
            string password = BitConverter.ToString(md5.ComputeHash(Encoding.UTF8.GetBytes(secret))).Replace("-", "").ToLowerInvariant();
            var fields = new Dictionary<string, string>
            {
                ["cookieuser"] = "1", ["vb_login_password"] = "", ["s"] = "", ["do"] = "login", ["forceredirect"] = "1",
                ["vb_login_username"] = account.Name, ["vb_login_md5password"] = password, ["vb_login_md5password_utf"] = password
            };
            await ReadScopedMemberPage(SimsOrigin, new Uri(SimsOrigin, "login.php"), jar, token, fields, ModTheSims);
        }
        var (_, home) = await ReadScopedMemberPage(SimsOrigin, SimsOrigin, jar, token, siteName: ModTheSims);
        if (home == null || !Regex.IsMatch(home, @"(?:login\.php\?do=logout|class=[""'][^""']*\blogout\b)", RegexOptions.IgnoreCase))
            throw new IOException("Mod The Sims did not accept the saved account.");
        return jar;
    }

    private async Task<Package> DiscoverModTheSims(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsSimsAddress(source) || account != null && !SimsHosts.Contains(account.Provider, StringComparer.OrdinalIgnoreCase)) return null;
        var article = SimsArticle.Match(source.AbsolutePath);
        if (!article.Success && !IsSimsFile(source)) return null;
        var jar = await OpenSimsAccount(account, token);
        var canonical = new Uri(SimsOrigin, source.PathAndQuery);
        if (!article.Success)
        {
            using var response = await OpenSimsDelivery(canonical, jar, null, token, HttpMethod.Head);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml")
                return null;
            string id = HttpUtility.ParseQueryString(canonical.Query)["file"];
            var disposition = response.Content.Headers.ContentDisposition;
            string name = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"') ?? id;
            var single = new Package { Source = source, Destination = destination, Name = name, Account = account };
            AddSimsFile(single, canonical, name, response.Content.Headers.ContentLength, account);
            return single;
        }

        var (page, html) = await ReadScopedMemberPage(SimsOrigin, canonical, jar, token, siteName: ModTheSims);
        if (html == null) return null;
        string title = FileNames.Safe(article.Groups["slug"].Value.Replace('-', ' '));
        var package = new Package { Source = source, Destination = destination, Name = title, Account = account };
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match link in MirrorAnchors.Matches(html))
        {
            var address = ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attrs"].Value, "href"));
            if (!IsSimsFile(address)) continue;
            string id = HttpUtility.ParseQueryString(address.Query)["file"];
            if (!known.Add(id)) continue;
            string name = WebUtility.HtmlDecode(Regex.Replace(link.Groups["label"].Value, "<[^>]*>", "")).Trim();
            if (name.Length == 0 || name.Equals("download", StringComparison.OrdinalIgnoreCase))
            {
                using var probe = await OpenSimsDelivery(new Uri(SimsOrigin, address.PathAndQuery), jar, null, token, HttpMethod.Head);
                name = probe.Content.Headers.ContentDisposition?.FileNameStar ?? probe.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? id;
                AddSimsFile(package, new Uri(SimsOrigin, address.PathAndQuery), name, probe.Content.Headers.ContentLength, account);
            }
            else AddSimsFile(package, new Uri(SimsOrigin, address.PathAndQuery), name, null, account);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddSimsFile(Package package, Uri file, string name, long? size, SavedAccount account)
    {
        AddEGalleryFile(package, file, name, size);
        BindFileToAccount(package.Files.Last(), account);
        package.Files.Last().HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumChunks: 5);
    }

    private Task<HttpResponseMessage> OpenSimsDelivery(Uri uri, CookieContainer jar, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, HttpMethod method = null) => GetFollowing(uri, token, (request, address) =>
    {
        if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("Mod The Sims sent an invalid attachment address.");
        if (IsSimsAddress(address)) request.Headers.Referrer = SimsOrigin;
        range?.Invoke(request, address);
    }, method, jar);

    private async Task<HttpResponseMessage> OpenSimsFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (account != null && !SimsHosts.Contains(account.Provider, StringComparer.OrdinalIgnoreCase)) account = null;
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account == null)
            throw new IOException("Select the saved Mod The Sims account for this attachment.");
        var jar = await OpenSimsAccount(account, token);
        var response = await OpenSimsDelivery(new Uri(SimsOrigin, file.Url.PathAndQuery), jar, range, token);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Mod The Sims returned a page instead of the requested file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedSims(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account == null ||
            saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool IsArticle(Uri url) => IsSimsAddress(url) && SimsArticle.IsMatch(url.AbsolutePath);
        var page = IsSimsFile(saved.Url) || IsArticle(saved.Url) ? saved.Url :
            IsSimsFile(source) || IsArticle(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverModTheSims(page, destination, account, token);
        var files = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (files?.Length != 1) return null;
        var asset = !IsSimsFile(saved.Url) && !IsArticle(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, files[0],
            (file, range, cancellation) => OpenSimsFile(file, account, range, cancellation), token, asset);
    }
}
