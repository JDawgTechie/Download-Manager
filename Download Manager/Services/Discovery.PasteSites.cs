using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] PasteHosts = { "paste2.org", "pastebin.com", "controlc.com", "tinypaste.com",
        "tny.cz", "pasted.co", "binbox.io", "pastehill.com", "textup.fr" };
    private static readonly HashSet<string> PasteReserved = new(StringComparer.OrdinalIgnoreCase)
        { "tools", "terms", "api", "contact", "login", "register", "press", "archive", "faq", "about", "trends", "signup" };
    private static readonly Regex PasteId = new(@"\A[a-z0-9]{1,80}\z", RegexOptions.IgnoreCase);
    private static readonly Regex PasteTitle = new(@"<h1\b[^>]*>(?<value>[^<]+)</h1>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PasteCode = new(
        """<textarea\b[^>]*>(?<value>.*?)</textarea>|<div\b[^>]*\bclass\s*=\s*["'](?:source[^"']*|paste-content)["'][^>]*>(?<value>.*?)</div>\s*</div>""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Paste2Lines = new(
        """<li\b[^>]*\bid\s*=\s*["']line-[0-9]+["'][^>]*>\s*<div\b[^>]*>(?<value>.*?)</div>\s*</li>""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PasteLineBreaks = new(@"<br\b[^>]*>|</(?:li|p)\s*>", RegexOptions.IgnoreCase);
    private static readonly Regex PasteTags = new(@"<(?:meta|input)\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PasteTargets = new("""(?:https?|ftp)://[^\s<>"']+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    internal Func<string, CancellationToken, Task<string>> RequestPastePassword { get; set; }

    private static (string Site, string Id) PasteSelection(Uri address)
    {
        string site = PasteHosts.FirstOrDefault(host => IsPostVideoAddress(address, host));
        if (site == null) return default;
        string[] path = address.AbsolutePath.Trim('/').Split('/');
        string id = path.Length == 1 ? path[0] : null;
        if (site == "pastebin.com" && path.Length == 1 && path[0] is "download.php" or "raw.php")
            id = HttpUtility.ParseQueryString(address.Query)["i"];
        if (path.Length == 2 && (site == "pastebin.com" && path[0] is "raw" or "dl" or "print" or "report" ||
            site == "pastehill.com" && path[0] is "download" or "embed")) id = path[1];
        return PasteId.IsMatch(id ?? "") && !PasteReserved.Contains(id) ? (site, id) : default;
    }

    private async Task<(Uri Page, string Title, string Body)> ReadPaste(Uri source, CancellationToken token, bool allowPasswordPrompt = true)
    {
        var (site, id) = PasteSelection(source);
        var origin = new Uri("https://" + source.Host + "/");
        var jar = new CookieContainer();
        Uri address = new(origin, Uri.EscapeDataString(id));
        var (page, html) = await ReadScopedMemberPage(origin, address, jar, token, siteName: site);
        string title = FilePageValue(PasteTitle, html);
        if (site == "pastehill.com")
        {
            string csrf = PasteTags.Matches(html).Cast<Match>().Select(tag => tag.Groups["attrs"].Value)
                .Where(attrs => ReadHtmlAttribute(attrs, "name") == "csrf-token")
                .Select(attrs => ReadHtmlAttribute(attrs, "content")).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(csrf)) return (page, title, null);
            var fields = new Dictionary<string, string> { ["slug"] = id, ["_token"] = csrf };
            if (html.IndexOf("unlock_form", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (!allowPasswordPrompt) return (page, title, null);
                fields["password"] = await PromptPastePassword(site, token);
            }
            var (_, response) = await ReadScopedMemberPage(origin, new Uri(origin, "get-paste"), jar, token, fields, site,
                request => request.Headers.Referrer = page);
            var data = ReadProviderJsonObject(response);
            if (Get(data, "status") == "error") throw new IOException("The paste could not be unlocked.");
            string encoded = Get(data, "content");
            string text = string.IsNullOrEmpty(encoded) ? null : WebUtility.HtmlDecode(Encoding.UTF8.GetString(DecodeBundleBase64(encoded)));
            return (page, title, text);
        }

        var (action, form) = ReadRegionalForm(origin, page, html, (_, body) =>
            HasPublishedFormField(body, "PostPasswordVerificationForm[password]") ||
            HasPublishedFormField(body, "password_" + id));
        if (action != null)
        {
            if (!allowPasswordPrompt) return (page, title, null);
            string field = site == "pastebin.com" ? "PostPasswordVerificationForm[password]" : "password_" + id;
            form[field] = await PromptPastePassword(site, token);
            (page, html) = await ReadScopedMemberPage(origin, action, jar, token, form, site);
        }
        if (site == "paste2.org")
        {
            var lines = Paste2Lines.Matches(html).Cast<Match>()
                .Select(line => WebUtility.HtmlDecode(AlphaMarkupTags.Replace(line.Groups["value"].Value, ""))).ToArray();
            return (page, title, lines.Length > 0 ? string.Join("\n", lines) : null);
        }
        if (site == "textup.fr")
        {
            var body = Regex.Match(html, """\bid\s*=\s*["']page-inner["'][^>]*>(?<value>[\s\S]*?)<[a-z]+\b[^>]*\bid\s*=\s*["']dialog-edit["']""",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            if (body.Success)
            {
                string text = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(PasteLineBreaks.Replace(body.Groups["value"].Value, "\n"), "")).Trim();
                return (page, title, text);
            }
        }
        var content = PasteCode.Match(html);
        if (content.Success)
        {
            string text = content.Groups["value"].Value;
            if (!content.Value.StartsWith("<textarea", StringComparison.OrdinalIgnoreCase))
                text = AlphaMarkupTags.Replace(PasteLineBreaks.Replace(text, "\n"), "");
            return (page, title, WebUtility.HtmlDecode(text));
        }
        if (site == "pastebin.com" && html.IndexOf("/raw/" + id, StringComparison.Ordinal) >= 0)
        {
            using var raw = await GetFollowing(new Uri(origin, "raw/" + id), token, (request, target) =>
            {
                if (!IsTakefileOrigin(origin, target) || target.AbsolutePath != "/raw/" + id)
                    throw new IOException("Pastebin redirected outside the selected raw paste.");
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            });
            if (raw.IsSuccessStatusCode && raw.Content.Headers.ContentType?.MediaType == "text/plain")
                return (page, title, await ReadText(raw.Content, token));
        }
        return (page, title, null);
    }

    private async Task<string> PromptPastePassword(string site, CancellationToken token)
    {
        string password = RequestPastePassword == null ? null : await RequestPastePassword(site, token);
        if (string.IsNullOrWhiteSpace(password)) throw new IOException("This paste requires its password.");
        return password;
    }

    private async Task<DownloadFile> ResolveQueuedPaste(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        string site = saved.EngineHost switch
        {
            "paste2org" or "paste2orgcrawler" => "paste2.org",
            "pastebincom" or "pastebincomcrawler" => "pastebin.com",
            "pastehillcom" => "pastehill.com",
            "textupfr" => "textup.fr",
            _ => "pasted.co"
        };
        var page = PasteSelection(saved.Url).Site == site ? saved.Url : PasteSelection(source).Site == site ? source : null;
        if (page == null) return null;
        var packages = await DiscoverPasteSite(page, destination, false, token, allowPasswordPrompt: false);
        var candidate = packages?.SingleOrDefault()?.Files.SingleOrDefault();
        if (!string.Equals(candidate?.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        candidate.RelativeFolder = saved.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }

    private async Task<IReadOnlyList<Package>> DiscoverPasteSite(Uri source, string destination, bool expand, CancellationToken token,
        bool allowPasswordPrompt = true)
    {
        var (site, id) = PasteSelection(source);
        if (site == null) return null;
        var (page, title, body) = await ReadPaste(source, token, allowPasswordPrompt);
        if (body == null) return null;
        var bytes = Encoding.UTF8.GetBytes(body);
        var name = FileNames.Safe(string.IsNullOrWhiteSpace(title) ? site + " - " + id : title);
        var package = new Package { Source = source, Name = name, Destination = destination };
        AddEGalleryFile(package, new UriBuilder(page) { Path = "/" + id, Query = "", Fragment = "" }.Uri, name + ".txt", bytes.LongLength);
        package.Files[0].Category = FileCategory.Documents;
        package.Files[0].HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumChunks: 1, ProbeRanges: false);
        using var digest = SHA256.Create();
        package.Files[0].Checksum = Hex(digest.ComputeHash(bytes));
        var packages = new List<Package> { package };
        if (!expand) return packages;
        var links = PasteTargets.Matches(body).Cast<Match>().Select(match => match.Value.TrimEnd('.', ',', ')', ']', ';'))
            .Select(value => Uri.TryCreate(value, UriKind.Absolute, out var target) ? target : null)
            .Where(target => IsPublicBundleTarget(target) && PasteSelection(target).Site == null).Distinct().Take(100);
        foreach (var link in links)
        {
            token.ThrowIfCancellationRequested();
            try { packages.AddRange(await DiscoverPackagesCore(link, destination, null, null, token, expandModSources: false)); }
            catch (IOException) { }
            catch (HttpRequestException) { }
        }
        return packages;
    }

    private async Task<HttpResponseMessage> OpenPasteSite(DownloadFile file, CancellationToken token)
    {
        var (_, _, body) = await ReadPaste(file.Url, token);
        if (body == null) throw new IOException("The service no longer shows the saved paste.");
        var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };
        result.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain") { CharSet = "utf-8" };
        return result;
    }
}
