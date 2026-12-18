using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string AnimeUltime = "anime-ultime.net";
    private static readonly Uri UltimeOrigin = new("https://www.anime-ultime.net/");
    private static readonly Regex UltimePath = new(
        @"\A/(?:(?<kind>file|info)-0-1/(?<id>[0-9]{1,20})(?:/(?<name>[^/]+))?|(?<kind>ddl)/(?<id>[0-9]{1,20})/orig/(?<name>[^/]+))/?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex UltimeSize = new(
        @"\bTaille\s*:\s*(?<amount>[0-9]+(?:[.,][0-9]+)?)\s*(?<unit>[KMGT][oObB]|[oObB])", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UltimeContainer = new(
        @"\bConteneur\s*:\s*(?<extension>mp4|mkv|avi|webm|flv|mov)\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UltimePremiumDate = new(
        @"\b[0-9]{1,2}\s+\p{L}+\s+20[0-9]{2}\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static Match UltimeSelection(Uri source) =>
        source is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(source) && source.Host is (AnimeUltime or "www.anime-ultime.net") ? UltimePath.Match(source.AbsolutePath) : null;

    private static bool IsUltimeAccount(SavedAccount account) => account is { Enabled: true, Provider: AnimeUltime } &&
        !string.IsNullOrWhiteSpace(account.Name) && !string.IsNullOrWhiteSpace(account.ProtectedSecret);

    private async Task<CookieContainer> OpenUltimeSession(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account == null) return jar;
        if (!IsUltimeAccount(account)) throw new IOException("Select an enabled Anime-Ultime account.");
        var (page, html) = await ReadScopedMemberPage(UltimeOrigin, UltimeOrigin, jar, token, siteName: "Anime-Ultime");
        var login = TakefileForms.Matches(html).Cast<Match>().FirstOrDefault(form =>
            ReadHtmlAttribute(form.Groups["attributes"].Value, "name") == "identification");
        if (login == null || Regex.IsMatch(login.Groups["body"].Value, @"\bdata-sitekey\s*=", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            throw new IOException("Anime-Ultime did not present a supported sign-in form.");
        string action = WebUtility.HtmlDecode(ReadHtmlAttribute(login.Groups["attributes"].Value, "action"));
        var address = action.Length == 0 ? page : new Uri(page, action);
        if (!IsTakefileOrigin(UltimeOrigin, address))
            throw new InvalidDataException("Anime-Ultime redirected its sign-in form outside the site.");
        var fields = new Dictionary<string, string>();
        foreach (Match input in TakefileInputs.Matches(login.Groups["body"].Value))
        {
            string attributes = input.Groups["attributes"].Value;
            string name = ReadHtmlAttribute(attributes, "name");
            if (name.Length > 0 && ReadHtmlAttribute(attributes, "type") == "hidden")
                fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "value"));
        }
        fields["Indexlogin"] = account.Name;
        fields["Indexpassword"] = account.Secret();
        var (_, result) = await ReadScopedMemberPage(UltimeOrigin, address, jar, token, fields, "Anime-Ultime");
        if (result.IndexOf("/disconnect", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("Anime-Ultime did not accept the saved credentials.");
        return jar;
    }

    private async Task CheckAnimeUltimeAccount(SavedAccount account, CancellationToken token)
    {
        var jar = await OpenUltimeSession(account, token);
        var (_, profile) = await ReadScopedMemberPage(UltimeOrigin, new Uri(UltimeOrigin, "premium-0-1"), jar, token, siteName: "Anime-Ultime");
        string date = UltimePremiumDate.Match(profile).Value;
        account.EngineStatus = DateTime.TryParse(date, CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None, out var expiry) &&
            expiry.Date >= DateTime.Today ? "Premium account" : "Signed in";
    }

    private static IEnumerable<Uri> UltimeLinks(Uri page, string html)
    {
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (href.Length > 0 && Uri.TryCreate(page, href, out var link) && UltimeSelection(link)?.Success == true)
                yield return link;
        }
    }

    private async Task<(DownloadFile File, Uri Delivery, CookieContainer Session)> ReadUltimeFile(string id, SavedAccount account,
        CancellationToken token)
    {
        var session = await OpenUltimeSession(account, token);
        var (page, html) = await ReadScopedMemberPage(UltimeOrigin, new Uri(UltimeOrigin, "info-0-1/" + id),
            session, token, siteName: "Anime-Ultime");
        if (UltimeSelection(page)?.Groups["id"].Value != id) return default;
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        string extension = UltimeContainer.Match(html).Groups["extension"].Value.ToLowerInvariant();
        if (extension.Length == 0) extension = "mp4";
        var size = UltimeSize.Match(html);
        string label = size.Groups["amount"].Value.Replace(',', '.') + " " +
            size.Groups["unit"].Value.ToUpperInvariant().Replace('O', 'B');
        var file = new DownloadFile
        {
            Name = FileNames.Safe(title.Length == 0 ? id : title) + "." + extension, Url = page,
            Size = ReadPublishedSize(label), HasEstimatedSize = true, Category = FileCategory.Video, UltimeAccountName = account?.Name,
            RequiresAccount = account != null,
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
        };
        var delivery = UltimeLinks(page, html).FirstOrDefault(link =>
        {
            var published = UltimeSelection(link);
            return published?.Groups["id"].Value == id && published.Groups["kind"].Value == "ddl";
        });
        return (file, delivery, session);
    }

    private async Task<Package> DiscoverAnimeUltime(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var selection = UltimeSelection(source);
        if (selection?.Success != true || account != null && !IsUltimeAccount(account)) return null;
        string id = selection.Groups["id"].Value;
        if (selection.Groups["kind"].Value != "file")
        {
            var (file, _, _) = await ReadUltimeFile(id, account, token);
            if (file == null) return null;
            var result = new Package { Source = file.Url, Destination = destination, Name = file.Name, Account = account };
            result.Files.Add(file);
            return result;
        }
        var session = await OpenUltimeSession(account, token);
        var (page, html) = await ReadScopedMemberPage(UltimeOrigin, new Uri(UltimeOrigin, "file-0-1/" + id),
            session, token, siteName: "Anime-Ultime");
        if (UltimeSelection(page)?.Groups["id"].Value != id) return null;
        var package = new Package
        {
            Source = page, Destination = destination, Name = FileNames.Safe(WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value)),
            UseSubfolder = true, Account = account
        };
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in UltimeLinks(page, html))
        {
            var item = UltimeSelection(entry);
            string video = item.Groups["id"].Value;
            if (item.Groups["kind"].Value != "info" || !ids.Add(video)) continue;
            string title = Uri.UnescapeDataString(item.Groups["name"].Value).Replace('-', ' ').Trim();
            package.Files.Add(new DownloadFile
            {
                Url = new Uri(UltimeOrigin, "info-0-1/" + video), Name = FileNames.Safe(title.Length == 0 ? video : title) + ".mp4",
                Category = FileCategory.Video, UltimeAccountName = account?.Name, RequiresAccount = account != null,
                HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
            });
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<Dictionary<string, object>> AuthorizeUltimeDownload(Uri page, string id, CookieContainer session, CancellationToken token)
    {
        var endpoint = new Uri(UltimeOrigin, "ddl/authorized_download.php");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        string cookie = session.GetCookieHeader(endpoint);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["idfile"] = id, ["type"] = "orig" });
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType == "text/html")
            throw new IOException("Anime-Ultime did not authorize the download.");
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
            foreach (string value in cookies)
                try { session.SetCookies(endpoint, value); }
                catch (CookieException) { }
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<HttpResponseMessage> OpenAnimeUltime(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        if (file.UltimeAccountName != null && !string.Equals(file.UltimeAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved Anime-Ultime account for this download.");
        string id = UltimeSelection(file.Url)?.Groups["id"].Value;
        if (string.IsNullOrEmpty(id)) throw new InvalidDataException("The saved Anime-Ultime video address is invalid.");
        var (current, address, session) = await ReadUltimeFile(id, file.UltimeAccountName == null ? null : account, token);
        if (current == null) throw new FileNotFoundException("Anime-Ultime no longer lists this video.");
        return await OpenUltimeDelivery(file, id, current.Url, address, session, setRange, token);
    }

    private async Task<HttpResponseMessage> OpenUltimeDelivery(DownloadFile file, string id, Uri page, Uri address,
        CookieContainer session, Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        if (file.UltimeAccountName == null) address = null;
        if (address == null)
        {
            var reply = await AuthorizeUltimeDownload(page, id, session, token);
            string link = Get(reply, "link");
            if (string.IsNullOrWhiteSpace(link) && Number(reply, "wait") is > 0 and <= 600)
            {
                await Task.Delay(TimeSpan.FromSeconds(Number(reply, "wait").Value), token);
                link = Get(await AuthorizeUltimeDownload(page, id, session, token), "link");
            }
            if (string.IsNullOrWhiteSpace(link) || !Uri.TryCreate(page, link, out address))
                throw new IOException("Anime-Ultime did not grant a file link. Try again later.");
        }
        if (address.Scheme == "http" && address.IsDefaultPort && IsHost(address, AnimeUltime))
            address = new UriBuilder(address) { Scheme = "https", Port = -1 }.Uri;
        var response = await GetFollowing(address, token, (request, uri) =>
        {
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !IsHost(uri, AnimeUltime))
                throw new InvalidDataException("Anime-Ultime redirected outside its file service.");
            if (uri.Host == UltimeOrigin.Host)
            {
                string cookie = session.GetCookieHeader(uri);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            setRange(request, uri);
        });
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json"))
        {
            using (response) throw new IOException("Anime-Ultime returned a page instead of the requested file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedUltime(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var selection = UltimeSelection(file.Url);
        if (selection?.Success != true || selection.Groups["kind"].Value == "file" ||
            account != null && !IsUltimeAccount(account)) return null;
        try
        {
            string id = selection.Groups["id"].Value;
            var (candidate, delivery, session) = await ReadUltimeFile(id, account, token);
            if (candidate == null) return null;
            bool exactSize = file.Size.HasValue && !file.HasEstimatedSize;
            if (!string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) &&
                (!exactSize || !FileNames.Extension(file.Name).Equals(FileNames.Extension(candidate.Name), StringComparison.OrdinalIgnoreCase)))
                return null;
            if (exactSize)
            {
                using var response = await OpenUltimeDelivery(candidate, id, candidate.Url, delivery, session, (request, _) =>
                {
                    request.Headers.Range = new RangeHeaderValue(0, 0);
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                }, token);
                if (response.StatusCode != HttpStatusCode.PartialContent ||
                    response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range || range.Length != file.Size)
                    return null;
                candidate.Size = file.Size;
                candidate.HasEstimatedSize = false;
            }
            candidate.Name = file.Name;
            candidate.Checksum = ReadQueuedChecksum(file);
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
