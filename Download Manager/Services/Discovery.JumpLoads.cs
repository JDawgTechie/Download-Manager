using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string JumpLoads = "jumploads.com";
    private const string GoLoady = "goloady.com";
    private static readonly Uri JumpOrigin = new("https://www.jumploads.com/");
    private static readonly Regex JumpPath = new(
        @"\A/(?<kind>file|folder)/(?<id>[a-z0-9_-]+)(?:/(?<slug>[^/]+))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex JumpHeading = new("""<h2\b(?<attrs>[^>]*)>(?<text>[^<]+)</h2>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JumpTimer = new("""\bid\s*=\s*["']freetimer["'][^>]*>\s*(?<seconds>[0-9]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JumpFreeFields = new(
        """\b(?<key>data-srv|freeaccess|data-dl|freetoken)\s*=\s*(?<quote>["'])(?<value>[^"']+)\k<quote>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JumpUser = new("""\bume\s*=\s*(?<json>\{.*?\})\s*,\s""",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static string JumpLoadsId(Uri source, string kind)
    {
        if (!IsPostVideoAddress(source, JumpLoads) && !IsPostVideoAddress(source, GoLoady)) return "";
        var route = JumpPath.Match(source.AbsolutePath);
        return route.Groups["kind"].Value.Equals(kind, StringComparison.OrdinalIgnoreCase) ? route.Groups["id"].Value : "";
    }

    private async Task<CookieContainer> OpenJumpLoadsSession(SavedAccount account, CancellationToken token)
    {
        if (account == null) return new CookieContainer();
        if (!account.Enabled || account.Provider is not (JumpLoads or GoLoady)) throw new IOException("Select an enabled Jumploads account.");
        var jar = ReadJBrowserSession(account, JumpOrigin);
        if (jar.GetCookies(JumpOrigin).Count == 0)
        {
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(account.Secret()))
                throw new IOException("Enter Jumploads credentials or an authorized browser session.");
            var login = new Uri(JumpOrigin, "user/login");
            var (page, html) = await ReadScopedMemberPage(JumpOrigin, login, jar, token, siteName: JumpLoads);
            if (page.AbsolutePath != login.AbsolutePath || ShareChallenge.IsMatch(html))
                throw new IOException("Complete Jumploads sign-in in the browser and save the resulting session.");
            long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var endpoint = new Uri(JumpOrigin, "app/user/signin?_tm=" + timestamp.ToString(CultureInfo.InvariantCulture));
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Referrer = login;
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Headers.Add("Origin", JumpOrigin.GetLeftPart(UriPartial.Authority));
            string initial = jar.GetCookieHeader(endpoint);
            if (initial.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", initial);
            var credentials = new Dictionary<string, object>
            {
                ["em"] = account.Name, ["passw"] = account.Secret(), ["robo"] = "__", ["___uctmp"] = timestamp
            };
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(credentials), Encoding.UTF8, "application/json");
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) throw new IOException("Jumploads did not accept the saved login.");
            string body = await ReadText(response.Content, token);
            if (!body.TrimStart().StartsWith("{", StringComparison.Ordinal)) throw new IOException("Jumploads returned an invalid login response.");
            var result = Parse(body);
            foreach (string name in new[] { "uid", "ut", "ud", "si" })
            {
                string value = Get(result, name);
                if (string.IsNullOrWhiteSpace(value)) throw new IOException("Jumploads did not provide an account session.");
                jar.Add(JumpOrigin, new Cookie("__" + name, value, "/") { Secure = true });
            }
        }
        var (_, profile) = await ReadScopedMemberPage(JumpOrigin, new Uri(JumpOrigin, "drive/"), jar, token, siteName: JumpLoads);
        if (profile.IndexOf("/user/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("Jumploads did not accept the saved session.");
        var data = JumpUser.Match(profile);
        var info = data.Success ? Parse(data.Groups["json"].Value) : null;
        var bandwidth = Map(info, "bw");
        if (Number(bandwidth, "avl") is { } available && Number(bandwidth, "cons") is { } used)
            account.EngineTraffic = Math.Max(0, available - used);
        account.EngineStatus = Number(Map(info, "pro"), "expiry") > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? "Premium" : "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverJumpLoads(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        string fileId = JumpLoadsId(source, "file");
        string folderId = JumpLoadsId(source, "folder");
        if ((fileId.Length == 0 && (!expand || folderId.Length == 0)) || account != null && account.Provider is not (JumpLoads or GoLoady))
            return null;
        var start = new Uri(JumpOrigin, source.PathAndQuery);
        var jar = await OpenJumpLoadsSession(account, token);
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (fileId.Length > 0)
        {
            using var response = await ReadJumpDownload(start, jar, token);
            if (!response.IsSuccessStatusCode) return null;
            string slug = Uri.UnescapeDataString(JumpPath.Match(start.AbsolutePath).Groups["slug"].Value);
            string name = response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"');
            long? size = response.Content.Headers.ContentLength;
            if (JumpIsPage(response))
            {
                string html = await ReadText(response.Content, token);
                name = JumpLabel(html, "filename");
                size = ParseDataHuSize(JumpLabel(html, "filesize"));
            }
            name = string.IsNullOrWhiteSpace(name) ? (slug.Length > 0 ? slug : fileId) : name;
            package.Name = FileNames.Safe(name);
            AddJumpFile(package, start, name, size, "");
            return package;
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<(Uri Address, string Relative)>();
        pending.Enqueue((start, ""));
        while (pending.Count > 0)
        {
            var (address, parent) = pending.Dequeue();
            if (!visited.Add(JumpLoadsId(address, "folder"))) continue;
            var (page, html) = await ReadScopedMemberPage(JumpOrigin, address, jar, token, siteName: JumpLoads);
            if (package.Name == null) package.Name = FileNames.Safe(JumpLabel(html, "name") ?? folderId);
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = link.Groups["attributes"].Value;
                var child = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                string nextFolder = JumpLoadsId(child, "folder");
                string nextFile = JumpLoadsId(child, "file");
                if (nextFolder.Length == 0 && nextFile.Length == 0) continue;
                string markup = link.Groups["label"].Value;
                string slug = Uri.UnescapeDataString(JumpPath.Match(child.AbsolutePath).Groups["slug"].Value);
                string title = JumpLabel(markup, "file-name-") ?? (slug.Length > 0 ? slug : nextFile.Length > 0 ? nextFile : nextFolder);
                var canonical = new Uri(JumpOrigin, child.PathAndQuery);
                if (nextFolder.Length > 0)
                    pending.Enqueue((canonical, Path.Combine(parent, FileNames.Safe(title))));
                else if (!package.Files.Any(item => item.Url == canonical && item.RelativeFolder == parent))
                    AddJumpFile(package, canonical, title, ParseDataHuSize(JumpLabel(markup, "s14 c777 font")), parent);
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static string JumpLabel(string html, string classPrefix) => JumpHeading.Matches(html).Cast<Match>()
        .Where(match => ReadHtmlAttribute(match.Groups["attrs"].Value, "class").StartsWith(classPrefix, StringComparison.OrdinalIgnoreCase))
        .Select(match => WebUtility.HtmlDecode(match.Groups["text"].Value).Trim()).FirstOrDefault();

    private static void AddJumpFile(Package package, Uri address, string name, long? size, string relative)
    {
        AddEGalleryFile(package, address, name, size);
        var file = package.Files.Last();
        file.RelativeFolder = relative;
        bool signedIn = package.Account != null;
        file.HttpPolicy = new SavedHttpPolicy(signedIn, signedIn && package.Account.EngineStatus == "Premium", 0,
            MaximumChunks: signedIn && package.Account.EngineStatus == "Premium" ? 5 : 1);
    }

    private static bool JumpIsPage(HttpResponseMessage response) =>
        response.Content.Headers.ContentDisposition == null && response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml";

    private async Task<HttpResponseMessage> ReadJumpDownload(Uri address, CookieContainer jar, CancellationToken token,
        Action<HttpRequestMessage, Uri> configure = null, Uri referrer = null)
    {
        return await GetFollowing(address, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("The download redirected to an invalid address.");
            if (IsTakefileOrigin(JumpOrigin, target))
            {
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            if (referrer != null && target.Host == address.Host) request.Headers.Referrer = referrer;
            configure?.Invoke(request, target);
        });
    }

    private async Task<HttpResponseMessage> OpenJumpLoadsFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account?.Provider is not (JumpLoads or GoLoady))
            throw new IOException("Select the saved JumpLoads account for this download.");
        if (account?.Provider is not (JumpLoads or GoLoady)) account = null;
        var jar = await OpenJumpLoadsSession(account, token);
        var page = new Uri(JumpOrigin, file.Url.PathAndQuery);
        Action<HttpRequestMessage, Uri> configure = account == null ? null : range;
        var first = await ReadJumpDownload(page, jar, token, configure);
        if (!first.IsSuccessStatusCode || !JumpIsPage(first)) return first;
        string html;
        using (first) html = await ReadText(first.Content, token);
        var delivery = AlphaEpisodeAnchors.Matches(html).Cast<Match>().Select(match =>
                ReadMediaLink(page, ReadHtmlAttribute(match.Groups["attributes"].Value, "href")))
            .FirstOrDefault(address => address != null && address.AbsolutePath.StartsWith("/dl/", StringComparison.Ordinal));
        if (delivery == null && !ShareChallenge.IsMatch(html) && html.IndexOf("check_captcha", StringComparison.OrdinalIgnoreCase) < 0 &&
            html.IndexOf("verifyfiledownloadpasscode", StringComparison.OrdinalIgnoreCase) < 0)
        {
            var fields = JumpFreeFields.Matches(html).Cast<Match>().ToLookup(match => match.Groups["key"].Value,
                match => WebUtility.HtmlDecode(match.Groups["value"].Value), StringComparer.OrdinalIgnoreCase);
            string server = fields["freeaccess"].FirstOrDefault() ?? fields["data-srv"].FirstOrDefault();
            string grant = fields["freetoken"].FirstOrDefault() ?? fields["data-dl"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(server) && !string.IsNullOrWhiteSpace(grant) &&
                ReadMediaLink(page, HttpUtility.UrlDecode(server)) is { } baseAddress && server != "dlsize")
            {
                if (int.TryParse(JumpTimer.Match(html).Groups["seconds"].Value, out int seconds) && seconds > 0 && seconds <= 300)
                    await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                if (seconds <= 300)
                    delivery = new Uri(baseAddress.AbsoluteUri.TrimEnd('/') + "/download.php?accesstoken=" + Uri.EscapeDataString(grant));
            }
        }
        if (delivery == null && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(selected) && selected != page && JumpLoadsId(selected, "file").Length == 0)
                delivery = selected;
        }
        if (delivery == null) throw new IOException("Jumploads did not publish a download. Complete any required steps in your browser.");
        var response = await ReadJumpDownload(delivery, jar, token, configure, page);
        if (response.IsSuccessStatusCode && JumpIsPage(response))
        {
            using (response) throw new IOException("Jumploads returned a page instead of the file.");
        }
        return response;
    }
}
