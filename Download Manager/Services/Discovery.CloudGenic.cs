using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string CloudGenic = "cloudgenic.net";
    private static readonly Uri CloudGenicOrigin = new("https://cloudgenic.net/");
    private static readonly Regex CloudGenicPath = new(
        @"\A/file/[a-fA-F0-9]{32}(?:/[^/]+)?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CloudGenicLoginNonce = new(
        """\blp\s*=\s*["'](?<nonce>[a-fA-F0-9]{32})["']""", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex CloudGenicSignOut = new(
        """\bonclick\s*=\s*["']signout\b""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex CloudGenicRedirect = new(
        """\bwindow\.location\.href\s*=\s*["'](?<url>https://[^"']+)["']""", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsCloudGenicFile(Uri source) =>
        IsPostVideoAddress(source, CloudGenic) && CloudGenicPath.IsMatch(source.AbsolutePath);

    private static bool IsCloudGenicDelivery(Uri address) =>
        address is { Scheme: "https" } && IsPostVideoAddress(address, CloudGenic);

    private async Task<CookieContainer> OpenCloudGenicSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: CloudGenic } || string.IsNullOrWhiteSpace(account.Name)) return null;
        string secret = account.Secret();
        if (string.IsNullOrEmpty(secret)) return null;
        var jar = new CookieContainer();
        string header = ReadSiteCookieHeader(secret, CloudGenic, CloudGenicOrigin.Host);
        if (header != null)
        {
            foreach (string raw in header.Split(';'))
            {
                string pair = raw.TrimStart();
                int equals = pair.IndexOf('=');
                jar.Add(CloudGenicOrigin, new Cookie(pair.Substring(0, equals), pair.Substring(equals + 1), "/"));
            }
            return jar;
        }
        var (page, html) = await ReadScopedMemberPage(CloudGenicOrigin, new Uri(CloudGenicOrigin, "login"), jar, token, siteName: CloudGenic);
        if (Regex.IsMatch(html, @"\bdata-sitekey\s*=", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            throw new IOException("Complete sign-in on CloudGenic and save the resulting session cookies.");
        string nonce = CloudGenicLoginNonce.Match(html).Groups["nonce"].Value;
        if (nonce.Length == 0) return null;
        string password;
        using (var md5 = MD5.Create()) password = Hex(md5.ComputeHash(Encoding.UTF8.GetBytes(secret)));
        string data = new JavaScriptSerializer().Serialize(new { email = account.Name, password, lp = nonce });
        var endpoint = new Uri(CloudGenicOrigin, "core/process.php");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("Origin", CloudGenicOrigin.GetLeftPart(UriPartial.Authority));
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        string cookie = jar.GetCookieHeader(endpoint);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["action"] = "login", ["data"] = data });
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (string value in values)
                try { jar.SetCookies(endpoint, value); }
                catch (CookieException) { }
        return jar.GetCookies(CloudGenicOrigin).Count > 0 ? jar : null;
    }

    private async Task CheckCloudGenicAccount(SavedAccount account, CancellationToken token)
    {
        var jar = await OpenCloudGenicSession(account, token);
        if (jar == null) throw new IOException("CloudGenic did not accept the saved login.");
        var (_, profile) = await ReadScopedMemberPage(CloudGenicOrigin, new Uri(CloudGenicOrigin, "user-account"), jar,
            token, siteName: CloudGenic);
        if (!CloudGenicSignOut.IsMatch(profile)) throw new IOException("CloudGenic did not accept the saved session.");
        account.EngineStatus = "Signed in";
    }

    private Task<HttpResponseMessage> ReadCloudGenic(Uri source, CookieContainer jar, HttpMethod method, CancellationToken token,
        Action<HttpRequestMessage, Uri> range = null, Uri referrer = null) =>
        GetFollowing(source, token, (request, target) =>
        {
            if (!IsCloudGenicDelivery(target)) throw new InvalidDataException("The page redirected outside CloudGenic.");
            if (referrer != null) request.Headers.Referrer = referrer;
            if (jar != null && target.Host == CloudGenicOrigin.Host)
            {
                string header = jar.GetCookieHeader(target);
                if (header.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", header);
            }
            range?.Invoke(request, target);
        }, method);

    private async Task<(Uri Page, Uri File)> ResolveCloudGenic(Uri share, CookieContainer jar, CancellationToken token)
    {
        using var response = await ReadCloudGenic(share, jar, HttpMethod.Get, token);
        if (!response.IsSuccessStatusCode) return default;
        Uri page = response.RequestMessage.RequestUri;
        if (HasAnonymousAttachment(response)) return (page, page);
        if (response.Content.Headers.ContentType?.MediaType != "text/html") return default;
        string html = await ReadText(response.Content, token);
        string location = WebUtility.HtmlDecode(CloudGenicRedirect.Match(html).Groups["url"].Value);
        return Uri.TryCreate(location, UriKind.Absolute, out var address) && IsCloudGenicDelivery(address) && address != page ?
            (page, address) : (page, null);
    }

    private async Task<Package> DiscoverCloudGenic(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsCloudGenicFile(source) || account != null && account.Provider != CloudGenic) return null;
        var share = new Uri(CloudGenicOrigin, source.PathAndQuery);
        var jar = await OpenCloudGenicSession(account, token);
        if (account != null && jar == null) return null;
        var (page, file) = await ResolveCloudGenic(share, jar, token);
        if (file == null) return null;
        using var head = await ReadCloudGenic(file, jar, HttpMethod.Head, token, referrer: page);
        bool probeLength = head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ||
            HasAnonymousAttachment(head) && !head.Content.Headers.ContentLength.HasValue;
        using var probe = probeLength ? await ReadCloudGenic(file, jar, HttpMethod.Get, token, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, page) : null;
        var response = probe ?? head;
        if (!HasAnonymousAttachment(response)) return null;
        var info = AnonymousAttachment(response);
        if (probe != null)
        {
            if (probe.StatusCode != HttpStatusCode.PartialContent ||
                probe.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0, Length: > 0 } total ||
                probe.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))) return null;
            info.Size = total.Length;
        }
        var package = new Package { Source = share, Destination = destination, Name = info.Name, Account = account };
        package.Files.Add(new DownloadFile
        {
            Url = share, Name = info.Name, Size = info.Size, Category = FileNames.Category(info.Name), RequiresAccount = jar != null,
            FileAccount = jar == null ? null : new DownloadAccount(CloudGenic, account.Name)
        });
        return package;
    }

    private async Task<HttpResponseMessage> OpenCloudGenic(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false) throw new IOException("Select the saved CloudGenic account for this file.");
        var jar = file.RequiresAccount ? await OpenCloudGenicSession(account, token) : null;
        if (file.RequiresAccount && jar == null) throw new IOException("Select an authorized CloudGenic account.");
        var (page, address) = await ResolveCloudGenic(file.Url, jar, token);
        if (address == null) throw new IOException("CloudGenic did not publish a download for the saved file.");
        var response = await ReadCloudGenic(address, jar, HttpMethod.Get, token, range, page);
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            file.Size is long expected && (response.Content.Headers.ContentRange?.Length ??
                response.Content.Headers.ContentLength) is long size && size != expected))
        {
            using (response) throw new IOException("CloudGenic did not return the saved file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedCloudGenic(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || saved.RequiresAccount && account == null ||
            saved.FileAccount?.Matches(account) == false) return null;
        var share = IsCloudGenicFile(saved.Url) ? saved.Url :
            IsCloudGenicDelivery(saved.Url) && IsCloudGenicFile(source) ? source : null;
        if (share == null) return null;
        var package = await DiscoverCloudGenic(share, destination, account, token);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(saved.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)) return null;
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }
}
