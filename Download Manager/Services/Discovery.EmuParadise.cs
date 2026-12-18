using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string EmuParadise = "emuparadise.me";
    private static readonly Uri EmuOrigin = new("https://www.emuparadise.me/");
    private static readonly Regex EmuCatalogPath = new(@"\A/[^/]+/[^/]+/[0-9]{1,18}(?:-download(?:-[0-9]{1,5})?)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex EmuNumericId = new(@"\A[0-9]{1,18}\z", RegexOptions.CultureInvariant);

    private static bool IsEmuCatalog(Uri address) => IsPostVideoAddress(address, EmuParadise) &&
        (EmuCatalogPath.IsMatch(address.AbsolutePath) || address.AbsolutePath == "/roms/roms.php" &&
            EmuNumericId.IsMatch(HttpUtility.ParseQueryString(address.Query)["gid"] ?? ""));

    private static bool IsEmuDelivery(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (IsHost(address, EmuParadise) || IsHost(address, "mprd.se"));

    private async Task<CookieContainer> OpenEmuAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: EmuParadise }) throw new IOException("Select an enabled EmuParadise account.");
        var jar = new CookieContainer();
        string secret = account.Secret()?.Trim();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the EmuParadise transaction ID or saved browser session.");
        if (IsAbbyWintersCookie(secret) || secret.StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, EmuOrigin, secret, EmuParadise);
        else
        {
            if (secret.Length > 128 || !secret.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
                throw new IOException("The EmuParadise transaction ID is invalid.");
            await ReadScopedMemberPage(EmuOrigin, new Uri(EmuOrigin, "premium-login.php?txn_id=" + Uri.EscapeDataString(secret)),
                jar, token, siteName: "EmuParadise");
        }
        var (_, html) = await ReadScopedMemberPage(EmuOrigin, EmuOrigin, jar, token, siteName: "EmuParadise");
        if (html.IndexOf("logout=1", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("EmuParadise did not confirm the saved session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverEmuCatalog(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsEmuCatalog(source) || account != null && account is not { Enabled: true, Provider: EmuParadise }) return null;
        var jar = account == null ? new CookieContainer() : await OpenEmuAccount(account, token);
        var start = new Uri(EmuOrigin, source.PathAndQuery);
        var queue = new Queue<Uri>();
        var visited = new HashSet<Uri>();
        var files = new HashSet<Uri>();
        var package = new Package { Source = source, Destination = destination, Account = account };
        queue.Enqueue(start);
        while (queue.Count > 0 && visited.Count < 100)
        {
            var next = queue.Dequeue();
            if (!visited.Add(next)) continue;
            var (page, html) = await ReadScopedMemberPage(EmuOrigin, next, jar, token, siteName: "EmuParadise");
            if (html.IndexOf("This game is unavailable", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            package.Name ??= EGalleryTitle(page, html);
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string attributes = link.Groups["attributes"].Value;
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
                string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
                if (href.Length == 0 || !Uri.TryCreate(page, href, out var address) || !IsEmuDelivery(address) || address == page) continue;
                string caption = ReadHtmlAttribute(attributes, "title");
                if (IsEmuCatalog(address) && (label.StartsWith("Download", StringComparison.OrdinalIgnoreCase) ||
                    caption.IndexOf("Info and Download", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    queue.Enqueue(new Uri(EmuOrigin, address.PathAndQuery));
                    continue;
                }
                bool published = address.AbsolutePath == "/roms/get-download.php" && HttpUtility.ParseQueryString(address.Query)["test"] == null ||
                    FileNames.Category(address.AbsolutePath) == FileCategory.Archives;
                if (!published || !files.Add(address)) continue;
                using var head = await RequestEmuFile(address, page, jar, HttpMethod.Head, null, token);
                using var firstByte = head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ||
                    HasAnonymousAttachment(head) && head.Content.Headers.ContentLength == null
                    ? await RequestEmuFile(address, page, jar, HttpMethod.Get, (request, _) =>
                    {
                        request.Headers.Range = new RangeHeaderValue(0, 0);
                        request.Headers.AcceptEncoding.ParseAdd("identity");
                    }, token) : null;
                var response = firstByte ?? head;
                if (!HasAnonymousAttachment(response)) continue;
                var (_, name, size) = AnonymousAttachment(response);
                if (response.StatusCode == HttpStatusCode.PartialContent) size = response.Content.Headers.ContentRange?.Length;
                package.Files.Add(new DownloadFile { Url = address, Name = name, Size = size, Category = FileNames.Category(name),
                    EmuDownloadPage = page, EmuAccountName = account?.Name, RequiresAccount = account != null,
                    HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 1) });
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedEmu(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || saved.RequiresAccount && account == null ||
            saved.EmuAccountName is { } owner && !string.Equals(account?.Name, owner, StringComparison.OrdinalIgnoreCase)) return null;
        var page = IsEmuCatalog(saved.EmuDownloadPage) ? saved.EmuDownloadPage :
            IsEmuCatalog(saved.Url) ? saved.Url : IsEmuDelivery(saved.Url) && IsEmuCatalog(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverEmuCatalog(page, destination, account, token);
        var matches = package?.Files.Where(item => string.Equals(item.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            item.Size == saved.Size).Take(2).ToArray();
        return matches?.Length == 1 ? RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved)) : null;
    }

    private Task<HttpResponseMessage> RequestEmuFile(Uri address, Uri page, CookieContainer jar, HttpMethod method,
        Action<HttpRequestMessage, Uri> range, CancellationToken token) => GetFollowing(address, token, (request, target) =>
        {
            if (!IsEmuDelivery(target)) throw new InvalidDataException("EmuParadise redirected outside its file service.");
            request.Headers.Referrer = target.Host == page.Host ? page : EmuOrigin;
            if (target.Host == EmuOrigin.Host)
            {
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range?.Invoke(request, target);
        }, method);

    private async Task<HttpResponseMessage> OpenEmuFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (!IsEmuCatalog(file.EmuDownloadPage) || !IsEmuDelivery(file.Url) || file.RequiresAccount &&
            (account is not { Enabled: true, Provider: EmuParadise } || !string.Equals(file.EmuAccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved EmuParadise link or account is unavailable.");
        var jar = file.RequiresAccount ? await OpenEmuAccount(account, token) : new CookieContainer();
        var response = await RequestEmuFile(file.Url, file.EmuDownloadPage, jar, HttpMethod.Get, range, token);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("EmuParadise returned a page instead of a file.");
        }
        return RequireSavedDeliverySize(response, file, "EmuParadise");
    }
}
