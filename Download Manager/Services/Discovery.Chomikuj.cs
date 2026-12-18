using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Chomikuj = "chomikuj.pl";
    private static readonly Uri ChomikujOrigin = new("https://chomikuj.pl/");
    private static readonly Regex ChomikujFile = new(@",(?<id>[0-9]{1,18})\.[a-zA-Z0-9]{1,12}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ChomikujFolderId = new(@"\A[0-9]{1,18}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ChomikujLogout = new(
        """\bhref\s*=\s*["'][^"']*/login/logout(?:[?#][^"']*)?["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ChomikujSize = new(
        """<p\b[^>]*\bclass\s*=\s*["']fileSize["'][^>]*>(?<size>[^<]+)</p>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsChomikujPage(Uri address) => IsPostVideoAddress(address, Chomikuj) &&
        address.Host is Chomikuj or "www.chomikuj.pl" && address.AbsolutePath.Length > 1 &&
        !address.AbsolutePath.StartsWith("/action/", StringComparison.OrdinalIgnoreCase);

    private static bool IsChomikujDelivery(Uri address) =>
        address is { Scheme: "https" } && IsPostVideoAddress(address, Chomikuj);

    private static bool IsChomikujFilePage(Uri address) => IsChomikujPage(address) && ChomikujFile.IsMatch(address.AbsolutePath);

    private async Task<CookieContainer> OpenChomikujSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Chomikuj } || string.IsNullOrWhiteSpace(account.Name)) return null;
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) return null;
        var jar = new CookieContainer();
        string stored = ReadSiteCookieHeader(secret, Chomikuj, ChomikujOrigin.Host);
        if (stored != null && stored.Split(';').Any(pair => pair.TrimStart().StartsWith("RememberMe=", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (string pair in stored.Split(';'))
            {
                string value = pair.TrimStart();
                int equals = value.IndexOf('=');
                jar.Add(ChomikujOrigin, new Cookie(value.Substring(0, equals), value.Substring(equals + 1), "/"));
            }
            return jar;
        }

        var (_, html) = await ReadScopedMemberPage(ChomikujOrigin, ChomikujOrigin, jar, token, siteName: Chomikuj);
        if (Regex.IsMatch(html, @"\bdata-sitekey\s*=", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            throw new IOException("Complete sign-in at Chomikuj and save the resulting browser session.");
        var endpoint = new Uri(ChomikujOrigin, "action/Login/TopBarLogin");
        var fields = new List<KeyValuePair<string, string>>
        {
            new("Login", account.Name), new("Password", secret), new("ReturnUrl", "")
        };
        foreach (Match input in TakefileInputs.Matches(html))
        {
            string attributes = input.Groups["attributes"].Value;
            if (ReadHtmlAttribute(attributes, "name") == "__RequestVerificationToken")
                fields.Add(new("__RequestVerificationToken", WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "value"))));
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Referrer = ChomikujOrigin;
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        string cookies = jar.GetCookieHeader(endpoint);
        if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
        request.Content = new FormUrlEncodedContent(fields);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || !ArdFlag(Parse(await ReadText(response.Content, token)), "IsSuccess")) return null;
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (string value in values)
                try { jar.SetCookies(endpoint, value); }
                catch (CookieException) { }
        return jar.GetCookies(ChomikujOrigin)["RememberMe"] != null ? jar : null;
    }

    private async Task CheckChomikujAccount(SavedAccount account, CancellationToken token)
    {
        var jar = await OpenChomikujSession(account, token);
        if (jar == null) throw new IOException("Chomikuj did not accept the saved account.");
        var (_, html) = await ReadScopedMemberPage(ChomikujOrigin, new Uri(ChomikujOrigin, Uri.EscapeDataString(account.Name)),
            jar, token, siteName: Chomikuj);
        if (!ChomikujLogout.IsMatch(html)) throw new IOException("Chomikuj did not accept the saved browser session.");
        account.EngineStatus = "Signed in";
    }

    private Task<HttpResponseMessage> ReadChomikuj(Uri source, CookieContainer jar, CancellationToken token,
        Action<HttpRequestMessage, Uri> range = null) =>
        GetFollowing(source, token, (request, target) =>
        {
            if (!IsChomikujDelivery(target)) throw new InvalidDataException("The file redirected outside Chomikuj.");
            if (jar != null && target.Host == ChomikujOrigin.Host)
            {
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range?.Invoke(request, target);
        });

    private static Uri ChomikujPublishedDownload(Uri page, string html)
    {
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string attributes = anchor.Groups["attributes"].Value;
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim();
            if (!label.Equals("Download", StringComparison.OrdinalIgnoreCase) && !label.Equals("Pobierz", StringComparison.OrdinalIgnoreCase) &&
                !Regex.IsMatch(attributes, @"\sdownload(?:\s|=|\z)", RegexOptions.IgnoreCase)) continue;
            var file = PublicPostMediaLink(page, ReadHtmlAttribute(attributes, "href"), Chomikuj);
            if (file != null && file != page && !IsChomikujFilePage(file) &&
                !file.AbsolutePath.StartsWith("/action/", StringComparison.OrdinalIgnoreCase)) return file;
        }
        return null;
    }

    private async Task<Package> DiscoverChomikuj(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsChomikujPage(source) || account != null && account.Provider != Chomikuj) return null;
        var first = new Uri(ChomikujOrigin, source.PathAndQuery);
        var jar = await OpenChomikujSession(account, token);
        if (account != null && jar == null) throw new IOException("Chomikuj did not accept the saved account.");
        var package = new Package { Source = first, Destination = destination, Account = account };
        var visited = new HashSet<Uri>();
        var files = new HashSet<Uri>();
        var folders = new Queue<(Uri Page, string RelativeFolder)>();
        var folderPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { first.AbsolutePath.TrimEnd('/') };
        folders.Enqueue((first, null));
        while (folders.Count > 0)
        {
            var folder = folders.Dequeue();
            for (var next = folder.Page; next != null && visited.Add(next);)
            {
                using var response = await ReadChomikuj(next, jar, token);
                var page = response.RequestMessage.RequestUri;
                if (HasAnonymousAttachment(response))
                {
                    var file = AnonymousAttachment(response);
                    package.Name = file.Name;
                    package.Files.Add(new DownloadFile
                    {
                        Url = next, Name = file.Name, Size = file.Size, Category = FileNames.Category(file.Name), RequiresAccount = jar != null,
                        FileAccount = jar == null ? null : new DownloadAccount(Chomikuj, account.Name), RelativeFolder = folder.RelativeFolder
                    });
                    break;
                }
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") break;
                string html = await ReadText(response.Content, token);
                string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
                package.Name ??= FileNames.Safe(title.Length > 0 ? title : "Chomikuj");
                if (IsChomikujFilePage(first))
                {
                    if (IsChomikujFilePage(page) && ChomikujFile.Match(page.AbsolutePath).Groups["id"].Value ==
                        ChomikujFile.Match(first.AbsolutePath).Groups["id"].Value)
                    {
                        long? size = ParseDataHuSize(WebUtility.HtmlDecode(ChomikujSize.Match(html).Groups["size"].Value).Replace('\u00a0', ' '));
                        AddChomikujFile(package, first, jar != null, folder.RelativeFolder, size);
                    }
                    break;
                }
                next = null;
                foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
                {
                    string attributes = anchor.Groups["attributes"].Value;
                    var link = PublicPostMediaLink(page, ReadHtmlAttribute(attributes, "href"), Chomikuj);
                    if (link == null) continue;
                    string relation = ReadHtmlAttribute(attributes, "rel");
                    if (IsChomikujFilePage(link))
                    {
                        link = new Uri(ChomikujOrigin, link.AbsolutePath);
                        if (files.Add(link)) AddChomikujFile(package, link, jar != null, folder.RelativeFolder);
                    }
                    else if (link.AbsolutePath == folder.Page.AbsolutePath && relation.Equals("next", StringComparison.OrdinalIgnoreCase))
                        next = new Uri(ChomikujOrigin, link.PathAndQuery);
                    else if (IsChomikujPage(link) && ChomikujFolderId.IsMatch(relation) &&
                        link.AbsolutePath.TrimEnd('/').Length > folder.Page.AbsolutePath.TrimEnd('/').Length + 1 &&
                        link.AbsolutePath.StartsWith(folder.Page.AbsolutePath.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase) &&
                        link.AbsolutePath.TrimEnd('/').Substring(folder.Page.AbsolutePath.TrimEnd('/').Length + 1).IndexOf('/') < 0 &&
                        folderPaths.Add(link.AbsolutePath.TrimEnd('/')))
                    {
                        string name = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "title"));
                        if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(link.AbsolutePath.TrimEnd('/').Split('/').Last());
                        folders.Enqueue((new Uri(ChomikujOrigin, link.AbsolutePath), Path.Combine(folder.RelativeFolder ?? "", FileNames.Safe(name))));
                    }
                }
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddChomikujFile(Package package, Uri url, bool account, string relativeFolder, long? size = null)
    {
        string tail = Uri.UnescapeDataString(url.Segments.Last());
        string name = FileNames.Safe(ChomikujFile.Replace(tail, match => FileNames.Extension(match.Value)));
        package.Files.Add(new DownloadFile
        {
            Url = new Uri(ChomikujOrigin, url.PathAndQuery), Name = name, Category = FileNames.Category(name), RequiresAccount = account,
            FileAccount = account ? new DownloadAccount(Chomikuj, package.Account.Name) : null, RelativeFolder = relativeFolder,
            Size = size, HasEstimatedSize = size.HasValue
        });
    }

    private async Task<HttpResponseMessage> OpenChomikuj(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        if (file.FileAccount?.Matches(account) == false) throw new IOException("Select the saved Chomikuj account for this file.");
        var jar = file.RequiresAccount ? await OpenChomikujSession(account, token) : null;
        if (file.RequiresAccount && jar == null) throw new IOException("Select an authorized Chomikuj account for this file.");
        if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var cached) &&
            IsChomikujDelivery(cached) && cached != file.Url && !IsChomikujFilePage(cached))
        {
            var response = await OpenChomikujDelivery(file, cached, jar, range, token);
            if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.NotFound))
                return response;
            response.Dispose();
        }
        var first = await ReadChomikuj(file.Url, jar, token, range);
        if (HasAnonymousAttachment(first)) return RequireSavedDeliverySize(first, file, "Chomikuj");
        Uri address = null;
        using (first)
        {
            var page = first.RequestMessage.RequestUri;
            if (first.IsSuccessStatusCode && first.Content.Headers.ContentType?.MediaType == "text/html" &&
                IsChomikujFilePage(page) && ChomikujFile.Match(page.AbsolutePath).Groups["id"].Value ==
                    ChomikujFile.Match(file.Url.AbsolutePath).Groups["id"].Value)
            {
                string html = await ReadText(first.Content, token);
                address = ChomikujPublishedDownload(page, html);
                if (address == null && jar != null)
                    address = await ReadChomikujOwnedDownload(page, html, jar, token);
            }
        }
        bool selectedInBrowser = false;
        if (address == null && allowBrowser && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(file.Url, token);
            token.ThrowIfCancellationRequested();
            if (IsChomikujDelivery(selected) && selected != file.Url && !IsChomikujFilePage(selected))
            {
                address = selected;
                selectedInBrowser = true;
            }
        }
        if (address == null) throw new IOException("Open the Chomikuj file page in your browser to complete the download.");
        var delivery = await OpenChomikujDelivery(file, address, jar, range, token);
        if (selectedInBrowser && delivery.IsSuccessStatusCode)
        {
            if (HasAnonymousAttachment(delivery) && !string.Equals(AnonymousAttachment(delivery).Name, file.Name, StringComparison.OrdinalIgnoreCase))
            {
                delivery.Dispose();
                throw new IOException("Select the original Chomikuj file to continue the download.");
            }
            file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
        }
        return delivery;
    }

    private async Task<Uri> ReadChomikujOwnedDownload(Uri page, string html, CookieContainer jar, CancellationToken token)
    {
        if (!IsTakefileOrigin(ChomikujOrigin, page) || ShareChallenge.IsMatch(html)) return null;
        const string field = "__RequestVerificationToken";
        string verification = TakefileInputs.Matches(html).Cast<Match>()
            .Select(input => input.Groups["attributes"].Value)
            .Where(attributes => ReadHtmlAttribute(attributes, "name") == field)
            .Select(attributes => WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "value")))
            .FirstOrDefault(value => value.Length is > 0 and <= 4096);
        if (verification == null) return null;
        try
        {
            var fields = new Dictionary<string, string>
            {
                ["FileId"] = ChomikujFile.Match(page.AbsolutePath).Groups["id"].Value, [field] = verification
            };
            var (_, result) = await ReadScopedMemberPage(ChomikujOrigin, new Uri(ChomikujOrigin, "action/License/DownloadContext"),
                jar, token, fields, "Chomikuj", request =>
                {
                    request.Headers.Referrer = page;
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                    request.Headers.Accept.ParseAdd("application/json");
                }, allowMissing: true);
            var data = ReadProviderJsonObject(result);
            string markup = Get(data, "Content");
            if (markup == null || ArdFlag(data, "ContainsCaptcha") || ShareChallenge.IsMatch(markup)) return null;
            return AlphaEpisodeAnchors.Matches(markup).Cast<Match>().Select(anchor => anchor.Groups["attributes"].Value)
                .Where(attributes => ReadHtmlAttribute(attributes, "class").Split(' ').Contains("downloadFileWithDM"))
                .Select(attributes => ReadMediaLink(page, ReadHtmlAttribute(attributes, "href")))
                .FirstOrDefault(url => IsChomikujDelivery(url) && !IsChomikujFilePage(url) &&
                    !url.AbsolutePath.StartsWith("/action/", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> OpenChomikujDelivery(DownloadFile file, Uri address, CookieContainer jar,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await ReadChomikuj(address, jar, token, (request, target) =>
        {
            if (target.Host == ChomikujOrigin.Host) request.Headers.Referrer = file.Url;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Chomikuj returned a page instead of the saved file.");
        }
        return RequireSavedDeliverySize(response, file, "Chomikuj");
    }

    private async Task<DownloadFile> ResolveQueuedChomikuj(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || saved.RequiresAccount && account == null ||
            saved.FileAccount?.Matches(account) == false) return null;
        var properties = ReadQueuedProperties(saved);
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        string fileId = Get(properties, "fileid") ?? Get(descriptor, "fileid");
        var originals = ReadQueuedStreamPages(saved, source, IsChomikujFilePage)
            .Concat(ReadQueuedDescriptorPages(saved, IsChomikujFilePage))
            .GroupBy(address => ChomikujFile.Match(address.AbsolutePath).Groups["id"].Value, StringComparer.Ordinal)
            .Take(2).ToArray();
        if (originals.Length != 1 || fileId != null && fileId != originals[0].Key) return null;
        var original = originals[0].First();
        var package = await DiscoverChomikuj(original, destination, account, token);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase) ||
            candidate.Size.HasValue && !candidate.HasEstimatedSize && candidate.Size != saved.Size) return null;
        var cached = DirectHttpAddress(SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery));
        if (IsChomikujDelivery(cached) && !IsChomikujFilePage(cached))
            candidate.GeneratedLinkProtectedDelivery = saved.GeneratedLinkProtectedDelivery;
        if (!candidate.Size.HasValue || candidate.HasEstimatedSize)
        {
            HttpResponseMessage response;
            try
            {
                response = await OpenChomikuj(candidate, account, (request, _) =>
                {
                    request.Headers.Range = new RangeHeaderValue(0, 0);
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                }, token, allowBrowser: false);
            }
            catch (IOException) when (!token.IsCancellationRequested) { return null; }
            using (response)
            {
                var headers = response.Content.Headers;
                if (response.StatusCode != HttpStatusCode.PartialContent ||
                    headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range || range.Length != saved.Size ||
                    headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))) return null;
            }
        }
        candidate.Size = saved.Size;
        candidate.HasEstimatedSize = false;
        candidate.RelativeFolder = saved.RelativeFolder;
        candidate.Checksum = ReadQueuedChecksum(saved);
        return candidate;
    }
}
