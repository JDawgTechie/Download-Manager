using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string OralOverdose = "oraloverdose.com";
    private const string AnalOverdose = "analoverdose.com";
    private const string PervCity = "pervcity.com";
    private const string BangingBeauties = "bangingbeauties.com";
    private const string ChocolateBjs = "chocolatebjs.com";
    private static readonly HashSet<string> PervCitySites = new(StringComparer.OrdinalIgnoreCase)
    {
        AnalOverdose, BangingBeauties, ChocolateBjs, OralOverdose, PervCity, "upherasshole.com"
    };
    private static readonly Regex PervCityPagePath = new(
        @"\A/(?<kind>scenes|trailers)/(?<name>[a-z0-9_-]+)\.html/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PervCityOption = new(
        @"<option\b(?<attributes>[^>]*)>(?<label>[^<]*)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PervCityBytes = new(
        @"\((?<size>[0-9]+(?:\.[0-9]+)?\s+(?:MB|GB))\)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PervCityQuality = new(
        @"\b(?<quality>[0-9]{3,4}p|4k)\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PervCityTrailer = new(
        """["'](?<path>/trailers/[^"'<>]+\.mp4)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PervCityMember = new(
        """\bclass\s*=\s*["'][^"']*\bfa-user\b[^"']*["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static string PervCityProvider(Uri address)
    {
        if (address is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } || !IsWeb(address)) return null;
        string site = address.Host.StartsWith("members.", StringComparison.Ordinal) ? address.Host.Substring(8) :
            address.Host.StartsWith("www.", StringComparison.Ordinal) ? address.Host.Substring(4) : address.Host;
        return PervCitySites.Contains(site) ? site : null;
    }

    private static string PervCityCookie(SavedAccount account) =>
        account is { Enabled: true, Provider: not null } && PervCitySites.Contains(account.Provider)
            ? ReadSiteCookieHeader(account.Secret(), account.Provider, "members." + account.Provider) : null;

    private static bool SupportsPervCityPassword(string provider) =>
        provider is AnalOverdose or OralOverdose or PervCity or BangingBeauties or ChocolateBjs;

    private async Task CheckPervCityAccount(SavedAccount account, string cookie, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://members." + account.Provider + "/");
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || !PervCityMember.IsMatch(await ReadText(response.Content, token)))
            throw new IOException("The site did not accept the saved browser session.");
        account.EngineStatus = "Member session";
    }

    private async Task<string> OpenPervCitySession(SavedAccount account, CancellationToken token)
    {
        if (PervCityCookie(account) is { } cookie) return cookie;
        string password = account?.Secret();
        if (account is not { Enabled: true } || string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrEmpty(password))
            throw new IOException("Enter the account name and password or a saved browser session.");
        var origin = new Uri("https://members." + account.Provider + "/");
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, origin, jar, token, siteName: account.Provider);
        if (html.IndexOf("img.cptcha", StringComparison.OrdinalIgnoreCase) >= 0 ||
            ShareChallenge.IsMatch(html) || PortalLoginChallenge.IsMatch(html))
            throw new IOException("Complete the sign-in in your browser and save its session cookies.");
        var (action, form) = ReadRegionalForm(origin, page, html, (address, body) =>
            address.AbsolutePath.EndsWith("auth.form", StringComparison.OrdinalIgnoreCase) &&
            HasPublishedFormField(body, "uid") && HasPublishedFormField(body, "pwd"));
        if (action == null) throw new IOException("The site did not publish a supported sign-in form.");
        form["uid"] = account.Name;
        form["pwd"] = password;
        form["rmb"] = "y";
        var (_, profile) = await ReadScopedMemberPage(origin, action, jar, token, form, account.Provider);
        string session = jar.GetCookieHeader(origin);
        if (!PervCityMember.IsMatch(profile) || session.Length == 0) throw new IOException("The site did not accept the saved sign-in.");
        return session;
    }

    private async Task<(Uri Page, Uri Media, string Title, string Quality, long? Size)> ReadPervCity(
        Uri source, SavedAccount account, string preferred, CancellationToken token, string session = null)
    {
        string site = PervCityProvider(source);
        if (site == null) return default;
        var selection = PervCityPagePath.Match(source.AbsolutePath);
        if (!selection.Success) return default;
        bool member = selection.Groups["kind"].Value.Equals("scenes", StringComparison.OrdinalIgnoreCase);
        string slug = selection.Groups["name"].Value;
        string cookie = member && account?.Provider == site
            ? session ?? (SupportsPervCityPassword(site) ? await OpenPervCitySession(account, token) : PervCityCookie(account))
            : null;
        if (member && cookie == null) return default;
        var page = new Uri("https://" + (member ? "members." : "") + site + source.AbsolutePath);
        using var response = await GetFollowing(page, token, (request, target) =>
        {
            if (target.Scheme != "https" || PervCityProvider(target) != site ||
                target.AbsolutePath.TrimEnd('/') != page.AbsolutePath.TrimEnd('/') || member && target.Host != page.Host)
                throw new InvalidDataException("The site redirected outside the selected scene.");
            if (cookie != null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        });
        if (!response.IsSuccessStatusCode) return default;
        string html = await ReadText(response.Content, token);
        if (!member)
        {
            string path = PervCityTrailer.Match(html).Groups["path"].Value;
            return path.Length > 0 ? (page, new Uri(page, WebUtility.HtmlDecode(path)), FileNames.Safe(slug.Replace('-', ' ')), "trailer", null) : default;
        }
        if (!PervCityMember.IsMatch(html)) return default;
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        if (title.Length == 0) title = slug;
        var options = new List<(Uri Media, string Key, long? Size)>();
        foreach (Match option in PervCityOption.Matches(html))
        {
            string url = WebUtility.HtmlDecode(ReadHtmlAttribute(option.Groups["attributes"].Value, "value"));
            if (!Uri.TryCreate(page, url, out var media) || media.Scheme != "https" || !media.IsDefaultPort ||
                media.UserInfo.Length != 0 || !IsHost(media, site) || !media.AbsolutePath.StartsWith("/protected/", StringComparison.Ordinal) ||
                !media.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) continue;
            string label = WebUtility.HtmlDecode(option.Groups["label"].Value);
            string quality = PervCityQuality.Match(label).Groups["quality"].Value.ToLowerInvariant();
            if (quality.Length == 0) quality = media.AbsolutePath;
            if (preferred != null && quality != preferred) continue;
            string size = PervCityBytes.Match(label).Groups["size"].Value;
            options.Add((media, quality, ReadPublishedSize(size)));
        }
        var selected = options.OrderByDescending(item => item.Size).FirstOrDefault();
        return selected.Media == null ? default : (page, selected.Media, FileNames.Safe(title), selected.Key, selected.Size);
    }

    private async Task<Package> DiscoverPervCity(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var (page, media, title, quality, size) = await ReadPervCity(source, account, null, token);
        if (media == null) return null;
        bool member = quality != "trailer";
        var package = new Package { Source = page, Destination = destination, Name = title, Account = member ? account : null };
        package.Files.Add(new DownloadFile
        {
            Url = page, Name = title + ".mp4", Category = FileCategory.Video, Size = size, HasEstimatedSize = size.HasValue,
            PervCity = new PervCitySelection(member ? account.Name : null, quality), RequiresAccount = member,
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
        });
        return package;
    }

    private async Task<HttpResponseMessage> OpenPervCity(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        string name = file.PervCity.AccountName;
        if (name != null && !string.Equals(name, account?.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved site account for this scene.");
        string cookie = name == null ? null : SupportsPervCityPassword(account?.Provider)
            ? await OpenPervCitySession(account, token) : PervCityCookie(account);
        var (page, media, _, _, _) = await ReadPervCity(file.Url, account, file.PervCity.Quality, token, cookie);
        if (media == null) throw new IOException("The site did not publish the selected video.");
        return await OpenPervCityMedia(file, page, media, cookie, setRange, token);
    }

    private async Task<HttpResponseMessage> OpenPervCityMedia(DownloadFile file, Uri page, Uri media, string cookie,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        string site = PervCityProvider(page);
        var response = await GetFollowing(media, token, (request, target) =>
        {
            if (target.Scheme != "https" || !target.IsDefaultPort || target.UserInfo.Length != 0 || !IsHost(target, site))
                throw new InvalidDataException("The video redirected outside its delivery site.");
            if (cookie != null && target.Host == page.Host && target.AbsolutePath.StartsWith("/protected/", StringComparison.Ordinal))
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            setRange(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The site returned a page instead of the selected video.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedAnalOverdose(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (file.Size is not > 0 || file.HasEstimatedSize || PervCityProvider(file.Url) != AnalOverdose ||
            !FileNames.Extension(file.Name).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            return null;

        string preferred = PervCityQuality.Match(file.Name).Groups["quality"].Value.ToLowerInvariant();
        try
        {
            bool scene = PervCityPagePath.Match(file.Url.AbsolutePath).Groups["kind"].Value.Equals("scenes", StringComparison.OrdinalIgnoreCase);
            string cookie = scene && account?.Provider == AnalOverdose ? await OpenPervCitySession(account, token) : null;
            var (page, media, _, quality, _) = await ReadPervCity(file.Url, account,
                preferred.Length == 0 ? null : preferred, token, cookie);
            if (media == null) return null;
            bool member = quality != "trailer";
            var candidate = new DownloadFile
            {
                Url = page, Name = file.Name, Category = FileCategory.Video, Size = file.Size,
                PervCity = new PervCitySelection(member ? account.Name : null, quality), RequiresAccount = member,
                Checksum = ReadQueuedChecksum(file),
                HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
            };
            using var response = await OpenPervCityMedia(candidate, page, media, cookie, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token);
            return response.StatusCode == HttpStatusCode.PartialContent &&
                response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range &&
                range.Length == file.Size ? candidate : null;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
