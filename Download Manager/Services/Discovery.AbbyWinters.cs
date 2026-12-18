using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string AbbyWinters = "abbywinters.com";
    private static readonly Uri AbbyWintersOrigin = new("https://www.abbywinters.com/");
    private static readonly Regex AbbyWintersPath = new(
        @"\A/(?<folder>[A-Za-z0-9_-]{1,150}/[A-Za-z0-9_-]{1,150}/[A-Za-z0-9_-]{1,150})(?:/(?<kind>images/stills|video/[A-Za-z0-9_-]{1,150}))?/?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex AbbyWintersLinks = new(@"<a\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AbbyWintersSources = new(
        """\bdata-sources\s*=\s*(?<quote>["'])(?<data>.*?)\k<quote>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex AbbyWintersExpiry = new(
        @"<th>\s*Rebill date\s*:?\s*</th>\s*<td>(?<date>[^<]+)</td>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsAbbyWintersCookie(string value) =>
        value is { Length: > 0 and <= 4096 } && SavedCookiePairs.IsMatch(value);

    internal static string ReadAbbyWintersCookieHeader(string value)
    {
        string header = value?.Trim() ?? "";
        return header.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)
            ? header.Substring("Cookie:".Length).TrimStart() : header;
    }

    private static string AbbyWintersSession(SavedAccount account)
    {
        if (account?.Provider != AbbyWinters || !account.Enabled) return null;
        string cookie = ReadAbbyWintersCookieHeader(SavedAccount.ReadProtectedValue(account.ProtectedAbbyWintersSession));
        if (cookie.Length == 0)
        {
            string legacy = account.Secret();
            if (legacy.TrimStart().StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
                cookie = ReadAbbyWintersCookieHeader(legacy);
        }
        return IsAbbyWintersCookie(cookie) ? cookie : null;
    }

    private static Uri AbbyWintersPage(Uri source)
    {
        if (source == null || !IsWeb(source) || !source.IsDefaultPort || source.UserInfo.Length != 0 ||
            source.Host is not (AbbyWinters or "www.abbywinters.com") || !AbbyWintersPath.IsMatch(source.AbsolutePath))
            return null;
        return new Uri(AbbyWintersOrigin, source.AbsolutePath.TrimEnd('/'));
    }

    private static bool AbbyWintersStorage(Uri target) => target.Scheme == "https" && target.IsDefaultPort &&
        target.UserInfo.Length == 0 && IsHost(target, AbbyWinters);

    private async Task<string> ReadAbbyWintersPage(Uri source, string cookie, CancellationToken token)
    {
        using var response = await GetFollowing(source, token, (request, address) =>
        {
            if (!AbbyWintersStorage(address) || address.Host != AbbyWintersOrigin.Host)
                throw new IOException("The member page redirected outside the signed-in site.");
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        });
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new FileNotFoundException("The member page is unavailable.");
        response.EnsureSuccessStatusCode();
        string html = await ReadText(response.Content, token);
        if (!AbbyWintersLinks.Matches(html).Cast<Match>().Any(link =>
            Uri.TryCreate(AbbyWintersOrigin, WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href")),
                out var address) && address.Host == AbbyWintersOrigin.Host && address.AbsolutePath.TrimEnd('/') == "/logout"))
            throw new IOException("Sign in on the provider’s site and update the saved browser session.");
        return html;
    }

    private async Task CheckAbbyWintersAccount(SavedAccount account, string cookie, CancellationToken token)
    {
        string html = await ReadAbbyWintersPage(new Uri(AbbyWintersOrigin, "myaccount/subscriptions"), cookie, token);
        string date = WebUtility.HtmlDecode(AbbyWintersExpiry.Match(html).Groups["date"].Value).Trim();
        account.EngineStatus = DateTimeOffset.TryParseExact(date, "dd MMM yyyy", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out var expiration) && expiration > DateTimeOffset.Now ? "Premium account" : "Member session";
        account.EngineUnlimitedTraffic = true;
    }

    private static bool TryAbbyWintersFile(Uri page, string link, out Uri address)
    {
        if (!string.IsNullOrEmpty(link) && Uri.TryCreate(page, WebUtility.HtmlDecode(link), out address) &&
            AbbyWintersStorage(address) && address.AbsolutePath.Length > 1) return true;
        address = null;
        return false;
    }

    private static Uri[] AbbyWintersMedia(Uri page, string html, bool includeVideoRenditions = false)
    {
        if (AbbyWintersPath.Match(page.AbsolutePath).Groups["kind"].Value == "images/stills")
            return AbbyWintersLinks.Matches(html).Cast<Match>()
                .Select(link => link.Groups["attributes"].Value)
                .Where(attrs => ReadHtmlAttribute(attrs, "class").Split(' ').Contains("card-thumb"))
                .Select(attrs => TryAbbyWintersFile(page, ReadHtmlAttribute(attrs, "href"), out var address) ? address : null)
                .ToArray();

        string json = WebUtility.HtmlDecode(AbbyWintersSources.Match(html).Groups["data"].Value);
        if (json.Length == 0) return Array.Empty<Uri>();
        var sources = new JavaScriptSerializer().Deserialize<Dictionary<string, object>[]>(json);
        if (sources == null) return Array.Empty<Uri>();
        var renditions = includeVideoRenditions ? sources : sources.Skip(Math.Max(0, sources.Length - 1));
        return renditions
            .Select(source => TryAbbyWintersFile(page, Get(source, "src"), out var address) ? address : null)
            .Where(address => address != null).ToArray();
    }

    private static DownloadFile AbbyWintersFile(Uri page, Uri address, int position, string accountName)
    {
        string name = Uri.UnescapeDataString(address.Segments.Last());
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(new[] { '/', '\\' }) >= 0)
            return null;
        return new DownloadFile
        {
            Url = new UriBuilder(page) { Fragment = position < 0 ? "" : "image-" + position.ToString(CultureInfo.InvariantCulture) }.Uri,
            Name = name, Category = FileNames.Category(name), RequiresAccount = true,
            AbbyWintersFile = new AbbyWintersDownload(accountName, position, name)
            {
                MediaPathDigest = AbbyWintersMediaPathDigest(address)
            },
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
        };
    }

    private static string AbbyWintersMediaPathDigest(Uri address)
    {
        using var sha = SHA256.Create();
        return Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(address.AbsolutePath)));
    }

    private async Task<Package> DiscoverAbbyWinters(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var page = AbbyWintersPage(source);
        if (page == null || AbbyWintersSession(account) is not { } cookie) return null;
        var package = new Package
        {
            Source = page, Destination = destination, Account = account,
            Name = AbbyWintersPath.Match(page.AbsolutePath).Groups["folder"].Value.Replace("/", " - ").Replace('_', ' ')
        };
        var seen = new HashSet<Uri>();
        var pending = new Queue<Uri>();
        seen.Add(page);
        pending.Enqueue(page);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var current = pending.Dequeue();
            string html = await ReadAbbyWintersPage(current, cookie, token);
            string kind = AbbyWintersPath.Match(current.AbsolutePath).Groups["kind"].Value;
            if (kind.Length == 0)
            {
                foreach (Match link in AbbyWintersLinks.Matches(html))
                {
                    string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                    if (!Uri.TryCreate(current, href, out var candidate) || AbbyWintersPage(candidate) is not { } media ||
                        !media.AbsolutePath.StartsWith(current.AbsolutePath + "/", StringComparison.Ordinal) || !seen.Add(media))
                        continue;
                    if (seen.Count > 1000) return null;
                    pending.Enqueue(media);
                }
                continue;
            }
            var addresses = AbbyWintersMedia(current, html);
            for (int i = 0; i < addresses.Length; i++)
            {
                if (addresses[i] == null) continue;
                var file = AbbyWintersFile(current, addresses[i], kind == "images/stills" ? i : -1, account.Name);
                if (file != null) package.Files.Add(file);
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenAbbyWintersFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var selection = file.AbbyWintersFile;
        if (!string.Equals(selection.AccountName, account?.Name, StringComparison.OrdinalIgnoreCase) ||
            AbbyWintersSession(account) is not { } cookie || AbbyWintersPage(file.Url) is not { } page)
            throw new IOException("The saved member session for this file is unavailable.");
        var files = AbbyWintersMedia(page, await ReadAbbyWintersPage(page, cookie, token),
            includeVideoRenditions: selection.MediaPathDigest != null);
        int index = Math.Max(0, selection.PictureIndex);
        Uri address;
        if (selection.MediaPathDigest is { } savedPath)
        {
            var matches = files.Where(candidate => candidate != null && AbbyWintersMediaPathDigest(candidate) == savedPath)
                .GroupBy(candidate => candidate.IdnHost, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First()).Take(2).ToArray();
            address = matches.Length == 1 ? matches[0] : null;
        }
        else
        {
            address = index < files.Length ? files[index] : null;
        }
        if (address == null || Uri.UnescapeDataString(address.Segments.Last()) != selection.OriginalName)
            throw new IOException("The member page no longer identifies the selected file.");
        var response = await GetFollowing(address, token, (request, uri) =>
        {
            if (!AbbyWintersStorage(uri)) throw new IOException("The member download redirected outside the delivery service.");
            if (uri.Host == AbbyWintersOrigin.Host) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            setRange(request, uri);
        });
        if (response.IsSuccessStatusCode &&
            response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json"))
        {
            using (response) throw new IOException("The member site returned a page instead of the requested file.");
        }
        return RequireSavedDeliverySize(response, file, AbbyWinters);
    }

    private async Task<DownloadFile> ResolveQueuedAbbyWinters(DownloadFile file, Uri source, SavedAccount account,
        CancellationToken token)
    {
        if (AbbyWintersSession(account) is not { } cookie || file.FileAccount?.Matches(account) == false ||
            file.AbbyWintersFile?.AccountName is { } owner && !string.Equals(owner, account.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var properties = ReadQueuedProperties(file);
            var originals = ReadQueuedStreamPages(file, source, address => AbbyWintersPage(address) != null)
                .Select(AbbyWintersPage)
                .Append(AbbyWintersPage(DirectHttpAddress(Get(properties, "mainlink"))))
                .Where(address => address != null).Distinct().Take(2).ToArray();
            var page = originals.Length == 1 ? originals[0] : null;
            if (page == null) return null;
            string kind = AbbyWintersPath.Match(page.AbsolutePath).Groups["kind"].Value;
            if (kind.Length == 0) return null;
            var files = AbbyWintersMedia(page, await ReadAbbyWintersPage(page, cookie, token), includeVideoRenditions: true);
            var originalAddress = DirectHttpAddress(Get(properties, "directurl")) ??
                (AbbyWintersPage(file.Url) == null ? file.Url : null);
            bool hasOriginalPath = originalAddress != null && AbbyWintersStorage(originalAddress);
            string pathDigest = file.AbbyWintersFile?.MediaPathDigest;
            var matches = files.Where(address => address != null && (pathDigest != null
                ? AbbyWintersMediaPathDigest(address) == pathDigest : hasOriginalPath
                ? address.AbsolutePath.Equals(originalAddress.AbsolutePath, StringComparison.Ordinal)
                : string.Equals(Uri.UnescapeDataString(address.Segments.Last()), file.Name, StringComparison.Ordinal)))
                .GroupBy(address => address.GetLeftPart(UriPartial.Path), StringComparer.Ordinal)
                .Select(group => group.First()).Take(2).ToArray();
            if (matches.Length != 1) return null;
            var selected = matches[0];
            if (!hasOriginalPath && pathDigest == null && kind == "images/stills" &&
                (!int.TryParse(Get(properties, "image_position"), NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                 index != Array.IndexOf(files, selected))) return null;
            var candidate = AbbyWintersFile(page, selected, kind == "images/stills" ? Array.IndexOf(files, selected) : -1, account.Name);
            if (candidate == null) return null;
            candidate.RelativeFolder = file.RelativeFolder;
            BindFileToAccount(candidate, account);
            using (var probe = await OpenRepresentationProbe(candidate, account, token))
            {
                var range = probe.Content?.Headers.ContentRange;
                candidate.Size = probe.StatusCode switch
                {
                    HttpStatusCode.OK => probe.Content?.Headers.ContentLength,
                    HttpStatusCode.PartialContent when range is { Unit: "bytes", From: 0, To: 0 } => range.Length,
                    _ => null
                };
            }
            if (candidate.Size == null) return null;
            return RestoreIdentifiedQueuedFile(file, candidate, QueuedChecksum(file, properties));
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or
            InvalidDataException or TimeoutException or ArgumentException or InvalidOperationException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
