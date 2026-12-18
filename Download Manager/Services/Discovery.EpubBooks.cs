using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string EpubBooks = "epubbooks.com";
    private static readonly Uri EpubOrigin = new("https://www.epubbooks.com/");
    private static readonly Regex EpubBookPath = new(@"\A/book/[0-9]{1,18}-[-a-z0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex EpubDownloadPath = new(@"\A/downloads/(?<id>[0-9]{1,18})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex EpubFormats = new(@"<li\b[^>]*>(?<item>.*?)</li\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex EpubSize = new(@"\b[0-9]+(?:\.[0-9]+)?\s+(?:KB|MB|GB)\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<CookieContainer> OpenEpubAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: EpubBooks }) throw new IOException("Select an enabled epubBooks account.");
        var jar = new CookieContainer();
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the epubBooks password or saved session cookies.");
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, EpubOrigin, secret, EpubBooks);
        else
        {
            var (page, html) = await ReadScopedMemberPage(EpubOrigin, new Uri(EpubOrigin, "login"), jar, token, siteName: "epubBooks");
            if (ShareChallenge.IsMatch(html)) throw new IOException("Complete sign-in on epubBooks and enter your session cookies.");
            var form = TakefileForms.Matches(html).Cast<Match>().FirstOrDefault(match => match.Groups["body"].Value.IndexOf("user[password]", StringComparison.Ordinal) >= 0);
            if (form == null) throw new IOException("epubBooks did not publish a sign-in form.");
            string action = ReadHtmlAttribute(form.Groups["attributes"].Value, "action");
            if (!Uri.TryCreate(page, WebUtility.HtmlDecode(action), out var submit) || !IsTakefileOrigin(EpubOrigin, submit) ||
                submit.AbsolutePath.TrimEnd('/') != "/login")
                throw new IOException("epubBooks changed its sign-in page.");
            var fields = new Dictionary<string, string>();
            foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
            {
                string attrs = input.Groups["attributes"].Value;
                string name = ReadHtmlAttribute(attrs, "name");
                if (name.Length > 0 && ReadHtmlAttribute(attrs, "type") == "hidden")
                    fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"));
            }
            fields["user[email]"] = account.Name;
            fields["user[password]"] = secret;
            fields["user[remember_me]"] = "1";
            await ReadScopedMemberPage(EpubOrigin, submit, jar, token, fields, "epubBooks");
        }
        var (_, profile) = await ReadScopedMemberPage(EpubOrigin, EpubOrigin, jar, token, siteName: "epubBooks");
        if (profile.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) < 0) throw new IOException("epubBooks did not confirm the saved session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverEpubBooks(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, EpubBooks) || account != null && account is not { Enabled: true, Provider: EpubBooks }) return null;
        bool book = EpubBookPath.IsMatch(source.AbsolutePath);
        if (!book && !EpubDownloadPath.IsMatch(source.AbsolutePath)) return null;
        var page = new Uri(EpubOrigin, source.PathAndQuery);
        var package = new Package { Source = source, Destination = destination, Account = account };
        var jar = account == null ? new CookieContainer() : await OpenEpubAccount(account, token);
        if (!book)
        {
            using var response = await RequestEpubBookMetadata(page, EpubOrigin, jar, account != null, token);
            if (!HasAnonymousAttachment(response)) return null;
            var (_, name, size) = AnonymousAttachment(response);
            package.Name = name;
            AddEpubBook(package, page, EpubOrigin, name, size, account);
            return package;
        }
        var (listing, html) = await ReadScopedMemberPage(EpubOrigin, page, jar, token, siteName: "epubBooks");
        package.Name = EGalleryTitle(listing, html);
        var seen = new HashSet<Uri>();
        foreach (Match row in EpubFormats.Matches(html))
        {
            string item = row.Groups["item"].Value;
            string sizeText = EpubSize.Match(item).Value;
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(item))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
                if (!Uri.TryCreate(listing, href, out var target) || !IsTakefileOrigin(EpubOrigin, target) || !EpubDownloadPath.IsMatch(target.AbsolutePath) || !seen.Add(target)) continue;
                string label = AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "");
                string description = label.IndexOf("EPUB", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    label.IndexOf("Kindle", StringComparison.OrdinalIgnoreCase) >= 0 || label.IndexOf("MOBI", StringComparison.OrdinalIgnoreCase) >= 0
                    ? label : AlphaMarkupTags.Replace(item, "");
                string extension = description.IndexOf("Kindle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    description.IndexOf("MOBI", StringComparison.OrdinalIgnoreCase) >= 0 ? ".mobi" : ".epub";
                AddEpubBook(package, target, listing, package.Name + extension, ParseDataHuSize(sizeText), account, estimated: true);
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddEpubBook(Package package, Uri target, Uri page, string name, long? size,
        SavedAccount account, bool estimated = false)
    {
        AddEGalleryFile(package, target, name, size);
        var file = package.Files.Last();
        file.EpubBookPage = page;
        file.EpubBookAccountName = account?.Name;
        file.RequiresAccount = account != null;
        file.HasEstimatedSize = size.HasValue && estimated;
        file.HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumActiveFiles: 1);
    }

    private async Task<HttpResponseMessage> RequestEpubBookMetadata(Uri address, Uri page, CookieContainer jar,
        bool authenticated, CancellationToken token)
    {
        if (!authenticated) return await RequestEpubBook(address, page, jar, false, HttpMethod.Get, token);
        var response = await RequestEpubBook(address, page, jar, authenticated, HttpMethod.Head, token);
        if (response.StatusCode is not (HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented) &&
            (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength.HasValue)) return response;
        response.Dispose();
        return await RequestEpubBook(address, page, jar, authenticated, HttpMethod.Get, token);
    }

    private async Task<DownloadFile> ResolveQueuedEpubBook(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        string accountRequired = Get(properties, "accountrequired") ?? Get(descriptor, "accountrequired");
        if (saved.FileAccount?.Matches(account) == false ||
            (saved.RequiresAccount || bool.TryParse(accountRequired, out bool legacyRequiresAccount) && legacyRequiresAccount) && account == null ||
            saved.EpubBookAccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        bool IsBook(Uri address) => IsPostVideoAddress(address, EpubBooks) && EpubBookPath.IsMatch(address.AbsolutePath);
        var origins = ReadQueuedStreamPages(saved, source, address => IsPostVideoAddress(address, EpubBooks))
            .Append(DirectHttpAddress(Get(properties, "mainlink"))).Append(DirectHttpAddress(Get(descriptor, "mainlink")))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"))).Prepend(saved.EpubBookPage)
            .Where(address => IsPostVideoAddress(address, EpubBooks)).ToArray();
        var editions = origins.Where(address => EpubDownloadPath.IsMatch(address.AbsolutePath))
            .Select(address => address.AbsolutePath.TrimEnd('/')).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (editions.Length > 1) return null;
        string edition = editions.SingleOrDefault();
        bool hasVerifiedSavedSize = saved.Size is > 0 && !saved.HasEstimatedSize;
        if (!hasVerifiedSavedSize && edition == null) return null;
        var books = origins.Where(IsBook).GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal)
            .Take(2).ToArray();
        Uri page = IsBook(saved.EpubBookPage) ? saved.EpubBookPage :
            books.Length == 1 ? books[0].First() : edition == null ? null : new Uri(EpubOrigin, edition);
        if (page == null) return null;
        var package = await DiscoverEpubBooks(page, destination, account, token);
        var choices = package?.Files.Where(item => edition != null
            ? item.Url.AbsolutePath.TrimEnd('/') == edition
            : string.Equals(item.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (choices?.Length != 1) return null;
        var current = choices[0];
        string attachmentName = current.Name;
        if (current.HasEstimatedSize || !current.Size.HasValue)
        {
            var jar = account == null ? new CookieContainer() : await OpenEpubAccount(account, token);
            using var response = await RequestEpubBookMetadata(current.Url, current.EpubBookPage, jar, account != null, token);
            if (!HasAnonymousAttachment(response)) return null;
            var (_, confirmedName, size) = AnonymousAttachment(response);
            attachmentName = confirmedName;
            current.Size = size;
            current.HasEstimatedSize = false;
        }
        if (!string.Equals(attachmentName, saved.Name, StringComparison.OrdinalIgnoreCase))
        {
            if (edition == null || !IsBook(page) || !MatchesLegacyEpubBookName(page, saved.Name, attachmentName)) return null;
        }
        if (current.Size is not > 0 || hasVerifiedSavedSize && current.Size != saved.Size) return null;
        current.Name = saved.Name;
        current.Category = FileNames.Category(saved.Name);
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        current.Checksum = ReadQueuedChecksum(saved);
        return current;
    }

    private static bool MatchesLegacyEpubBookName(Uri book, string savedName, string attachmentName)
    {
        string extension = Path.GetExtension(savedName);
        if ((!string.Equals(extension, ".epub", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(extension, ".mobi", StringComparison.OrdinalIgnoreCase)) ||
            !string.Equals(extension, Path.GetExtension(attachmentName), StringComparison.OrdinalIgnoreCase)) return false;
        string route = book.AbsolutePath.TrimEnd('/').Split('/').Last();
        string slug = route.Substring(route.IndexOf('-') + 1);
        return string.Equals(savedName, slug + extension, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRestartableLegacyEpubBook(DownloadFile saved, DownloadFile current)
    {
        if (!IsPostVideoAddress(current.Url, EpubBooks) ||
            !EpubDownloadPath.IsMatch(current.Url.AbsolutePath)) return false;
        return !IsPostVideoAddress(saved.Url, EpubBooks) || !EpubDownloadPath.IsMatch(saved.Url.AbsolutePath) ||
            string.Equals(saved.Url.AbsolutePath.TrimEnd('/'), current.Url.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);
    }

    private async Task<HttpResponseMessage> RequestEpubBook(Uri address, Uri page, CookieContainer jar, bool authenticated, HttpMethod method,
        CancellationToken token)
    {
        if (!authenticated)
        {
            if (EpubBookPath.IsMatch(page.AbsolutePath))
                await ReadScopedMemberPage(EpubOrigin, page, jar, token, siteName: "epubBooks");
            using var create = new HttpRequestMessage(HttpMethod.Post, new Uri(EpubOrigin, "downloads"))
            {
                Content = new StringContent("{\"id\":" + EpubDownloadPath.Match(address.AbsolutePath).Groups["id"].Value + "}", Encoding.UTF8, "application/json")
            };
            create.Headers.Referrer = page;
            create.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            string sessionCookie = jar.GetCookieHeader(create.RequestUri);
            if (sessionCookie.Length > 0) create.Headers.TryAddWithoutValidation("Cookie", sessionCookie);
            using var request = await SendForHeaders(create, token);
            if (!request.IsSuccessStatusCode) throw new IOException($"epubBooks returned HTTP {(int)request.StatusCode}.");
            if (request.Headers.TryGetValues("Set-Cookie", out var cookies))
                foreach (string cookie in cookies)
                    try { jar.SetCookies(create.RequestUri, cookie); }
                    catch (CookieException) { }
            var data = Parse(await ReadText(request.Content, token));
            string id = Get(data, "id");
            if (!long.TryParse(id, out long ticket) || ticket <= 0) throw new IOException("epubBooks did not issue a download ticket.");
            address = new Uri(EpubOrigin, $"downloads/{ticket}/file");
        }
        return await GetFollowing(address, token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsDebridPublicLink(target)) throw new InvalidDataException("The book delivery address is invalid.");
            if (!IsTakefileOrigin(EpubOrigin, target)) return;
            request.Headers.Referrer = page;
            string cookie = jar.GetCookieHeader(target);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }, method);
    }

    private async Task<HttpResponseMessage> OpenEpubBook(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (!IsTakefileOrigin(EpubOrigin, file.Url) || !EpubDownloadPath.IsMatch(file.Url.AbsolutePath) ||
            !IsTakefileOrigin(EpubOrigin, file.EpubBookPage) || file.RequiresAccount &&
            (account is not { Enabled: true, Provider: EpubBooks } || !string.Equals(account.Name, file.EpubBookAccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved epubBooks link or account is unavailable.");
        var jar = file.RequiresAccount ? await OpenEpubAccount(account, token) : new CookieContainer();
        var response = await RequestEpubBook(file.Url, file.EpubBookPage, jar, file.RequiresAccount, HttpMethod.Get, token);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("epubBooks returned a page instead of a book.");
        }
        return RequireSavedDeliverySize(response, file, "epubBooks");
    }
}
