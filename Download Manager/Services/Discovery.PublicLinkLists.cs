using System.Net;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] PublicPasteHosts =
    {
        "compupaste.com", "lupaste.com", "pfree.gatonplayseries.com", "avohdlinks.latinomegahd.net",
        "hopepaste.download", "fullpaste.todofullxd.com", "box.sphinxanime.net", "multipaste.org"
    };
    private static readonly Regex PublicPasteKey = new(@"\A[a-zA-Z0-9-]{1,160}\z", RegexOptions.CultureInvariant);
    private static readonly Regex PublishedPaste = new(
        """<(?:div|section|pre)\b[^>]*\bclass\s*=\s*["'][^"']*\btab_content\b[^"']*["'][^>]*>(?<body>.*?)(?:wp-pagenavi|Reportar\s*</a>|</main>|\z)""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex PlainTextPaste = new(
        """<(?:pre|textarea)\b[^>]*>(?<text>.*?)</(?:pre|textarea)\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private async Task<IReadOnlyList<Package>> DiscoverPublicLinkList(Uri source, string destination, CancellationToken token)
    {
        if (source is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } || !IsWeb(source)) return null;
        bool canna = (IsHost(source, "canna-power.to") || IsHost(source, "canna.to")) &&
            source.AbsolutePath is "/links.php" or "/cpuser/links.php";
        string domain = canna ? (IsHost(source, "canna-power.to") ? "canna-power.to" : "canna.to") :
            PublicPasteHosts.FirstOrDefault(host => IsHost(source, host));
        if (domain == null) return null;
        var query = HttpUtility.ParseQueryString(source.Query);
        if (canna)
        {
            if (!long.TryParse(query["kat_id"], out long category) || category < 0 ||
                !long.TryParse(query["fileid"], out long file) || file <= 0) return null;
            query["action"] = "popup";
        }
        else if (source.AbsolutePath is not ("/" or "/index.php") ||
            query["v"] is not { } id || !PublicPasteKey.IsMatch(id)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "", Query = query.ToString() }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, domain, token);
        if (html != null)
        {
            var links = new HashSet<Uri>();
            string content = canna ? html : PublishedPaste.Match(html).Groups["body"].Value;
            foreach (Match markup in AlphaEpisodeAnchors.Matches(content))
            {
                string attributes = markup.Groups["attributes"].Value;
                if (canna && !ReadHtmlAttribute(attributes, "target").Equals("_blank", StringComparison.OrdinalIgnoreCase)) continue;
                string value = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
                if (Uri.TryCreate(page, value, out var link) && IsDebridPublicLink(link) && !IsHost(link, domain))
                    links.Add(link);
            }
            if (!canna)
            {
                foreach (Match block in PlainTextPaste.Matches(content))
                {
                    string visible = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(block.Groups["text"].Value, " "));
                    foreach (Match postedLink in BundleUrls.Matches(visible))
                        if (Uri.TryCreate(postedLink.Value, UriKind.Absolute, out var link) &&
                            IsDebridPublicLink(link) && !IsHost(link, domain)) links.Add(link);
                }
                foreach (Match form in TakefileForms.Matches(html))
                {
                    string action = WebUtility.HtmlDecode(ReadHtmlAttribute(form.Groups["attributes"].Value, "action"));
                    if (!Uri.TryCreate(action, UriKind.Absolute, out var local) ||
                        !local.IsLoopback || !IsWeb(local) || local.AbsolutePath is not ("/flash/addcrypted" or "/flash/addcrypted2")) continue;
                    var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
                    {
                        string attrs = input.Groups["attributes"].Value;
                        fields[ReadHtmlAttribute(attrs, "name")] = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"));
                    }
                    fields.TryGetValue("crypted", out var encrypted);
                    fields.TryGetValue("k", out var key);
                    fields.TryGetValue("jk", out var script);
                    links.UnionWith(DecodeCnlLinks(encrypted, key, script));
                }
            }
            var packages = await DiscoverBundleTargets(links, destination, token);
            if (packages.Count > 0) return packages;
        }
        if (RequestBrowserLink == null) return null;
        var (selected, _) = await RequestBrowserLink(page ?? address, token);
        token.ThrowIfCancellationRequested();
        return IsDebridPublicLink(selected) && !IsHost(selected, domain)
            ? await DiscoverBundleTargets(new[] { selected }, destination, token) : null;
    }
}
