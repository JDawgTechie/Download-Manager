using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] JioUploadHosts = { "jioupload.com", "jioupload.xyz", "zoroly.lol", "ajdown.space", "domesy.lol" };
    private static readonly Regex JioUploadPath = new(@"\A/(?<id>[a-z0-9]{10,})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex JioUploadDetail = new(
        """File\s+(?<key>name|size):\s*</b>\s*</span>\s*<span\b[^>]*>(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JioUploadTitle = new("""<h5\b[^>]*>\s*(?:About\s+)?(?<title>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JioUploadConfig = new("""\bconst\s+downloadConfig\s*=\s*(?<json>\{[^}]*\})""",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static string JioUploadSite(Uri address) => JioUploadHosts.FirstOrDefault(domain => IsPostVideoAddress(address, domain));
    private static string JioUploadId(Uri address) => JioUploadSite(address) == null ? "" : JioUploadPath.Match(address.AbsolutePath).Groups["id"].Value;

    private async Task<Package> DiscoverJioUpload(Uri source, string destination, CancellationToken token)
    {
        string id = JioUploadId(source);
        if (id.Length == 0) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), JioUploadSite(source), token);
        if (html == null) return null;
        var details = JioUploadDetail.Matches(html).Cast<Match>().ToLookup(match => match.Groups["key"].Value,
            match => WebUtility.HtmlDecode(match.Groups["value"].Value).Trim(), StringComparer.OrdinalIgnoreCase);
        string name = details["name"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(name)) name = WebUtility.HtmlDecode(JioUploadTitle.Match(html).Groups["title"].Value).Trim();
        if (string.IsNullOrWhiteSpace(name)) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        AddEGalleryFile(package, page, name, ParseDataHuSize(details["size"].FirstOrDefault()));
        return package;
    }

    private async Task<HttpResponseMessage> OpenJioUpload(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        var page = JPublicAddress(file.Url);
        string id = JioUploadId(page);
        var origin = new Uri(page.GetLeftPart(UriPartial.Authority));
        var cookies = new CookieContainer();
        var (loaded, html) = await ReadScopedMemberPage(origin, page, cookies, token, siteName: "JioUpload");
        Uri delivery = ReadJioPublishedDownload(loaded, html);
        if (delivery == null && await SubmitJioDownloadForm(origin, loaded, html, cookies, token) is { } prepared)
        {
            delivery = ReadJioPublishedDownload(loaded, prepared);
            if (delivery == null)
            {
                string csrf = JpgMetaLink.Matches(prepared).Cast<Match>().Select(tag => tag.Groups["attrs"].Value)
                    .Where(attrs => ReadHtmlAttribute(attrs, "name") == "csrf-token")
                    .Select(attrs => WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "content"))).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(csrf))
                {
                    cookies.SetCookies(origin, "rqf=" + id);
                    var generate = new Uri(origin, id + "/file/generate");
                    using var request = new HttpRequestMessage(HttpMethod.Post, generate) { Content = new StringContent("") };
                    request.Headers.Accept.ParseAdd("application/json");
                    request.Headers.Referrer = loaded;
                    request.Headers.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
                    request.Headers.Add("X-Requested-With", "XMLHttpRequest");
                    request.Headers.Add("X-CSRF-Token", csrf);
                    request.Headers.TryAddWithoutValidation("Cookie", cookies.GetCookieHeader(generate));
                    using var response = await SendForHeaders(request, token);
                    if (response.IsSuccessStatusCode)
                    {
                        string text = await ReadText(response.Content, token);
                        if (text.TrimStart().StartsWith("{", StringComparison.Ordinal))
                            delivery = ReadMediaLink(loaded, Get(Parse(text), "download_link"));
                    }
                }
            }
        }
        if (delivery == null && allowBrowser && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(loaded, token);
            if (IsPublishedFileDelivery(selected) && selected != loaded && JioUploadId(selected).Length == 0)
                delivery = selected;
        }
        if (delivery == null) throw new IOException("Complete the JioUpload download step in the browser.");
        var result = await GetFollowing(delivery, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("The file redirected to an invalid address.");
            if (target.Host == delivery.Host) request.Headers.Referrer = loaded;
            if (IsTakefileOrigin(origin, target))
            {
                string cookie = cookies.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range(request, target);
        });
        if (result.IsSuccessStatusCode && IsUnexpectedHtml(result, file))
        {
            using (result) throw new IOException("JioUpload returned a page instead of the file.");
        }
        return result;
    }

    private static Uri ReadJioPublishedDownload(Uri page, string html)
    {
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = anchor.Groups["attributes"].Value;
            if (JpgDownloadAttribute.IsMatch(attrs) &&
                ReadMediaLink(page, ReadHtmlAttribute(attrs, "href")) is { } candidate &&
                candidate != page && JioUploadId(candidate).Length == 0) return candidate;
        }
        return null;
    }

    private async Task<string> SubmitJioDownloadForm(Uri origin, Uri page, string html, CookieContainer cookies, CancellationToken token)
    {
        var config = JioUploadConfig.Match(html);
        if (!config.Success || Number(Parse(config.Groups["json"].Value), "captcha") != 0 || ShareChallenge.IsMatch(html)) return null;
        foreach (Match form in TakefileForms.Matches(html))
        {
            string attrs = form.Groups["attributes"].Value;
            if (ReadHtmlAttribute(attrs, "id") != "down_2Form" ||
                !ReadHtmlAttribute(attrs, "method").Equals("post", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "action")), out var action) ||
                !IsTakefileOrigin(origin, action)) continue;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
            {
                string attributes = input.Groups["attributes"].Value;
                string name = ReadHtmlAttribute(attributes, "name");
                if (name.Length > 0 && ReadHtmlAttribute(attributes, "type") == "hidden")
                    fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "value"));
            }
            var (_, result) = await ReadScopedMemberPage(origin, action, cookies, token, fields, "JioUpload",
                request => request.Headers.Referrer = page);
            return result;
        }
        return null;
    }
}
