using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string MyCima = "mycima.cc";
    private const string MyDaddy = "mydaddy.cc";
    private const string MyDebrid = "mydebrid.com";
    private static readonly Uri MyDebridApi = new("https://api.mydebrid.com/v1/");
    private static readonly Regex MyCimaPath = new(@"\A/[a-z]+\.php\z", RegexOptions.IgnoreCase);
    private static readonly Regex MyCimaId = new(@"\A[a-z0-9]{1,80}\z", RegexOptions.IgnoreCase);
    private static readonly Regex MyCimaBlocks = new(
        """<div\b[^>]*\bid=["'](?<id>pm-download|Season[0-9]+)["'][^>]*>(?<body>.*?)</div>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex MyDaddyPath = new(@"\A/video/[a-z0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MyDaddySource = new(
        """<source\b(?<attrs>[^>]+)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MyDaddyQuality = new(
        @"(?<value>[0-9]{3,4})(?:p)?(?:\.mp4|\b)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MyDaddyComponents = new(
        """["']nrpuv["']\s*,\s*(?<server>[a-z0-9_$]+)\s*\+\s*["']pubs/["']\s*\+\s*(?<id>[a-z0-9_$]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsMyCima(Uri source) => IsPostVideoAddress(source, MyCima) && MyCimaPath.IsMatch(source.AbsolutePath) &&
        MyCimaId.IsMatch(HttpUtility.ParseQueryString(source.Query)["vid"] ?? "");

    private async Task<IReadOnlyList<Package>> DiscoverMyCima(Uri source, string destination, CancellationToken token)
    {
        if (!IsMyCima(source)) return null;
        var query = HttpUtility.ParseQueryString(source.Query);
        string vid = query["vid"];
        string season = query["season"];
        var start = new UriBuilder(JPublicAddress(source)) { Path = "/downloads.php", Query = "vid=" + Uri.EscapeDataString(vid) }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, MyCima, token);
        if (html == null) return null;
        string section = season == null ? "pm-download" : "Season" + season;
        var links = MyCimaBlocks.Matches(html).Cast<Match>()
            .Where(block => block.Groups["id"].Value.Equals(section, StringComparison.OrdinalIgnoreCase))
            .SelectMany(block => MirrorAnchors.Matches(block.Groups["body"].Value).Cast<Match>())
            .Select(anchor => ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attrs"].Value, "href")))
            .Where(address => address != null && address != page).Distinct().ToArray();
        var packages = new List<Package>();
        foreach (var link in links)
        {
            if (season != null && IsMyCima(link))
            {
                string episodeId = HttpUtility.ParseQueryString(link.Query)["vid"];
                var episodePage = new UriBuilder(link) { Query = "vid=" + Uri.EscapeDataString(episodeId) }.Uri;
                var episode = await DiscoverMyCima(episodePage, destination, token);
                if (episode != null) packages.AddRange(episode);
            }
        }
        packages.AddRange(await DiscoverBundleTargets(links.Where(address => !IsMyCima(address)), destination, token));
        return packages;
    }

    private static bool IsMyDaddy(Uri address) => IsPostVideoAddress(address, MyDaddy) && MyDaddyPath.IsMatch(address.AbsolutePath);

    private static string MyDaddyVariable(string html, string variable) => Regex.Match(html,
        @"(?<![\w$])" + Regex.Escape(variable) + """\s*=\s*["'](?<value>[^"'<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)).Groups["value"].Value;

    private async Task<(Uri Page, Uri Media, string Title)> ReadMyDaddy(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), MyDaddy, token);
        if (html == null) return default;
        html = html.Replace(@"\/", "/").Replace("\\\"", "\"");
        var parts = MyDaddyComponents.Match(html);
        string prefix = null;
        if (parts.Success)
        {
            string server = MyDaddyVariable(html, parts.Groups["server"].Value);
            string id = MyDaddyVariable(html, parts.Groups["id"].Value);
            if (server.Length > 0 && MyCimaId.IsMatch(id)) prefix = server.TrimEnd('/') + "/pubs/" + id + "/";
        }
        var media = MyDaddySource.Matches(html).Cast<Match>()
            .Select(match => ReadHtmlAttribute(match.Groups["attrs"].Value, "src"))
            .Select(value => prefix != null && value.StartsWith("nrpuv", StringComparison.Ordinal) ? prefix + value.Substring(5) : value)
            .Select(value => (Address: ReadMediaLink(page, value), Quality: MyDaddyQuality.Match(value).Groups["value"].Value))
            .Where(sourceItem => sourceItem.Address != null && !sourceItem.Address.AbsolutePath.Contains("/nrpuv"))
            .OrderByDescending(sourceItem => int.TryParse(sourceItem.Quality, out int quality) ? quality : 0)
            .Select(sourceItem => sourceItem.Address).FirstOrDefault() ?? HPublishedVideo(page, html).FirstOrDefault();
        return (page, media, EGalleryTitle(page, html));
    }

    private async Task<Package> DiscoverMyDaddy(Uri source, string destination, CancellationToken token)
    {
        var (page, media, title) = await ReadMyDaddy(source, token);
        if (media == null) return null;
        if (FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            return await DiscoverHlsPackage(page, media, title, destination, token, page);
        var package = new Package { Source = source, Name = title, Destination = destination };
        AddEGalleryFile(package, page, title + ".mp4");
        return package;
    }

    private async Task<HttpResponseMessage> OpenMyDaddy(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _) = await ReadMyDaddy(file.Url, token);
        if (media == null) throw new IOException("The site did not renew the requested video.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private async Task<Dictionary<string, object>> CallMyDebrid(string route, Dictionary<string, string> fields, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(MyDebridApi, route));
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = new FormUrlEncodedContent(fields);
        using var response = await SendForHeaders(request, token);
        string body = (await ReadText(response.Content, token)).TrimStart();
        var data = body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
        string error = Get(data, "error");
        if (error == "FILE_NOT_FOUND") throw new FileNotFoundException("MyDebrid could not find the requested file.");
        if (!response.IsSuccessStatusCode || !ArdFlag(data, "success"))
            throw new IOException(error is "TOKEN_EXPIRED" or "INVALID_TOKEN" ? "The MyDebrid session expired." :
                error is "LIMIT_EXCEEDED" or "HOST_UNAVAILABLE" ? "MyDebrid could not prepare this host link right now." :
                "MyDebrid did not accept the account or request.");
        return data;
    }

    private async Task<string> OpenMyDebrid(SavedAccount account, CancellationToken token)
    {
        string secret = account.Secret() ?? "";
        if (secret.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return secret.Substring(7).Trim();
        if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0) throw new IOException("Enter the MyDebrid sign-in.");
        var data = await CallMyDebrid("login", new Dictionary<string, string>
        {
            ["username"] = account.Name, ["password"] = secret
        }, token);
        string access = Get(data, "token");
        if (string.IsNullOrEmpty(access)) throw new IOException("MyDebrid did not issue an account token.");
        return access;
    }

    private async Task CheckMyDebrid(SavedAccount account, CancellationToken token)
    {
        string access = await OpenMyDebrid(account, token);
        var data = await CallMyDebrid("account-status", new Dictionary<string, string> { ["token"] = access }, token);
        bool premium = string.Equals(Get(data, "accountType"), "premium", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Get(data, "expiryDate"), "expired", StringComparison.OrdinalIgnoreCase);
        account.EngineStatus = premium ? "Premium link generator" : "Free account";
        account.EngineUnlimitedTraffic = premium;
    }

    private async Task<string> GenerateMyDebrid(Uri source, SavedAccount account, CancellationToken token)
    {
        string access = await OpenMyDebrid(account, token);
        var data = await CallMyDebrid("get-download-url", new Dictionary<string, string>
        {
            ["token"] = access, ["fileUrl"] = source.AbsoluteUri
        }, token);
        return Get(data, "downloadUrl");
    }
}
