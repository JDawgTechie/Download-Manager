using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] OuoDomains = { "ouo.io", "ouo.press", "ouo.today", "cpmlink.net", "uskip.me" };
    private static readonly Regex OuoPath = new(@"\A/(?:s/)?[a-z0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OuoTags = new(@"<(?:a|meta)\b[^>]*>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string OuoDomain(Uri address) => OuoDomains.FirstOrDefault(domain => IsPostVideoAddress(address, domain));

    private static Uri OuoTarget(Uri page, string value)
    {
        var target = ReadMediaLink(page, value);
        return IsPublicBundleTarget(target) && OuoDomain(target) == null ? target : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverOuo(Uri source, string destination, CancellationToken token)
    {
        string domain = OuoDomain(source);
        if (domain == null) return null;

        var query = HttpUtility.ParseQueryString(source.Query);
        string value = query["s"] ?? query["cr"];
        if (string.IsNullOrWhiteSpace(value) && !OuoPath.IsMatch(source.AbsolutePath)) return null;
        Uri target = null;
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out _))
            {
                try { value = new UTF8Encoding(false, true).GetString(DecodeBundleBase64(value.Replace(' ', '+'))); }
                catch (FormatException) { value = null; }
                catch (DecoderFallbackException) { value = null; }
            }
            if (Uri.TryCreate(value, UriKind.Absolute, out var decoded) && IsPublicBundleTarget(decoded) && OuoDomain(decoded) == null)
                target = decoded;
        }

        if (target == null)
        {
            var (page, redirect, html) = await ReadPublishedRelay(source, domain, token);
            target = OuoTarget(page, redirect?.AbsoluteUri);
            if (target == null && html != null && !ShareChallenge.IsMatch(html))
            {
                foreach (Match tag in OuoTags.Matches(html))
                {
                    string attributes = tag.Value;
                    if (string.Equals(ReadHtmlAttribute(attributes, "id"), "btn-main", StringComparison.OrdinalIgnoreCase))
                        target = OuoTarget(page, ReadHtmlAttribute(attributes, "href"));
                    if (string.Equals(ReadHtmlAttribute(attributes, "http-equiv"), "refresh", StringComparison.OrdinalIgnoreCase))
                    {
                        string content = ReadHtmlAttribute(attributes, "content") ?? "";
                        var refresh = Regex.Match(content, @"\A\s*[0-9]+\s*;\s*url\s*=\s*(.+)\z", RegexOptions.IgnoreCase);
                        if (refresh.Success) target = OuoTarget(page, refresh.Groups[1].Value.Trim().Trim('\'', '"'));
                    }
                    if (target != null) break;
                }
            }
            if (target == null && RequestBrowserLink != null)
            {
                var (selected, _) = await RequestBrowserLink(source, token);
                if (IsPublicBundleTarget(selected) && OuoDomain(selected) == null) target = selected;
            }
        }

        if (target == null) throw new IOException("The short link did not provide a destination.");
        return await DiscoverPackagesCore(target, destination, null, null, token, expandModSources: false);
    }
}
