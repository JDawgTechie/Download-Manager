using System.Net;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex P3dPost = Route(@"/post/[0-9]+(?:/[a-z0-9_-]+)?");
    private static readonly Regex PRoleplayPost = Route(@"/[0-9]+-[a-z0-9_-]+\.html");
    private static bool IsRoleplayPost(Uri source) =>
        IsPostVideoAddress(source, "pornroleplay.org") && PRoleplayPost.IsMatch(source.AbsolutePath);
    private static readonly Regex P3dImage = Route(@"/post/[0-9]+/[a-f0-9]+\.(?:jpe?g|png|webp)");
    private static readonly Regex P3dEmbed = Route(@"/videos/embed/[a-f0-9-]+");
    private static readonly Regex P4kPost = Route(@"/(?!wp-content|category|tag|page)[a-z0-9-]+");
    private static readonly Regex PPostLinks = new("""<(?:a|iframe|img|video|source)\b(?<attrs>[^>]+)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PPostEmbed = new("""<iframe\b(?<attrs>[^>]+)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex P4kContent = new(
        """(?:<(?:div|article)\b[^>]*\bclass=["'][^"']*\b(?:entry|post-content|entry-content)\b[^"']*["'][^>]*>|<table\b[^>]*\bclass=["']dltable["'][^>]*>)(?<value>.*?)(?:</article>|class=["']crp_related|class=["']easySpoilerConclude|$)""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex P3dPublished = new("""["'](?<value>https?://[^"'<>]+/(?:post/[0-9]+/[a-f0-9]+\.(?:jpe?g|png|webp)|videos/embed/[a-f0-9-]+|embed/[0-9]+/[^"'<>]+))["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PAggregatorId = new(@"\A[a-z0-9_-]{1,120}\z", RegexOptions.IgnoreCase);
    private static readonly Regex PHubId = new(@"\Aph[a-f0-9]+\z", RegexOptions.IgnoreCase);

    private async Task<IReadOnlyList<Package>> DiscoverPPostLinks(Uri source, string destination, CancellationToken token)
    {
        string domain = IsPostVideoAddress(source, "porn3dx.com") && P3dPost.IsMatch(source.AbsolutePath) ? "porn3dx.com" :
            P4kPost.IsMatch(source.AbsolutePath) && IsPostVideoAddress(source, "porn4k.to") ? "porn4k.to" :
            P4kPost.IsMatch(source.AbsolutePath) && IsPostVideoAddress(source, "xxx-blog.to") ? "xxx-blog.to" :
            source.AbsolutePath == "/video" && IsPostVideoAddress(source, "pornado.co") ? "pornado.co" :
            source.AbsolutePath == "/video" && IsPostVideoAddress(source, "tubesafari.com") ? "tubesafari.com" : null;
        if (domain == null) return null;
        bool aggregator = domain is "pornado.co" or "tubesafari.com";
        if (aggregator)
        {
            var query = HttpUtility.ParseQueryString(source.Query);
            string id = query["id"];
            if (!PAggregatorId.IsMatch(id ?? "")) return null;
            if (PHubId.IsMatch(id) && query["d"] == null)
                return await DiscoverBundleTargets(new[] { new Uri("https://www.pornhub.com/embed/" + id) }, destination, token);
        }
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), domain, token);
        if (html == null) return null;
        string title = EGalleryTitle(page, html);
        var files = new Package { Source = source, Name = title, Destination = destination };
        var links = new HashSet<Uri>();
        var images = new HashSet<Uri>();
        if (domain == "porn3dx.com")
        {
            foreach (Match match in P3dPublished.Matches(html.Replace(@"\/", "/")))
                AddP3d(ReadMediaLink(page, match.Groups["value"].Value));
            foreach (Match tag in PPostLinks.Matches(html))
            {
                string attrs = tag.Groups["attrs"].Value;
                foreach (string name in new[] { "data-full-url", "href", "src" })
                    AddP3d(ReadMediaLink(page, ReadHtmlAttribute(attrs, name)));
            }
        }
        else if (aggregator)
            foreach (Match item in PPostEmbed.Matches(html))
            {
                string attrs = item.Groups["attrs"].Value;
                AddExternal(ReadMediaLink(page, ReadHtmlAttribute(attrs, "data-src")));
                AddExternal(ReadMediaLink(page, ReadHtmlAttribute(attrs, "src")));
            }
        else
        {
            string content = P4kContent.Match(html).Groups["value"].Value;
            if (content.Length == 0) content = html;
            foreach (Match tag in PPostLinks.Matches(content))
            {
                string attrs = tag.Groups["attrs"].Value;
                var uri = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                if (uri == null) continue;
                if ((IsHost(uri, "xxx-blog.to") || IsHost(uri, "porn4k.to")) && uri.AbsolutePath.TrimEnd('/') == "/download")
                {
                    string original = uri.Query.TrimStart('?');
                    if (original.StartsWith("url=", StringComparison.OrdinalIgnoreCase)) original = original.Substring(4);
                    AddExternal(ReadMediaLink(page, Uri.UnescapeDataString(original)));
                }
                else if (ReadHtmlAttribute(attrs, "target") == "_blank" || FileNames.Category(uri.AbsolutePath) is FileCategory.Archives or FileCategory.Video)
                    AddExternal(uri);
            }
        }
        var packages = new List<Package>();
        if (files.Files.Count > 0) packages.Add(files);
        if (links.Count > 0) packages.AddRange(await DiscoverBundleTargets(links.Take(100), destination, token));
        return packages.Count > 0 ? packages : null;

        void AddP3d(Uri address)
        {
            if (!IsPublishedFileDelivery(address)) return;
            if (IsHost(address, domain) && P3dImage.IsMatch(address.AbsolutePath) && images.Add(address))
                AddEGalleryFile(files, address, FileNames.Safe(Uri.UnescapeDataString(address.Segments.Last())));
            else if (IsMediaDelivery(address) || IsHost(address, domain) && P3dEmbed.IsMatch(address.AbsolutePath)) links.Add(address);
        }

        void AddExternal(Uri address)
        {
            if (IsPublicBundleTarget(address) && !IsPostVideoAddress(address, domain) &&
                !IsPostVideoAddress(address, "porn4k.to") && !IsPostVideoAddress(address, "xxx-blog.to")) links.Add(address);
        }
    }
}
