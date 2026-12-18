using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Filedon = "filedon.co";
    private static readonly Uri FiledonOrigin = new("https://filedon.co/");
    private static readonly Regex FiledonPath = new(@"\A/(?:view|embed)/(?<id>[a-z0-9]{1,200})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FiledonInertia = new("""\bdata-page\s*=\s*(?<quote>["'])(?<value>.*?)\k<quote>""", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex FiledonMeta = new(@"<meta\b(?<attrs>[^>]+)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task PostFiledon(Uri endpoint, Uri page, CookieContainer jar, string html, object fields, CancellationToken token)
    {
        string csrf = FiledonMeta.Matches(html).Cast<Match>()
            .Select(meta => meta.Groups["attrs"].Value)
            .Where(attrs => ReadHtmlAttribute(attrs, "name").Equals("csrf-token", StringComparison.OrdinalIgnoreCase))
            .Select(attrs => WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "content"))).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(csrf) || csrf.Length > 2048 || csrf.Any(char.IsControl))
            throw new IOException("Filedon did not provide a download session.");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(new JavaScriptSerializer().Serialize(fields), Encoding.UTF8, "application/json")
        };
        string cookies = jar.GetCookieHeader(endpoint);
        if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
        request.Headers.Referrer = page;
        request.Headers.TryAddWithoutValidation("Origin", FiledonOrigin.GetLeftPart(UriPartial.Authority));
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrf);
        using var response = await SendForHeaders(request, token);
        if (response.Headers.TryGetValues("Set-Cookie", out var updates))
            foreach (string update in updates)
                try { jar.SetCookies(endpoint, update); }
                catch (CookieException) { }
        if (!response.IsSuccessStatusCode && (int)response.StatusCode is not (302 or 303))
            throw new IOException($"Filedon returned HTTP {(int)response.StatusCode}.");
    }

    private async Task<(Dictionary<string, object> Data, string Html, string Password)> ReadFiledon(Uri page, CookieContainer cookies,
        string password, bool prompt, CancellationToken token)
    {
        var (_, html) = await ReadScopedMemberPage(FiledonOrigin, page, cookies, token, siteName: Filedon);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var data = ParseFiledon(html);
            if (Get(data, "component") != "public/view-password") return (data, html, password);
            if (password == null && prompt) password = await ReadDropCollectionPassword(FiledonPath.Match(page.AbsolutePath).Groups["id"].Value, token);
            if (password == null) throw new IOException("A password is required for this Filedon link.");
            await PostFiledon(page, page, cookies, html, new { password }, token);
            (_, html) = await ReadScopedMemberPage(FiledonOrigin, page, cookies, token, siteName: Filedon);
            if (Get(ParseFiledon(html), "component") != "public/view-password") return (ParseFiledon(html), html, password);
            if (!prompt) break;
            password = null;
        }
        throw new IOException("Filedon did not accept the share password.");
    }

    private static Dictionary<string, object> ParseFiledon(string html)
    {
        string data = FilePageValue(FiledonInertia, html);
        return data.StartsWith("{", StringComparison.Ordinal) ? Parse(data) : null;
    }

    private async Task<Package> DiscoverFiledon(Uri source, string destination, CancellationToken token,
        string protectedPassword = null, bool allowPrompt = true)
    {
        if (!IsPostVideoAddress(source, Filedon) || !FiledonPath.IsMatch(source.AbsolutePath)) return null;
        var page = new Uri(FiledonOrigin, "view/" + FiledonPath.Match(source.AbsolutePath).Groups["id"].Value);
        string storedPassword = protectedPassword == null ? null : SavedAccount.ReadProtectedValue(protectedPassword);
        if (protectedPassword != null && storedPassword == null) return null;
        var (data, _, password) = await ReadFiledon(page, new CookieContainer(), storedPassword, allowPrompt, token);
        if (Get(data, "component") != "public/view") return null;
        var props = Map(data, "props");
        var metadata = Map(Map(props, "sharing"), "files") ?? Map(props, "files");
        var sharing = Map(props, "sharing_meta");
        if (ArdFlag(sharing, "is_expired") || ArdFlag(sharing, "limit_reached") ||
            Get(metadata, "status") is { } status && status != "active") return null;
        string name = Get(metadata, "name");
        if (string.IsNullOrWhiteSpace(name)) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        AddEGalleryFile(package, page, name, Number(metadata, "size"));
        var file = package.Files[0];
        file.FFilePage = new PublishedFilePage(Filedon, page, null,
            password == null ? null : password == storedPassword ? protectedPassword : SavedAccount.ProtectValue(password));
        file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
        return package;
    }

    private async Task<Uri> ResolveFiledon(PublishedFilePage saved, CancellationToken token)
    {
        var page = saved.Page;
        if (!IsTakefileOrigin(FiledonOrigin, page) || !FiledonPath.IsMatch(page.AbsolutePath))
            throw new InvalidDataException("The saved Filedon link is invalid.");
        var cookies = new CookieContainer();
        string password = saved.ProtectedPassword == null ? null : SavedAccount.ReadProtectedValue(saved.ProtectedPassword);
        var (data, html, _) = await ReadFiledon(page, cookies, password, false, token);
        if (Get(data, "component") != "public/view" ||
            string.Equals(Get(Map(Map(data, "props"), "sharing_meta"), "allow_download"), "false", StringComparison.OrdinalIgnoreCase))
            throw new IOException("This Filedon share does not allow downloads.");
        string id = FiledonPath.Match(page.AbsolutePath).Groups["id"].Value;
        await PostFiledon(new Uri(FiledonOrigin, "download/" + id), page, cookies, html, new Dictionary<string, string>(), token);
        (_, html) = await ReadScopedMemberPage(FiledonOrigin, page, cookies, token, siteName: Filedon);
        string result = Get(Map(Map(ParseFiledon(html), "props"), "flash"), "download_url");
        return Uri.TryCreate(result, UriKind.Absolute, out var address) && IsPublishedFileDelivery(address) ? address : null;
    }
}
