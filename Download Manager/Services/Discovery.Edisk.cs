using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Edisk = "edisk.cz";
    private static readonly Uri EdiskOrigin = new("https://www.edisk.eu/");
    private static readonly string[] EdiskDomains = { Edisk, "edisk.sk", "edisk.eu" };
    private static readonly Regex EdiskPath = new(@"\A/(?:[a-z]{2}/)?(?:stahni|download|stiahni)/(?<id>[0-9]{1,18})/[^/]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex EdiskCredit = new(@"\bCredit:\s*(?<credit>[0-9]+(?:[.,][0-9]+)?\s*(?:[KMGT]B)?)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex EdiskLogout = new(@"/account/(?:logout|logoff)(?:[/?""']|\z)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex EdiskFileHeading = new(@"<h1\b[^>]*>(?<name>.*?)\s*\((?<size>[0-9][^<>()]*)\)\s*</h1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex EdiskPremiumPage = new(@"[""'](?:/cz/)?/?x-premium/(?<id>[0-9]{1,18})/?[""']",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsEdiskShare(Uri source) => EdiskDomains.Any(domain => IsPostVideoAddress(source, domain)) && EdiskPath.IsMatch(source.AbsolutePath);
    internal static bool IsEdiskAccountHost(string host) => EdiskDomains.Contains(host, StringComparer.OrdinalIgnoreCase);

    private static bool IsEdiskDelivery(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        EdiskDomains.Any(domain => IsHost(address, domain));

    private async Task<CookieContainer> OpenEdiskAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Edisk }) throw new IOException("Select an enabled eDisk account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter your eDisk password or session cookies.");
        var session = new CookieContainer();
        var signIn = new Uri(EdiskOrigin, "account/login/");
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(session, EdiskOrigin, secret, "edisk.eu");
        else
        {
            var (page, html) = await ReadScopedMemberPage(EdiskOrigin, signIn, session, token, siteName: "eDisk");
            if (ShareChallenge.IsMatch(html)) throw new IOException("Sign in on eDisk and enter your browser session cookies.");
            var (submit, fields) = TakefileLoginForm(EdiskOrigin, page, html, account.Name, secret, exactLoginPath: "/account/login/");
            if (submit == null) throw new IOException("eDisk did not publish a supported sign-in form.");
            var (result, _) = await ReadScopedMemberPage(EdiskOrigin, submit, session, token, fields, "eDisk");
            if (result.AbsolutePath.TrimEnd('/') == "/account/login") throw new IOException("eDisk did not accept the sign-in.");
        }
        var (profile, accountPage) = await ReadScopedMemberPage(EdiskOrigin, new Uri(EdiskOrigin, "account/stats/"), session, token, siteName: "eDisk");
        var credit = EdiskCredit.Match(accountPage);
        if (profile.AbsolutePath.TrimEnd('/') != "/account/stats" || !EdiskLogout.IsMatch(accountPage) && !credit.Success)
            throw new IOException("eDisk did not confirm the saved sign-in.");
        string amount = credit.Groups["credit"].Value.Trim();
        account.EngineTraffic = amount.Length == 0 ? null : ParseDataHuSize(amount.Any(char.IsLetter) ? amount : amount + " MB");
        account.EngineStatus = account.EngineTraffic > 0 ? "Signed in (Credit available)" : "Signed in";
        return session;
    }

    private static void ApplyEdiskAccess(HttpRequestMessage request, Uri target, Uri page, CookieContainer session)
    {
        if (!IsEdiskDelivery(target)) throw new InvalidDataException("eDisk redirected outside its file service.");
        if (target.Host == page.Host)
        {
            request.Headers.Referrer = page;
            string cookie = session?.GetCookieHeader(target);
            if (!string.IsNullOrEmpty(cookie)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }
    }

    private async Task<(Uri Address, CookieContainer Session, string Name, long? Size, bool Estimated, bool BrowserSelected)> ReadEdiskDownload(
        Uri page, SavedAccount account, CancellationToken token, bool transferring)
    {
        var session = account == null ? new CookieContainer() : await OpenEdiskAccount(account, token);
        using var response = await GetFollowing(page, token,
            (request, target) => ApplyEdiskAccess(request, target, page, session), cookies: session);
        if (HasAnonymousAttachment(response))
        {
            var (_, name, size) = AnonymousAttachment(response);
            if (response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                size = null;
            return (response.RequestMessage.RequestUri, session, name, size, false, false);
        }
        if (!response.IsSuccessStatusCode) return default;
        string html = await ReadText(response.Content, token);
        string id = EdiskPath.Match(page.AbsolutePath).Groups["id"].Value;
        var listing = response.RequestMessage.RequestUri;
        var heading = EdiskFileHeading.Match(html);
        string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(heading.Groups["name"].Value, "")).Trim();
        var listingSize = ParseDataHuSize(WebUtility.HtmlDecode(heading.Groups["size"].Value).Replace('\u00A0', ' '));
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
            if (!Uri.TryCreate(listing, href, out var address) || !IsEdiskDelivery(address)) continue;
            if (Regex.IsMatch(address.AbsolutePath, @"\A/(?:[a-z]{2}/)?download-fast/" + id + @"(?:/|\z)"))
                return (address, session, label, listingSize, true, false);
        }
        if (transferring && account?.EngineTraffic > 0 && IsTakefileOrigin(EdiskOrigin, listing) &&
            EdiskPremiumPage.Matches(html).Cast<Match>().Any(match => match.Groups["id"].Value == id))
        {
            var endpoint = new Uri(EdiskOrigin, $"cz/x-premium/{id}");
            var (result, markup) = await ReadScopedMemberPage(EdiskOrigin, endpoint, session, token,
                new Dictionary<string, string>(), "eDisk", request =>
                {
                    request.Headers.Referrer = listing;
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                });
            foreach (Match link in AlphaEpisodeAnchors.Matches(markup))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (Uri.TryCreate(result, href, out var address) && IsEdiskDelivery(address) &&
                    Regex.IsMatch(address.AbsolutePath, @"\A/(?:[a-z]{2}/)?(?:stahni-rychle|download-fast)/" + id + @"(?:/|\z)"))
                    return (address, session, label, listingSize, true, false);
            }
        }
        if (transferring && RequestBrowserLink != null)
        {
            var (chosen, _) = await RequestBrowserLink(page, token);
            token.ThrowIfCancellationRequested();
            if (IsEdiskDelivery(chosen) && !IsEdiskShare(chosen)) return (chosen, session, label, listingSize, true, true);
        }
        return (null, session, label, listingSize, true, false);
    }

    private async Task<Package> DiscoverEdisk(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsEdiskShare(source) || account != null && account is not { Enabled: true, Provider: Edisk }) return null;
        var page = new Uri(EdiskOrigin, source.PathAndQuery);
        var (address, session, name, size, estimated, _) = await ReadEdiskDownload(page, account, token, transferring: false);
        if (address != null && (estimated || size == null || string.IsNullOrEmpty(name)))
        {
            using var head = await GetFollowing(address, token,
                (request, target) => ApplyEdiskAccess(request, target, page, session), HttpMethod.Head, session);
            using var firstByte = head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ||
                HasAnonymousAttachment(head) && !head.Content.Headers.ContentLength.HasValue
                ? await GetFollowing(address, token, (request, target) =>
                {
                    ApplyEdiskAccess(request, target, page, session);
                    request.Headers.Range = new RangeHeaderValue(0, 0);
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                }, cookies: session) : null;
            var response = firstByte ?? head;
            if (HasAnonymousAttachment(response) &&
                response.Content.Headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            {
                var (_, attachmentName, attachmentSize) = AnonymousAttachment(response);
                if (response.StatusCode == HttpStatusCode.OK)
                    (name, size, estimated) = (attachmentName, attachmentSize, false);
                else if (response.StatusCode == HttpStatusCode.PartialContent &&
                    response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0, Length: > 0 } range)
                    (name, size, estimated) = (attachmentName, range.Length, false);
            }
        }
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = FileNames.Safe(name);
        var package = new Package { Source = source, Name = name, Destination = destination, Account = account };
        package.Files.Add(new DownloadFile { Url = page, Name = name, Size = size, Category = FileNames.Category(name), EdiskShare = true,
            HasEstimatedSize = estimated && size.HasValue, EdiskAccountName = account?.Name, RequiresAccount = account != null,
            HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 1, ProbeRanges: false) });
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedEdisk(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.RequiresAccount && account == null || saved.FileAccount?.Matches(account) == false ||
            saved.EdiskAccountName is { } name && !string.Equals(account?.Name, name, StringComparison.OrdinalIgnoreCase))
            return null;
        var properties = ReadQueuedProperties(saved);
        var shares = ReadQueuedStreamPages(saved, source, IsEdiskShare)
            .Concat(ReadQueuedDescriptorPages(saved, IsEdiskShare))
            .Append(DirectHttpAddress(Get(properties, "mainlink"))).Where(IsEdiskShare)
            .GroupBy(address => EdiskPath.Match(address.AbsolutePath).Groups["id"].Value, StringComparer.Ordinal)
            .Take(2).ToArray();
        var page = shares.Length == 1 ? IsEdiskShare(saved.Url) ? saved.Url : shares[0].First() : null;
        if (page == null) return null;
        var package = await DiscoverEdisk(page, destination, account, token);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        if (saved.Size is > 0 && !saved.HasEstimatedSize)
        {
            if (current.Size.HasValue && !current.HasEstimatedSize && current.Size != saved.Size) return null;
            current.Size = saved.Size;
            current.HasEstimatedSize = false;
        }
        current.Checksum = ReadQueuedChecksum(saved);
        current.RelativeFolder = saved.RelativeFolder;
        return current;
    }

    private async Task<HttpResponseMessage> OpenEdiskFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (!IsEdiskShare(file.Url) || !IsTakefileOrigin(EdiskOrigin, file.Url) || file.RequiresAccount &&
            (account is not { Enabled: true, Provider: Edisk } || !string.Equals(account.Name, file.EdiskAccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved eDisk link or account is unavailable.");
        var (address, session, name, _, _, browserSelected) =
            await ReadEdiskDownload(file.Url, file.RequiresAccount ? account : null, token, transferring: true);
        if (address == null) throw new IOException("eDisk did not publish a download link.");
        var response = await GetFollowing(address, token, (request, target) =>
        {
            ApplyEdiskAccess(request, target, file.Url, session);
            range(request, target);
        }, cookies: session);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("eDisk returned a page instead of a file.");
        }
        if (response.IsSuccessStatusCode && browserSelected &&
            (!HasAnonymousAttachment(response) || !string.Equals(AnonymousAttachment(response).Name,
                FileNames.Safe(string.IsNullOrWhiteSpace(name) ? file.Name : name), StringComparison.OrdinalIgnoreCase)))
        {
            using (response) throw new IOException("Select the original eDisk attachment.");
        }
        return RequireSavedDeliverySize(response, file, "eDisk");
    }
}
