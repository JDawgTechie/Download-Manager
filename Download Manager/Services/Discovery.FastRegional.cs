using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string FastShare = "fastshare.cloud";
    internal const string Feemoo = "feemoo.com";
    private static readonly string[] FastShareDomains = { FastShare, "fastshare.live", "fastshare.cz", "fastshare.pl", "netshare.cz", "dinoshare.cz" };
    private static readonly Uri FastShareOrigin = new("https://fastshare.cloud/");
    private static readonly Uri FeemooOrigin = new("https://www.feemoo.com/");
    private static readonly Regex FastSharePath = new(@"\A/(?:[0-9]{1,18}|[a-fA-F0-9]{32,128})(?:/[^/]+)?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex FeemooPath = new(@"\A/(?:(?:[^/]+/)?s/(?<id>[a-z0-9]{1,128})/?|file-(?<id>[0-9]{1,18})\.html)\z", RegexOptions.IgnoreCase);
    private static readonly Regex FastShareCredit = new(@"(?:Kredit|Credit|Kredyty)\s*:\s*</td>\s*<td[^>]*>\s*(?<size>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FastRegionalLogout = new("""\b(?:href|action)\s*=\s*["'][^"']*(?:/logout\.php|[?&](?:action|task)=logout|/logout)[^"']*["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsFastShare(Uri source) => FastShareDomains.Any(host => IsPostVideoAddress(source, host)) && FastSharePath.IsMatch(source.AbsolutePath);
    internal static bool IsFeemoo(Uri source) => (IsPostVideoAddress(source, Feemoo) || IsPostVideoAddress(source, "feimaoyun.com")) && FeemooPath.IsMatch(source.AbsolutePath);
    private static Uri FastRegionalOrigin(string provider) => provider == FastShare ? FastShareOrigin : FeemooOrigin;

    private async Task<CookieContainer> OpenFastRegionalAccount(SavedAccount account, CancellationToken token)
    {
        string provider = account.Provider;
        var origin = FastRegionalOrigin(provider);
        var jar = new CookieContainer();
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException($"Enter your {provider} password or browser session cookies.");
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal)) ImportTakefileSession(jar, origin, secret, provider);
        else
        {
            var fields = provider == FastShare ? new Dictionary<string, string> { ["login"] = account.Name, ["heslo"] = secret } :
                new Dictionary<string, string> { ["action"] = "login", ["task"] = "login", ["username"] = account.Name, ["password"] = secret, ["remember"] = "1" };
            await ReadScopedMemberPage(origin, new Uri(origin, provider == FastShare ? "sql.php" : "home.php"), jar, token, fields, provider);
        }
        var (_, profile) = await ReadScopedMemberPage(origin, new Uri(origin, provider == FastShare ? "user" : "home.php"), jar, token, siteName: provider);
        if (!FastRegionalLogout.IsMatch(profile) && !MemberLogoutLink.IsMatch(profile)) throw new IOException($"{provider} did not confirm the saved session.");
        if (provider == FastShare)
        {
            string quota = WebUtility.HtmlDecode(FastShareCredit.Match(profile).Groups["size"].Value).Replace(" ", "").Trim();
            account.EngineTraffic = ParseDataHuSize(quota);
            account.EngineStatus = account.EngineTraffic > 0 || profile.IndexOf("Unlimited downloads", StringComparison.OrdinalIgnoreCase) >= 0 ?
                "Signed in (Premium)" : "Signed in";
        }
        else account.EngineStatus = ShareAccountStatus(profile);
        return jar;
    }

    private static bool IsFastRegionalDelivery(Uri target, string provider) => target is { Scheme: "https" } && IsDebridPublicLink(target) &&
        (provider == FastShare ? FastShareDomains.Any(host => IsHost(target, host)) : IsHost(target, Feemoo) || IsHost(target, "feimaoyun.com"));

    private async Task<Uri> ReadFastRegionalDelivery(Uri source, string provider, CookieContainer jar, CancellationToken token,
        bool allowBrowser = true)
    {
        var origin = FastRegionalOrigin(provider);
        var (page, html) = await ReadScopedMemberPage(origin, source, jar, token, siteName: provider);
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
            if (!Uri.TryCreate(page, href, out var target) || !IsFastRegionalDelivery(target, provider)) continue;
            if (target.AbsolutePath.Equals("/download.php", StringComparison.OrdinalIgnoreCase) || target.AbsolutePath.Equals("/dl.php", StringComparison.OrdinalIgnoreCase))
                return target;
        }
        if (provider == FastShare && !ShareChallenge.IsMatch(html) && html.IndexOf("securimage_show.php", StringComparison.OrdinalIgnoreCase) < 0)
        {
            foreach (Match form in TakefileForms.Matches(html))
            {
                string action = WebUtility.HtmlDecode(ReadHtmlAttribute(form.Groups["attributes"].Value, "action"));
                if (!Uri.TryCreate(page, action, out var target) || !IsTakefileOrigin(origin, target) || !target.AbsolutePath.StartsWith("/free/", StringComparison.Ordinal)) continue;
                using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = new FormUrlEncodedContent(new Dictionary<string, string>()) };
                request.Headers.Referrer = page;
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
                using var response = await SendForHeaders(request, token);
                if ((int)response.StatusCode is 301 or 302 or 303 && response.Headers.Location != null)
                {
                    var redirect = new Uri(target, response.Headers.Location);
                    if (IsFastRegionalDelivery(redirect, provider)) return redirect;
                }
                break;
            }
        }
        if (allowBrowser && RequestBrowserLink != null)
        {
            var (chosen, _) = await RequestBrowserLink(page, token);
            if (IsFastRegionalDelivery(chosen, provider) && chosen != source && !IsFastShare(chosen) && !IsFeemoo(chosen)) return chosen;
        }
        return null;
    }

    private Task<HttpResponseMessage> RequestFastRegionalFile(Uri address, Uri page, string provider, CookieContainer jar,
        HttpMethod method, Action<HttpRequestMessage, Uri> range, CancellationToken token) => GetFollowing(address, token, (request, target) =>
        {
            if (!IsFastRegionalDelivery(target, provider)) throw new InvalidDataException("The file redirected outside its delivery service.");
            if (target.Host == page.Host)
            {
                request.Headers.Referrer = page;
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range?.Invoke(request, target);
        }, method);

    private async Task<Package> DiscoverFastRegional(Uri source, string destination, SavedAccount account, CancellationToken token,
        bool allowBrowser = true)
    {
        string provider = IsFastShare(source) ? FastShare : IsFeemoo(source) ? Feemoo : null;
        if (provider == null || account != null && (!account.Enabled || account.Provider != provider)) return null;
        var origin = FastRegionalOrigin(provider);
        var page = new Uri(origin, source.PathAndQuery);
        var jar = account == null ? new CookieContainer() : await OpenFastRegionalAccount(account, token);
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        string name;
        long? size;
        Uri media = null;
        if (provider == Feemoo)
        {
            string id = FeemooPath.Match(page.AbsolutePath).Groups["id"].Value;
            var (_, json) = await ReadScopedMemberPage(origin, new Uri(origin, "index.php/down/new_detailv2"), jar,
                token, new Dictionary<string, string> { ["code"] = id }, provider);
            var result = Parse(json);
            if (Number(result, "status") != 1) return null;
            var data = Map(result, "data");
            name = Get(data, "file_name");
            size = Number(data, "file_origin_size");
            if (string.IsNullOrWhiteSpace(name)) return null;
        }
        else
        {
            media = await ReadFastRegionalDelivery(page, provider, jar, token, allowBrowser);
            if (media == null) return null;
            using var response = await RequestFastRegionalFile(media, page, provider, jar, HttpMethod.Head, null, token);
            if (HasAnonymousAttachment(response) && response.Content.Headers.ContentLength.HasValue)
                (_, name, size) = AnonymousAttachment(response);
            else
            {
                if (!HasAnonymousAttachment(response) && response.StatusCode is not (HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented))
                    return null;
                using var probe = await RequestFastRegionalFile(media, page, provider, jar, HttpMethod.Get, (request, _) =>
                {
                    request.Headers.Range = new RangeHeaderValue(0, 0);
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                }, token);
                if (probe.StatusCode == HttpStatusCode.PartialContent && HasAnonymousAttachment(probe) &&
                    probe.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0, Length: > 0 } range)
                {
                    (_, name, _) = AnonymousAttachment(probe);
                    size = range.Length;
                }
                else if (HasAnonymousAttachment(response))
                    (_, name, size) = AnonymousAttachment(response);
                else return null;
            }
        }
        name = FileNames.Safe(name);
        var package = new Package { Source = source, Name = name, Destination = destination, Account = account };
        package.Files.Add(new DownloadFile
        {
            Url = page, Name = name, Size = size, Category = FileNames.Category(name), FastRegionalProvider = provider,
            FastRegionalAccountName = account?.Name, RequiresAccount = account != null,
            FastRegionalDelivery = media == null ? null : SavedAccount.ProtectValue(media.AbsoluteUri),
            HttpPolicy = new SavedHttpPolicy(premium, premium && provider == FastShare, 0, MaximumActiveFiles: premium ? 0 : 1)
        });
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedFastRegional(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        string provider = file.EngineHost is Feemoo or "feimaoyun.com" ? Feemoo : FastShare;
        if (file.RequiresAccount && account == null || account != null && account.Provider != provider ||
            file.FastRegionalAccountName != null && !string.Equals(file.FastRegionalAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        bool IsShare(Uri address) => provider == FastShare ? IsFastShare(address) : IsFeemoo(address);
        var page = IsShare(file.Url) ? file.Url : IsShare(source) ? source : null;
        if (page == null) return null;
        var current = (await DiscoverFastRegional(page, destination, account, token, allowBrowser: false))?.Files.SingleOrDefault();
        return string.Equals(current?.Name, file.Name, StringComparison.OrdinalIgnoreCase)
            ? RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file)) : null;
    }

    private async Task<HttpResponseMessage> OpenFastRegionalFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string provider = file.FastRegionalProvider;
        if (provider is not (FastShare or Feemoo) || !IsTakefileOrigin(FastRegionalOrigin(provider), file.Url) || file.RequiresAccount &&
            (account is not { Enabled: true } || account.Provider != provider || !string.Equals(account.Name, file.FastRegionalAccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved download or account is unavailable.");
        var jar = file.RequiresAccount ? await OpenFastRegionalAccount(account, token) : new CookieContainer();
        bool useCached = Uri.TryCreate(SavedAccount.ReadProtectedValue(file.FastRegionalDelivery), UriKind.Absolute, out var cached) &&
            IsFastRegionalDelivery(cached, provider);
        Uri address = useCached ? cached : await ReadFastRegionalDelivery(file.Url, provider, jar, token);
        if (address == null) throw new IOException($"{provider} did not return a download link.");
        var response = await RequestFastRegionalFile(address, file.Url, provider, jar, HttpMethod.Get, range, token);
        if (useCached && response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.Gone or HttpStatusCode.NotFound)
        {
            response.Dispose();
            file.FastRegionalDelivery = null;
            address = await ReadFastRegionalDelivery(file.Url, provider, jar, token);
            if (address == null) throw new IOException($"{provider} did not renew the saved file link.");
            response = await RequestFastRegionalFile(address, file.Url, provider, jar, HttpMethod.Get, range, token);
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException($"{provider} returned a page instead of the file.");
        }
        response = RequireSavedDeliverySize(response, file, provider);
        if (response.IsSuccessStatusCode && (!useCached || address != cached))
            file.FastRegionalDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
        return response;
    }
}
