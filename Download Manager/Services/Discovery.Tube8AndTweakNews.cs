using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Tube8 = "tube8.com";
    internal const string TweakNews = "tweaknews.eu";
    private static readonly Uri Tube8Origin = new("https://www.tube8.com/");
    private static readonly Uri TweakNewsOrigin = new("https://www.tweaknews.eu/");
    private static readonly Regex Tube8Path = Route(@"/(?:[^/]+/)+(?<value>[0-9]{1,16})");
    private static readonly Regex Tube8PlayerData = new("""
        ["']?mediaDefinition["']?\s*:\s*(?<value>\[)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Tube8Title = new("""
        "video_title"\s*:\s*(?<value>"(?:[^"\\]|\\.)+")
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TweakNewsUsername = new("""
        <td\b[^>]*>\s*Username\s*:\s*</td>\s*<td\b[^>]*>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TweakNewsRemaining = new("""
        <td\b[^>]*>\s*Data\s+Remaining\s*:\s*</td>\s*<td\b[^>]*>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsTube8Source(Uri source) =>
        (IsPostVideoAddress(source, Tube8) || IsPostVideoAddress(source, "tube8.es") ||
            IsPostVideoAddress(source, "tube8.fr")) && Tube8Path.IsMatch(source.AbsolutePath);

    private async Task<System.Net.CookieContainer> SignInTube8(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, Tube8Origin, Tube8);
        bool savedSession = cookies.Count > 0;
        var (_, html) = await ReadScopedMemberPage(Tube8Origin, Tube8Origin, cookies, token, siteName: "Tube8");
        if (SPageLinks(Tube8Origin, html).Any(link => IsPostVideoAddress(link, Tube8) &&
            link.AbsolutePath.TrimEnd('/').EndsWith("/logout", StringComparison.OrdinalIgnoreCase))) return cookies;

        if (savedSession || ShareChallenge.IsMatch(html))
            throw new IOException("Open Tube8 in your browser to check the account session.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrEmpty(secret))
            throw new IOException("Enter your Tube8 username and password.");
        var (_, result) = await ReadScopedMemberPage(Tube8Origin, new Uri(Tube8Origin, "ajax2/login/"), cookies, token,
            new Dictionary<string, string> { ["username"] = account.Name, ["password"] = secret, ["rememberme"] = "NO" },
            "Tube8", request =>
            {
                request.Headers.Referrer = Tube8Origin;
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            });
        if (!result.TrimStart().StartsWith("1|", StringComparison.Ordinal))
            throw new IOException("Tube8 did not confirm the sign-in.");
        return cookies;
    }

    private async Task CheckTube8(SavedAccount account, CancellationToken token)
    {
        await SignInTube8(account, token);
        account.EngineStatus = "Signed in";
        account.EngineUnlimitedTraffic = true;
    }

    private static IEnumerable<(Uri Address, int Height)> Tube8MediaOptions(Uri page, string json)
    {
        if (string.IsNullOrWhiteSpace(json)) yield break;
        foreach (var row in PSourceRows(json))
        {
            var address = ReadMediaLink(page, Get(row, "videoUrl"));
            if (!IsPublishedFileDelivery(address)) continue;
            int.TryParse(Get(row, "height") ?? Get(row, "quality"), out int height);
            yield return (address, height);
        }
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadTube8(Uri source, SavedAccount account, CancellationToken token)
    {
        var address = new Uri(Tube8Origin, "porn-video/" + FilePageValue(Tube8Path, source.AbsolutePath) + "/");
        var (page, html) = account is { Enabled: true, Provider: Tube8 }
            ? await ReadScopedMemberPage(Tube8Origin, address, await SignInTube8(account, token), token, siteName: "Tube8")
            : await ReadPublicVideoPost(address, Tube8, token);
        if (html == null || !IsTube8Source(page) || ShareChallenge.IsMatch(html)) return default;

        string title = EGalleryTitle(page, html);
        if (Tube8Title.Match(html) is { Success: true } match)
        {
            string value = Get(Parse("{\"title\":" + match.Groups["value"].Value + "}"), "title");
            if (!string.IsNullOrWhiteSpace(value)) title = FileNames.Safe(System.Net.WebUtility.HtmlDecode(value));
        }
        var candidates = Tube8PlayerData.Matches(html).Cast<Match>().Take(10)
            .SelectMany(definition => Tube8MediaOptions(page, ReadHubArray(html, definition.Groups["value"].Index)))
            .OrderByDescending(item => item.Height);
        foreach (var item in candidates)
        {
            if (IsSMediaDelivery(item.Address, false, false)) return (page, item.Address, title);
            if (item.Address.Scheme != "https" || !IsPostVideoAddress(item.Address, Tube8)) continue;
            using var request = new HttpRequestMessage(HttpMethod.Get, item.Address);
            request.Headers.Referrer = page;
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") continue;
            var stream = Tube8MediaOptions(item.Address, await ReadText(response.Content, token))
                .OrderByDescending(option => option.Height).Select(option => option.Address)
                .FirstOrDefault(option => IsSMediaDelivery(option, false, false));
            if (stream != null) return (page, stream, title);
        }
        var published = SMediaCandidates(page, html, false, false).OrderByDescending(item => item.Height).FirstOrDefault().Address;
        return (page, published, title);
    }

    private async Task CheckTweakNews(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, TweakNewsOrigin, TweakNews);
        if (cookies.Count == 0)
        {
            await CheckNativeUsenetAccount(account, token);
            return;
        }

        await ReadTweakNewsAccount(account, cookies, token);
        if (!string.IsNullOrEmpty(SavedAccount.ReadProtectedValue(account.ProtectedNewsServicePassword)))
            await CheckNativeUsenetAccount(account, token);
    }

    private async Task ReadTweakNewsAccount(SavedAccount account, System.Net.CookieContainer cookies, CancellationToken token)
    {
        var (page, html) = await ReadScopedMemberPage(TweakNewsOrigin, new Uri(TweakNewsOrigin, "en/member"),
            cookies, token, siteName: "Tweaknews");
        string username = FilePageValue(TweakNewsUsername, html);
        if (username.Length == 0 || !SPageLinks(page, html).Any(link => IsPostVideoAddress(link, TweakNews) &&
            link.AbsolutePath.TrimEnd('/').EndsWith("/member/logout", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Tweaknews did not confirm an active account or show its news username.");
        account.NewsServiceUsername = username;
        account.EngineTraffic = ReadPublishedSize(FilePageValue(TweakNewsRemaining, html));
        account.EngineStatus = "Signed in";
        if (account.EngineTraffic == 0) throw new IOException("This Tweaknews account has no data left.");
    }

    private async Task<(string User, string Password)> GetTweakNewsCredentials(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, TweakNewsOrigin, TweakNews);
        if (cookies.Count == 0) return (account.NewsServiceUsername ?? account.Name, account.Secret());

        if (string.IsNullOrWhiteSpace(account.NewsServiceUsername)) await ReadTweakNewsAccount(account, cookies, token);
        string password = SavedAccount.ReadProtectedValue(account.ProtectedNewsServicePassword);
        if (string.IsNullOrEmpty(password) && RequestAllsyncPassword != null)
            password = await RequestAllsyncPassword("Tweaknews news server", token);
        if (string.IsNullOrEmpty(password)) throw new IOException("Enter the Tweaknews news server password.");
        return (account.NewsServiceUsername, password);
    }
}
