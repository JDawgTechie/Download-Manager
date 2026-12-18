using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string GigaPeta = "gigapeta.com";
    private static readonly Uri GigaPetaOrigin = new("https://gigapeta.com/");
    private static readonly Regex GigaPetaFile = new(@"\A/dl/(?<value>[a-z0-9_]{1,150})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GigaPetaFolder = new(@"\A/folder/[a-f0-9]{10,150}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GigaPetaFileName = new("""\balt\s*=\s*["']file["'][^>]*>\s*(?:-->)?\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GigaPetaSize = new("""\b(?:File size|Size)\s*:?\s*</th>\s*<td\b[^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GigaPetaSession = new("""\bid\s*=\s*["']authinfo["']|[?&]exit\b""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GigaPetaPremium = new(@"\bpremium\s*</b>\s*account\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsGigaPeta(Uri source) => IsPostVideoAddress(source, GigaPeta) &&
        (GigaPetaFile.IsMatch(source.AbsolutePath) || GigaPetaFolder.IsMatch(source.AbsolutePath));

    private async Task<CookieContainer> OpenGigaPetaAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: GigaPeta }) throw new IOException("Select an enabled GigaPeta account.");
        string secret = account.Secret();
        if (string.IsNullOrEmpty(secret)) throw new IOException("Enter the GigaPeta password or signed-in cookies.");
        var jar = new CookieContainer();
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, GigaPetaOrigin, secret, GigaPeta);
        else
        {
            var (page, html) = await ReadScopedMemberPage(GigaPetaOrigin, GigaPetaOrigin, jar, token, siteName: "GigaPeta");
            var (action, fields) = ReadRegionalForm(GigaPetaOrigin, page, html, (_, content) =>
                content.IndexOf("auth_token", StringComparison.OrdinalIgnoreCase) >= 0);
            if (action == null) throw new IOException("Sign in to GigaPeta in your browser and enter your session cookies.");
            fields["auth_login"] = account.Name;
            fields["auth_passwd"] = secret;
            await ReadScopedMemberPage(GigaPetaOrigin, action, jar, token, fields, "GigaPeta");
        }
        var (_, profile) = await ReadScopedMemberPage(GigaPetaOrigin, GigaPetaOrigin, jar, token, siteName: "GigaPeta");
        if (!GigaPetaSession.IsMatch(profile)) throw new IOException("GigaPeta did not confirm the saved session.");
        account.EngineStatus = GigaPetaPremium.IsMatch(profile) ? "Signed in (Premium)" : "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverGigaPeta(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsGigaPeta(source) || account != null && (!account.Enabled || account.Provider != GigaPeta)) return null;
        bool folder = GigaPetaFolder.IsMatch(source.AbsolutePath);
        if (folder && !expand) return null;
        Uri start = account == null && source.Scheme == "http" ? new Uri("http://gigapeta.com" + source.PathAndQuery) :
            new Uri(GigaPetaOrigin, source.PathAndQuery);
        var jar = account == null ? new CookieContainer() : await OpenGigaPetaAccount(account, token);
        var (page, html) = await ReadGigaPetaPage(start, jar, token);
        var package = new Package { Source = source, Destination = destination, Account = account, Name = EGalleryTitle(page, html) };
        if (!folder)
        {
            string name = FilePageValue(GigaPetaFileName, html);
            if (name.Length == 0) name = FilePageValue(GigaPetaFile, page.AbsolutePath);
            package.Name = FileNames.Safe(name);
            string sizeLabel = FilePageValue(GigaPetaSize, html);
            Add(page, name, ParseDataHuSize(sizeLabel));
            package.Files[0].HasEstimatedSize = package.Files[0].Size.HasValue && IsFFileSizeEstimate(sizeLabel);
            return package;
        }
        var (action, fields) = ReadRegionalForm(GigaPetaOrigin, page, html, (_, form) => form.IndexOf("dirpass", StringComparison.OrdinalIgnoreCase) >= 0);
        if (action != null)
        {
            fields["dirpass"] = await ReadDropCollectionPassword(package.Name, token);
            (page, html) = await ReadScopedMemberPage(GigaPetaOrigin, action, jar, token, fields, "GigaPeta");
            if (ReadRegionalForm(GigaPetaOrigin, page, html, (_, form) => form.IndexOf("dirpass", StringComparison.OrdinalIgnoreCase) >= 0).Address != null)
                throw new IOException("GigaPeta rejected the folder password.");
        }
        var files = new HashSet<Uri>();
        var visited = new HashSet<Uri>();
        for (int step = 0; step < 100 && visited.Add(page); step++)
        {
            Uri next = null;
            int current = 0;
            int.TryParse(HttpUtility.ParseQueryString(page.Query)["p"], out current);
            int nextNumber = int.MaxValue;
            foreach (Match match in AlphaEpisodeAnchors.Matches(html))
            {
                string raw = WebUtility.HtmlDecode(ReadHtmlAttribute(match.Groups["attributes"].Value, "href"));
                if (!Uri.TryCreate(page, raw, out var address) || !IsGigaPeta(address) || address.Host != page.Host) continue;
                if (GigaPetaFile.IsMatch(address.AbsolutePath) && files.Add(address))
                {
                    string name = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(match.Groups["label"].Value, "")).Trim();
                    Add(address, name.Length == 0 ? FilePageValue(GigaPetaFile, address.AbsolutePath) : name, null);
                }
                else if (address.AbsolutePath == page.AbsolutePath && int.TryParse(HttpUtility.ParseQueryString(address.Query)["p"], out int number) &&
                         number > current && number < nextNumber && !visited.Contains(address))
                {
                    nextNumber = number;
                    next = address;
                }
            }
            if (next == null) break;
            (page, html) = await ReadGigaPetaPage(next, jar, token);
        }
        return package.Files.Count == 0 ? null : package;

        void Add(Uri address, string name, long? size)
        {
            AddEGalleryFile(package, address, name, size);
            var file = package.Files.Last();
            bool premium = account?.EngineStatus == "Signed in (Premium)";
            file.FFilePage = new PublishedFilePage(GigaPeta, address, account?.Name, null);
            file.RequiresAccount = account != null;
            file.HttpPolicy = new SavedHttpPolicy(premium, premium, 0, MaximumActiveFiles: premium ? 0 : 1, MaximumChunks: premium ? 6 : 1);
        }
    }

    private async Task<(Uri Page, string Html)> ReadGigaPetaPage(Uri address, CookieContainer jar, CancellationToken token)
    {
        if (address.Scheme == "https") return await ReadScopedMemberPage(GigaPetaOrigin, address, jar, token, siteName: "GigaPeta");
        using var response = await GetFollowing(address, token, (_, target) =>
        {
            if (!IsPostVideoAddress(target, GigaPeta)) throw new InvalidDataException("The GigaPeta page redirected outside its site.");
        });
        response.EnsureSuccessStatusCode();
        return (response.RequestMessage.RequestUri, await ReadText(response.Content, token));
    }

    private async Task<HttpResponseMessage> OpenGigaPeta(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowBrowser = true)
    {
        var saved = file.FFilePage;
        Uri start = saved.Page;
        if (!IsGigaPeta(start) || !GigaPetaFile.IsMatch(start.AbsolutePath) ||
            saved.AccountName != null && (account?.Provider != GigaPeta || !account.Enabled ||
            !string.Equals(account.Name, saved.AccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved GigaPeta address or account is unavailable.");
        var jar = saved.AccountName == null ? new CookieContainer() : await OpenGigaPetaAccount(account, token);
        var response = await GetFollowing(start, token, Setup);
        if (HasAnonymousAttachment(response)) return RequireSavedDeliverySize(response, file, "GigaPeta");
        string html;
        Uri page;
        using (response)
        {
            page = response.RequestMessage.RequestUri;
            html = response.IsSuccessStatusCode ? await ReadText(response.Content, token) : "";
        }
        var (action, form) = ReadRegionalForm(GigaPetaOrigin, page, html, (target, content) =>
            GigaPetaFile.IsMatch(target.AbsolutePath) && content.IndexOf("captcha", StringComparison.OrdinalIgnoreCase) < 0);
        if (action != null)
        {
            form["download"] = "Download";
            using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(form) };
            Setup(request, action);
            response = await SendForHeaders(request, token);
            if (HasAnonymousAttachment(response)) return RequireSavedDeliverySize(response, file, "GigaPeta");
            using (response)
            {
                if ((int)response.StatusCode is 301 or 302 or 303 && response.Headers.Location is { } location)
                    return await GetFollowing(new Uri(action, location), token, Setup);
            }
        }
        if (allowBrowser && RequestBrowserLink != null)
        {
            var (address, _) = await RequestBrowserLink(page, token);
            if (IsPostVideoAddress(address, GigaPeta) && address != page)
                return await GetFollowing(address, token, Setup);
        }
        throw new IOException("GigaPeta did not provide a download. Complete the download step in the browser if prompted.");

        void Setup(HttpRequestMessage request, Uri address)
        {
            if (!IsPostVideoAddress(address, GigaPeta) || start.Scheme == "https" && address.Scheme != "https")
                throw new InvalidDataException("The download redirected outside GigaPeta.");
            if (IsTakefileOrigin(GigaPetaOrigin, address))
            {
                string cookie = jar.GetCookieHeader(address);
                if (cookie.Length != 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range(request, address);
        }
    }
}
