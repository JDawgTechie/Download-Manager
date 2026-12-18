using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Fichier = "1fichier.com";
    internal const string WhirlpoolPrefix = "whirlpool:";
    private static readonly Uri FichierApi = new("https://api.1fichier.com/v1/");
    private static readonly Uri FichierWebsite = new("https://1fichier.com/");
    private static readonly Uri FichierConsole = new(FichierWebsite, "console/index.pl");
    private static readonly string[] FichierDomains = { Fichier, "alterupload.com", "cjoint.net", "desfichiers.net", "desfichiers.com",
        "dfichiers.com", "megadl.fr", "mesfichiers.org", "piecejointe.net", "pjointe.com", "tenvoi.com", "dl4free.com" };
    private static readonly Regex FichierPublicName = new(
        """<(?:td|th)\b[^>]*>\s*(?:Filename|File name|Nom du fichier)\s*:?\s*</(?:td|th)>\s*<td\b[^>]*>(?<value>[^<]{1,1024})</td>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FichierPublicAttachment = new(
        """<a\b(?<attributes>[^>]*?)>\s*(?:Click here to download|Cliquez ici pour télécharger)\s*</a>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FichierGuestButton = new(
        """\A(?:free download|show the download link|téléchargement gratuit|afficher le lien de téléchargement)\z""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FichierGuestButtonTag = new(
        """<button\b(?<attributes>[^>]*)>(?<label>[^<]*)</button>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FichierGuestWait = new(
        """\b(?:var\s+count\s*=\s*0*[1-9]\d*|countdown|you must wait|vous devez attendre)\b""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly SavedHttpPolicy FichierPublicPolicy = new(true, false, 0, ProbeRanges: false, MaximumChunks: 1);
    private readonly ConditionalWeakTable<SavedAccount, FichierWebsiteSession> fichierWebsiteSessions = new();
    internal Func<string, CancellationToken, Task<string>> RequestFichierPassword { get; set; }

    internal static bool IsFichierShareHost(Uri uri) => FichierDomains.Contains(
        uri.Host.StartsWith("www.", StringComparison.Ordinal) ? uri.Host.Substring(4) : uri.Host, StringComparer.OrdinalIgnoreCase);

    private static Uri FichierShare(Uri source)
    {
        if (source is not { IsAbsoluteUri: true } || !IsWeb(source) || !IsFichierShareHost(source) || source.UserInfo.Length != 0 || !source.IsDefaultPort ||
            source.AbsolutePath != "/") return null;
        var link = Regex.Match(source.Query, @"\A\?([a-z0-9]{5,20})(?:&|$)", RegexOptions.CultureInvariant);
        return link.Success ? new UriBuilder(source) { Scheme = Uri.UriSchemeHttps, Port = -1, Fragment = "", Query = link.Groups[1].Value }.Uri : null;
    }

    private static string FichierApiKey(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: Fichier }) return null;
        string secret = account.Secret()?.Trim();
        if (secret?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
            secret = secret.Substring(7).Trim();
        else if (secret?.StartsWith("key:", StringComparison.OrdinalIgnoreCase) == true)
            secret = secret.Substring(4).Trim();
        return secret?.Length is (32 or 40) && secret.All(character =>
            character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '=') ? secret : null;
    }

    private sealed class FichierWebsiteSession
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal CookieContainer Cookies;
    }

    private async Task<CookieContainer> OpenFichierWebsiteAccount(SavedAccount account, CancellationToken token, bool verify = false)
    {
        if (account is not { Enabled: true, Provider: Fichier })
            throw new IOException("Select the saved 1fichier account for this file.");
        var session = fichierWebsiteSessions.GetValue(account, _ => new FichierWebsiteSession());
        await session.Gate.WaitAsync(token);
        try
        {
            if (!verify && session.Cookies?.GetCookies(FichierWebsite)["SID"] != null) return session.Cookies;
            var cookies = SCookies(account, FichierWebsite, Fichier);
            if (session.Cookies?.GetCookies(FichierWebsite)["SID"] != null) cookies = session.Cookies;
            if (cookies.GetCookies(FichierWebsite)["SID"] == null)
            {
                string password = account.Secret();
                if (cookies.Count != 0 || account.Name?.Contains("@") != true || string.IsNullOrWhiteSpace(password) ||
                    password.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Enter the 1fichier account email and password or paste its signed-in Cookie header.");
                var (page, html) = await ReadScopedMemberPage(FichierWebsite, FichierConsole, cookies, token, siteName: Fichier);
                var (login, fields) = ReadRegionalForm(FichierWebsite, page, html, (address, body) =>
                    address.AbsolutePath == "/login.pl" && HasPublishedFormField(body, "mail") && HasPublishedFormField(body, "pass"));
                if (login == null) throw new IOException("Sign in at 1fichier and paste the resulting Cookie header into this account.");
                fields["mail"] = account.Name;
                fields["pass"] = password;
                fields.Remove("other");
                await ReadScopedMemberPage(FichierWebsite, login, cookies, token, fields, Fichier);
            }
            var (_, profile) = await ReadScopedMemberPage(FichierWebsite, FichierConsole, cookies, token, siteName: Fichier);
            if (cookies.GetCookies(FichierWebsite)["SID"] == null || ShareChallenge.IsMatch(profile) ||
                profile.IndexOf("/logout.pl", StringComparison.OrdinalIgnoreCase) < 0)
            {
                session.Cookies = null;
                throw new IOException("Complete 1fichier sign-in in your browser and paste the resulting Cookie header into this account.");
            }
            session.Cookies = cookies;
            account.EngineStatus = "Signed in";
            return cookies;
        }
        finally { session.Gate.Release(); }
    }

    private async Task<Package> DiscoverFichier(Uri source, string destination, SavedAccount account, CancellationToken token,
        string storedPassword = null, bool allowPrompt = true, bool allowPublic = false)
    {
        if (!IsFichierShareHost(source)) return null;
        if (FichierApiKey(account) is not { } secret)
        {
            var publicShare = FichierShare(source);
            if (!allowPublic || publicShare == null || account != null && account is not { Enabled: true, Provider: Fichier })
                return null;
            return await DiscoverFichierPublic(source, publicShare, destination, token, account);
        }
        if (FichierFolder(source) is { } folder)
            return await ReadFichierFolder(source, folder, destination, account, token, storedPassword, allowPrompt);
        if (FichierShare(source) is not { } url) return null;
        var (metadata, password) = await ReadFichierFileInfo(url, secret, null, storedPassword, false, token, allowPrompt);
        string name = Get(metadata, "filename");
        if (string.IsNullOrWhiteSpace(name) || Number(metadata, "size") is not long size)
            throw new InvalidDataException("1fichier did not return the requested file metadata.");
        var package = new Package { Source = source, Destination = destination, Account = account, Name = name };
        package.Files.Add(new DownloadFile
        {
            Name = name, Url = url, Category = FileNames.Category(name), Size = size, RequiresAccount = true,
            Checksum = FichierChecksum(metadata), FichierApiFile = true, ProtectedFichierPassword = ProtectFichierPassword(password)
        });
        BindFileToAccount(package.Files[0], account);
        package.SetAccountStatus(AccountState.Connected);
        return package;
    }

    private async Task<Package> DiscoverFichierPublic(Uri source, Uri share, string destination, CancellationToken token,
        SavedAccount account = null)
    {
        CookieContainer cookies = account == null ? null : await OpenFichierWebsiteAccount(account, token);
        if (cookies != null) share = new Uri(FichierWebsite, share.PathAndQuery);
        using var response = await OpenFichierPublicShare(share, null, token, cookies);
        if (!response.IsSuccessStatusCode) return null;
        var attachment = HasAnonymousAttachment(response) ? AnonymousAttachment(response) : default;
        string name = attachment.Name;
        if (name == null && response.Content.Headers.ContentType?.MediaType == "text/html")
            name = WebUtility.HtmlDecode(FilePageValue(FichierPublicName, await ReadText(response.Content, token))).Trim();
        if (string.IsNullOrWhiteSpace(name)) return null;
        var package = new Package { Source = source, Destination = destination, Name = name, Account = account };
        AddEGalleryFile(package, share, name, attachment.Size);
        package.Files[0].FFilePage = new PublishedFilePage(Fichier, share, account?.Name, null);
        package.Files[0].HttpPolicy = FichierPublicPolicy;
        BindFileToAccount(package.Files[0], account);
        return package;
    }

    private Task<HttpResponseMessage> OpenFichierPublicShare(Uri share, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, CookieContainer cookies = null) => GetFollowing(share, token, (request, target) =>
    {
        if (!IsFichierDownloadAddress(target) || FichierShare(target) is { } other && other.Query != share.Query)
            throw new InvalidDataException("1fichier redirected away from the selected share.");
        range?.Invoke(request, target);
    }, cookies: cookies ?? new CookieContainer());

    private async Task<HttpResponseMessage> OpenFichierPublic(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowInteractive, SavedAccount account)
    {
        var share = FichierShare(file.Url);
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount &&
            (account is not { Enabled: true, Provider: Fichier } ||
                !string.Equals(file.FFilePage?.AccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved 1fichier account for this file.");
        var cookies = file.RequiresAccount ? await OpenFichierWebsiteAccount(account, token) : new CookieContainer();
        if (share != null && file.RequiresAccount) share = new Uri(FichierWebsite, share.PathAndQuery);
        var cached = share == null ? file.Url :
            DirectHttpAddress(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery));
        string acceptedPassword = null;
        HttpResponseMessage response = null;
        if (cached != null && IsFichierDownloadAddress(cached) && FichierShare(cached) == null)
        {
            response = await OpenFichierDownload(cached, range, token, cookies);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) return response;
            if (!HasAnonymousAttachment(response))
            {
                response.Dispose();
                response = null;
            }
        }
        if (response == null)
        {
            if (share == null)
                throw new IOException("The saved 1fichier delivery expired. Add its original share link to download it again.");
            file.GeneratedLinkProtectedDelivery = null;
            response = await OpenFichierPublicShare(share, range, token, cookies);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) return response;
            if (HasAnonymousAttachment(response))
                cached = response.RequestMessage.RequestUri;
            else
            {
                Uri page;
                string html;
                using (response)
                {
                    page = response.RequestMessage.RequestUri;
                    html = response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"
                        ? await ReadText(response.Content, token) : null;
                }
                cached = html == null ? null : ReadFichierPublicAttachment(page, html);
                response = null;
                if (cached == null && html != null)
                    (response, acceptedPassword) = await SubmitFichierGuestForms(file, share, page, html, cookies, range,
                        token, allowInteractive);
                if (response == null)
                {
                    if (cached == null && allowInteractive && RequestBrowserLink != null)
                        (cached, _) = await RequestBrowserLink(share, token);
                    if (cached == null || !IsFichierDownloadAddress(cached) || FichierShare(cached) != null)
                        throw new IOException("Complete the download on 1fichier and select the resulting file link.");
                    response = await OpenFichierDownload(cached, range, token, cookies);
                }
                else cached = response.RequestMessage.RequestUri;
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) return response;
            }
        }
        if (!HasAnonymousAttachment(response))
        {
            file.GeneratedLinkProtectedDelivery = null;
            using (response) throw new IOException("1fichier did not return the selected file. Open the share again to refresh its link.");
        }
        var (_, name, _) = AnonymousAttachment(response);
        if (!string.Equals(name, file.Name, StringComparison.OrdinalIgnoreCase))
        {
            file.GeneratedLinkProtectedDelivery = null;
            using (response) throw new IOException("1fichier returned a different file.");
        }
        file.GeneratedLinkProtectedDelivery = null;
        response = RequireSavedDeliverySize(response, file, "1fichier");
        if (acceptedPassword != null)
            file.ProtectedFichierPassword = ProtectFichierPassword(acceptedPassword);
        if (share != null && FichierShare(cached) == null)
            file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(cached.AbsoluteUri);
        return response;
    }

    private async Task<(HttpResponseMessage Response, string Password)> SubmitFichierGuestForms(DownloadFile file,
        Uri share, Uri page, string html, CookieContainer cookies, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowInteractive)
    {
        string password = null;
        for (int stage = 0; stage < 3; stage++)
        {
            if (FichierShare(page)?.Query != share.Query || ShareChallenge.IsMatch(html) || FichierGuestWait.IsMatch(html))
                return default;
            var (action, fields) = ReadRegionalForm(page, page, html, (address, contents) =>
                FichierShare(address)?.Query == share.Query && IsFichierPasswordForm(contents));
            if (action != null)
            {
                if (password != null)
                {
                    file.ProtectedFichierPassword = null;
                    throw new InvalidDataException("1fichier did not accept the share password.");
                }
                password = UnprotectFichierPassword(file.ProtectedFichierPassword);
                if (password == null && allowInteractive) password = await AskFichierPassword(file.Name, token);
                if (password == null) return default;
                fields["pass"] = password;
            }
            else
            {
                (action, fields) = ReadRegionalForm(page, page, html, (address, contents) =>
                    FichierShare(address)?.Query == share.Query && IsFichierGuestForm(contents));
                if (action == null) return default;
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(fields) };
            request.Headers.Referrer = page;
            string cookie = cookies.GetCookieHeader(action);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            var response = await SendForHeaders(request, token);
            if (HasAnonymousAttachment(response)) return (response, password);
            using (response)
            {
                if (response.Headers.TryGetValues("Set-Cookie", out var updates))
                    foreach (string value in updates)
                        try { cookies.SetCookies(action, value); }
                        catch (CookieException) { }
                if ((int)response.StatusCode is 301 or 302 or 303 && response.Headers.Location is { } location &&
                    Uri.TryCreate(action, location.OriginalString, out var target) &&
                    IsFichierDownloadAddress(target) && FichierShare(target) == null)
                    return (await OpenFichierDownload(target, range, token, cookies), password);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return default;
                html = await ReadText(response.Content, token);
                page = action;
            }
            if (ReadFichierPublicAttachment(page, html) is { } delivery)
                return (await OpenFichierDownload(delivery, range, token, cookies), password);
        }
        return default;
    }

    private static bool IsFichierPasswordForm(string html)
    {
        var inputs = TakefileInputs.Matches(html).Cast<Match>().Select(input => input.Groups["attributes"].Value).ToArray();
        return inputs.Count(attributes => ReadHtmlAttribute(attributes, "type") == "password" &&
            ReadHtmlAttribute(attributes, "name") == "pass") == 1 && inputs.All(attributes =>
            ReadHtmlAttribute(attributes, "formaction").Length == 0 && ReadHtmlAttribute(attributes, "formmethod").Length == 0 &&
            (ReadHtmlAttribute(attributes, "type") is "hidden" or "submit" ||
                ReadHtmlAttribute(attributes, "type") == "password" && ReadHtmlAttribute(attributes, "name") == "pass"));
    }

    private static bool IsFichierGuestForm(string html)
    {
        var inputs = TakefileInputs.Matches(html).Cast<Match>()
            .Select(input => input.Groups["attributes"].Value).ToArray();
        if (inputs.Any(attributes => ReadHtmlAttribute(attributes, "type") is not ("hidden" or "submit") ||
            ReadHtmlAttribute(attributes, "formaction").Length > 0 || ReadHtmlAttribute(attributes, "formmethod").Length > 0))
            return false;
        var submit = inputs.Where(attributes => ReadHtmlAttribute(attributes, "type") == "submit").Take(2).ToArray();
        var buttons = FichierGuestButtonTag.Matches(html);
        if (submit.Length != 0)
            return submit.Length == 1 && buttons.Count == 0 &&
                FichierGuestButton.IsMatch(WebUtility.HtmlDecode(ReadHtmlAttribute(submit[0], "value")).Trim());
        if (buttons.Count != 1) return false;
        var button = buttons[0];
        string buttonAttributes = button.Groups["attributes"].Value;
        return ReadHtmlAttribute(buttonAttributes, "name").Length == 0 &&
            ReadHtmlAttribute(buttonAttributes, "formaction").Length == 0 &&
            ReadHtmlAttribute(buttonAttributes, "formmethod").Length == 0 &&
            ReadHtmlAttribute(buttonAttributes, "type").ToLowerInvariant() is "" or "submit" &&
            FichierGuestButton.IsMatch(WebUtility.HtmlDecode(button.Groups["label"].Value).Trim());
    }

    private static Uri ReadFichierPublicAttachment(Uri page, string html)
    {
        var links = FichierPublicAttachment.Matches(html).Cast<Match>()
            .Select(link => ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attributes"].Value, "href")))
            .Where(address => address != null && IsFichierDownloadAddress(address) && FichierShare(address) == null)
            .Distinct().Take(2).ToArray();
        return links.Length == 1 ? links[0] : null;
    }

    private async Task<DownloadFile> ResolveQueuedFichierFile(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false) return null;
        bool IsShare(Uri address) => FichierShare(address) != null;
        var retained = ReadQueuedStreamPages(file, source, IsShare)
            .Concat(ReadQueuedDescriptorPages(file, IsShare))
            .Concat(IsShare(file.FFilePage?.Page) ? new[] { file.FFilePage.Page } : Array.Empty<Uri>())
            .Select(FichierShare).GroupBy(address => address.Query, StringComparer.Ordinal).Take(2).ToArray();
        if (retained.Length > 1) return null;
        var direct = retained.SingleOrDefault()?.First();
        if (FichierApiKey(account) == null)
        {
            if (account != null && account is not { Enabled: true, Provider: Fichier } || file.RequiresAccount && account == null)
                return null;
            var cached = account == null ? await RestoreQueuedFichierAttachment(file, direct, destination, token) : null;
            if (cached != null || direct == null) return cached;
            var publicFile = (await DiscoverFichierPublic(source ?? direct, direct, destination, token, account))?.Files.SingleOrDefault();
            if (publicFile == null || !string.Equals(publicFile.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
            if (!file.HasEstimatedSize && file.Size.HasValue && publicFile.Size.HasValue && publicFile.Size != file.Size) return null;
            publicFile.RelativeFolder = file.RelativeFolder;
            if (!file.HasEstimatedSize) publicFile.Size ??= file.Size;
            publicFile.Checksum = ReadFichierQueuedChecksum(file);
            publicFile.ProtectedFichierPassword = ReadFichierQueuedProtectedPassword(file);
            return publicFile;
        }
        var page = direct ?? FichierFolder(source);
        if (page == null) return null;
        try
        {
            string password = UnprotectFichierPassword(ReadFichierQueuedProtectedPassword(file));
            var package = await DiscoverFichier(page, destination, account, token, password, allowPrompt: false);
            var matches = package?.Files.Where(candidate => direct != null || file.Size is > 0 && !file.HasEstimatedSize &&
                candidate.Size == file.Size && string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches?.Length != 1) return null;
            var current = matches[0];
            current.RelativeFolder = file.RelativeFolder ?? current.RelativeFolder;
            return RestoreIdentifiedQueuedFile(file, current, ReadFichierQueuedChecksum(file));
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is InvalidDataException or HttpRequestException or TimeoutException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string ReadFichierQueuedChecksum(DownloadFile file)
    {
        string checksum = ReadQueuedChecksum(file);
        return checksum?.Length == 128 && checksum.All(Uri.IsHexDigit) ? WhirlpoolPrefix + checksum.ToLowerInvariant() : checksum;
    }

    private static string ReadFichierQueuedProtectedPassword(DownloadFile file) =>
        file.ProtectedFichierPassword ?? ProtectFichierPassword(Get(ReadQueuedProperties(file), "pass") ??
            Get(ReadProviderJsonObject(file.EngineLink), "pass"));

    private async Task<DownloadFile> RestoreQueuedFichierAttachment(DownloadFile file, Uri share, string destination,
        CancellationToken token)
    {
        if (file.Size is not > 0 || file.HasEstimatedSize) return null;
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        var cached = new[] { file.Url, DirectHttpAddress(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery)),
            DirectHttpAddress(Get(properties, "hotlink")), DirectHttpAddress(Get(descriptor, "hotlink")),
            DirectHttpAddress(Get(properties, "freeLink")), DirectHttpAddress(Get(descriptor, "freeLink")) }
            .Where(address => address != null && IsFichierDownloadAddress(address) && FichierShare(address) == null).Distinct();
        foreach (var address in cached)
        {
            try
            {
                using var response = await OpenFichierDownload(address,
                    (request, _) => request.Headers.Range = new RangeHeaderValue(0, 0), token);
                if (!HasAnonymousAttachment(response) ||
                    response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))) continue;
                var delivery = AnonymousAttachment(response);
                if (!string.Equals(delivery.Name, file.Name, StringComparison.OrdinalIgnoreCase) ||
                    (response.StatusCode == HttpStatusCode.PartialContent
                        ? response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } bytes || bytes.Length != file.Size
                        : response.StatusCode != HttpStatusCode.OK || delivery.Size != file.Size)) continue;
                var page = share ?? address;
                var package = new Package { Source = page, Destination = destination, Name = delivery.Name };
                AddEGalleryFile(package, page, delivery.Name, file.Size);
                var restored = package.Files[0];
                restored.FFilePage = new PublishedFilePage(Fichier, page, null, null);
                restored.HttpPolicy = FichierPublicPolicy;
                restored.Checksum = ReadFichierQueuedChecksum(file);
                restored.RelativeFolder = file.RelativeFolder;
                if (share != null) restored.ProtectedFichierPassword = ReadFichierQueuedProtectedPassword(file);
                if (share != null) restored.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
                return restored;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or IOException or InvalidDataException or TimeoutException)
            {
            }
        }
        return null;
    }

    internal async Task<DownloadFile> ResolveFichierDownload(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (FichierApiKey(account) is not { } secret || file.FileAccount?.Matches(account) == false || FichierShare(file.Url) is not { } source)
            throw new InvalidDataException("Choose a saved 1fichier API key for this download.");
        string password = UnprotectFichierPassword(file.ProtectedFichierPassword);
        long? resolvedSize = file.Size;
        string checksum = file.Checksum;
        if (file.FichierNeedsMetadata)
        {
            var (metadata, accepted) = await ReadFichierFileInfo(source, secret, file.Name, password, file.FichierNeedsPassword, token);
            if (Number(metadata, "size") is not long size || file.Size.HasValue && file.Size != size ||
                !string.Equals(Get(metadata, "filename"), file.Name, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The 1fichier file name or size changed. Find it again before downloading.");
            resolvedSize = size;
            string currentChecksum = FichierChecksum(metadata);
            if (checksum != null && currentChecksum?.Length == checksum.Length &&
                !string.Equals(currentChecksum, checksum, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The 1fichier file checksum changed. Find it again before downloading.");
            checksum ??= currentChecksum;
            password = accepted;
        }
        var data = await ReadFichierApi("download/get_token.cgi", secret, new { url = source.AbsoluteUri, no_ssl = 0, pass = password }, token);
        if (!Uri.TryCreate(Get(data, "url"), UriKind.Absolute, out var target) || !IsFichierDownloadAddress(target) ||
            Uri.UnescapeDataString(target.AbsoluteUri).Contains(secret))
            throw new InvalidDataException("1fichier did not return a secure download address.");
        if (file.FichierNeedsMetadata)
        {
            file.ProtectedFichierPassword = ProtectFichierPassword(password);
            file.Size = resolvedSize;
            file.Checksum = checksum;
            file.FichierNeedsMetadata = false;
            file.FichierNeedsPassword = false;
        }
        return new DownloadFile
        {
            Name = file.Name, Url = target, Size = file.Size, Checksum = file.Checksum, Category = file.Category, FichierApiFile = true
        };
    }

    private static Uri FichierFolder(Uri source)
    {
        if (source is not { IsAbsoluteUri: true } || !IsWeb(source) || !source.IsDefaultPort || source.UserInfo.Length != 0 || !IsFichierShareHost(source))
            return null;
        var match = Regex.Match(source.AbsolutePath, @"\A/(?:[a-z]{2}/)?dir/([A-Za-z0-9]{1,128})/?\z", RegexOptions.CultureInvariant);
        return match.Success ? new UriBuilder(source)
        {
            Scheme = Uri.UriSchemeHttps, Port = -1, Path = "/dir/" + match.Groups[1].Value, Fragment = "", Query = "json=1"
        }.Uri : null;
    }

    private async Task<Package> ReadFichierFolder(Uri source, Uri folder, string destination, SavedAccount account,
        CancellationToken token, string storedPassword = null, bool allowPrompt = true)
    {
        string password = storedPassword;
        string name = folder.Segments.Last();
        object[] entries;
        while (true)
        {
            using var response = password == null
                ? await OpenFichierDownload(folder, (_, _) => { }, token)
                : await RequestFichierFolder(folder, password, token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new FileNotFoundException("This 1fichier folder is no longer available.");
            response.EnsureSuccessStatusCode();
            string content = await ReadText(response.Content, token);
            if (content.TrimStart().StartsWith("[", StringComparison.Ordinal))
            {
                entries = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(content) as object[];
                break;
            }
            if (!Regex.IsMatch(content, @"<input\b[^>]*\btype\s*=\s*(?:[""']password[""']|password\b)", RegexOptions.IgnoreCase))
                throw new InvalidDataException("1fichier did not return a public folder listing.");
            if (!allowPrompt) throw new InvalidDataException("The 1fichier folder requires its saved password.");
            password = await AskFichierPassword(name, token);
        }
        if (entries == null || entries.Length == 0) throw new InvalidDataException("The 1fichier folder is empty.");
        var package = new Package { Source = source, Destination = destination, Account = account, Name = name };
        var seen = new HashSet<Uri>();
        string protectedPassword = ProtectFichierPassword(password);
        foreach (object item in entries)
        {
            token.ThrowIfCancellationRequested();
            var entry = item as Dictionary<string, object>;
            string fileName = Get(entry, "filename");
            if (string.IsNullOrWhiteSpace(fileName) || Number(entry, "size") is not long size ||
                !Uri.TryCreate(folder, Get(entry, "link"), out var url) || FichierShare(url) is not { } share)
                throw new InvalidDataException("1fichier returned an invalid folder entry.");
            if (!seen.Add(share)) continue;
            bool passwordProtected = Number(entry, "password") == 1;
            package.Files.Add(new DownloadFile
            {
                Name = fileName, Url = share, Size = size, Category = FileNames.Category(fileName), RequiresAccount = true,
                FichierApiFile = true, FichierNeedsMetadata = true, FichierNeedsPassword = passwordProtected,
                ProtectedFichierPassword = passwordProtected ? protectedPassword : null
            });
            BindFileToAccount(package.Files.Last(), account);
        }
        package.SetAccountStatus(AccountState.Connected);
        return package;
    }

    private async Task<HttpResponseMessage> RequestFichierFolder(Uri folder, string password, CancellationToken token)
    {
        using var body = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("pass", password) });
        using var request = new HttpRequestMessage(HttpMethod.Post, folder) { Content = body };
        return await SendForHeaders(request, token);
    }

    private async Task<(Dictionary<string, object> Metadata, string Password)> ReadFichierFileInfo(Uri url, string secret,
        string name, string password, bool needsPassword, CancellationToken token, bool allowPrompt = true)
    {
        if (needsPassword && password == null) password = await AskFichierPassword(name, token);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var metadata = await ReadFichierApi("file/info.cgi", secret, new { url = url.AbsoluteUri, pass = password },
                token, allowPasswordChallenge: true);
            bool success = string.Equals(Get(metadata, "status"), "OK", StringComparison.OrdinalIgnoreCase);
            if (success && (Number(metadata, "pass") != 1 || password != null)) return (metadata, password);
            if (!allowPrompt) throw new InvalidDataException("The 1fichier file requires its saved password.");
            password = await AskFichierPassword(name ?? Get(metadata, "filename"), token);
        }
    }

    private async Task<string> AskFichierPassword(string name, CancellationToken token)
    {
        var prompt = RequestFichierPassword;
        string password = prompt == null ? null : await prompt(name, token);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(password)) throw new InvalidDataException("The 1fichier link requires its share password.");
        return password;
    }

    private static string FichierChecksum(Dictionary<string, object> metadata)
    {
        string digest = Get(metadata, "checksum");
        if (string.IsNullOrWhiteSpace(digest)) return null;
        if (digest.Length != 128 || !digest.All(Uri.IsHexDigit))
            throw new InvalidDataException("1fichier returned an invalid Whirlpool checksum.");
        return WhirlpoolPrefix + digest.ToLowerInvariant();
    }

    private static string ProtectFichierPassword(string password) => string.IsNullOrEmpty(password) ? null :
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser));

    private static string UnprotectFichierPassword(string password) => string.IsNullOrEmpty(password) ? null :
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(password), null, DataProtectionScope.CurrentUser));

    private Task<HttpResponseMessage> OpenFichierDownload(Uri address, Action<HttpRequestMessage, Uri> setRange, CancellationToken token,
        CookieContainer cookies = null) =>
        GetFollowing(address, token, (request, uri) =>
        {
            if (!IsFichierDownloadAddress(uri))
                throw new InvalidDataException("1fichier redirected outside its HTTPS download service.");
            setRange?.Invoke(request, uri);
        }, cookies: cookies);

    private static bool IsFichierDownloadAddress(Uri address) =>
        address.Scheme == Uri.UriSchemeHttps && address.UserInfo.Length == 0 && address.IsDefaultPort &&
        FichierDomains.Any(domain => IsHost(address, domain));

    private async Task CheckFichierAccount(SavedAccount account, string secret, CancellationToken token)
    {
        var profile = await ReadFichierApi("user/info.cgi", secret, null, token);
        long? offer = Number(profile, "offer");
        account.EngineStatus = offer switch { 0 => "Free account", 1 => "Premium", 2 => "Access", 3 => "Gold", _ => null };
        if (account.EngineStatus == null)
            throw new InvalidDataException("1fichier did not return the account plan.");
        account.EngineUnlimitedTraffic = false;
        account.EngineTraffic = double.TryParse(Get(profile, "cdn"), NumberStyles.Float, CultureInfo.InvariantCulture, out double credits) &&
            credits >= 0 && credits < 8_000_000_000 ? (long)(credits * 1024 * 1024 * 1024) : null;
    }

    private async Task<Dictionary<string, object>> ReadFichierApi(string endpoint, string secret, object payload, CancellationToken token,
        bool allowPasswordChallenge = false)
    {
        using var body = new StringContent(payload == null ? "" : new JavaScriptSerializer().Serialize(payload), Encoding.UTF8, "application/json");
        var result = await ReadAccountApi(new Uri(FichierApi, endpoint), secret, token, body);
        if (!string.Equals(Get(result, "status"), "OK", StringComparison.OrdinalIgnoreCase) &&
            (!allowPasswordChallenge || Get(result, "message")?.IndexOf("password", StringComparison.OrdinalIgnoreCase) is not >= 0))
            throw new InvalidDataException("1fichier rejected the API request. Check the account and file access.");
        return result;
    }
}
