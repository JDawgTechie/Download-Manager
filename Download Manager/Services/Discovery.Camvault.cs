using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Camvault = "camvault.xyz";
    private static readonly Uri CamvaultOrigin = new("https://www.camvault.xyz/");
    private static readonly Regex CamvaultPage = new(
        @"\A/(?:download/[a-zA-Z0-9_-]+-[0-9]+\.html|cloud/file/[a-zA-Z0-9_/%+\-=]+)\z", RegexOptions.CultureInvariant);
    private static readonly Regex CamvaultLogout = new(
        """\b(?:href|action)\s*=\s*["'][^"']*/users/logout(?:[?#][^"']*)?["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex CamvaultFileName = new(
        """<i\b[^>]*\bclass\s*=\s*["'][^"']*\b(?:fa-file-video-o|fa-file)\b[^"']*["'][^>]*>\s*</i>(?<name>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex CamvaultStreamQuery = new(@"\A\?[a-fA-F0-9]{128}\z", RegexOptions.CultureInvariant);
    private static readonly Regex CamvaultPublishedStream = new(
        """["'](?<url>(?:https?://[^/"'<>]+)?/v2/\?[a-f0-9]{128})["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex CamvaultFormId = new(@"\A[0-9A-Za-z_-]{1,128}\z", RegexOptions.CultureInvariant);

    private static bool IsCamvault(Uri address) => IsPostVideoAddress(address, Camvault) || IsPostVideoAddress(address, "camvault.to");
    private static bool IsCamvaultPage(Uri address) => IsCamvault(address) && CamvaultPage.IsMatch(address.AbsolutePath);
    private static bool IsCamvaultDelivery(Uri address) => address is { Scheme: "https" } && IsCamvault(address) && !IsCamvaultPage(address);

    private async Task<string> OpenCamvaultSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Camvault }) return null;
        string secret = account.Secret();
        string cookie = ReadSiteCookieHeader(secret, Camvault, CamvaultOrigin.Host);
        if (cookie != null) return cookie;
        if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(secret)) return null;
        var cookies = new CookieContainer();
        const string loginPath = "/login.html";
        var (page, html) = await ReadScopedMemberPage(CamvaultOrigin, new Uri(CamvaultOrigin, loginPath), cookies, token, siteName: Camvault);
        if (Regex.IsMatch(html, @"\b(?:data-sitekey|g-recaptcha|recaptcha/api\.js)\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            throw new IOException("Complete sign-in on Camvault and save the resulting browser session.");
        var (endpoint, fields) = TakefileLoginForm(CamvaultOrigin, page, html, account.Name, secret, exactLoginPath: loginPath);
        if (endpoint == null) return null;
        var (_, result) = await ReadScopedMemberPage(CamvaultOrigin, endpoint, cookies, token, fields, Camvault);
        return CamvaultLogout.IsMatch(result) ? ReadSiteCookieHeader(cookies.GetCookieHeader(CamvaultOrigin), Camvault, CamvaultOrigin.Host) : null;
    }

    private Task<HttpResponseMessage> ReadCamvault(Uri address, string cookie, HttpMethod method, CancellationToken token,
        Action<HttpRequestMessage, Uri> range = null) =>
        GetFollowing(address, token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsCamvault(target))
                throw new InvalidDataException("The Camvault page redirected outside its service.");
            if (cookie != null && target.Host == CamvaultOrigin.Host)
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            range?.Invoke(request, target);
        }, method);

    private async Task CheckCamvaultAccount(SavedAccount account, CancellationToken token)
    {
        string cookie = await OpenCamvaultSession(account, token);
        if (cookie == null) throw new IOException("Camvault did not accept the saved login.");
        using var response = await ReadCamvault(new Uri(CamvaultOrigin, "premium"), cookie, HttpMethod.Get, token);
        if (!response.IsSuccessStatusCode || !CamvaultLogout.IsMatch(await ReadText(response.Content, token)))
            throw new IOException("Camvault did not accept the saved browser session.");
        account.EngineStatus = "Signed in";
    }

    private static Uri CamvaultMedia(Uri page, string html)
    {
        foreach (Match tag in PostMediaTags.Matches(html))
        {
            if (!tag.Groups["tag"].Value.Equals("source", StringComparison.OrdinalIgnoreCase) &&
                !tag.Groups["tag"].Value.Equals("video", StringComparison.OrdinalIgnoreCase)) continue;
            string value = WebUtility.HtmlDecode(ReadHtmlAttribute(tag.Groups["attributes"].Value, "src"));
            if (!Uri.TryCreate(page, value, out var address) || address.Scheme != "https" || !IsCamvault(address)) continue;
            if (FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm" ||
                address.AbsolutePath == "/v2/" && CamvaultStreamQuery.IsMatch(address.Query)) return address;
        }
        foreach (Match match in CamvaultPublishedStream.Matches(html))
            if (Uri.TryCreate(page, match.Groups["url"].Value, out var stream) && IsCamvaultDelivery(stream)) return stream;
        return null;
    }

    private async Task<Package> DiscoverCamvault(Uri source, string destination, SavedAccount account, CancellationToken token,
        bool ownMediaOnly = false)
    {
        if (!IsCamvaultPage(source) || account != null && account.Provider != Camvault) return null;
        string cookie = await OpenCamvaultSession(account, token);
        if (account != null && cookie == null) return null;
        var address = cookie == null ? new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri :
            new Uri(CamvaultOrigin, source.PathAndQuery);
        using var response = await ReadCamvault(address, cookie, HttpMethod.Get, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return null;
        var page = response.RequestMessage.RequestUri;
        string html = await ReadText(response.Content, token);
        string title = WebUtility.HtmlDecode(CamvaultFileName.Match(html).Groups["name"].Value).Trim();
        if (title.Length == 0) title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        var package = new Package
        {
            Source = address, Destination = destination, Account = account,
            Name = FileNames.Safe(title.Length == 0 ? "Camvault" : title)
        };
        if (CamvaultMedia(page, html) is { } media)
        {
            string extension = FileNames.Extension(media.AbsolutePath);
            if (extension.Length == 0) extension = ".mp4";
            string name = package.Name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? package.Name : package.Name + extension;
            package.Files.Add(new DownloadFile
            {
                Url = address, Name = name, Category = FileCategory.Video, RequiresAccount = cookie != null,
                MemberVideoAccount = cookie == null ? null : new DownloadAccount(Camvault, account.Name)
            });
        }
        else if (cookie != null && CamvaultCloudFileId(page, html) != null &&
            FileNames.Category(package.Name) is FileCategory.Video or FileCategory.Images or FileCategory.Audio or FileCategory.Archives)
        {
            package.Files.Add(new DownloadFile
            {
                Url = address, Name = package.Name, Category = FileNames.Category(package.Name), RequiresAccount = true,
                MemberVideoAccount = new DownloadAccount(Camvault, account.Name),
                HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false)
            });
        }
        if (ownMediaOnly) return package.Files.Count > 0 ? package : null;

        var seen = new HashSet<Uri>();
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string value = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (!Uri.TryCreate(page, value, out var external) || external.Scheme != "https" ||
                !MegaPublicLink.IsShareSite(external) || !seen.Add(external)) continue;
            var shared = await DiscoverMegaShare(external, destination, null, token);
            if (shared != null) package.Files.AddRange(shared.Files);
        }
        if (package.Files.Count > 0) return package;
        var selected = await SelectCamvaultFile(page, destination, token);
        if (selected?.Files.SingleOrDefault() is { } file)
        {
            selected.Account = account;
            file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(file.Url.AbsoluteUri);
            file.Url = address;
            file.RequiresAccount = account != null;
            file.MemberVideoAccount = account == null ? null : new DownloadAccount(Camvault, account.Name);
        }
        return selected;
    }

    private async Task<Package> SelectCamvaultFile(Uri page, string destination, CancellationToken token)
    {
        if (RequestBrowserLink == null) return null;
        var (selected, _) = await RequestBrowserLink(page, token);
        token.ThrowIfCancellationRequested();
        if (!IsCamvaultDelivery(selected)) return null;
        return await DiscoverHttpAttachment(page, selected, destination, token, IsCamvaultDelivery,
            getOnUnsupportedHead: true, allowInline: true);
    }

    private async Task<HttpResponseMessage> OpenCamvault(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        if (file.MemberVideoAccount?.Matches(account) == false || file.FileAccount?.Matches(account) == false)
            throw new IOException("Select the saved Camvault account for this file.");
        string cookie = file.RequiresAccount ? await OpenCamvaultSession(account, token) : null;
        if (file.RequiresAccount && cookie == null) throw new IOException("Select an authorized Camvault account for this file.");
        if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var cached) &&
            IsCamvaultDelivery(cached))
        {
            try
            {
                var reuse = await OpenCamvaultMedia(file, cached, file.Url, cookie, range, token);
                if (reuse.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.NotFound))
                    return reuse;
                reuse.Dispose();
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is HttpRequestException or IOException or InvalidDataException or TimeoutException)
            { }
        }
        using var page = await ReadCamvault(file.Url, cookie, HttpMethod.Get, token);
        var reference = page.RequestMessage.RequestUri;
        string markup = page.IsSuccessStatusCode ? await ReadText(page.Content, token) : "";
        if (IsCamvaultPage(reference) && reference.AbsolutePath != file.Url.AbsolutePath)
            throw new IOException("Camvault redirected to another file.");
        if (CamvaultMedia(reference, markup) is { } media)
            return await OpenCamvaultMedia(file, media, reference, cookie, range, token);
        if (allowBrowser && cookie != null && file.HttpPolicy?.Resume == false && CamvaultCloudFileId(reference, markup) is { } id)
            return await OpenCamvaultCloudForm(file, reference, id, cookie, range, token);
        if (allowBrowser && file.Size is long length)
        {
            var selected = await SelectCamvaultFile(file.Url, "", token);
            if (selected?.Files.SingleOrDefault() is { } candidate && candidate.Size == length &&
                string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase))
            {
                var renewed = await OpenCamvaultMedia(file, candidate.Url, file.Url, cookie, range, token);
                if (renewed.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(candidate.Url.AbsoluteUri);
                return renewed;
            }
        }
        throw new IOException("Camvault did not provide the saved video.");
    }

    private static string CamvaultCloudFileId(Uri page, string markup)
    {
        if (page.Host != CamvaultOrigin.Host || !page.AbsolutePath.StartsWith("/cloud/file/", StringComparison.Ordinal) ||
            ShareChallenge.IsMatch(markup)) return null;
        var files = TakefileForms.Matches(markup).Cast<Match>()
            .Where(form => ReadHtmlAttribute(form.Groups["attributes"].Value, "id") == "DownloadFileForm")
            .SelectMany(form => TakefileInputs.Matches(form.Groups["body"].Value).Cast<Match>())
            .Select(input => input.Groups["attributes"].Value)
            .Where(fields => ReadHtmlAttribute(fields, "name") == "fileID")
            .Select(fields => WebUtility.HtmlDecode(ReadHtmlAttribute(fields, "value")))
            .Where(value => CamvaultFormId.IsMatch(value)).Distinct().Take(2).ToArray();
        return files.Length == 1 ? files[0] : null;
    }

    private async Task<HttpResponseMessage> OpenCamvaultCloudForm(DownloadFile file, Uri page, string id, string cookie,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        using var authorization = new HttpRequestMessage(HttpMethod.Post, new Uri(CamvaultOrigin, "cloud/downloadtoken"));
        authorization.Headers.Referrer = page;
        authorization.Headers.TryAddWithoutValidation("Cookie", cookie);
        authorization.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        authorization.Headers.Accept.ParseAdd("application/json");
        authorization.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["file_id"] = id });
        using var status = await SendForHeaders(authorization, token);
        status.EnsureSuccessStatusCode();
        var payload = ReadProviderJsonObject(await ReadText(status.Content, token));
        string host = Get(payload, "cdn");
        string downloadToken = Get(payload, "token");
        if (Uri.CheckHostName(host ?? "") != UriHostNameType.Dns ||
            !Uri.TryCreate("https://" + host + "/v2", UriKind.Absolute, out var delivery) || !IsCamvaultDelivery(delivery) ||
            string.IsNullOrEmpty(downloadToken) || downloadToken.Length > 4096 || downloadToken.Any(char.IsControl))
            throw new IOException("Camvault did not authorize the selected file.");

        using var request = new HttpRequestMessage(HttpMethod.Post, delivery);
        request.Headers.Referrer = page;
        range?.Invoke(request, delivery);
        if (request.Headers.Range != null) throw new IOException("The Camvault file form requires a full download.");
        if (delivery.Host == CamvaultOrigin.Host) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["fileID"] = id, ["downloadToken"] = downloadToken });
        var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.SeeOther &&
            response.Headers.Location is Uri location && Uri.TryCreate(delivery, location, out var target) && IsCamvaultDelivery(target))
        {
            response.Dispose();
            return await OpenCamvaultMedia(file, target, page, cookie, range, token);
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Camvault returned a page instead of the selected file.");
        }
        return RequireSavedDeliverySize(response, file, "Camvault");
    }

    private async Task<HttpResponseMessage> OpenCamvaultMedia(DownloadFile file, Uri media, Uri reference, string cookie,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await ReadCamvault(media, cookie, HttpMethod.Get, token, (request, target) =>
        {
            request.Headers.Referrer = reference;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Camvault returned a page instead of the video.");
        }
        return RequireSavedDeliverySize(response, file, "Camvault");
    }

    private async Task<DownloadFile> ResolveQueuedCamvault(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        var properties = ReadQueuedProperties(saved);
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var originals = ReadQueuedStreamPages(saved, source, IsCamvaultPage).Concat(ReadQueuedDescriptorPages(saved, IsCamvaultPage))
            .GroupBy(page => page.AbsolutePath, StringComparer.Ordinal).Take(2).ToArray();
        if (originals.Length > 1) return null;
        var original = originals.SingleOrDefault()?.First();
        if (saved.Size is not > 0 || saved.HasEstimatedSize || saved.RequiresAccount && account == null ||
            saved.MemberVideoAccount?.Matches(account) == false || saved.FileAccount?.Matches(account) == false)
            return null;
        var delivery = new[] { DirectHttpAddress(SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery)),
                DirectHttpAddress(Get(properties, "directurl")), DirectHttpAddress(Get(descriptor, "directurl")),
                DirectHttpAddress(saved.Url?.OriginalString) }
            .FirstOrDefault(IsCamvaultDelivery);
        if (IsCamvaultDelivery(delivery) && account == null &&
            FileNames.Extension(delivery.AbsolutePath).Equals(FileNames.Extension(saved.Name), StringComparison.OrdinalIgnoreCase))
        {
            var cached = new Package { Source = original ?? CamvaultOrigin };
            cached.Files.Add(new DownloadFile { Url = delivery, Name = saved.Name, Category = saved.Category });
            try
            {
                if (await MatchQueuedPublishedMedia(saved, cached, IsCamvaultDelivery, token) is { } recovered) return recovered;
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is HttpRequestException or IOException or InvalidDataException or TimeoutException)
            { }
        }
        if (original == null) return null;
        var package = await DiscoverCamvault(original, destination, account, token, ownMediaOnly: true);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !FileNames.Extension(candidate.Name).Equals(FileNames.Extension(saved.Name), StringComparison.OrdinalIgnoreCase))
            return null;
        if (candidate.HttpPolicy?.Resume == false) return null;
        using var response = await OpenCamvault(candidate, account, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token, allowBrowser: false);
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.PartialContent ||
            headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range || range.Length != saved.Size ||
            headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))) return null;
        candidate.Size = range.Length;
        candidate.Name = saved.Name;
        candidate.RelativeFolder = saved.RelativeFolder;
        candidate.Checksum = ReadQueuedChecksum(saved);
        BindFileToAccount(candidate, account);
        return candidate;
    }
}
