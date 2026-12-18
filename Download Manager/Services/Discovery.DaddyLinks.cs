using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string DaddyLinks = "lnk.snahp.eu";
    private static readonly Regex DaddyLinkPath = new(@"\A/[a-zA-Z0-9_.-]{1,160}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DaddyPublished = new(
        """<p\b[^>]*>\s*<a\b(?<attrs>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    internal Func<string, CancellationToken, Task<string>> RequestDaddyPassword { get; set; }

    private async Task<IReadOnlyList<Package>> DiscoverDaddyLinks(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, DaddyLinks) || !DaddyLinkPath.IsMatch(source.AbsolutePath)) return null;
        var origin = new Uri("https://" + DaddyLinks + "/");
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, source.PathAndQuery), jar, token, siteName: DaddyLinks);
        bool challenge = DaddyChallenge(html);
        if (!challenge && RequestDaddyPassword != null)
        {
            foreach (Match form in TakefileForms.Matches(html))
            {
                string attributes = form.Groups["attributes"].Value;
                if (!string.Equals(ReadHtmlAttribute(attributes, "method"), "post", StringComparison.OrdinalIgnoreCase) ||
                    !Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "action")), out var endpoint) ||
                    !IsTakefileOrigin(origin, endpoint)) continue;
                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                bool protectedLink = false;
                foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
                {
                    string attrs = input.Groups["attributes"].Value;
                    string name = ReadHtmlAttribute(attrs, "name");
                    if (name == "Pass1") protectedLink = true;
                    if (name.Length > 0 && ReadHtmlAttribute(attrs, "type").Equals("hidden", StringComparison.OrdinalIgnoreCase))
                        fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"));
                }
                if (!protectedLink) continue;
                string password = await RequestDaddyPassword(source.AbsolutePath.Trim('/'), token);
                if (string.IsNullOrEmpty(password)) throw new IOException("A password is required to open this link.");
                fields["Pass1"] = password;
                (page, html) = await ReadScopedMemberPage(origin, endpoint, jar, token, fields, DaddyLinks);
                challenge = DaddyChallenge(html);
                break;
            }
        }
        if (!challenge)
        {
            var links = DaddyPublished.Matches(html).Cast<Match>()
                .Select(tag => WebUtility.HtmlDecode(ReadHtmlAttribute(tag.Groups["attrs"].Value, "href")))
                .Select(value => value.Length > 0 && Uri.TryCreate(page, value, out var address) ? address : null)
                .Where(address => IsDebridPublicLink(address) && !IsHost(address, DaddyLinks));
            var packages = await DiscoverBundleTargets(links, destination, token);
            if (packages.Count > 0) return packages;
        }
        if (RequestBrowserLink == null) return null;
        var (selected, _) = await RequestBrowserLink(page, token);
        return IsDebridPublicLink(selected) && !IsHost(selected, DaddyLinks)
            ? await DiscoverBundleTargets(new[] { selected }, destination, token) : null;
    }

    private static bool DaddyChallenge(string html) => ShareChallenge.IsMatch(html) ||
        html.IndexOf("CaptchaSecurityImages.php", StringComparison.OrdinalIgnoreCase) >= 0 ||
        Regex.IsMatch(html, """\bname\s*=\s*["']security_code["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
}
