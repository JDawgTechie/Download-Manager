using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Doci = "doci.pl";
    private static readonly Uri DociOrigin = new("https://doci.pl/");
    private static readonly Regex DociIdentifier = new(
        """\bdata-(?:file|item)-id\s*=\s*["']?(?<id>[0-9]{1,15})\b|https://stream\.doci\.pl/pdf/(?<id>[0-9]{1,15})\b""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DociTitle = new(@"<h1\b[^>]*>(?<title>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DociSize = new(
        @"Rozmiar\s*:?\s*(?:</td>\s*<td[^>]*>\s*)?(?<size>[0-9.,]+\s*(?:[KMGT]?B))",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DociArticle = new(
        """<article\b(?<attributes>[^>]*)>(?<body>.*?)</article>""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DociItem = new(
        @"\A/[^/]+/(?:[^/]+/)*[^/,]+,[df][a-z0-9]+/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsDociPage(Uri source) => IsPostVideoAddress(source, Doci) &&
        source.AbsolutePath is not ("/" or "/regulations-pl" or "/contact") &&
        !source.AbsolutePath.StartsWith("/account/", StringComparison.OrdinalIgnoreCase) &&
        !source.AbsolutePath.StartsWith("/download/", StringComparison.OrdinalIgnoreCase);

    private async Task<Dictionary<string, object>> DociJson(string endpoint, object body, CookieContainer jar, CancellationToken token)
    {
        var address = new Uri(DociOrigin, endpoint);
        using var request = new HttpRequestMessage(HttpMethod.Post, address);
        string cookie = jar.GetCookieHeader(address);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = new StringContent(new JavaScriptSerializer().Serialize(body), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
            foreach (string value in cookies)
                try { jar.SetCookies(address, value); }
                catch (CookieException) { }
        if (!response.IsSuccessStatusCode) throw new IOException($"Doci returned HTTP {(int)response.StatusCode}.");
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<CookieContainer> OpenDociSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Doci }) throw new IOException("Select a Doci account.");
        string secret = account.Secret()?.TrimStart();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter a Doci password or browser cookies.");
        var jar = new CookieContainer();
        if (secret.StartsWith("[", StringComparison.Ordinal) || IsAbbyWintersCookie(secret))
        {
            ImportTakefileSession(jar, DociOrigin, secret, Doci);
            var (_, profile) = await ReadScopedMemberPage(DociOrigin, DociOrigin, jar, token, siteName: "Doci");
            if (profile.IndexOf("btnLogout", StringComparison.OrdinalIgnoreCase) < 0)
                throw new IOException("Doci did not accept the saved session.");
        }
        else
        {
            var (_, login) = await ReadScopedMemberPage(DociOrigin, DociOrigin, jar, token, siteName: "Doci");
            if (ShareChallenge.IsMatch(login)) throw new IOException("Sign in to Doci in your browser and enter the session cookies.");
            var result = await DociJson("account/signin_set", new
            {
                email_login = account.Name, password_login = secret, provider_login = "", remember_login = 1
            }, jar, token);
            if (!ArdFlag(result, "success")) throw new IOException("Doci did not accept the saved credentials.");
        }
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverDoci(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsDociPage(source) || account != null && account.Provider != Doci) return null;
        var canonical = new Uri(DociOrigin, source.AbsolutePath);
        var package = new Package { Source = canonical, Destination = destination, Account = account };
        var pending = new Queue<(Uri Address, string Folder)>();
        var visited = new HashSet<Uri>();
        pending.Enqueue((canonical, null));
        while (pending.Count > 0 && visited.Count < 1000)
        {
            var item = pending.Dequeue();
            if (!visited.Add(item.Address)) continue;
            var (page, html) = await ReadPublicVideoPost(item.Address, Doci, token);
            if (html == null || ShareChallenge.IsMatch(html)) continue;
            string title = WebUtility.HtmlDecode(DociTitle.Match(html).Groups["title"].Value).Trim();
            string id = DociIdentifier.Match(html).Groups["id"].Value;
            if (title.Length == 0) title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
            if (title.Length == 0) title = Uri.UnescapeDataString(page.Segments.Last().Trim('/'));
            if (id.Length > 0)
            {
                string name = FileNames.Safe(Path.HasExtension(title) ? title : title + ".pdf");
                string byteLabel = DociSize.Match(html).Groups["size"].Value;
                long? size = ParseDataHuSize(byteLabel);
                package.Name ??= name;
                package.Files.Add(new DownloadFile
                {
                    Url = item.Address, Name = name, Size = size,
                    HasEstimatedSize = size.HasValue && (byteLabel.IndexOfAny(new[] { '.', ',' }) >= 0 ||
                        DataHuSize.Match(byteLabel).Groups["unit"].Length > 1),
                    Category = FileNames.Category(name), RelativeFolder = item.Folder, RequiresAccount = account != null,
                    DociFileId = id, HttpPolicy = new SavedHttpPolicy(true, false, 0),
                    FileAccount = account == null ? null : new DownloadAccount(account.Provider, account.Name)
                });
                continue;
            }
            if (!expand) continue;
            package.Name ??= FileNames.Safe(title);
            foreach (Match article in DociArticle.Matches(html))
            {
                string className = ReadHtmlAttribute(article.Groups["attributes"].Value, "class");
                if (!className.Split(' ').Contains("elem")) continue;
                foreach (Match row in AlphaEpisodeAnchors.Matches(article.Groups["body"].Value))
                {
                    string href = WebUtility.HtmlDecode(ReadHtmlAttribute(row.Groups["attributes"].Value, "href"));
                    if (!Uri.TryCreate(page, href, out var link) || !IsPostVideoAddress(link, Doci) ||
                        !DociItem.IsMatch(link.AbsolutePath)) continue;
                    var address = new Uri(DociOrigin, link.AbsolutePath);
                    bool folder = Regex.IsMatch(link.AbsolutePath.TrimEnd('/'), @",d[a-z0-9]+\z", RegexOptions.IgnoreCase);
                    string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(row.Groups["label"].Value, "")).Trim();
                    if (label.Length == 0) label = link.Segments.Last().Trim('/');
                    pending.Enqueue((address, folder ? Path.Combine(item.Folder ?? "", FileNames.Safe(label)) : item.Folder));
                    break;
                }
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedDoci(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize ||
            (saved.RequiresAccount || account != null) && account is not { Enabled: true, Provider: Doci } ||
            saved.FileAccount is { } bound && (account?.Provider != bound.Provider ||
                !string.Equals(account?.Name, bound.Name, StringComparison.OrdinalIgnoreCase))) return null;
        var properties = ReadQueuedProperties(saved);
        string id = saved.DociFileId ?? Get(properties, "file_id") ?? Get(ReadProviderJsonObject(saved.EngineLink), "file_id");
        var pages = ReadQueuedStreamPages(saved, source, address => IsDociPage(address) &&
            (address.Host == Doci || address.Host == "www.doci.pl"))
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        if (pages.Length > 1) return null;
        var page = pages.SingleOrDefault()?.First();
        DownloadFile candidate;
        if (page != null)
            candidate = (await DiscoverDoci(page, destination, account, false, token))?.Files.SingleOrDefault();
        else
        {
            if (!long.TryParse(id, out long number) || number <= 0 || !IsPostVideoAddress(saved.Url, Doci)) return null;
            candidate = new DownloadFile
            {
                Url = new Uri(DociOrigin, "download/payment_info?file_id=" + id), DociFileId = id, Name = saved.Name,
                Category = saved.Category, RequiresAccount = account != null,
                FileAccount = account == null ? null : new DownloadAccount(Doci, account.Name),
                HttpPolicy = new SavedHttpPolicy(true, false, 0)
            };
        }
        if (candidate == null || !string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase) ||
            id != null && candidate.DociFileId != id) return null;
        if (candidate.HasEstimatedSize || !candidate.Size.HasValue)
        {
            using var response = await OpenDoci(candidate, account, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token);
            if (!response.IsSuccessStatusCode ||
                response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return null;
            if (page == null)
            {
                string name = response.Content.Headers.ContentDisposition?.FileNameStar ??
                    response.Content.Headers.ContentDisposition?.FileName?.Trim('"');
                if (name == null || !string.Equals(FileNames.Safe(name), saved.Name, StringComparison.OrdinalIgnoreCase))
                    return null;
            }
            candidate.Size = response.StatusCode switch
            {
                HttpStatusCode.PartialContent when response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range
                    => range.Length,
                HttpStatusCode.OK => response.Content.Headers.ContentLength,
                _ => null
            };
            candidate.HasEstimatedSize = false;
        }
        candidate.RelativeFolder = saved.RelativeFolder ?? candidate.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenDoci(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (!long.TryParse(file.DociFileId, out long id) || id <= 0 ||
            (!IsDociPage(file.Url) && file.Url != new Uri(DociOrigin, "download/payment_info?file_id=" + file.DociFileId)))
            throw new InvalidDataException("The saved Doci file is invalid.");
        if (file.FileAccount is { } bound && (account?.Provider != bound.Provider ||
            !string.Equals(account?.Name, bound.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the Doci account used to add this file.");
        var jar = file.RequiresAccount ? await OpenDociSession(account, token) : new CookieContainer();
        var data = await DociJson("download/payment_info", new
        {
            code = "", download_from_dir = 0, file_id = id, item_id = id, item_type = 1, menu_visible = 0, no_headers = 1
        }, jar, token);
        if (!ArdFlag(data, "success")) throw new IOException("Doci did not authorize the file download.");
        var details = Map(Map(data, "response"), "download_data");
        string url = Get(details, "download_url");
        string time = Get(details, "time");
        if (url != null && url.EndsWith("/", StringComparison.Ordinal) && time != null &&
            Regex.IsMatch(time, @"\A[a-z0-9_-]{1,100}\z", RegexOptions.IgnoreCase)) url += file.DociFileId + "/" + time;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != "https" || !IsPostVideoAddress(address, Doci))
            throw new InvalidDataException("Doci did not return a secure download address.");
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsPostVideoAddress(target, Doci))
                throw new InvalidDataException("Doci redirected outside its download service.");
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Doci returned a page instead of the file.");
        }
        return RequireSavedDeliverySize(response, file, "Doci");
    }
}
