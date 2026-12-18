using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed record AnimeOutPublicDownload(string OriginalName, Uri Delivery)
{
    public AnimeOutPublicDownload() : this(null, null) { }
}

internal sealed partial class Discovery
{
    internal const string AnimeOut = "animeout.xyz";
    private static readonly Uri AnimeOutLogin = new("https://ddl.animeout.com/");
    private static readonly Regex AnimeOutStatus = new(
        @">\s*You are Logged In\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AnimeOutContinuation = new(
        """["'](?<url>(?:https?://ddl\.animeout\.(?:xyz|com))?/public\.php\?[^"'<>\s]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AnimeOutPublishedDelivery = new(
        """\bvar\s+url\s*=\s*["'](?<url>[^"'<>\s]+)["']\s*;""", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsAnimeOutSite(Uri address) => address is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(address) && (IsHost(address, AnimeOut) || IsHost(address, "animeout.com"));

    private static bool IsAnimeOutSource(Uri address) => IsAnimeOutSite(address) &&
        address.AbsolutePath.StartsWith("/series/", StringComparison.Ordinal) &&
        FileNames.Category(address.AbsolutePath) == FileCategory.Video;

    private static bool IsAnimeOutAccount(SavedAccount account) =>
        account is { Provider: AnimeOut or "animeout.com", Enabled: true } &&
        !string.IsNullOrWhiteSpace(account.Name) && !string.IsNullOrWhiteSpace(account.ProtectedSecret);

    private async Task<CookieContainer> OpenAnimeOutSession(SavedAccount account, Uri origin, CancellationToken token)
    {
        if (!IsAnimeOutAccount(account) || !IsAnimeOutSite(origin) ||
            origin.Host is not ("ddl.animeout.com" or "ddl.animeout.xyz"))
            throw new IOException("Select an enabled AnimeOut account for the download site.");
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "index.php"), jar, token, siteName: "AnimeOut");
        if (AnimeOutStatus.IsMatch(html)) return jar;
        var login = TakefileForms.Matches(html).Cast<Match>().FirstOrDefault(form =>
            TakefileInputs.Matches(form.Groups["body"].Value).Cast<Match>().Any(input =>
                ReadHtmlAttribute(input.Groups["attributes"].Value, "name") == "password"));
        if (login == null || Regex.IsMatch(login.Groups["body"].Value, @"\bdata-sitekey\s*=", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            throw new IOException("AnimeOut did not publish a supported sign-in form.");
        string action = WebUtility.HtmlDecode(ReadHtmlAttribute(login.Groups["attributes"].Value, "action"));
        var endpoint = action.Length == 0 ? page : new Uri(page, action);
        if (!IsTakefileOrigin(origin, endpoint) || endpoint.AbsolutePath is not ("/index.php" or "/"))
            throw new InvalidDataException("AnimeOut redirected sign-in outside its download service.");
        var fields = new Dictionary<string, string>();
        foreach (Match input in TakefileInputs.Matches(login.Groups["body"].Value))
        {
            string attributes = input.Groups["attributes"].Value;
            string name = ReadHtmlAttribute(attributes, "name");
            if (name.Length > 0 && ReadHtmlAttribute(attributes, "type") == "hidden")
                fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "value"));
        }
        fields["username"] = account.Name;
        fields["password"] = account.Secret();
        var (_, profile) = await ReadScopedMemberPage(origin, endpoint, jar, token, fields, "AnimeOut");
        if (!AnimeOutStatus.IsMatch(profile)) throw new IOException("AnimeOut did not accept the saved credentials.");
        return jar;
    }

    private async Task CheckAnimeOutAccount(SavedAccount account, CancellationToken token)
    {
        await OpenAnimeOutSession(account, AnimeOutLogin, token);
        account.EngineStatus = "Signed in";
    }

    private static Uri SecureAnimeOut(Uri source) => new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;

    private static bool IsAnimeOutDelivery(Uri address) => IsAnimeOutSite(address) && address.Scheme == "https";

    private async Task<Uri> ReadAnimeOutPublicDelivery(Uri source, CancellationToken token)
    {
        async Task<(Uri Page, string Html)> ReadPage(Uri address, Func<Uri, bool> allowed)
        {
            using var response = await GetFollowing(address, token, (_, next) =>
            {
                if (!IsAnimeOutDelivery(next) || !allowed(next))
                    throw new InvalidDataException("AnimeOut redirected outside the selected file page.");
            });
            return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"
                ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
        }

        bool IsContinuation(Uri address) => IsAnimeOutDelivery(address) &&
            address.Host is ("ddl.animeout.xyz" or "ddl.animeout.com") && address.AbsolutePath == "/public.php" && address.Query.Length > 1;
        var (page, html) = await ReadPage(source, next => next.AbsolutePath == source.AbsolutePath || IsContinuation(next));
        if (html == null) return null;
        if (!IsContinuation(page))
        {
            var continuation = AnimeOutContinuation.Matches(html).Cast<Match>()
                .Select(match => Uri.TryCreate(page, WebUtility.HtmlDecode(match.Groups["url"].Value), out var next) &&
                    IsAnimeOutSite(next) ? SecureAnimeOut(next) : null)
                .Where(IsContinuation).Distinct().Take(2).ToArray();
            if (continuation.Length != 1) return null;
            var selected = continuation[0];
            (page, html) = await ReadPage(selected, next => IsContinuation(next) && next.Query == selected.Query);
            if (html == null) return null;
        }
        var links = AnimeOutPublishedDelivery.Matches(html).Cast<Match>()
            .Select(match => Uri.TryCreate(page, WebUtility.HtmlDecode(match.Groups["url"].Value), out var delivery) &&
                IsAnimeOutSite(delivery) ? SecureAnimeOut(delivery) : null)
            .Where(delivery => delivery != null && delivery != source && !IsContinuation(delivery)).Distinct().Take(2).ToArray();
        return links.Length == 1 ? links[0] : null;
    }

    private async Task<Package> SelectAnimeOutPublicFile(Uri source, string destination, bool allowBrowser, CancellationToken token)
    {
        Uri delivery = null;
        try { delivery = await ReadAnimeOutPublicDelivery(source, token); }
        catch (InvalidDataException) when (!token.IsCancellationRequested) { }
        Package package = null;
        if (delivery != null)
            package = await DiscoverHttpAttachment(source, delivery, destination, token, IsAnimeOutDelivery,
                getOnUnsupportedHead: true, allowInline: true);
        if (package == null && allowBrowser && RequestBrowserLink != null)
        {
            var (browser, _) = await RequestBrowserLink(source, token);
            if (!IsAnimeOutSite(browser)) return null;
            package = await DiscoverHttpAttachment(source, SecureAnimeOut(browser), destination, token, IsAnimeOutDelivery,
                getOnUnsupportedHead: true, allowInline: true);
        }
        if (package?.Files.SingleOrDefault() is { } result)
        {
            result.AnimeOutPublicFile = new AnimeOutPublicDownload(result.Name, result.Url);
            result.Url = source;
            result.HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, MaximumActiveFiles: 1);
        }
        return package;
    }

    private async Task<Package> DiscoverAnimeOut(Uri source, string destination, SavedAccount account, CancellationToken token,
        bool allowBrowserHandoff = true)
    {
        if (!IsAnimeOutSource(source) || account != null && !IsAnimeOutAccount(account)) return null;
        var address = SecureAnimeOut(source);
        if (account == null)
        {
            var direct = await DiscoverHttpAttachment(address, address, destination, token, IsAnimeOutDelivery,
                getOnUnsupportedHead: true, allowInline: true);
            return direct ?? await SelectAnimeOutPublicFile(address, destination, allowBrowserHandoff, token);
        }

        if (address.Host is not ("ddl.animeout.xyz" or "ddl.animeout.com")) return null;
        var origin = new Uri(address.GetLeftPart(UriPartial.Authority) + "/");
        var jar = await OpenAnimeOutSession(account, origin, token);
        using var head = await ReadAnimeOutMedia(address, jar, HttpMethod.Head,
            (request, _) => request.Headers.AcceptEncoding.ParseAdd("identity"), token);
        using var probe = head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ||
            head.IsSuccessStatusCode && head.Content.Headers.ContentLength == null
            ? await ReadAnimeOutMedia(address, jar, HttpMethod.Get, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token)
            : null;
        var response = probe ?? head;
        if (!response.IsSuccessStatusCode || !IsAnimeOutFile(response)) return null;
        var headers = response.Content.Headers;
        long? size = headers.ContentLength;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            if (headers.ContentRange is not { Unit: "bytes", From: 0, To: 0, Length: > 0 } range) return null;
            size = range.Length;
        }
        string name = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"') ??
            Uri.UnescapeDataString(address.Segments.Last());
        var package = new Package { Source = address, Destination = destination, Name = FileNames.Safe(name), Account = account };
        package.Files.Add(new DownloadFile
        {
            Url = address, Name = package.Name, Category = FileNames.Category(name), Size = size,
            RequiresAccount = true, AnimeOutAccountName = account.Name,
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, MaximumActiveFiles: 1)
        });
        return package;
    }

    private static bool IsAnimeOutFile(HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.MediaType is not ("text/html" or "application/xhtml+xml" or "application/json") &&
        (response.Content.Headers.ContentType?.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true ||
            string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase));

    private async Task<DownloadFile> ResolveQueuedAnimeOut(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        var savedPages = ReadQueuedStreamPages(file, source, IsAnimeOutSource).Select(SecureAnimeOut)
            .GroupBy(item => item.AbsolutePath, StringComparer.Ordinal).Take(2).Select(group => group.First()).ToArray();
        var page = IsAnimeOutSource(file.Url) ? SecureAnimeOut(file.Url) : savedPages.Length == 1 ? savedPages[0] : null;
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && !IsAnimeOutAccount(account) ||
            file.AnimeOutAccountName is { } savedAccount &&
            !string.Equals(savedAccount, account?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            if (page == null)
            {
                if (account != null || file.RequiresAccount || file.HasEstimatedSize || file.Size is not > 0) return null;
                var descriptor = ReadProviderJsonObject(file.EngineLink);
                var retained = new[] { file.AnimeOutPublicFile?.Delivery, file.Url,
                    DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")) }
                    .Where(IsAnimeOutDelivery).Distinct();
                foreach (var address in retained)
                {
                    var delivery = (await DiscoverHttpAttachment(address, address, destination, token, IsAnimeOutDelivery,
                        getOnUnsupportedHead: true, allowInline: true))?.Files.SingleOrDefault();
                    if (!MatchesQueuedMetadata(file, delivery, null) ||
                        !string.Equals(delivery.Name, file.Name, StringComparison.OrdinalIgnoreCase)) continue;
                    delivery.RelativeFolder = file.RelativeFolder;
                    delivery.AnimeOutPublicFile = new AnimeOutPublicDownload(delivery.Name, delivery.Url);
                    delivery.HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, MaximumActiveFiles: 1);
                    return RestoreIdentifiedQueuedFile(file, delivery, ReadQueuedChecksum(file));
                }
                return null;
            }
            bool allowBrowser = account == null && file.Size is > 0 && !file.HasEstimatedSize;
            var package = await DiscoverAnimeOut(page, destination, account, token, allowBrowserHandoff: allowBrowser);
            var candidate = package?.Files.SingleOrDefault();
            if (!MatchesQueuedMetadata(file, candidate, null) ||
                !string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
                (candidate.AnimeOutPublicFile != null || !IsAnimeOutSource(file.Url) || file.Size is not > 0 || file.HasEstimatedSize ||
                    !FileNames.Extension(file.Name).Equals(FileNames.Extension(candidate.Name), StringComparison.OrdinalIgnoreCase)))
                return null;
            candidate.Name = file.Name;
            candidate.RelativeFolder = file.RelativeFolder;
            candidate.Checksum = ReadQueuedChecksum(file);
            BindFileToAccount(candidate, account);
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> OpenAnimeOutPublicFile(DownloadFile file,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var selected = file.AnimeOutPublicFile;
        var page = IsAnimeOutSource(file.Url) ? SecureAnimeOut(file.Url) : null;
        if (!IsAnimeOutDelivery(selected?.Delivery) || page == null && file.Url != selected.Delivery)
            throw new InvalidDataException("The saved AnimeOut public download is invalid.");
        Task<HttpResponseMessage> OpenDelivery(Uri delivery) => GetFollowing(delivery, token, (request, next) =>
        {
            if (!IsAnimeOutDelivery(next)) throw new InvalidDataException("AnimeOut redirected outside its download service.");
            request.Headers.Referrer = page;
            setRange?.Invoke(request, next);
        });
        var response = await OpenDelivery(selected.Delivery);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone ||
            response.IsSuccessStatusCode && !IsAnimeOutFile(response))
        {
            response.Dispose();
            if (page == null)
                throw new IOException("The saved AnimeOut download expired. Add its original series link to download it again.");
            var package = await SelectAnimeOutPublicFile(page, null, true, token);
            var replacement = package?.Files.SingleOrDefault();
            if (replacement?.AnimeOutPublicFile is not { } renewed || renewed.OriginalName != selected.OriginalName ||
                !MatchesQueuedMetadata(file, replacement, null))
                throw new InvalidDataException("AnimeOut did not return the original file.");
            response = RequireSavedDeliverySize(await OpenDelivery(renewed.Delivery), file, "AnimeOut");
            if (response.IsSuccessStatusCode && IsAnimeOutFile(response)) file.AnimeOutPublicFile = renewed;
        }
        if (response.IsSuccessStatusCode && !IsAnimeOutFile(response))
        {
            using (response) throw new InvalidDataException("AnimeOut returned a page instead of the selected file.");
        }
        return RequireSavedDeliverySize(response, file, "AnimeOut");
    }

    private Task<HttpResponseMessage> ReadAnimeOutMedia(Uri address, CookieContainer jar, HttpMethod method,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token) =>
        GetFollowing(address, token, (request, target) =>
        {
            if (!IsAnimeOutDelivery(target)) throw new InvalidDataException("AnimeOut redirected outside its download service.");
            string cookie = target.Host == address.Host ? jar.GetCookieHeader(target) : "";
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            setRange?.Invoke(request, target);
        }, method);

    private async Task<HttpResponseMessage> OpenAnimeOut(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        if (!IsAnimeOutSource(file.Url) || !IsAnimeOutAccount(account) ||
            !string.Equals(file.AnimeOutAccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved AnimeOut account for this download.");
        var origin = new Uri(file.Url.GetLeftPart(UriPartial.Authority) + "/");
        var jar = await OpenAnimeOutSession(account, origin, token);
        var response = await ReadAnimeOutMedia(file.Url, jar, HttpMethod.Get, setRange, token);
        if (response.IsSuccessStatusCode && !IsAnimeOutFile(response))
        {
            using (response) throw new IOException("AnimeOut returned a page instead of the requested file.");
        }
        return response;
    }
}
