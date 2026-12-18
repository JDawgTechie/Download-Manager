using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string FileFactory = "filefactory.com";
    private static readonly Uri FileFactoryOrigin = new("https://www.filefactory.com/");
    private static readonly Uri FileFactoryClassicOrigin = new("https://classic.filefactory.com/");
    private static readonly Regex FactoryFile = new(@"\A/(?:file|preview|trafficshare)/(?<id>[a-z0-9]{1,128})(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FactoryFolder = new(@"\A/(?:folder/[a-f0-9]{16}|share/fi:[a-z0-9,:]{1,4096})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FactoryName = new("""\bclass\s*=\s*["']file-name["'][^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FactorySize = new("""\bid\s*=\s*["']file_info["'][^>]*>\s*(?<value>[0-9.,]+\s*[a-z]{1,5})""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FactoryClassic = new(@"NEXT_REDIRECT;replace;(?<path>https://classic\.filefactory\.com/file/[a-z0-9]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FactoryFileLinks = new("""(?:^|["'\s])(?<url>/file/[a-z0-9]+(?:/[^?"'\s<>]+)?)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FactoryClassicTrafficShare = new("""\bid\s*=\s*['"]download-premium['"][^>]*>\s*<a\b(?<attributes>[^>]*)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsSameFactoryFile(Uri expected, Uri actual) =>
        IsPostVideoAddress(actual, FileFactory) && FactoryFile.Match(expected.AbsolutePath) is { Success: true } identity &&
        string.Equals(identity.Groups["id"].Value, FactoryFile.Match(actual.AbsolutePath).Groups["id"].Value, StringComparison.OrdinalIgnoreCase);

    private static string FactoryValue(string markup, string key)
    {
        string text = WebUtility.HtmlDecode(markup).Replace("\\\"", "\"");
        return Regex.Match(text, "\"" + Regex.Escape(key) + "\"?\\s*:\\s*(?:\"(?<value>[^\"<>]{1,4096})\"|(?<value>[0-9]+))",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)).Groups["value"].Value;
    }

    private async Task<CookieContainer> OpenFileFactoryAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Provider: FileFactory, Enabled: true }) throw new IOException("Select an enabled FileFactory account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter signed-in FileFactory session cookies.");
        var jar = new CookieContainer();
        secret = secret.Trim();
        if (secret.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) secret = secret.Substring(7).TrimStart();
        if (secret.StartsWith("[", StringComparison.Ordinal))
        {
            ImportTakefileSession(jar, FileFactoryOrigin, secret, FileFactory);
            ImportTakefileSession(jar, FileFactoryClassicOrigin, secret, FileFactory);
        }
        else if (IsAbbyWintersCookie(secret)) ImportTakefileSession(jar, FileFactoryOrigin, secret, FileFactory);
        else
        {
            var (page, html) = await ReadScopedMemberPage(FileFactoryOrigin, new Uri(FileFactoryOrigin, "signin"), jar, token, siteName: FileFactory);
            var (action, fields) = TakefileLoginForm(FileFactoryOrigin, page, html, account.Name, secret, exactLoginPath: "/signin");
            if (action == null || ShareChallenge.IsMatch(html))
                throw new IOException("Complete FileFactory sign-in in your browser and enter its session cookies.");
            await ReadScopedMemberPage(FileFactoryOrigin, action, jar, token, fields, FileFactory);
        }
        string profile = await ReadFileFactoryProfile(FileFactoryOrigin, jar, token) ?? "";
        var (email, premium) = ReadFileFactoryProfileIdentity(profile);
        bool challenged = ShareChallenge.IsMatch(profile);
        if (email.Length == 0 && !challenged && jar.GetCookies(FileFactoryOrigin).Count != 0)
        {
            var sessionAddress = new Uri(FileFactoryOrigin, "api/auth/session");
            var (sessionPage, body) = await ReadScopedMemberPage(FileFactoryOrigin, sessionAddress, jar, token, siteName: FileFactory,
                headers: request => request.Headers.Accept.ParseAdd("application/json"), allowMissing: true);
            if (sessionPage == sessionAddress && body?.TrimStart().StartsWith("{", StringComparison.Ordinal) == true)
            {
                var user = Map(ReadProviderJsonObject(body), "user");
                email = Get(user, "email") ?? "";
                premium = IsArchiveFlagSet(Get(user, "isPremium")) || IsArchiveFlagSet(Get(user, "isLifetime")) ||
                    IsArchiveFlagSet(Get(user, "lifetimeMember")) ||
                    Get(user, "member_type")?.IndexOf("premium", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }
        if (email.Length == 0 && !challenged && jar.GetCookies(FileFactoryClassicOrigin).Count != 0)
        {
            string classic = await ReadFileFactoryProfile(FileFactoryClassicOrigin, jar, token) ?? "";
            (email, premium) = ReadFileFactoryProfileIdentity(classic);
        }
        if (!string.Equals(email, account.Name, StringComparison.OrdinalIgnoreCase) || email.Length == 0)
            throw new IOException("FileFactory did not confirm the selected session.");
        account.EngineStatus = premium ? "Signed in (Premium)" : "Signed in";
        return jar;
    }

    private async Task<string> ReadFileFactoryProfile(Uri origin, CookieContainer jar, CancellationToken token)
    {
        using var response = await GetFollowing(new Uri(origin, "account/"), token, (_, target) =>
        {
            if (!IsTakefileOrigin(FileFactoryOrigin, target) && !IsTakefileOrigin(FileFactoryClassicOrigin, target) ||
                target.AbsolutePath is not ("/account/" or "/account" or "/signin"))
                throw new InvalidDataException("FileFactory redirected away from its account pages.");
        }, cookies: jar);
        return response.IsSuccessStatusCode && response.RequestMessage.RequestUri.AbsolutePath is "/account/" or "/account"
            ? await ReadText(response.Content, token) : null;
    }

    private static (string Email, bool Premium) ReadFileFactoryProfileIdentity(string profile)
    {
        if (ShareChallenge.IsMatch(profile)) return ("", false);
        string email = FactoryValue(profile, "email");
        string member = FactoryValue(profile, "member_type");
        bool premium = member.IndexOf("premium", StringComparison.OrdinalIgnoreCase) >= 0 ||
            member.Equals("lifetime", StringComparison.OrdinalIgnoreCase);
        return (email, premium);
    }

    private static Uri FactoryPage(Uri source)
    {
        var origin = source.Host == FileFactoryClassicOrigin.Host ? FileFactoryClassicOrigin : FileFactoryOrigin;
        return new Uri(origin, source.AbsolutePath + source.Query);
    }

    private async Task<DownloadFile> ResolveQueuedFileFactory(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        bool IsPage(Uri page) => IsPostVideoAddress(page, FileFactory) && FactoryFile.IsMatch(page.AbsolutePath);
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var pages = ReadQueuedStreamPages(saved, source, IsPage).Prepend(saved.FFilePage?.Page)
            .Concat(ReadQueuedDescriptorPages(saved, IsPage))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"))).Where(IsPage).ToArray();
        if (pages.Length == 0 || pages.Any(page => !IsSameFactoryFile(pages[0], page))) return null;
        return await ResolveQueuedPublishedFile(saved, pages[0], destination, account, token);
    }

    private async Task<(Uri Page, string Html)> ReadFactoryPage(Uri start, CookieContainer jar, CancellationToken token)
    {
        bool IsSamePage(Uri target) => target is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
            target.Host is (FileFactory or "www.filefactory.com" or "classic.filefactory.com") &&
            (IsSameFactoryFile(start, target) || FactoryFolder.IsMatch(start.AbsolutePath) &&
                string.Equals(start.AbsolutePath.TrimEnd('/'), target.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
        async Task<(Uri Page, string Html)> Read(Uri address)
        {
            using var response = await GetFollowing(address, token, (_, target) =>
            {
                if (!IsSamePage(target)) throw new InvalidDataException("FileFactory redirected away from the selected file or folder.");
            }, cookies: jar);
            if (!response.IsSuccessStatusCode) throw new IOException($"FileFactory returned HTTP {(int)response.StatusCode}.");
            return (response.RequestMessage.RequestUri, await ReadText(response.Content, token));
        }
        var (page, html) = await Read(start);
        if (FactoryClassic.Match(html) is { Success: true } migration &&
            Uri.TryCreate(migration.Groups["path"].Value, UriKind.Absolute, out var classic) && classic != page &&
            IsSameFactoryFile(start, classic)) return await Read(classic);
        return (page, html);
    }

    private async Task<Package> DiscoverFileFactory(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, FileFactory) || account != null && (account.Provider != FileFactory || !account.Enabled)) return null;
        bool folder = FactoryFolder.IsMatch(source.AbsolutePath);
        if (folder ? !expand : !FactoryFile.IsMatch(source.AbsolutePath)) return null;
        Uri start = FactoryPage(source);
        var jar = account == null ? new CookieContainer() : await OpenFileFactoryAccount(account, token);
        var (page, html) = await ReadFactoryPage(start, jar, token);
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (!folder)
        {
            if (!IsSameFactoryFile(start, page)) return null;
            AddFile(page, html);
            if (package.Files.Count == 0) return null;
            package.Name = package.Files[0].Name;
            return package;
        }

        package.Name = EGalleryTitle(page, html);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int number = 1; number <= 100; number++)
        {
            int before = ids.Count;
            foreach (Match link in FactoryFileLinks.Matches(WebUtility.HtmlDecode(html).Replace(@"\/", "/")).Cast<Match>().Take(5000))
            {
                if (!Uri.TryCreate(page, link.Groups["url"].Value, out var target)) continue;
                var match = FactoryFile.Match(target.AbsolutePath);
                if (!match.Success || !ids.Add(match.Groups["id"].Value)) continue;
                AddFile(target, null);
            }
            if (ids.Count == before || html.IndexOf("page=" + (number + 1), StringComparison.OrdinalIgnoreCase) < 0) break;
            (page, html) = await ReadFactoryPage(new UriBuilder(start) { Query = "page=" + (number + 1) }.Uri, jar, token);
        }
        return package.Files.Count == 0 ? null : package;

        void AddFile(Uri address, string details)
        {
            string name = details == null ? "" : FactoryValue(details, "disp_filename");
            if (name.Length == 0 && details != null) name = FilePageValue(FactoryName, details);
            if (name.Length == 0)
            {
                var match = FactoryFile.Match(address.AbsolutePath);
                if (!match.Success) return;
                name = Uri.UnescapeDataString(address.Segments.Last().Trim('/'));
            }
            string sizeLabel = details == null ? "" : FilePageValue(FactorySize, details);
            bool exactSize = long.TryParse(details == null ? null : FactoryValue(details, "size"), out long bytes);
            long? size = exactSize ? bytes : ParseDataHuSize(sizeLabel);
            AddEGalleryFile(package, address, name, size);
            var file = package.Files[package.Files.Count - 1];
            file.HasEstimatedSize = size.HasValue && !exactSize && IsFFileSizeEstimate(sizeLabel);
            file.RequiresAccount = account != null;
            file.FFilePage = new PublishedFilePage(FileFactory, address, account?.Name, null);
            bool premium = account?.EngineStatus == "Signed in (Premium)";
            file.HttpPolicy = new SavedHttpPolicy(premium, premium, 0, MaximumActiveFiles: premium ? 0 : 1);
        }
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveFileFactory(Uri start, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(start, FileFactory) || !FactoryFile.IsMatch(start.AbsolutePath)) return default;
        var jar = account == null ? new CookieContainer() : await OpenFileFactoryAccount(account, token);
        var (page, html) = await ReadFactoryPage(start, jar, token);
        if (!IsSameFactoryFile(start, page)) return (null, jar);
        bool trafficShare = page.AbsolutePath.StartsWith("/trafficshare/", StringComparison.OrdinalIgnoreCase);
        bool preview = page.AbsolutePath.StartsWith("/preview/", StringComparison.OrdinalIgnoreCase);
        bool premium = account?.EngineStatus == "Signed in (Premium)" || trafficShare;
        if (ShareChallenge.IsMatch(html)) return (null, jar);
        if (trafficShare && page.Host == FileFactoryClassicOrigin.Host && FactoryClassicTrafficShare.Match(html) is { Success: true } traffic &&
            FactoryDownloadAddress(page, ReadHtmlAttribute(traffic.Groups["attributes"].Value, "href")) is { } shared)
            return (shared, jar);

        int seconds = 60;
        foreach (Match tag in FileCatalogMeta.Matches(html))
        {
            string attrs = tag.Groups["attrs"].Value;
            if (ReadHtmlAttribute(attrs, "id") == "countdown_clock" && int.TryParse(ReadHtmlAttribute(attrs, "data-delay"), out int delay))
                seconds = delay;
        }
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = link.Groups["attributes"].Value;
            string name = AlphaMarkupTags.Replace(link.Groups["label"].Value, "").Trim();
            if (name is not ("Slow Download" or "Start Download") && ReadHtmlAttribute(attrs, "id") != "image_info_dl") continue;
            string address = ReadHtmlAttribute(attrs, "data-href");
            if (address.Length == 0) address = ReadHtmlAttribute(attrs, "href");
            if (FactoryDownloadAddress(page, address) is not { } delivery) continue;
            if (!premium && !preview && seconds is > 0 and <= 180) await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            if (premium || preview || seconds is >= 0 and <= 180) return (delivery, jar);
        }
        string requestToken = FactoryValue(html, "requestToken");
        if (requestToken.Length == 0 && !preview || !IsTakefileOrigin(FileFactoryOrigin, page) ||
            !premium && !preview && seconds is < 0 or > 180) return (null, jar);
        if (!premium && !preview && seconds > 0) await Task.Delay(TimeSpan.FromSeconds(seconds), token);
        var endpoint = new Uri(FileFactoryOrigin, "api/download/initiate");
        var payload = new Dictionary<string, string>
        {
            ["hash"] = FactoryFile.Match(page.AbsolutePath).Groups["id"].Value,
            ["type"] = premium ? "premium" : "free"
        };
        if (requestToken.Length != 0) payload["token"] = requestToken;
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(new JavaScriptSerializer().Serialize(payload), Encoding.UTF8, "application/json")
        };
        string cookie = jar.GetCookieHeader(endpoint);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.Referrer = page;
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return (null, jar);
        var data = Parse(await ReadText(response.Content, token));
        return (Uri.TryCreate(Get(data, "url") ?? Get(data, "downloadUrl"), UriKind.Absolute, out var signed) &&
            IsPublishedFileDelivery(signed) ? signed : null, jar);
    }

    private static Uri FactoryDownloadAddress(Uri page, string value) =>
        Uri.TryCreate(page, WebUtility.HtmlDecode(value), out var delivery) && delivery != page &&
        IsPublishedFileDelivery(delivery) ? delivery : null;
}
