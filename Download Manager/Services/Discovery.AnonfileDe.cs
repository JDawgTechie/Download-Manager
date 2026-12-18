using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string AnonfileDe = "anonfile.de";
    private static readonly Uri AnonfileOrigin = new("https://anonfile.de/");
    private static readonly Regex AnonfilePublishedLogout = new(
        """\bhref\s*=\s*["'][^"']*(?:/logout\.html|\?op=logout)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsAnonfileDe(Uri address) => IsPostVideoAddress(address, AnonfileDe);
    private static bool IsAnonfileDeSource(Uri address) => IsAnonfileDe(address) && AnafastPostPath.IsMatch(address.AbsolutePath);
    private static bool IsAnonfileDeAccount(SavedAccount account) =>
        account is { Provider: AnonfileDe, Enabled: true } && !string.IsNullOrWhiteSpace(account.Name) &&
        !string.IsNullOrWhiteSpace(account.ProtectedSecret);

    private async Task<CookieContainer> AnonfileDeSession(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (!IsAnonfileDeAccount(account)) return jar;
        string secret = account.Secret();
        if (IsTakefileCookieHeader(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
        {
            ImportTakefileSession(jar, AnonfileOrigin, secret, AnonfileDe);
            return jar;
        }
        var (page, html) = await ReadScopedMemberPage(AnonfileOrigin, new Uri(AnonfileOrigin, "login.html"), jar, token, siteName: "Anonfile.de");
        if (Regex.IsMatch(html, @"\bdata-sitekey\s*=", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            throw new IOException("Sign in to Anonfile.de in your browser and enter the resulting session cookies.");
        var (action, fields) = TakefileLoginForm(AnonfileOrigin, page, html, account.Name, secret, allowLoginHtml: true);
        if (action == null) throw new IOException("Anonfile.de did not publish a supported sign-in form.");
        var (_, profile) = await ReadScopedMemberPage(AnonfileOrigin, action, jar, token, fields, "Anonfile.de");
        if (!AnonfilePublishedLogout.IsMatch(profile)) throw new IOException("Anonfile.de did not accept the saved credentials.");
        return jar;
    }

    private async Task CheckAnonfileDeAccount(SavedAccount account, CancellationToken token)
    {
        var jar = await AnonfileDeSession(account, token);
        var (_, profile) = await ReadScopedMemberPage(AnonfileOrigin, new Uri(AnonfileOrigin, "?op=my_account"),
            jar, token, siteName: "Anonfile.de");
        if (!AnonfilePublishedLogout.IsMatch(profile)) throw new IOException("Anonfile.de did not accept the saved browser session.");
        account.EngineStatus = "Signed in";
    }

    private Task<HttpResponseMessage> ReadAnonfileDeAttachment(Uri address, CookieContainer jar, HttpMethod method,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token) =>
        GetFollowing(address, token, (request, target) =>
        {
            if (!IsAnonfileDe(target) || target.Scheme != "https")
                throw new InvalidDataException("Anonfile.de redirected outside its file service.");
            if (target.Host == AnonfileOrigin.Host)
            {
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            setRange?.Invoke(request, target);
        }, method);

    private async Task<Package> DiscoverAnonfileDe(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsAnonfileDeSource(source) || account != null && !IsAnonfileDeAccount(account)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Host = AnonfileDe, Port = -1, Fragment = "" }.Uri;
        var jar = await AnonfileDeSession(account, token);
        var (_, file) = await FindAnonfileDeDelivery(address, jar, account, token);
        if (file == null) return null;
        var package = new Package { Name = file.Name, Source = file.Url, Destination = destination, Account = account };
        package.Files.Add(file);
        return package;
    }

    private async Task<(Uri Address, DownloadFile File)> FindAnonfileDeDelivery(Uri address, CookieContainer jar,
        SavedAccount account, CancellationToken token)
    {
        var direct = await ProbeAnonfileDe(address, address, jar, account, token);
        if (direct.File != null) return direct;
        var (page, html) = await ReadScopedMemberPage(AnonfileOrigin, address, jar, token, siteName: "Anonfile.de");
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string attributes = link.Groups["attributes"].Value;
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
            string id = ReadHtmlAttribute(attributes, "id");
            if (!label.Equals("Download", StringComparison.OrdinalIgnoreCase) && id is not ("downloadbtn" or "download-button"))
                continue;
            var delivery = PublicPostMediaLink(page, ReadHtmlAttribute(attributes, "href"), AnonfileDe);
            if (delivery == null || delivery == page) continue;
            var result = await ProbeAnonfileDe(delivery, address, jar, account, token);
            if (result.File != null) return result;
        }
        return default;
    }

    private async Task<(Uri Address, DownloadFile File)> ProbeAnonfileDe(Uri address, Uri source, CookieContainer jar,
        SavedAccount account, CancellationToken token)
    {
        using var head = await ReadAnonfileDeAttachment(address, jar, HttpMethod.Head,
            (request, _) => request.Headers.AcceptEncoding.ParseAdd("identity"), token);
        using var probe = head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented
            ? await ReadAnonfileDeAttachment(address, jar, HttpMethod.Get, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token)
            : null;
        var response = probe ?? head;
        var headers = response.Content.Headers;
        if (!response.IsSuccessStatusCode ||
            !string.Equals(headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
            return default;
        long? size = headers.ContentLength;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            if (headers.ContentRange is not { Unit: "bytes", From: 0, To: 0, Length: > 0 } range) return default;
            size = range.Length;
        }
        var delivery = response.RequestMessage.RequestUri;
        string name = headers.ContentDisposition.FileNameStar ?? headers.ContentDisposition.FileName?.Trim('"') ??
            Uri.UnescapeDataString(delivery.Segments.Last().Trim('/'));
        return (delivery, new DownloadFile
        {
            Url = source, Name = FileNames.Safe(name), Category = FileNames.Category(name), Size = size,
            RequiresAccount = account != null, AnonfileAccountName = account?.Name
        });
    }

    private async Task<HttpResponseMessage> OpenAnonfileDe(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        if (!IsAnonfileDe(file.Url) || file.AnonfileAccountName != null &&
            (!IsAnonfileDeAccount(account) || !string.Equals(file.AnonfileAccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved Anonfile.de account for this download.");
        var jar = await AnonfileDeSession(file.AnonfileAccountName == null ? null : account, token);
        var address = file.Url;
        if (IsAnonfileDeSource(address))
        {
            var (delivery, current) = await FindAnonfileDeDelivery(address, jar, account, token);
            if (current == null || !MatchesQueuedMetadata(file, current, null))
                throw new IOException("Anonfile.de did not return the saved file.");
            address = delivery;
        }
        var response = await ReadAnonfileDeAttachment(address, jar, HttpMethod.Get, setRange, token);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Anonfile.de returned a page instead of the requested file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedAnonfileDe(DownloadFile file, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (!IsAnonfileDeSource(file.Url) || file.RequiresAccount && !IsAnonfileDeAccount(account)) return null;
        try
        {
            var package = await DiscoverAnonfileDe(file.Url, destination, account, token);
            var candidate = package?.Files.SingleOrDefault();
            if (!MatchesQueuedMetadata(file, candidate, null) ||
                !string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) &&
                (file.Size is not > 0 || file.HasEstimatedSize ||
                    !FileNames.Extension(file.Name).Equals(FileNames.Extension(candidate.Name), StringComparison.OrdinalIgnoreCase)))
                return null;
            candidate.Name = file.Name;
            candidate.Checksum = ReadQueuedChecksum(file);
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
