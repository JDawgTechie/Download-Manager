using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string UploadGig = "uploadgig.com";
    private const string UploadHaven = "uploadhaven.com";
    private const string Upstore = "upstore.net";
    private static readonly Regex GigFile = Route(@"/file/download/[a-zA-Z0-9]+(?:/[^/]+)?");
    private static readonly Regex HavenFile = Route(@"/download/[a-fA-F0-9]{32}");
    private static readonly Regex UpstoreFile = Route(@"/(?<value>[a-zA-Z0-9]{2,})(?:/[^/]+)?");
    private static readonly Regex UpstoreFolder = Route(@"/d/[a-zA-Z0-9]+");
    private static readonly Regex GigTitle = new("""\bclass=["']filename["'][^>]*>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GigSize = new("""\bclass=["']filesize["'][^>]*>\s*\[(?<value>[^\]<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HavenTitle = new("""(?:\bFile\s*:\s*|>\s*Download file\s*-\s*)(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HavenSize = new("""\bSize\s*:\s*(?<value>[0-9.,]+\s*[KMGT]?i?B)\b""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HavenDownload = new("""["'](?<value>https://[a-zA-Z0-9.-]+\.uploadhaven\.com/[^"'<>\s]*[?&]key=[^"'<>\s]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HavenTimer = new("""\bvar\s+seconds\s*=\s*(?<value>[0-9]+)|\bclass=["'][^"']*\bdownload-timer-seconds\b[^"']*["'][^>]*>\s*(?<value>[0-9]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UpstoreTitle = new("""<h2\b[^>]*>\s*(?<value>[^<]+)\s*</h2>\s*<div\b[^>]*class=["']comment["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UpstoreSize = new("""<div\b[^>]*class=["']comment["'][^>]*>[^<]*?(?<value>[0-9.,]+\s*[KMGT]?i?B)\b""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UpstoreRow = new("""<td\b[^>]*class=["']left["'][^>]*>\s*<a\b[^>]*href=["'](?<value>/[a-zA-Z0-9]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UMemberSignOut = new("""\bhref\s*=\s*["'][^"']*/account/logout/?["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static readonly Regex UMembPremium = new(
        """\bPackage expire date\s*:?\s*</dt>\s*<dd>\s*[0-9]{4}/[0-9]{2}/[0-9]{2}|\buh-badge-pro\b|\b(?:eternal|unlimited)\s+premium\b|\bpremium\s+(?:till|until)\b""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsUMemberProvider(string provider) => provider is UploadGig or UploadHaven or Upstore;

    private static string UMemberProvider(Uri address)
    {
        if (IsPostVideoAddress(address, UploadGig) && GigFile.IsMatch(address.AbsolutePath)) return UploadGig;
        if (IsPostVideoAddress(address, UploadHaven) && HavenFile.IsMatch(address.AbsolutePath)) return UploadHaven;
        if ((IsPostVideoAddress(address, Upstore) || IsPostVideoAddress(address, "upsto.re")) &&
            (UpstoreFolder.IsMatch(address.AbsolutePath) || UpstoreFile.IsMatch(address.AbsolutePath) &&
                address.Segments[1].Trim('/').ToLowerInvariant() is not ("account" or "login" or "main" or "load" or "d" or "faq" or "terms")))
            return Upstore;
        return null;
    }

    internal static bool IsUMemberSource(Uri address, string provider) => IsUMemberProvider(provider) && UMemberProvider(address) == provider;

    private static Uri UploadHavenReferrer(DownloadFile file)
    {
        if (file.SavedHttpHeaders?.TryGetValue("Referer", out string saved) == true && ReadHavenReferrer(saved) is { } current)
            return current;
        var properties = ReadQueuedProperties(file);
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        return ReadHavenReferrer(Get(properties, "URL_REFERRER")) ?? ReadHavenReferrer(Get(descriptor, "URL_REFERRER")) ??
            ReadHavenReferrer(Get(properties, "URL_CONTAINER")) ?? ReadHavenReferrer(Get(descriptor, "URL_CONTAINER"));
    }

    private static Uri ReadHavenReferrer(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var address) && IsPublishedFileDelivery(address) && !IsHost(address, UploadHaven)
            ? new UriBuilder(address) { Query = "", Fragment = "" }.Uri : null;

    private static bool UMemberDelivery(Uri address, string provider) => IsPublishedFileDelivery(address) &&
        (IsHost(address, provider) || provider == Upstore && IsHost(address, "upsto.re")) &&
        (address.Host != provider && address.Host != "www." + provider && address.Host is not ("upsto.re" or "www.upsto.re")
            || address.AbsolutePath.StartsWith("/delivery/", StringComparison.Ordinal) ||
            provider == Upstore && address.AbsolutePath.StartsWith("/l/", StringComparison.Ordinal));

    private async Task<CookieContainer> OpenUMemberSession(SavedAccount account, CancellationToken token)
    {
        string provider = account.Provider;
        var origin = new Uri("https://" + provider + "/");
        string profilePath = provider == UploadGig ? "user/my_account" : provider == Upstore ? "" : "account";
        var session = SCookies(account, origin, provider);
        if (session.Count == 0)
        {
            string loginPath = provider == UploadGig ? "login/form" : provider == Upstore ? "account/login/" : "account/login";
            string passwordField = provider == UploadGig ? "pass" : "password";
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, loginPath), session, token, siteName: provider);
            var (action, fields) = ReadRegionalForm(origin, page, html, (_, form) =>
                HasPublishedFormField(form, "email") && HasPublishedFormField(form, passwordField));
            if (action == null)
                throw new IOException($"Sign in to {provider} in your browser and use the resulting session cookies.");
            fields["email"] = account.Name;
            fields[passwordField] = account.Secret();
            await ReadScopedMemberPage(origin, action, session, token, fields, provider, request =>
            {
                if (provider == UploadGig) request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            });
        }
        var (location, profile) = await ReadScopedMemberPage(origin, new Uri(origin, profilePath), session, token, siteName: provider);
        bool signedIn = provider == UploadGig
            ? location.AbsolutePath == "/user/my_account" && !string.IsNullOrWhiteSpace(session.GetCookies(origin)["fs_secure"]?.Value)
            : UMemberSignOut.IsMatch(profile);
        if (!signedIn || ShareChallenge.IsMatch(profile))
            throw new IOException($"{provider} did not confirm the saved session.");
        if (provider == Upstore && !UMembPremium.IsMatch(profile) && !SharePremium.IsMatch(profile))
            (_, profile) = await ReadScopedMemberPage(origin, new Uri(origin, "stat/download/?lang=en"), session, token, siteName: provider);
        account.EngineStatus = UMembPremium.IsMatch(profile) ? "Signed in (Premium)" : ShareAccountStatus(profile);
        return session;
    }

    private static SavedHttpPolicy UMemberPolicy(string provider, SavedAccount account)
    {
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        bool resume = provider == UploadHaven || premium;
        return new SavedHttpPolicy(resume, premium, 0, MaximumActiveFiles: premium ? 0 : 1,
            ProbeRanges: resume, MaximumChunks: premium ? 0 : 1);
    }

    private async Task<Package> DiscoverUMemberShare(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token,
        Uri referrer = null)
    {
        string provider = UMemberProvider(source);
        if (provider == null || account != null && (!account.Enabled || account.Provider != provider)) return null;
        var origin = new Uri("https://" + provider + "/");
        var address = new Uri(origin, source.PathAndQuery);
        var session = account == null ? new CookieContainer() : await OpenUMemberSession(account, token);
        if (provider == Upstore && UpstoreFolder.IsMatch(address.AbsolutePath) && !expand) return null;
        var metadataSession = provider == UploadGig ? new CookieContainer() : session;
        var (page, html) = await ReadScopedMemberPage(origin, address, metadataSession, token, siteName: provider, headers: request =>
        {
            if (referrer != null) request.Headers.Referrer = referrer;
        });
        if (!IsUMemberSource(page, provider) || provider == UploadHaven &&
            !string.Equals(page.AbsolutePath.TrimEnd('/'), address.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return null;
        var package = new Package { Source = page, Destination = destination, Account = account };
        if (provider == Upstore && UpstoreFolder.IsMatch(page.AbsolutePath))
        {
            foreach (string path in UpstoreRow.Matches(html).Cast<Match>().Select(row => row.Groups["value"].Value).Distinct(StringComparer.Ordinal))
            {
                var child = new Uri(origin, path);
                if (!IsUMemberSource(child, Upstore)) continue;
                var (filePage, markup) = await ReadScopedMemberPage(origin, child, session, token, siteName: provider);
                AddUMemberFile(package, filePage, markup, provider, account);
            }
            package.Name = EGalleryTitle(page, html);
        }
        else
        {
            AddUMemberFile(package, page, html, provider, account);
            package.Name = package.Files.FirstOrDefault()?.Name;
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static void AddUMemberFile(Package package, Uri page, string html, string provider, SavedAccount account)
    {
        if (!IsUMemberSource(page, provider)) return;
        var (title, size) = provider switch
        {
            UploadGig => (GigTitle, GigSize),
            UploadHaven => (HavenTitle, HavenSize),
            _ => (UpstoreTitle, UpstoreSize)
        };
        string name = FilePageValue(title, html);
        if (name.Length == 0) return;
        AddEGalleryFile(package, page, name, ReadPublishedSize(FilePageValue(size, html)));
        var file = package.Files.Last();
        BindFileToAccount(file, account);
        file.HttpPolicy = UMemberPolicy(provider, account);
    }

    private async Task<HttpResponseMessage> OpenUMemberFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string provider = UMemberProvider(file.Url);
        if (file.FileAccount?.Matches(account) == false ||
            file.RequiresAccount && (account is not { Enabled: true } || account.Provider != provider))
            throw new IOException("Select the saved account for this file service.");
        var origin = new Uri("https://" + provider + "/");
        var start = new Uri(origin, file.Url.PathAndQuery);
        if (provider == UploadHaven)
        {
            var savedDelivery = DirectHttpAddress(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery));
            if (UMemberDelivery(savedDelivery, provider))
            {
                try
                {
                    var cached = await OpenAdditionalUFile(file, start, savedDelivery, address => UMemberDelivery(address, provider), range, token);
                    if (cached.IsSuccessStatusCode || cached.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                        return RequireSavedDeliverySize(cached, file, provider);
                    cached.Dispose();
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
                { }
            }
        }
        var session = file.RequiresAccount ? await OpenUMemberSession(account, token) : new CookieContainer();
        var referrer = provider == UploadHaven ? UploadHavenReferrer(file) : null;
        var response = await GetFollowing(start, token, (request, address) =>
        {
            if (!IsTakefileOrigin(origin, address) && !UMemberDelivery(address, provider))
                throw new InvalidDataException("The download redirected outside the file service.");
            if (provider == UploadHaven && IsUMemberSource(address, provider) &&
                !string.Equals(address.AbsolutePath.TrimEnd('/'), start.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("UploadHaven redirected to a different file.");
            if (IsTakefileOrigin(origin, address))
            {
                string cookie = session.GetCookieHeader(address);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            if (referrer != null) request.Headers.Referrer = IsTakefileOrigin(origin, address) ? referrer : start;
            range?.Invoke(request, address);
        });
        bool browserRequired = provider == UploadHaven && response.StatusCode == HttpStatusCode.Forbidden && RequestBrowserLink != null;
        if ((!response.IsSuccessStatusCode || !IsUnexpectedHtml(response, file)) && !browserRequired)
            return provider == UploadHaven ? RequireSavedDeliverySize(response, file, provider) : response;
        Uri page;
        string html;
        using (response)
        {
            page = response.RequestMessage.RequestUri;
            html = browserRequired ? "" : await ReadText(response.Content, token);
        }
        Uri delivery = null;
        if (IsTakefileOrigin(origin, page) && !ShareChallenge.IsMatch(html))
        {
            delivery = SPageLinks(page, html).FirstOrDefault(address => UMemberDelivery(address, provider));
            if (delivery == null && provider == UploadHaven)
            {
                var form = TakefileForms.Matches(html).Cast<Match>().FirstOrDefault(candidate =>
                    ReadHtmlAttribute(candidate.Groups["attributes"].Value, "id") is "form-join" or "form-download");
                var (action, fields) = form == null ? default : ReadRegionalForm(origin, page, form.Value, (_, _) => true);
                if (action != null && action.AbsolutePath.StartsWith("/download", StringComparison.Ordinal))
                {
                    if (int.TryParse(FilePageValue(HavenTimer, html), out int seconds) && seconds is > 0 and <= 120)
                        await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                    if (seconds <= 120)
                    {
                        var (_, result) = await ReadScopedMemberPage(origin, action, session, token, fields, provider,
                            request => request.Headers.Referrer = page);
                        if (!ShareChallenge.IsMatch(result))
                            delivery = ReadMediaLink(page, FilePageValue(HavenDownload, result));
                    }
                }
            }
            else if (delivery == null && provider == Upstore && file.RequiresAccount && account.EngineStatus == "Signed in (Premium)")
            {
                var (_, result) = await ReadScopedMemberPage(origin, new Uri(origin, "load/premium/"), session, token,
                    new Dictionary<string, string> { ["js"] = "1", ["hash"] = FilePageValue(UpstoreFile, page.AbsolutePath) }, provider);
                delivery = ReadMediaLink(page, Get(ReadProviderJsonObject(result), "ok"));
            }
        }
        bool browserSelected = false;
        if (!UMemberDelivery(delivery, provider) && RequestBrowserLink != null)
        {
            (delivery, _) = await RequestBrowserLink(start, token);
            if (provider == UploadHaven && UMemberDelivery(delivery, provider))
            {
                var attachment = await DiscoverHttpAttachment(start, delivery, null, token, target => UMemberDelivery(target, provider),
                    getOnUnsupportedHead: true, savedHeaders: new Dictionary<string, string> { ["Referer"] = start.AbsoluteUri });
                if (!MatchesBrowserRelayFile(file, attachment?.Files.SingleOrDefault()))
                    throw new IOException("The browser download does not match the selected UploadHaven file.");
                browserSelected = true;
            }
        }
        if (!UMemberDelivery(delivery, provider))
            throw new IOException($"Complete the download steps on {provider} and provide the file link.");
        var download = await OpenAdditionalUFile(file, start, delivery, address => UMemberDelivery(address, provider), range, token);
        if (provider != UploadHaven) return download;
        download = RequireSavedDeliverySize(download, file, provider);
        if (browserSelected && download.IsSuccessStatusCode)
            file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
        return download;
    }

    private async Task<DownloadFile> ResolveQueuedUMember(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        string provider = file.EngineHost == "upstorefolder" ? Upstore :
            IsUMemberProvider(file.EngineHost) ? file.EngineHost : UMemberProvider(file.Url);
        if (provider == null || file.HasSegmentedMedia || file.FileAccount?.Matches(account) == false ||
            file.RequiresAccount && (account is not { Enabled: true } || account.Provider != provider)) return null;
        var page = UMemberProvider(file.Url) == provider ? file.Url : UMemberProvider(source) == provider ? source : null;
        if (provider == UploadHaven)
        {
            bool IsFilePage(Uri address) => IsUMemberSource(address, UploadHaven);
            var pages = ReadQueuedStreamPages(file, source, IsFilePage)
                .Concat(ReadQueuedDescriptorPages(file, IsFilePage))
                .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            if (pages.Length != 1) return null;
            page = pages[0].First();
        }
        if (page == null || page != file.Url && (UpstoreFolder.IsMatch(page.AbsolutePath) || file.Size is not > 0 || file.HasEstimatedSize))
            return null;
        try
        {
            var referrer = provider == UploadHaven ? UploadHavenReferrer(file) : null;
            if (provider == UploadHaven && !file.RequiresAccount && account == null && file.Size is > 0 && !file.HasEstimatedSize)
            {
                var descriptor = ReadProviderJsonObject(file.EngineLink);
                var properties = ReadQueuedProperties(file);
                var deliveries = new[] { SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery),
                    Get(properties, "directlink_free"), Get(descriptor, "directlink_free") }
                    .Select(DirectHttpAddress).Where(address => UMemberDelivery(address, provider)).Distinct();
                var headers = new Dictionary<string, string> { ["Referer"] = JPublicAddress(page).AbsoluteUri };
                foreach (var delivery in deliveries)
                {
                    Package attachment;
                    try
                    {
                        attachment = await DiscoverHttpAttachment(page, delivery, destination, token,
                            target => UMemberDelivery(target, provider), getOnUnsupportedHead: true, savedHeaders: headers);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested &&
                        error is IOException or HttpRequestException or InvalidDataException or TimeoutException) { continue; }
                    var candidate = attachment?.Files.SingleOrDefault();
                    if (!MatchesBrowserRelayFile(file, candidate)) continue;
                    candidate.Url = page;
                    candidate.RelativeFolder = file.RelativeFolder;
                    candidate.SavedHttpHeaders = referrer == null ? null :
                        new Dictionary<string, string> { ["Referer"] = referrer.AbsoluteUri };
                    candidate.HttpPolicy = UMemberPolicy(provider, null);
                    candidate.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
                    if (RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file)) is { } restored) return restored;
                }
            }
            var package = await DiscoverUMemberShare(page, destination, account, true, token, referrer);
            var matches = package?.Files.Where(candidate => string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
                MatchesQueuedMetadata(file, candidate, null)).Take(2).ToArray();
            if (matches?.Length != 1) return null;
            matches[0].RelativeFolder = file.RelativeFolder ?? matches[0].RelativeFolder;
            if (referrer != null) matches[0].SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = referrer.AbsoluteUri };
            return RestoreIdentifiedQueuedFile(file, matches[0], ReadQueuedChecksum(file));
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
        {
            return null;
        }
    }
}
