using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri PortalApi = new("https://site-api.project1service.com/");
    internal const string BangBros = "bangbros.com";
    internal const string BiEmpire = "biempire.com";
    private static readonly HashSet<string> PortalDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "adultmobile.com", "babes.com", "bangbrothers.com", "bangbrothers.net", BangBros, "bignaturals.com",
        BiEmpire, "blackgfs.com", "blackisbetter.com", "brazzer.com", "brazzers.com", "cumfiesta.com",
        "dancingbear.com", "daredorm.com", "digitalplayground.com", "dontbreakme.com", "erito.com", "eritos.com",
        "fakedrivingschool.com", "fakehostel.com", "fakehub.com", "familyhookups.com", "femalefaketaxi.com",
        "fitnessrooms.com", "gfleaks.com", "happytugs.com", "hentaipros.com", "iknowthatgirl.com", "inthevip.com",
        "kinkyspa.com", "letsdoeit.com", "lilhumpers.com", "metrohd.com", "mikesapartment.com", "milehighmedia.com",
        "milfhunter.com", "mofos.com", "momsbangteens.com", "momslickteens.com", "moneytalks.com", "mygf.com",
        "hentaipros.com", "pornportal.com", "propertysex.com", "publicpickups.com", "realityjunkies.com", "realitykings.com",
        "roundandbrown.com", "seancody.com", "sexyhub.com", "sneakysex.com", "spankwirepremium.com", "spicevids.com",
        "squirted.com", "sweetheartvideo.com", "teenpinkvideos.com", "transangels.com", "transsensual.com",
        "trueamateurs.com", "twistys.com", "welivetogether.com", "whynotbi.com", "8thstreetlatinas.com",
        "teenslovehugecocks.com", "touchmywife.com"
    };
    private static readonly Regex PortalPath = new(
        @"\A/(?<kind>gallery|trailer|scene|series|video)/(?<id>[0-9]{1,18})(?:/[A-Za-z0-9-]{1,200})?/?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex PortalInstance = new(
        @"window\.__JUAN\.rawInstance\s*=\s*(?<json>\{.*?\})\s*;", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex PortalJwt = new(
        """"jwt"\s*:\s*"(?<token>[^"]+)"""", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex PortalGalleryPattern = new(
        @"\A[A-Za-z0-9._-]*%(?:0(?<width>[1-9]))?d[A-Za-z0-9._-]*\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex PortalLoginChallenge = new(
        """\b(?:siteKeyV3|siteKey)\s*["']?\s*:\s*["'][^"']+["']|(?:g-recaptcha|h-captcha|cf-turnstile)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private sealed record PortalSession(Uri Origin, string Instance, string Authorization);
    private sealed record PortalVariant(string Id, string Quality, string Name, long? Size, string Checksum, Uri Address, bool Full,
        string ImageKey = null, bool? OfficialDownload = null);

    private static string PortalDomain(string host)
    {
        if (string.IsNullOrEmpty(host)) return null;
        string domain = host.StartsWith("site-ma.", StringComparison.OrdinalIgnoreCase) ? host.Substring(8)
            : host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host.Substring(4) : host;
        if (domain == "touchmywife.com" && !host.StartsWith("site-ma.", StringComparison.OrdinalIgnoreCase)) return null;
        return PortalDomains.Contains(domain) ? domain.ToLowerInvariant() : null;
    }

    private static (string Domain, string Id) PortalPage(Uri page)
    {
        if (page == null || !IsWeb(page) || !page.IsDefaultPort || page.UserInfo.Length != 0) return default;
        var path = PortalPath.Match(page.AbsolutePath);
        return path.Success ? (PortalDomain(page.Host), path.Groups["id"].Value) : default;
    }

    private static bool IsPortalMedia(Uri uri) => uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        (IsHost(uri, "project1service.com") || IsHost(uri, "pornportal.com") || IsHost(uri, "gammacdn.com"));

    private static bool ValidPortalToken(string value) => value is { Length: > 0 and <= 4096 } && HttpToken68.IsMatch(value);

    private static string ReadPortalCookie(string cookie, string name)
    {
        if (!IsAbbyWintersCookie(cookie)) return null;
        string key = name + "=";
        var matches = cookie.Split(';').Select(part => part.Trim())
            .Where(part => part.StartsWith(key, StringComparison.Ordinal)).Take(2).ToArray();
        string value = matches.Length == 1 ? matches[0].Substring(key.Length).Trim('"') : null;
        return ValidPortalToken(value) ? value : null;
    }

    private static string PortalAccountCookie(SavedAccount account, string domain)
    {
        if (account?.Enabled != true || PortalDomain(account.Provider) != domain) return null;
        string browser = SavedAccount.ReadProtectedValue(account.ProtectedPortalSession);
        string session = ReadSiteCookieHeader(browser, domain, "site-ma." + domain);
        if (ReadPortalCookie(session, "access_token_ma") != null) return session;
        if (account.PortalLoginSession.Expires > DateTimeOffset.UtcNow) return account.PortalLoginSession.Value;
        string saved = account.Secret()?.Trim();
        if (saved?.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) == true)
            saved = saved.Substring("Cookie:".Length).TrimStart();
        string credential = ReadSiteCookieHeader(saved, domain, "site-ma." + domain);
        return ReadPortalCookie(credential, "access_token_ma") == null ? null : credential;
    }

    private async Task<string> OpenPortalAccountCookie(SavedAccount account, string domain, CancellationToken token)
    {
        string saved = PortalAccountCookie(account, domain);
        if (saved != null || domain is not (BangBros or BiEmpire) || account?.Enabled != true || PortalDomain(account.Provider) != domain)
            return saved;
        string password = account.Secret();
        if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(password)) return null;
        var origin = new Uri("https://site-ma." + domain + "/");
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "login"), jar, token, siteName: domain);
        if (PortalLoginChallenge.IsMatch(html)) return null;
        string principal = null;
        var (action, fields) = ReadRegionalForm(origin, page, html, (target, body) =>
        {
            if (target.AbsolutePath.TrimEnd('/') is not ("/login" or "/login_check" or "/authenticate")) return false;
            var names = TakefileInputs.Matches(body).Cast<Match>()
                .Select(input => ReadHtmlAttribute(input.Groups["attributes"].Value, "name")).ToArray();
            var principals = names.Where(name => name is "username" or "email").Take(2).ToArray();
            if (principals.Length != 1 || !names.Contains("password")) return false;
            principal = principals[0];
            return true;
        });
        if (action == null) return null;
        fields[principal] = account.Name;
        fields["password"] = password;
        await ReadScopedMemberPage(origin, action, jar, token, fields, domain, request => request.Headers.Referrer = page);
        string cookie = jar.GetCookieHeader(origin);
        if (ReadPortalCookie(cookie, "access_token_ma") == null) return null;
        account.PortalLoginSession = (cookie, DateTimeOffset.UtcNow.AddMinutes(15));
        return cookie;
    }

    private async Task<PortalSession> ReadPortalSession(string domain, string cookie, CancellationToken token)
    {
        var origin = new Uri("https://site-ma." + domain + "/");
        string authorization = ReadPortalCookie(cookie, "access_token_ma");
        string instance = ReadPortalCookie(cookie, "instance_token");
        if (authorization != null && instance != null) return new PortalSession(origin, instance, authorization);
        var page = new Uri(origin, cookie == null ? "login" : "");
        using var response = await GetFollowing(page, token, (request, uri) =>
        {
            if (uri.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority) || uri.UserInfo.Length != 0)
                throw new IOException("The portal redirected outside its member site.");
            if (cookie != null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        });
        if (!response.IsSuccessStatusCode) return null;
        string html = await ReadText(response.Content, token);
        string json = PortalInstance.Match(html).Groups["json"].Value;
        if (json.Length == 0) return null;
        Dictionary<string, object> config;
        try { config = Parse(json); }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        if (Get(Map(config, "domain"), "hostname") != origin.Host) return null;
        instance = PortalJwt.Match(json).Groups["token"].Value;
        return ValidPortalToken(instance) ? new PortalSession(origin, instance, authorization) : null;
    }

    private async Task<Dictionary<string, object>> ReadPortalData(PortalSession session, string resource, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(PortalApi, resource));
        request.Headers.Referrer = session.Origin;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("Origin", session.Origin.GetLeftPart(UriPartial.Authority));
        request.Headers.TryAddWithoutValidation("Instance", session.Instance);
        if (session.Authorization != null) request.Headers.TryAddWithoutValidation("Authorization", session.Authorization);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        try { return Parse(await ReadText(response.Content, token)); }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private async Task CheckPortalAccount(SavedAccount account, string domain, string cookie, CancellationToken token)
    {
        if (cookie == null) throw new InvalidDataException("Sign in on the provider’s member site, then save the browser Cookie header.");
        var session = await ReadPortalSession(domain, cookie, token);
        var profile = session == null ? null : await ReadPortalData(session, "v1/self", token);
        if (string.IsNullOrWhiteSpace(Get(profile, "username")))
        {
            account.PortalLoginSession = default;
            throw new IOException("The provider did not accept this session. Sign in in your browser and update the existing account's member cookies.");
        }
        account.EngineStatus = "Member session";
    }

    private static IEnumerable<Dictionary<string, object>> PortalEntries(object rows) =>
        rows is IDictionary dictionary ? dictionary.Values.Cast<object>().OfType<Dictionary<string, object>>() :
            rows is IList list ? list.OfType<Dictionary<string, object>>() : Enumerable.Empty<Dictionary<string, object>>();

    private static IEnumerable<PortalVariant> ReadPortalImages(Dictionary<string, object> release, string id)
    {
        var posters = Map(Map(release, "images"), "poster");
        if (posters != null)
            foreach (var poster in posters)
            {
                if (!int.TryParse(poster.Key, NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                    index == int.MaxValue) continue;
                var image = PortalEntries(poster.Value).Where(row => Number(row, "height") > 0)
                    .OrderByDescending(row => Number(row, "height"))
                    .Select(row => PortalImageAddress(Get(row, "url"))).FirstOrDefault(address => address != null);
                if (image != null)
                    yield return new PortalVariant(id, null, FileNames.Safe((index + 1).ToString(CultureInfo.InvariantCulture) +
                        "_" + Uri.UnescapeDataString(image.Segments.Last())), null, null, image, false, "poster/" + poster.Key);
            }
        if (!release.TryGetValue("galleries", out var galleries)) yield break;
        foreach (var gallery in PortalEntries(galleries))
        {
            if (!string.Equals(Get(gallery, "format"), "pictures", StringComparison.OrdinalIgnoreCase) ||
                Number(gallery, "filesCount") is not (> 0 and <= 10000) ||
                Number(gallery, "id") is not { } galleryId) continue;
            int count = (int)Number(gallery, "filesCount").Value;
            string template = Get(gallery, "filePattern");
            string baseUrl = Get(gallery, "url");
            if (template == null || baseUrl == null) continue;
            var pattern = PortalGalleryPattern.Match(template);
            int marker = baseUrl.IndexOf(template, StringComparison.Ordinal);
            if (!pattern.Success || marker < 0 || baseUrl.IndexOf(template, marker + template.Length, StringComparison.Ordinal) >= 0)
                continue;
            string format = "D" + pattern.Groups["width"].Value;
            for (int index = 1; index <= count; index++)
            {
                string name = Regex.Replace(template, "%(?:0[1-9])?d", index.ToString(format, CultureInfo.InvariantCulture));
                var image = PortalImageAddress(baseUrl.Substring(0, marker) + name + baseUrl.Substring(marker + template.Length));
                if (image != null)
                    yield return new PortalVariant(id, null, FileNames.Safe(name), null, null, image, false,
                        "gallery/" + galleryId.ToString(CultureInfo.InvariantCulture) + "/" + index.ToString(CultureInfo.InvariantCulture));
            }
        }
    }

    private static Uri PortalImageAddress(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var address) && IsPortalMedia(address) &&
        FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" ? address : null;

    private static IEnumerable<PortalVariant> ReadPortalVariants(Dictionary<string, object> item, bool full,
        object publishedFiles = null)
    {
        string id = Get(item, "id");
        string title = Get(item, "title") ?? id;
        if (id == null) yield break;
        var groups = Map(item, "videos");
        var group = Map(groups, full ? "full" : Get(item, "type") == "trailer" ? "full" : "mediabook");
        if (publishedFiles == null && group?.TryGetValue("files", out publishedFiles) != true) yield break;
        foreach (var row in PortalEntries(publishedFiles))
        {
            var urls = Map(row, "urls");
            string download = Get(urls, "download");
            bool official = !string.IsNullOrWhiteSpace(download);
            string link = official ? download : Get(row, "type") == "progressive" ? Get(urls, "view") : null;
            string quality = Get(row, "format");
            if (quality == null || !Regex.IsMatch(quality, @"\A[0-9]{2,4}p\z") ||
                !Uri.TryCreate(link, UriKind.Absolute, out var address) || !IsPortalMedia(address) ||
                SavedHttpFlag(row, "drm") || SavedHttpFlag(row, "drm_protected") ||
                FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".m3u8" or ".mpd" || Get(row, "codec") == "av1")
                continue;
            string namedFile = HttpUtility.ParseQueryString(address.Query)["filename"];
            if (string.IsNullOrWhiteSpace(namedFile)) namedFile = title + " " + quality + ".mp4";
            string checksum = Get(row, "md5");
            yield return new PortalVariant(id, quality, FileNames.Safe(namedFile), Number(row, "sizeBytes"),
                checksum?.Length == 32 && checksum.All(Uri.IsHexDigit) ? checksum : null, address, full, OfficialDownload: official);
        }
    }

    private async Task<(string Name, PortalVariant[] Variants)> ReadPortalRelease(string domain, string id,
        string cookie, CancellationToken token, bool imagesOnly = false)
    {
        var session = await ReadPortalSession(domain, cookie, token);
        if (session == null) return default;
        var release = Map(await ReadPortalData(session, "v2/releases/" + id, token), "result");
        if (release == null || Get(release, "id") != id) return default;
        string name = Get(release, "title") ?? id;
        var images = ReadPortalImages(release, id);
        if (imagesOnly) return (name, images.ToArray());
        release.TryGetValue("children", out var children);
        var items = new[] { release }.Concat(PortalEntries(children));
        bool allowDownload = session.Authorization != null && SavedHttpFlag(release, "isDownloadable");
        var variants = allowDownload ? items.Where(item => Get(item, "type") is "full" or "scene")
            .SelectMany(item => ReadPortalVariants(item, full: true)).ToArray() : Array.Empty<PortalVariant>();
        if (allowDownload)
        {
            try
            {
                var downloads = await ReadPortalData(session, "v1/video-download/" + id, token);
                if (downloads?.TryGetValue("files", out var published) == true && published != null)
                {
                    var authorized = ReadPortalVariants(release, full: true, publishedFiles: published).Distinct().ToArray();
                    var qualities = new HashSet<string>(authorized.Select(asset => asset.Quality), StringComparer.Ordinal);
                    variants = authorized.Concat(variants.Where(asset => asset.Id != id || !qualities.Contains(asset.Quality))).ToArray();
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or TimeoutException)
            {
            }
        }
        if (variants.Length == 0) variants = items.SelectMany(item => ReadPortalVariants(item, full: false)).ToArray();
        return (name, variants.Concat(images).ToArray());
    }

    private static DownloadFile PortalFile(Uri page, PortalVariant variant, SavedAccount account) => new()
    {
        Name = variant.Name, Url = new UriBuilder(page) { Fragment = variant.Id + "-" + (variant.ImageKey ?? variant.Quality) }.Uri,
        Category = variant.ImageKey == null ? FileCategory.Video : FileCategory.Images,
        Size = variant.Size, Checksum = variant.Checksum, RequiresAccount = account != null || variant.Full,
        PortalFile = new PortalDownload(variant.Id, variant.Quality, variant.Full, account?.Name, account?.Provider)
        {
            ImageKey = variant.ImageKey,
            ImagePath = variant.ImageKey == null ? null : variant.Address.GetLeftPart(UriPartial.Path),
            OfficialDownload = variant.OfficialDownload
        },
        HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
    };

    private async Task<Package> DiscoverPortal(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var (domain, id) = PortalPage(source);
        if (domain == null) return null;
        string cookie = await OpenPortalAccountCookie(account, domain, token);
        if (account != null && cookie == null) return null;
        var release = await ReadPortalRelease(domain, id, cookie, token);
        if (release.Variants == null || release.Variants.Length == 0) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var package = new Package { Source = page, Destination = destination, Name = release.Name, Account = account };
        foreach (var group in release.Variants.Distinct().GroupBy(item => (item.Id, item.Quality, item.ImageKey)))
        {
            var choices = group.Take(2).ToArray();
            if (choices.Length == 1) package.Files.Add(PortalFile(page, choices[0], account));
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<HttpResponseMessage> OpenPortalFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var (domain, id) = PortalPage(file.Url);
        if (domain == null) throw new InvalidDataException("The saved portal file address is invalid.");
        var selection = file.PortalFile;
        string cookie = selection.AccountName == null ? null : await OpenPortalAccountCookie(account, domain, token);
        if ((selection.Full || selection.AccountName != null) && (cookie == null ||
            !string.Equals(selection.AccountName, account?.Name, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(selection.AccountProvider, account.Provider, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved portal account is unavailable.");
        var release = await ReadPortalRelease(domain, id, cookie, token, imagesOnly: selection.ImageKey != null);
        var matches = release.Variants?.Where(item => item.Id == selection.VideoId && item.Quality == selection.Quality &&
            item.ImageKey == selection.ImageKey &&
            (selection.ImagePath == null || item.Address.GetLeftPart(UriPartial.Path) == selection.ImagePath) &&
            (selection.OfficialDownload == null || item.OfficialDownload == selection.OfficialDownload) &&
            item.Full == selection.Full && (!file.Size.HasValue || item.Size == null || file.Size == item.Size) &&
            (file.Checksum?.Length != 32 || item.Checksum == null || file.Checksum.Equals(item.Checksum, StringComparison.OrdinalIgnoreCase)))
            .Distinct().Take(2).ToArray();
        if (matches?.Length != 1) throw new IOException("The portal no longer identifies a unique match for this video version.");
        var response = await GetFollowing(matches[0].Address, token, (request, uri) =>
        {
            if (!IsPortalMedia(uri)) throw new IOException("The portal redirected outside its media service.");
            setRange(request, uri);
        });
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json"))
        {
            using (response) throw new IOException("The portal returned a page instead of the selected video.");
        }
        return RequireSavedDeliverySize(response, file, domain);
    }

    private async Task<DownloadFile> ResolveQueuedPortal(DownloadFile file, Uri source, SavedAccount account,
        CancellationToken token)
    {
        try
        {
            var properties = ReadQueuedProperties(file);
            var selection = file.PortalFile;
            if (file.FileAccount?.Matches(account) == false || selection?.AccountName is { } owner &&
                (!string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase) ||
                 selection.AccountProvider != account?.Provider)) return null;
            string videoId = selection?.VideoId ?? Get(properties, "videoid");
            string quality = selection?.Quality ?? Get(properties, "quality");
            bool? official = selection?.OfficialDownload ??
                (bool.TryParse(Get(properties, "is_download"), out bool wasDownload) ? wasDownload : null);
            string galleryId = Get(properties, "galleryid");
            if (file.RequiresAccount && account == null) return null;
            bool IsPage(Uri address) => PortalPage(address).Domain != null;
            var originals = ReadQueuedStreamPages(file, source, IsPage)
                .Concat(ReadQueuedDescriptorPages(file, IsPage)).GroupBy(PortalPage).Take(2).ToArray();
            if (originals.Length != 1) return null;
            var page = originals[0].First();
            if (PortalPage(page) is not ({ } domain, { } releaseId)) return null;
            string imageKey = selection?.ImageKey;
            if (imageKey != null) galleryId = selection.VideoId;
            else if (galleryId != null)
            {
                if (releaseId != galleryId || !int.TryParse(Get(properties, "gallery_position"), NumberStyles.None,
                    CultureInfo.InvariantCulture, out int position) || !int.TryParse(Get(properties, "gallery_image_position"),
                    NumberStyles.None, CultureInfo.InvariantCulture, out int image)) return null;
                imageKey = Get(properties, "gallerytype") switch
                {
                    "thumbnail_slash_poster" when position == image => "poster/" + image.ToString(CultureInfo.InvariantCulture),
                    "gallery" when image > 0 => "gallery/" + position.ToString(CultureInfo.InvariantCulture) + "/" +
                        image.ToString(CultureInfo.InvariantCulture),
                    _ => null
                };
                if (imageKey == null) return null;
            }
            else if (videoId == null || quality == null) return null;
            string cookie = await OpenPortalAccountCookie(account, domain, token);
            if (account != null && cookie == null) return null;
            var release = await ReadPortalRelease(domain, releaseId, cookie, token, imagesOnly: imageKey != null);
            Uri original = imageKey == null ? null : DirectHttpAddress(Get(properties, "directurl")) ?? file.Url;
            string originalImagePath = selection?.ImagePath ??
                (IsPortalMedia(original) ? original.GetLeftPart(UriPartial.Path) : null);
            if (imageKey != null && originalImagePath == null) return null;
            var matches = release.Variants?.Distinct().Where(item => imageKey != null
                ? item.Id == galleryId && item.ImageKey == imageKey &&
                    item.Address.GetLeftPart(UriPartial.Path) == originalImagePath
                : item.Id == videoId && item.Quality == quality.TrimEnd('p') + "p" &&
                    (official == null || item.OfficialDownload == official) &&
                    (selection == null || item.Full == selection.Full)).Take(2).ToArray();
            if (matches?.Length != 1) return null;
            var candidate = PortalFile(new UriBuilder(page) { Scheme = "https", Port = -1, Fragment = "" }.Uri, matches[0], account);
            if (!string.IsNullOrWhiteSpace(file.Name))
                candidate.Name = file.Name;
            candidate.RelativeFolder = file.RelativeFolder;
            BindFileToAccount(candidate, account);
            if (candidate.Size == null && file.Size.HasValue && !file.HasEstimatedSize)
            {
                using var probe = await OpenRepresentationProbe(candidate, account, token);
                candidate.Size = probe.StatusCode switch
                {
                    HttpStatusCode.PartialContent when probe.Content.Headers.ContentRange is
                        { Unit: "bytes", From: 0, To: 0 } range => range.Length,
                    HttpStatusCode.OK => probe.Content.Headers.ContentLength,
                    _ => null
                };
            }
            return RestoreIdentifiedQueuedFile(file, candidate, QueuedChecksum(file, properties));
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or
            InvalidDataException or ArgumentException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
