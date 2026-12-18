using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Ufile = "ufile.io";
    internal const string Uloz = "uloz.to";
    private static readonly Uri UfileOrigin = new("https://ufile.io/");
    private static readonly Uri UlozOrigin = new("https://uloz.to/");
    private static readonly string[] UlozDomains = { Uloz, "ulozto.sk", "ulozto.cz", "ulozto.net", "zachowajto.pl" };
    private static readonly Regex UfileCode = Route(@"/(?<value>[a-z0-9]{2,64})");
    private static readonly Regex UfileFolder = Route(@"/f/(?<value>[a-z0-9]+)");
    private static readonly Regex UlozFile = Route(@"/(?:file|soubory)/(?<value>[!a-z0-9]+)(?:/[^/]+)?");
    private static readonly Regex UlozFolder = Route(@"/folder/[a-z0-9]+(?:/[a-z0-9]+)*(?:/name/[^?#]+)?");
    private static readonly Regex UlozTracking = Route(@"/(?:file|download)-tracking/[a-f0-9]{96}");
    private static readonly Regex UfileName = new("""
        \bclass\s*=\s*["'][^"']*\bfile-name\b[^"']*["'][^>]*>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UfileSize = new("""
        \bFile\s+Size\s*:\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UfileRows = new("""
        <div\b[^>]*\bclass\s*=\s*["'][^"']*\bfile-wrapper\b[^"']*["'][^>]*>(?<value>[\s\S]{0,8000}?)(?=<div\b[^>]*\bclass\s*=\s*["'][^"']*\bfile-wrapper\b|\z)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UfileRowName = new("""
        \bclass\s*=\s*["']name["'][^>]*\btitle\s*=\s*["'](?<value>[^"']+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UfileRowSize = new("""
        \bclass\s*=\s*["']expiry["'][^>]*>\s*(?<value>[0-9.]+\s+[a-z]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UlozSignOut = new(@"\bdo=web-logout\b", RegexOptions.IgnoreCase);
    private static readonly Regex UStorageDownloadPath = Route(@"/(?:download|download/file|download-dialog/fast|download-dialog/direct|dl)(?:/[^/]+)*");
    private static readonly HashSet<string> UfileReserved = new(StringComparer.OrdinalIgnoreCase)
        { "login", "logout", "register", "upload", "about", "pricing", "terms", "privacy", "dashboard", "contact", "faq", "download", "help", "features" };

    private static Uri UStorageOrigin(string provider) => provider == Ufile ? UfileOrigin : UlozOrigin;

    private static string UStorageProvider(Uri source)
    {
        if (IsPostVideoAddress(source, Ufile) || IsPostVideoAddress(source, "uploadfiles.io")) return Ufile;
        return UlozDomains.Any(domain => IsPostVideoAddress(source, domain)) ? Uloz : null;
    }

    internal static bool IsUStorageSource(Uri source, string provider) => UStorageProvider(source) == provider && (provider switch
    {
        Ufile => UfileFolder.IsMatch(source.AbsolutePath) ||
            UfileCode.IsMatch(source.AbsolutePath) && !UfileReserved.Contains(source.AbsolutePath.Trim('/')),
        Uloz => UlozFile.IsMatch(source.AbsolutePath) || UlozFolder.IsMatch(source.AbsolutePath) || UlozTracking.IsMatch(source.AbsolutePath),
        _ => false
    });

    private static Uri CanonicalUStorage(Uri source, string provider)
    {
        var result = new UriBuilder(source) { Scheme = "https", Port = -1, Host = UStorageOrigin(provider).Host, Fragment = "" };
        if (provider == Uloz && result.Path.StartsWith("/file/", StringComparison.OrdinalIgnoreCase))
            result.Path = "/soubory/" + result.Path.Substring(6);
        return result.Uri;
    }

    private static bool UStorageLoggedIn(string provider, string html) => provider == Ufile
        ? MemberLogoutLink.IsMatch(html) : UlozSignOut.IsMatch(html);

    private async Task<CookieContainer> OpenUStorageSession(string provider, SavedAccount account, CancellationToken token)
    {
        var origin = UStorageOrigin(provider);
        var jar = SCookies(account, origin, provider);
        if (account == null) return jar;
        if (account is not { Enabled: true } || account.Provider != provider)
            throw new IOException($"Select an enabled {provider} account.");
        string profilePath = provider == Ufile ? "dashboard" : "";
        var profile = new Uri(origin, profilePath);
        if (jar.Count == 0)
        {
            string password = account.Secret();
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrEmpty(password))
                throw new IOException($"Enter your {provider} sign-in details or browser session.");
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "login"), jar, token, siteName: provider);
            if (ShareChallenge.IsMatch(html)) throw new IOException($"Sign in to {provider} in your browser and save the authorized session.");
            var (action, fields) = TakefileLoginForm(origin, page, html, account.Name, password, exactLoginPath: "/login");
            if (action == null) throw new IOException($"{provider} did not publish a supported sign-in form.");
            await ReadScopedMemberPage(origin, action, jar, token, fields, provider);
        }
        var (_, state) = await ReadScopedMemberPage(origin, profile, jar, token, siteName: provider);
        if (!UStorageLoggedIn(provider, state)) throw new IOException($"{provider} did not confirm the saved session.");
        account.EngineStatus = Regex.IsMatch(state, @"\b(?:Premium Account|Premium Plan|Paid Plan)\b",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)) ? "Signed in (Premium)" : "Signed in";
        return jar;
    }

    private static bool IsUStorageDelivery(Uri source, string provider) =>
        IsPublishedFileDelivery(source) && UStorageProvider(source) == provider;

    private static Uri UStoragePublishedLink(Uri page, string html, string provider)
    {
        foreach (Match item in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = item.Groups["attributes"].Value;
            var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
            if (address == page || !IsUStorageDelivery(address, provider)) continue;
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(item.Groups["label"].Value, "")).Trim();
            if (ReadHtmlAttribute(attrs, "download").Length > 0 ||
                UStorageDownloadPath.IsMatch(address.AbsolutePath) && label.StartsWith("Download", StringComparison.OrdinalIgnoreCase))
                return address;
        }
        return null;
    }

    private async Task<Package> DiscoverUStorage(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        string provider = UStorageProvider(source);
        if (provider == null || !IsUStorageSource(source, provider) || account != null && account.Provider != provider) return null;
        if (provider == Uloz && account == null) return null;
        var origin = UStorageOrigin(provider);
        var initial = CanonicalUStorage(source, provider);
        var jar = await OpenUStorageSession(provider, account, token);
        var (page, html) = await ReadScopedMemberPage(origin, initial, jar, token, siteName: provider);
        if (!IsUStorageSource(page, provider) || provider == Uloz && !UStorageLoggedIn(provider, html)) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html), Account = account };
        if (provider == Ufile && UfileFolder.IsMatch(page.AbsolutePath))
        {
            if (!expand) return null;
            var seen = new HashSet<Uri>();
            foreach (Match row in UfileRows.Matches(html))
            {
                string entry = row.Groups["value"].Value;
                var target = SPageLinks(page, entry).FirstOrDefault(link => IsUStorageSource(link, provider) && UfileCode.IsMatch(link.AbsolutePath));
                if (target == null || !seen.Add(target = CanonicalUStorage(target, provider))) continue;
                string name = FilePageValue(UfileRowName, entry);
                AddUStorageFile(package, target, name.Length == 0 ? target.Segments.Last() : name,
                    ReadPublishedSize(FilePageValue(UfileRowSize, entry)), "", provider, account);
            }
        }
        else if (provider == Uloz && UlozFolder.IsMatch(page.AbsolutePath))
        {
            if (!expand) return null;
            await AddUlozFolder(package, page, html, jar, token);
        }
        else
        {
            string name = provider == Ufile ? FilePageValue(UfileName, html) : "";
            if (provider == Ufile && name.Length == 0 && UStoragePublishedLink(page, html, provider) == null) return null;
            if (provider == Uloz && UStoragePublishedLink(page, html, provider) == null && RequestBrowserLink == null) return null;
            AddUStorageFile(package, page, name.Length == 0 ? package.Name : name,
                provider == Ufile ? ReadPublishedSize(FilePageValue(UfileSize, html)) : null, "", provider, account);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task AddUlozFolder(Package package, Uri root, string rootHtml, CookieContainer jar, CancellationToken token)
    {
        var pending = new Queue<(Uri Address, string Path, string Markup)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Enqueue((root, "", rootHtml));
        while (pending.Count > 0)
        {
            var (address, relative, saved) = pending.Dequeue();
            if (!seen.Add(UlozFolderKey(address))) continue;
            string html = saved;
            if (html == null)
            {
                (address, html) = await ReadScopedMemberPage(UlozOrigin, address, jar, token, siteName: Uloz);
                if (!UlozFolder.IsMatch(address.AbsolutePath) || !UStorageLoggedIn(Uloz, html)) continue;
                relative = Path.Combine(relative, EGalleryTitle(address, html));
            }
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                var link = ReadMediaLink(address, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
                if (!IsUStorageSource(link, Uloz)) continue;
                if (UlozFolder.IsMatch(link.AbsolutePath) && UlozFolderKey(link).StartsWith(UlozFolderKey(address) + "/", StringComparison.OrdinalIgnoreCase))
                    pending.Enqueue((CanonicalUStorage(link, Uloz), relative, null));
                if (!UlozFile.IsMatch(link.AbsolutePath) || !files.Add(FilePageValue(UlozFile, link.AbsolutePath))) continue;
                string name = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim();
                AddUStorageFile(package, CanonicalUStorage(link, Uloz), name.Length == 0 ? EGalleryTitle(link, html) : name,
                    null, relative, Uloz, package.Account);
            }
        }
    }

    private static string UlozFolderKey(Uri address) =>
        address.AbsolutePath.Split(new[] { "/name/" }, StringSplitOptions.None)[0].TrimEnd('/');

    private static void AddUStorageFile(Package package, Uri address, string name, long? size, string folder, string provider, SavedAccount account)
    {
        AddEGalleryFile(package, address, name, size);
        var file = package.Files[package.Files.Count - 1];
        file.RelativeFolder = folder;
        file.RequiresAccount = provider == Uloz || account != null;
        BindFileToAccount(file, account);
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        file.HttpPolicy = new SavedHttpPolicy(true, premium, 0, MaximumChunks: premium ? 0 : 1);
    }

    private async Task<HttpResponseMessage> OpenUStorage(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string provider = UStorageProvider(file.Url);
        if (provider == null || file.FileAccount?.Matches(account) == false ||
            (file.RequiresAccount || provider == Uloz) && (account is not { Enabled: true } || account.Provider != provider))
            throw new IOException("Select the account authorized to download this file.");
        var jar = await OpenUStorageSession(provider, account, token);
        var origin = UStorageOrigin(provider);
        var (page, html) = await ReadScopedMemberPage(origin, CanonicalUStorage(file.Url, provider), jar, token, siteName: provider);
        if (provider == Uloz && !UStorageLoggedIn(provider, html)) throw new IOException("Ulož.to did not confirm access to this file.");
        var address = UStoragePublishedLink(page, html, provider);
        if (address == null && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (selected != page && IsUStorageDelivery(selected, provider) &&
                (!IsUStorageSource(selected, provider) || !IsTakefileOrigin(origin, selected)))
                address = selected;
        }
        if (!IsUStorageDelivery(address, provider))
            throw new IOException($"{provider} did not provide a downloadable link.");
        var response = await GetFollowing(address, token, (request, next) =>
        {
            if (!IsUStorageDelivery(next, provider)) throw new InvalidDataException("The downloadable file redirected outside its service.");
            if (IsTakefileOrigin(origin, next))
            {
                string cookie = jar.GetCookieHeader(next);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            request.Headers.Referrer = page;
            range(request, next);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            response.Dispose();
            throw new IOException("The storage provider returned a page instead of the requested file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedUStorage(DownloadFile file, string destination, SavedAccount account, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false ||
            (file.RequiresAccount || file.EngineHost == Uloz) &&
            (account is not { Enabled: true } || account.Provider != file.EngineHost)) return null;
        try
        {
            var package = await DiscoverUStorage(file.Url, destination, account, false, token);
            var candidate = package?.Files.SingleOrDefault();
            if (candidate == null || !string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase) ||
                !MatchesQueuedMetadata(file, candidate, null)) return null;
            candidate.RelativeFolder = file.RelativeFolder ?? candidate.RelativeFolder;
            candidate.Checksum = QueuedChecksum(file, ReadQueuedProperties(file));
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }
}
