using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string OrangeDox = "dl.orangedox.com";
    private static readonly Uri OrangeOrigin = new("https://dl.orangedox.com/");
    internal Func<string, CancellationToken, Task<string>> RequestOrangePassword { get; set; }
    internal const string TokyoMotion = "tokyomotion.net";
    private const string OsakaMotion = "osakamotion.net";
    private static readonly Uri OsakaOrigin = new("https://www.osakamotion.net/");
    private static readonly Uri TokyoOrigin = new("https://www.tokyomotion.net/");
    private static string OsakaProvider(Uri source) => IsPostVideoAddress(source, TokyoMotion) ? TokyoMotion : OsakaMotion;
    private static readonly Regex OrangeShare = new(@"\A/[a-z0-9]+(?:/[^/]+)*/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OrangePassword = new("""\bname\s*=\s*["']pwd["']""", RegexOptions.IgnoreCase);
    private static readonly Regex OsakaVideo = new(@"\A/(?:video/[0-9]+(?:/[^/]+)?|embed/[a-f0-9]{20})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OsakaLogout = new("""\bhref\s*=\s*["'][^"']*/logout(?:[?"'/]|$)""", RegexOptions.IgnoreCase);

    private static bool IsOrangeDox(Uri source) => IsPostVideoAddress(source, OrangeDox) &&
        source.Host == OrangeOrigin.Host && OrangeShare.IsMatch(source.AbsolutePath);
    private static bool IsOsakaVideo(Uri source) => IsPostVideoAddress(source, OsakaProvider(source)) && OsakaVideo.IsMatch(source.AbsolutePath);

    private async Task<(Uri Delivery, Uri Drive, string Name, long? Size)> ReadOrangeDelivery(Uri source, CancellationToken token,
        CookieContainer session = null)
    {
        var query = HttpUtility.ParseQueryString(source.Query);
        query["dl"] = "1";
        var address = new UriBuilder(JPublicAddress(source)) { Query = query.ToString() }.Uri;
        for (int hop = 0; hop < 10 && IsPublishedFileDelivery(address); hop++)
        {
            if (IsPostVideoAddress(address, "drive.google.com")) return (null, address, null, null);
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            if (session != null && IsTakefileOrigin(OrangeOrigin, address))
                AddOrangeCookie(request, address, session);
            using var response = await SendForHeaders(request, token);
            if (session != null && IsTakefileOrigin(OrangeOrigin, address) && response.Headers.TryGetValues("Set-Cookie", out var cookies))
                foreach (string cookie in cookies)
                    try { session.SetCookies(address, cookie); }
                    catch (CookieException) { }
            if ((int)response.StatusCode == 429) throw new IOException("Orangedox is limiting requests. Try again later.");
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location != null)
            {
                address = new Uri(address, response.Headers.Location);
                continue;
            }
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType is null or "text/html" or "application/xhtml+xml")
                return default;
            var disposition = response.Content.Headers.ContentDisposition;
            string name = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"') ?? Uri.UnescapeDataString(address.Segments.Last().Trim('/'));
            return (address, null, name, response.Content.Headers.ContentLength);
        }
        return default;
    }

    private static void AddOrangeCookie(HttpRequestMessage request, Uri address, CookieContainer session)
    {
        if (!IsTakefileOrigin(OrangeOrigin, address)) return;
        string cookie = session.GetCookieHeader(address);
        if (cookie.Length != 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
    }

    private async Task<(Uri Page, string Html, string Password)> OpenOrangePage(Uri source, CookieContainer session,
        string password, bool prompt, CancellationToken token)
    {
        var (page, html) = await ReadScopedMemberPage(OrangeOrigin, JPublicAddress(source), session, token,
            siteName: "Orangedox", allowMissing: true);
        if (html == null || !OrangePassword.IsMatch(html)) return (page, html, null);
        if (!IsOrangeChild(source, page))
            throw new IOException("Orangedox returned a password form outside the selected share.");
        var form = ReadRegionalForm(OrangeOrigin, page, html, (_, fields) => OrangePassword.IsMatch(fields));
        if (form.Address == null)
            throw new IOException("This Orangedox share requires access through the browser.");
        if (string.IsNullOrEmpty(password) && prompt && RequestOrangePassword != null)
            password = await RequestOrangePassword(Uri.UnescapeDataString(source.Segments.Last().Trim('/')), token);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(password)) throw new IOException("Enter the password for this Orangedox share.");
        form.Fields["pwd"] = password;
        (page, html) = await ReadScopedMemberPage(OrangeOrigin, form.Address, session, token, form.Fields, "Orangedox",
            request => request.Headers.Referrer = JPublicAddress(source));
        if (html == null || OrangePassword.IsMatch(html))
            throw new IOException("Orangedox did not accept the share password.");
        if (!IsOrangeDox(page) || !IsOrangeChild(source, page))
            (page, html) = await ReadScopedMemberPage(OrangeOrigin, JPublicAddress(source), session, token, siteName: "Orangedox");
        if (html == null || !IsOrangeChild(source, page) || OrangePassword.IsMatch(html))
            throw new IOException("The Orangedox share is still locked.");
        return (page, html, password);
    }

    private static bool IsOrangeChild(Uri root, Uri entry)
    {
        if (!IsOrangeDox(root) || !IsOrangeDox(entry)) return false;
        string prefix = root.AbsolutePath.TrimEnd('/');
        string path = entry.AbsolutePath.TrimEnd('/');
        return path.Equals(prefix, StringComparison.Ordinal) || path.StartsWith(prefix + "/", StringComparison.Ordinal);
    }

    private async Task<IReadOnlyList<Package>> DiscoverOrangeDox(Uri source, string destination, CancellationToken token)
    {
        if (!IsOrangeDox(source)) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(Uri.UnescapeDataString(source.Segments.Last().Trim('/'))) };
        var pending = new Queue<(Uri Page, string Relative)>();
        var visited = new HashSet<Uri> { source };
        var session = new CookieContainer();
        var access = new Dictionary<string, string>(StringComparer.Ordinal);
        pending.Enqueue((source, null));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var folder = pending.Dequeue();
            var (file, drive, name, size) = await ReadOrangeDelivery(folder.Page, token, session);
            string html = null;
            Uri page = folder.Page;
            if (file == null && drive == null)
            {
                string supplied;
                (page, html, supplied) = await OpenOrangePage(folder.Page, session, null, true, token);
                if (supplied != null)
                {
                    access[JPublicAddress(folder.Page).AbsoluteUri] = SavedAccount.ProtectValue(supplied);
                    (file, drive, name, size) = await ReadOrangeDelivery(folder.Page, token, session);
                }
            }
            if (drive != null)
            {
                var linked = await DiscoverBundleTargets(new[] { drive }, destination, token);
                foreach (var group in linked)
                    foreach (var entry in group.Files)
                    {
                        if (folder.Relative != null) entry.RelativeFolder = Path.Combine(folder.Relative, entry.RelativeFolder ?? "");
                        package.Files.Add(entry);
                    }
                continue;
            }
            if (file != null)
            {
                AddEGalleryFile(package, folder.Page, name, size);
                var entry = package.Files.Last();
                entry.RelativeFolder = folder.Relative;
                var matching = access.Where(grant => IsOrangeChild(new Uri(grant.Key), folder.Page))
                    .ToDictionary(grant => grant.Key, grant => grant.Value, StringComparer.Ordinal);
                entry.OrangeAccess = matching.Count == 0 ? null : matching;
                continue;
            }
            if (html == null) continue;
            if (!IsOrangeChild(source, page)) throw new IOException("Orangedox returned a different shared folder.");
            string prefix = page.AbsolutePath.TrimEnd('/') + "/";
            foreach (var next in MirrorAnchors.Matches(html).Cast<Match>()
                .Select(anchor => ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attrs"].Value, "href"))))
            {
                if (!IsOrangeDox(next) || !next.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal) ||
                    next.AbsolutePath.Substring(prefix.Length).Trim('/').Contains("/") || !visited.Add(next)) continue;
                string path = folder.Page == source ? null : Path.Combine(folder.Relative ?? "",
                    FileNames.Safe(Uri.UnescapeDataString(folder.Page.Segments.Last().Trim('/'))));
                pending.Enqueue((next, path));
            }
        }
        return package.Files.Count == 0 ? null : new[] { package };
    }

    private static Dictionary<string, string> ReadOrangeAccess(DownloadFile file)
    {
        if (file.OrangeAccess != null) return new Dictionary<string, string>(file.OrangeAccess, StringComparer.Ordinal);
        var access = new Dictionary<string, string>(StringComparer.Ordinal);
        if (file.OrangeAccessPage != null && !string.IsNullOrEmpty(file.ProtectedOrangePassword))
            access.Add(file.OrangeAccessPage.AbsoluteUri, file.ProtectedOrangePassword);
        return access;
    }

    private async Task RestoreOrangeAccess(Uri page, Dictionary<string, string> access, CookieContainer session, CancellationToken token)
    {
        var grants = access.Select(grant =>
            (Page: Uri.TryCreate(grant.Key, UriKind.Absolute, out var address) ? address : null, grant.Value)).ToArray();
        if (grants.Any(grant => !IsOrangeChild(grant.Page, page)))
            throw new InvalidDataException("The saved Orangedox share does not match this file.");
        foreach (var grant in grants.OrderBy(grant => grant.Page.AbsolutePath.Length))
            await OpenOrangePage(grant.Page, session, SavedAccount.ReadProtectedValue(grant.Value), false, token);
    }

    private async Task<HttpResponseMessage> OpenOrangeDox(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var session = new CookieContainer();
        await RestoreOrangeAccess(file.Url, ReadOrangeAccess(file), session, token);
        var (delivery, _, _, size) = await ReadOrangeDelivery(file.Url, token, session);
        if (delivery == null || file.Size.HasValue && size.HasValue && file.Size != size)
            throw new IOException("Orangedox did not publish a matching download.");
        return await OpenOrangeDelivery(file, delivery, session, range, token);
    }

    private async Task<HttpResponseMessage> OpenOrangeDelivery(DownloadFile file, Uri delivery, CookieContainer session,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await GetFollowing(delivery, token, (request, address) =>
        {
            if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("Orangedox redirected outside its download service.");
            AddOrangeCookie(request, address, session);
            if (address.Host == delivery.Host) request.Headers.Referrer = file.Url;
            range?.Invoke(request, address);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Orangedox returned a page instead of the selected file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedOrangeDox(DownloadFile saved, Uri source, CancellationToken token)
    {
        var checksum = ReadQueuedChecksum(saved);
        if (saved.RequiresAccount || checksum == null && (saved.Size is not > 0 || saved.HasEstimatedSize)) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var originals = ReadSavedCrawlerValues(descriptor, properties, "mainlink", "URL", "url").Select(DirectHttpAddress)
            .Where(IsOrangeDox).Select(JPublicAddress).Distinct().ToArray();
        var pages = ReadQueuedStreamPages(saved, source, IsOrangeDox).Concat(originals).Distinct().ToArray();
        var page = IsOrangeDox(saved.Url) ? saved.Url :
            pages.FirstOrDefault(candidate => pages.All(parent => IsOrangeChild(parent, candidate)));
        if (page == null || pages.Any(parent => !IsOrangeChild(parent, page))) return null;
        var session = new CookieContainer();
        var access = ReadOrangeAccess(saved);
        var passwords = ReadSavedCrawlerValues(descriptor, properties, "downloadPassword")
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (access.Count == 0 && passwords.Length == 1 && passwords[0].Length <= 1024)
        {
            var passwordPages = ReadSavedCrawlerValues(descriptor, properties, "mainlink")
                .Select(DirectHttpAddress).Where(IsOrangeDox).Select(JPublicAddress).Distinct().ToArray();
            var candidates = passwordPages.Length == 0 ? originals : passwordPages;
            if (candidates.Length == 1 && IsOrangeChild(candidates[0], page))
                access[candidates[0].AbsoluteUri] = SavedAccount.ProtectValue(passwords[0]);
        }
        await RestoreOrangeAccess(page, access, session, token);
        var (delivery, _, name, length) = await ReadOrangeDelivery(page, token, session);
        if (delivery == null)
        {
            foreach (var accessPage in pages.Where(parent => IsOrangeChild(parent, page))
                .Select(JPublicAddress).Distinct().OrderBy(parent => parent.AbsolutePath.Length))
            {
                if (access.ContainsKey(accessPage.AbsoluteUri)) continue;
                var (_, _, password) = await OpenOrangePage(accessPage, session, null, true, token);
                if (password != null) access[accessPage.AbsoluteUri] = SavedAccount.ProtectValue(password);
            }
            (delivery, _, name, length) = await ReadOrangeDelivery(page, token, session);
        }
        if (delivery == null || string.IsNullOrWhiteSpace(name)) return null;
        if (!IsOrangeDox(saved.Url) && IsPublishedFileDelivery(saved.Url) &&
            (saved.Url.Host != delivery.Host || saved.Url.AbsolutePath != delivery.AbsolutePath)) return null;
        var fileName = FileNames.Safe(name);
        var current = new DownloadFile
        {
            Url = page, Name = fileName, Size = length, Category = FileNames.Category(fileName),
            OrangeAccess = access.Count == 0 ? null : access
        };
        return await ProbeQueuedFile(saved, current, (file, range, cancellation) =>
            OpenOrangeDelivery(file, delivery, session, range, cancellation), token, delivery, allowUnknownSize: checksum != null);
    }

    private async Task<CookieContainer> OpenOsakaSession(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true, Provider: OsakaMotion or TokyoMotion }) return jar;
        var origin = account.Provider == TokyoMotion ? TokyoOrigin : OsakaOrigin;
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, origin, secret, account.Provider);
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0) throw new IOException("Enter the OsakaMotion username and password.");
            await ReadScopedMemberPage(origin, new Uri(origin, "login"), jar, token, new()
            {
                ["submit_login"] = "", ["username"] = account.Name, ["password"] = secret
            }, "OsakaMotion");
        }
        var (_, profile) = await ReadScopedMemberPage(origin, origin, jar, token, siteName: "OsakaMotion");
        if (!OsakaLogout.IsMatch(profile ?? "")) throw new IOException("OsakaMotion did not accept the saved sign-in.");
        return jar;
    }

    private async Task CheckOsakaAccount(SavedAccount account, CancellationToken token)
    {
        await OpenOsakaSession(account, token);
        account.EngineStatus = "Signed in";
        account.EngineUnlimitedTraffic = true;
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadOsaka(Uri source, SavedAccount account, CancellationToken token)
    {
        if (account != null && account.Provider != OsakaProvider(source)) throw new IOException("Select the saved account for this video.");
        var jar = await OpenOsakaSession(account, token);
        var origin = OsakaProvider(source) == TokyoMotion ? TokyoOrigin : OsakaOrigin;
        var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, source.PathAndQuery), jar, token, siteName: OsakaProvider(source));
        if (!IsOsakaVideo(page)) return default;
        return (page, HPublishedVideo(page, html).FirstOrDefault(), EGalleryTitle(page, html));
    }

    private async Task<Package> DiscoverOsaka(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsOsakaVideo(source) || account != null && account.Provider != OsakaProvider(source)) return null;
        var (page, media, title) = await ReadOsaka(source, account, token);
        if (media == null) return null;
        string extension = FileNames.Extension(media.AbsolutePath);
        var package = extension == ".m3u8" ? await DiscoverHlsPackage(page, media, title, destination, token, page) :
            new Package { Source = page, Destination = destination, Name = title };
        if (package == null) return null;
        package.Account = account;
        if (extension != ".m3u8") AddEGalleryFile(package, page, title + extension);
        foreach (var file in package.Files)
        {
            BindFileToAccount(file, account);
            file.HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: 20);
        }
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedOsaka(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != OsakaMotion) return null;
        bool IsPage(Uri address) => IsOsakaVideo(address) && OsakaProvider(address) == OsakaMotion;
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverOsaka(page, destination, account, token);
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenOsakaVideo(file, account, range, cancellation), token,
            !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<Uri> RenewOsakaPlaylist(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var (_, media, _) = await ReadOsaka(file.Url, SelectBoundProviderAccount(file, account, OsakaProvider(file.Url)), token);
        if (!IsPlaylist(media)) throw new IOException("OsakaMotion did not renew its playlist.");
        return media;
    }

    private async Task<HttpResponseMessage> OpenOsakaVideo(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var (page, media, _) = await ReadOsaka(file.Url, SelectBoundProviderAccount(file, account, OsakaProvider(file.Url)), token);
        if (media == null) throw new IOException("OsakaMotion did not publish the selected video.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
