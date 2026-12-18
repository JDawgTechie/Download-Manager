using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string MegaDp = "mega.dp.ua";
    private const string MegaGames = "megagames.com";
    private const string MegaWrzuta = "megawrzuta.pl";
    private static readonly string[] MegaDpDomains = { MegaDp, "mega2.dp.ua", "mega2.cc" };
    private static readonly Regex MegaDpFile = new(@"\A/(?:[a-z]{2}/)?f/[0-9]+/(?<hash>[a-f0-9]{32})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MegaDpFolder = new(@"\A/(?:[a-z]{2}/)?[a-z0-9]{3,}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MegaDpVideoId = new(@"\A[A-Za-z0-9_-]{11}\z");
    private static readonly Regex MegaDpName = new("""\bclass\s*=\s*["']urlfile["'][^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex MegaDpDelivery = new("""\bclass\s*=\s*["']hidden-link["'][^>]*\bdata-link\s*=\s*["'](?<url>[^"']+)""", RegexOptions.IgnoreCase);
    private static readonly Regex MegaDpRows = new("""<tr\b[^>]*>(?<row>.*?)</tr>""", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex MegaDpSize = new("""<td\b[^>]*\bstyle\s*=[^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex MegaDpPassword = new("""\bname\s*=\s*["']pass["']""", RegexOptions.IgnoreCase);
    private static readonly Regex MegaGamesPath = new(@"\A/(?:(?:fixes|mods|trainers|videos)/[a-z0-9-]+|download/[0-9]+/[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MegaGamesTarget = new(@"\A/(?:download|get)/[^/]+(?:/[^/]+)*/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MegaGamesName = new("""(?:\btitle\s*=\s*["']Download\s+(?<value>[^"']+?)\s+now["']|class=["']title page-title["']>\s*Download\s+(?<value>[^<]+))""",
        RegexOptions.IgnoreCase);
    private static readonly Regex MegaGamesSize = new("""File size\s*</dt>\s*<dd>(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex MegaGamesEncoded = new("""\bfrom\s*=\s*["'](?<host>[^"']+)["'][\s\S]{0,1500}?\breq\s*=\s*["'](?<path>[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MegaWrzutaPath = new(@"\A/(?:download/[a-f0-9]{32}\.html|(?:[a-z]{2}/)?[a-z0-9]{8,})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MegaWrzutaCount = new("""<span>\s*(?<value>[0-9]+)\s*</span>\s*pliki""", RegexOptions.IgnoreCase);
    private static readonly Regex MegaWrzutaTitle = new("""<h1\b[^>]*class\s*=\s*["']h3["'][^>]*>\s*Pobierz\s*-\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex MegaWrzutaSingleName = new("""<span\b[^>]*class\s*=\s*["']ml-2["'][^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex MegaWrzutaSize = new("""<span\b[^>]*class\s*=\s*["']text-muted["'][^>]*>\s*(?<value>[0-9][^<]+)""", RegexOptions.IgnoreCase);
    internal Func<string, CancellationToken, Task<string>> RequestMegaDpPassword { get; set; }

    private static string MegaDpHost(Uri address) => MegaDpDomains.FirstOrDefault(domain => IsPostVideoAddress(address, domain));
    private static bool IsMegaDpDownload(Uri source) => MegaDpHost(source) != null && MegaDpFile.IsMatch(source.AbsolutePath);
    private static bool IsMegaGames(Uri source) => IsPostVideoAddress(source, MegaGames) && MegaGamesPath.IsMatch(source.AbsolutePath);
    private static bool IsMegaWrzuta(Uri source) => IsPostVideoAddress(source, MegaWrzuta) && MegaWrzutaPath.IsMatch(source.AbsolutePath);

    private async Task<(Uri Page, string Html, string Password, CookieContainer Cookies)> ReadMegaDpPage(Uri source, string password,
        CancellationToken token, bool allowPrompt = true)
    {
        string site = MegaDpHost(source);
        var origin = new Uri("https://" + source.Host + "/");
        var start = JPublicAddress(source);
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, start, jar, token, siteName: site);
        var form = ReadRegionalForm(origin, page, html, (_, body) => MegaDpPassword.IsMatch(body));
        if (form.Address == null) return (page, html, password, jar);
        if (string.IsNullOrEmpty(password) && allowPrompt && RequestMegaDpPassword != null)
            password = await RequestMegaDpPassword(source.AbsolutePath.Trim('/'), token);
        if (string.IsNullOrWhiteSpace(password)) throw new IOException("Enter the password for this Mega DP share.");
        form.Fields["pass"] = password;
        (page, html) = await ReadScopedMemberPage(origin, form.Address, jar, token, form.Fields, site, request => request.Headers.Referrer = start);
        if (ReadRegionalForm(origin, page, html, (_, body) => MegaDpPassword.IsMatch(body)).Address != null)
            throw new IOException("The Mega DP share did not accept the password.");
        return (page, html, password, jar);
    }

    private async Task<DownloadFile> ResolveQueuedMegaPublished(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool dp = saved.EngineHost is "megadpua" or "megadpuafolder";
        bool IsPage(Uri address) => dp ? IsMegaDpDownload(address) : saved.EngineHost == "megagamescom"
            ? IsMegaGames(address) : IsMegaWrzuta(address);
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        string password = dp ? SavedAccount.ReadProtectedValue(saved.FFilePage?.ProtectedPassword) : null;
        var packages = await DiscoverMegaPublished(page, destination, false, token, password, allowPrompt: false);
        var candidate = packages?.SingleOrDefault()?.Files.SingleOrDefault();
        var asset = !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        if (dp) return await ProbeQueuedFile(saved, candidate, OpenMegaDpFile, token, asset);
        return await ProbeQueuedFile(saved, candidate,
            (file, range, cancellation) => OpenMegaPublishedFile(file, range, cancellation, allowBrowser: false), token, asset);
    }

    private async Task<IReadOnlyList<Package>> DiscoverMegaPublished(Uri source, string destination, bool expand, CancellationToken token,
        string storedPassword = null, bool allowPrompt = true)
    {
        string site = MegaDpHost(source);
        if (site != null)
        {
            if (source.Host.StartsWith("video.", StringComparison.OrdinalIgnoreCase) && source.AbsolutePath == "/")
            {
                string video = HttpUtility.ParseQueryString(source.Query)["video"];
                return expand && MegaDpVideoId.IsMatch(video ?? "")
                    ? await DiscoverBundleTargets(new[] { new Uri("https://www.youtube.com/watch?v=" + video) }, destination, token) : null;
            }
            bool file = IsMegaDpDownload(source);
            if (!file && (!expand || !MegaDpFolder.IsMatch(source.AbsolutePath) ||
                source.AbsolutePath.Trim('/').ToLowerInvariant() is "login" or "register" or "upload" or "privacy")) return null;
            var (page, html, password, _) = await ReadMegaDpPage(source, storedPassword, token, allowPrompt);
            var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
            string secret = password == null ? null : SavedAccount.ProtectValue(password);
            var seen = new HashSet<Uri>();
            if (file)
                AddMegaFile(page, html);
            else
                foreach (Match row in MegaDpRows.Matches(html))
                {
                    string entry = row.Groups["row"].Value;
                    var target = LCatalogLink.Matches(entry).Cast<Match>().Select(match => ReadMediaLink(page, match.Groups["url"].Value))
                        .FirstOrDefault(IsMegaDpDownload);
                    if (target != null) AddMegaFile(target, entry);
                }
            return package.Files.Count == 0 ? null : new[] { package };

            void AddMegaFile(Uri address, string markup)
            {
                if (!IsMegaDpDownload(address) || !seen.Add(address)) return;
                string hash = MegaDpFile.Match(address.AbsolutePath).Groups["hash"].Value;
                string name = FilePageValue(MegaDpName, markup);
                AddEGalleryFile(package, address, name.Length > 0 ? name : hash, ParseDataHuSize(FilePageValue(MegaDpSize, markup)));
                var item = package.Files.Last();
                item.Checksum = hash;
                item.FFilePage = new PublishedFilePage(MegaDp, address, null, secret);
                item.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
            }
        }
        if (!IsMegaGames(source) && !IsMegaWrzuta(source)) return null;
        site = IsMegaGames(source) ? MegaGames : MegaWrzuta;
        var (landing, text) = await ReadPublicVideoPost(JPublicAddress(source), site, token);
        if (text == null) return null;
        var result = new Package { Source = source, Destination = destination };
        string label = EGalleryTitle(landing, text);
        long? size;
        if (site == MegaWrzuta)
        {
            string count = FilePageValue(MegaWrzutaCount, text);
            if (count == "0") return null;
            bool bundle = int.TryParse(count, out int files) && files > 1;
            string title = FilePageValue(bundle ? MegaWrzutaTitle : MegaWrzutaSingleName, text);
            if (title.Length > 0) label = title;
            if (bundle && !label.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) label += ".zip";
            size = ParseDataHuSize(FilePageValue(MegaWrzutaSize, text));
        }
        else
        {
            string title = FilePageValue(MegaGamesName, text);
            if (title.Length > 0) label = title;
            if (label.EndsWith(".zipd", StringComparison.OrdinalIgnoreCase)) label = label.Substring(0, label.Length - 1);
            size = ParseDataHuSize(FilePageValue(MegaGamesSize, text));
        }
        result.Name = FileNames.Safe(label);
        AddEGalleryFile(result, landing, result.Name, size);
        result.Files[0].HttpPolicy = new SavedHttpPolicy(site != MegaWrzuta, false, 0, ProbeRanges: site != MegaWrzuta, MaximumChunks: 1);
        return new[] { result };
    }

    private async Task<HttpResponseMessage> OpenMegaDpFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string password = SavedAccount.ReadProtectedValue(file.FFilePage?.ProtectedPassword);
        var (page, html, _, jar) = await ReadMegaDpPage(file.Url, password, token);
        var delivery = ReadMediaLink(page, MegaDpDelivery.Match(html).Groups["url"].Value);
        if (delivery == null) throw new IOException("The Mega DP share did not publish a download.");
        return await GetFollowing(delivery, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("The Mega DP file redirected to an invalid address.");
            if (target.Host == delivery.Host) request.Headers.Referrer = page;
            range(request, target);
        }, cookies: jar);
    }

    private async Task<HttpResponseMessage> OpenMegaPublishedFile(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        bool games = IsMegaGames(file.Url);
        string site = games ? MegaGames : MegaWrzuta;
        var jar = new CookieContainer();
        var original = JPublicAddress(file.Url);
        var origin = new Uri(original.GetLeftPart(UriPartial.Authority) + "/");
        Uri page = original;
        var initial = await GetFollowing(original, token, Configure, cookies: jar);
        if (!initial.IsSuccessStatusCode || !IsUnexpectedHtml(initial, file)) return initial;
        string html;
        using (initial)
        {
            page = initial.RequestMessage.RequestUri;
            if (!IsTakefileOrigin(origin, page)) throw new IOException("The publisher redirected to a website instead of a file.");
            html = await ReadText(initial.Content, token);
        }
        if (games && !MegaGamesTarget.IsMatch(page.AbsolutePath))
        {
            var target = LCatalogLink.Matches(html).Cast<Match>().Select(match => ReadMediaLink(page, match.Groups["url"].Value))
                .FirstOrDefault(address => IsTakefileOrigin(origin, address) && MegaGamesTarget.IsMatch(address.AbsolutePath));
            if (target != null)
            {
                var response = await GetFollowing(target, token, Configure, cookies: jar);
                if (!response.IsSuccessStatusCode || !IsUnexpectedHtml(response, file)) return response;
                using (response)
                {
                    page = response.RequestMessage.RequestUri;
                    if (!IsTakefileOrigin(origin, page)) throw new IOException("The publisher redirected to a website instead of a file.");
                    html = await ReadText(response.Content, token);
                }
            }
        }
        if (ShareChallenge.IsMatch(html))
        {
            var selected = !allowBrowser || RequestBrowserLink == null ? (null, null) : await RequestBrowserLink(page, token);
            if (!IsPublishedFileDelivery(selected.Item1) || selected.Item1 == page)
                throw new IOException($"Complete verification at {site} to continue the download.");
            return await GetFollowing(selected.Item1, token, Configure, cookies: jar);
        }
        var form = ReadRegionalForm(origin, page, html, (_, _) => true);
        if (form.Address == null) throw new IOException($"The {site} page did not provide a download form.");
        using var request = new HttpRequestMessage(HttpMethod.Post, form.Address) { Content = new FormUrlEncodedContent(form.Fields) };
        Configure(request, form.Address);
        string cookie = jar.GetCookieHeader(form.Address);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        var submitted = await SendForHeaders(request, token);
        if (submitted.Headers.TryGetValues("Set-Cookie", out var updates))
            foreach (string update in updates)
                try { jar.SetCookies(form.Address, update); }
                catch (CookieException) { }
        if ((int)submitted.StatusCode is 301 or 302 or 303 && submitted.Headers.Location is { } redirect)
        {
            var target = ReadMediaLink(form.Address, redirect.OriginalString);
            submitted.Dispose();
            if (target == null) throw new IOException($"The {site} form returned an invalid download address.");
            return await GetFollowing(target, token, Configure, cookies: jar);
        }
        if (!games || !submitted.IsSuccessStatusCode || !IsUnexpectedHtml(submitted, file)) return submitted;
        using (submitted) html = await ReadText(submitted.Content, token);
        var encoded = MegaGamesEncoded.Match(html);
        var host = MegaPublicLink.Decode(encoded.Groups["host"].Value);
        Uri address = host == null ? null : ReadMediaLink(page, Encoding.UTF8.GetString(host) +
            Uri.EscapeDataString(Uri.UnescapeDataString(encoded.Groups["path"].Value)));
        if (address == null) throw new IOException("MegaGames did not provide a file address.");
        return await GetFollowing(address, token, Configure, cookies: jar);

        void Configure(HttpRequestMessage message, Uri target)
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException($"The {site} download returned an invalid address.");
            if (IsTakefileOrigin(origin, target)) message.Headers.Referrer = page;
            range(message, target);
        }
    }
}
