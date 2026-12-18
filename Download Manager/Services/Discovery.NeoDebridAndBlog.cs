using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string NeoDebrid = "neodebrid.com";
    private static readonly Uri NeoDebridOrigin = new("https://neodebrid.com/");
    private static readonly Regex NeoDebridFile = new(@"\A/dl/[a-z0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NeoDebridTitle = new(
        """<b>\s*Filename\s*:\s*</b>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex NeoDebridSize = new(
        """<b>\s*Filesize\s*:\s*</b>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly string[] NaughtyBlogSites =
        { "naughtyblog.my", "naughtyblog.org", "naughtyblog.co", "naughtyblog.me", "nablog.org", "naughtyblog.st" };
    private static readonly Regex NaughtyBlogPost = new(@"\A/[a-z0-9-]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NaughtyBlogHeading = new(
        """<h1\b[^>]*class=["'][^"']*\bpost-title\b[^"']*["'][^>]*>(?<value>.*?)</h1>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex NaughtyBlogEnd = new(
        """(?:<div\b[^>]*class=["'][^"']*\bcomments\b|function\s+validatecomment\s*\()""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsNeoDebridFile(Uri source) => IsPostVideoAddress(source, NeoDebrid) && NeoDebridFile.IsMatch(source.AbsolutePath);

    private async Task<Dictionary<string, object>> ReadNeoDebrid(string route, Dictionary<string, string> values, CancellationToken token)
    {
        var query = HttpUtility.ParseQueryString("");
        foreach (var value in values) query[value.Key] = value.Value;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(NeoDebridOrigin, "api/v2/" + route + "?" + query));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("NeoDebrid is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) throw new IOException("NeoDebrid did not accept the account or link request.");
        string body = (await ReadText(response.Content, token)).TrimStart();
        var data = body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
        string status = Get(data, "status");
        if (data == null || status != null && !status.Equals("success", StringComparison.OrdinalIgnoreCase))
            throw new IOException("NeoDebrid could not authorize this request.");
        return data;
    }

    private async Task<string> OpenNeoDebridAccount(SavedAccount account, CancellationToken token)
    {
        string secret = account.Secret() ?? "";
        if (secret.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && secret.Length > 7)
            return secret.Substring(7).Trim();
        if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0) throw new IOException("Enter the NeoDebrid sign-in.");
        var data = await ReadNeoDebrid("login", new Dictionary<string, string>
        {
            ["email"] = account.Name, ["password"] = secret
        }, token);
        return Get(data, "api_token") ?? throw new IOException("NeoDebrid did not issue an account token.");
    }

    private async Task CheckNeoDebrid(SavedAccount account, CancellationToken token)
    {
        var data = await ReadNeoDebrid("info", new Dictionary<string, string>
        {
            ["token"] = await OpenNeoDebridAccount(account, token)
        }, token);
        bool premium = Number(data, "timestamp") > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        account.EngineStatus = premium ? "Premium link generator" : "Free account";
        string traffic = Get(data, "traffic_left");
        account.EngineUnlimitedTraffic = string.Equals(traffic, "Unlimited", StringComparison.OrdinalIgnoreCase);
        account.EngineTraffic = ParseDataHuSize(traffic);
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateNeoDebrid(Uri source, SavedAccount account,
        CancellationToken token)
    {
        var data = await ReadNeoDebrid("download", new Dictionary<string, string>
        {
            ["token"] = await OpenNeoDebridAccount(account, token), ["link"] = source.AbsoluteUri
        }, token);
        var delivery = ReadMediaLink(NeoDebridOrigin, Get(data, "download"));
        if (delivery == null) throw new IOException("NeoDebrid did not publish a file link.");
        int chunks = (int)Math.Min(16, Math.Abs(Number(data, "chunks") is >= -16 and <= 16 ? Number(data, "chunks").Value : 1));
        return (delivery, new SavedHttpPolicy(true, chunks != 1, 0, MaximumChunks: chunks), null);
    }

    private async Task<Package> DiscoverNeoDebridFile(Uri source, string destination, CancellationToken token)
    {
        if (!IsNeoDebridFile(source)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), NeoDebrid, token);
        if (html == null) return null;
        string name = FilePageValue(NeoDebridTitle, html);
        if (name.Length == 0) name = EGalleryTitle(page, html);
        var package = new Package { Source = source, Name = name, Destination = destination };
        AddEGalleryFile(package, page, name, ParseDataHuSize(FilePageValue(NeoDebridSize, html)));
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedNeoDebrid(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account != null || saved.RequiresAccount || saved.GeneratedLinkProvider != null)
            return await ResolveQueuedGeneratedLink(saved, source, destination, account, token);
        var page = IsNeoDebridFile(saved.Url) ? saved.Url : IsNeoDebridFile(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverNeoDebridFile(page, destination, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenNeoDebridFile(file, range, cancellation, allowBrowser: false), token,
            !IsNeoDebridFile(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenNeoDebridFile(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(file.Url), NeoDebrid, token);
        if (html == null) throw new FileNotFoundException("NeoDebrid did not return the hosted file page.");
        var delivery = MirrorAnchors.Matches(html).Cast<Match>().Where(link =>
                Regex.IsMatch(link.Groups["attrs"].Value, @"\sdownload(?:\s|=|\z)", RegexOptions.IgnoreCase))
            .Select(link => ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attrs"].Value, "href")))
            .FirstOrDefault(address => address != null && !IsNeoDebridFile(address));
        if (delivery == null && allowBrowser && RequestBrowserLink != null)
        {
            var handled = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(handled.Address) && !IsNeoDebridFile(handled.Address)) delivery = handled.Address;
        }
        if (delivery == null) throw new IOException("Complete the NeoDebrid download step in your browser.");
        return await OpenKFileDelivery(file, delivery, range, token, page);
    }

    private async Task<IReadOnlyList<Package>> DiscoverNaughtyBlog(Uri source, string destination, CancellationToken token)
    {
        string site = NaughtyBlogSites.FirstOrDefault(domain => IsPostVideoAddress(source, domain));
        if (site == null || !NaughtyBlogPost.IsMatch(source.AbsolutePath) ||
            source.AbsolutePath.Trim('/').ToLowerInvariant() is "contact" or "webmasters") return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), site, token);
        if (html == null) return null;
        var title = NaughtyBlogHeading.Match(html);
        if (!title.Success) return null;
        string content = html.Substring(title.Index + title.Length);
        var end = NaughtyBlogEnd.Match(content);
        if (end.Success) content = content.Substring(0, end.Index);
        var links = MirrorAnchors.Matches(content).Cast<Match>()
            .Select(match => ReadMediaLink(page, ReadHtmlAttribute(match.Groups["attrs"].Value, "href")))
            .Where(address => address != null && !NaughtyBlogSites.Any(domain => IsPostVideoAddress(address, domain)))
            .Distinct().ToList();
        if (source.Fragment != "#nocaptcha" && RequestBrowserLink != null &&
            Regex.IsMatch(content, """\bdata-psid\s*=|["']recaptcha_key["']""", RegexOptions.IgnoreCase))
        {
            var handled = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(handled.Address) && !NaughtyBlogSites.Any(domain => IsPostVideoAddress(handled.Address, domain)))
                links.Add(handled.Address);
        }
        return await DiscoverBundleTargets(links, destination, token);
    }
}
