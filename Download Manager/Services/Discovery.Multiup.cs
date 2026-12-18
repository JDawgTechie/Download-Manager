using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Multiup = "multiup.io";
    private const string MultiVip = "multivip.net";
    private static readonly Uri MultiupOrigin = new("https://multiup.io/");
    private static readonly Uri MultiVipApi = new("https://multivip.net/api.php");
    private static readonly string[] MultiupHosts = { Multiup, "multiup.eu", "multiup.org", "goflix.sbs" };
    private static readonly Regex MultiupProject = new(@"\A/project/(?<id>[a-f0-9]{32})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MultiupFile = new(
        @"\A/(?:[a-z]{2}/)?(?:(?:fichiers/)?download/|mirror/)?(?<id>[a-z0-9]{32})(?:[_/][^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MultiupLegacy = new(@"\A(?<id>[a-z0-9]{32})(?:_[^/]+)?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MultiupMirrorTag = new(@"<(?:a|button)\b(?<attrs>[^>]+)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MultiupMetaRedirect = new(
        """http-equiv=["']refresh["'][^>]*content=["'][^"'<>]*?\burl\s*=\s*(?<value>[^"'<>]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string MultiupDomain(Uri source) => MultiupHosts.FirstOrDefault(host => IsPostVideoAddress(source, host));

    private static string MultiupFileId(Uri source)
    {
        if (MultiupDomain(source) == null) return "";
        string id = MultiupFile.Match(source.AbsolutePath).Groups["id"].Value;
        return id.Length > 0 ? id : MultiupLegacy.Match(HttpUtility.ParseQueryString(source.Query)["lien"] ?? "").Groups["id"].Value;
    }

    private static bool IsMultiupCollection(Uri source) => MultiupDomain(source) != null &&
        (MultiupProject.IsMatch(source.AbsolutePath) || MultiupFileId(source).Length > 0);

    private async Task<IReadOnlyList<Package>> DiscoverMultiup(Uri source, string destination, CancellationToken token)
    {
        if (!IsMultiupCollection(source)) return null;
        string host = MultiupDomain(source);
        var origin = host is "multiup.org" or "goflix.sbs" ? MultiupOrigin : new Uri("https://" + host + "/");
        var jar = new CookieContainer();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (MultiupProject.IsMatch(source.AbsolutePath))
        {
            var (project, html) = await ReadScopedMemberPage(origin, new Uri(origin, source.AbsolutePath), jar, token, siteName: Multiup);
            foreach (Match link in MirrorAnchors.Matches(html ?? ""))
            {
                var address = ReadMediaLink(project, ReadHtmlAttribute(link.Groups["attrs"].Value, "href"));
                string id = MultiupFileId(address);
                if (id.Length > 0) ids.Add(id);
            }
        }
        else ids.Add(MultiupFileId(source));

        var packages = new List<Package>();
        foreach (string id in ids)
        {
            token.ThrowIfCancellationRequested();
            var start = new Uri(origin, "download/" + id);
            var (page, html) = await ReadScopedMemberPage(origin, start, jar, token, siteName: Multiup);
            if (html == null) continue;
            var mirrors = new Uri(origin, "en/mirror/" + id);
            var (action, fields) = ReadRegionalForm(origin, page, html,
                (target, form) => target.AbsolutePath.EndsWith("/mirror/" + id, StringComparison.OrdinalIgnoreCase) &&
                    HasPublishedFormField(form, "_csrf_token"));
            var (listing, contents) = await ReadScopedMemberPage(origin, action ?? mirrors, jar, token, fields, Multiup);
            var targets = new HashSet<Uri>();
            AddMultiupTargets(listing, contents, targets);
            if (targets.Count == 0 && RequestBrowserLink != null && ShareChallenge.IsMatch(contents ?? ""))
            {
                var handled = await RequestBrowserLink(mirrors, token);
                if (IsPublishedFileDelivery(handled.Address) && MultiupDomain(handled.Address) == null)
                    targets.Add(handled.Address);
            }
            var final = new List<Uri>();
            foreach (var target in targets)
            {
                if (MultiupDomain(target) == null) final.Add(target);
                else if (await ResolveMultiupMirror(target, token) is { } resolved) final.Add(resolved);
            }
            packages.AddRange(await DiscoverBundleTargets(final, destination, token));
        }
        return packages;
    }

    private static void AddMultiupTargets(Uri page, string html, HashSet<Uri> targets)
    {
        foreach (Match tag in MultiupMirrorTag.Matches(html ?? ""))
        {
            string attributes = tag.Groups["attrs"].Value;
            var link = ReadMediaLink(page, ReadHtmlAttribute(attributes, "link"));
            if (link != null && (MultiupDomain(link) == null || IsMultiupRelay(link))) targets.Add(link);
            var href = ReadMediaLink(page, ReadHtmlAttribute(attributes, "href"));
            if (IsMultiupRelay(href)) targets.Add(href);
        }
    }

    private static bool IsMultiupRelay(Uri address) => MultiupDomain(address) != null &&
        address.AbsolutePath.IndexOf("/redirect-to-host/", StringComparison.OrdinalIgnoreCase) >= 0;

    private async Task<Uri> ResolveMultiupMirror(Uri start, CancellationToken token)
    {
        var seen = new HashSet<Uri>();
        var page = start;
        while (IsMultiupRelay(page) && seen.Count < 6 && seen.Add(page))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, page);
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                page = ReadMediaLink(page, location.OriginalString);
            else if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html")
                page = ReadMediaLink(page, FilePageValue(MultiupMetaRedirect, await ReadText(response.Content, token)));
            else return null;
        }

        return IsPublishedFileDelivery(page) && MultiupDomain(page) == null ? page : null;
    }

    private async Task<Dictionary<string, object>> CallMultiup(string route, CookieContainer jar,
        Dictionary<string, string> fields, CancellationToken token)
    {
        var endpoint = new Uri(MultiupOrigin, "/api/" + route);
        var (_, response) = await ReadScopedMemberPage(MultiupOrigin, endpoint, jar, token, fields, Multiup,
            request => request.Headers.Accept.ParseAdd("application/json"));
        var data = response != null && response.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(response) : null;
        if (!string.Equals(Get(data, "error"), "success", StringComparison.OrdinalIgnoreCase) &&
            !(Get(data, "status") == "0" && string.IsNullOrEmpty(Get(data, "error"))))
            throw new IOException("MultiUp did not accept the account or download request.");
        return data;
    }

    private async Task<CookieContainer> OpenMultiup(SavedAccount account, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(account.Secret()))
            throw new IOException("Enter the MultiUp name and password.");
        var jar = new CookieContainer();
        var data = await CallMultiup("login", jar, new Dictionary<string, string>
        {
            ["username"] = account.Name, ["password"] = account.Secret()
        }, token);
        account.EngineStatus = string.Equals(Get(data, "account_type"), "premium", StringComparison.OrdinalIgnoreCase)
            ? "Premium link generator" : "Free link generator";
        return jar;
    }

    private async Task<string> GenerateMultiup(Uri source, SavedAccount account, CancellationToken token)
    {
        var jar = await OpenMultiup(account, token);
        var response = await CallMultiup("generate-debrid-link", jar, new Dictionary<string, string>
        {
            ["link"] = source.AbsoluteUri
        }, token);
        return Get(response, "debrid_link");
    }

    private async Task<Dictionary<string, object>> CallMultiVip(Uri source, SavedAccount account, CancellationToken token)
    {
        string key = account.Secret();
        if (string.IsNullOrWhiteSpace(key)) throw new IOException("Enter the MultiVIP key.");
        var query = HttpUtility.ParseQueryString("");
        query["apipass"] = "jd2";
        query["do"] = source == null ? "keycheck" : "addlink";
        query["vipkey"] = key;
        if (source != null)
        {
            query["ip"] = "";
            query["link"] = source.AbsoluteUri;
        }
        Uri endpoint = new(MultiVipApi, "?" + query);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException("MultiVIP did not accept the secure API request.");
        string body = (await ReadText(response.Content, token)).TrimStart();
        var data = body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
        if (data == null || !string.IsNullOrEmpty(Get(data, "error_txt")) || Get(data, "error") is "204" or "401" or "403")
            throw new IOException("MultiVIP rejected the key or could not prepare this download.");
        return data;
    }

    private async Task CheckMultiVip(SavedAccount account, CancellationToken token)
    {
        var data = await CallMultiVip(null, account, token);
        if (Number(data, "diedate") is not long expiry || expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new IOException("The MultiVIP key has expired or its expiry could not be verified.");
        if (Number(data, "points") is long points && points >= 0 && points <= long.MaxValue / 1024)
            account.EngineTraffic = points * 1024;
        account.EngineStatus = Number(data, "limit") == 0 ? "Premium VIP key" : "Free VIP key";
    }
}
