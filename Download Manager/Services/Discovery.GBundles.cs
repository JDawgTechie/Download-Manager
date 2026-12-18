using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string GetTo = "get-to.link";
    private static readonly Regex GetToPage = new(@"\A/[a-z0-9-]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GetComicsList = new(@"\A/share/uploads/[0-9]+/[0-9]+/[a-z0-9_-]+\.txt\z", RegexOptions.IgnoreCase);
    private static readonly Regex GetComicsContent = new("""<section\b[^>]*\bclass\s*=\s*["'][^"']*\bpost-contents\b[^"']*["'][^>]*>(?<body>.*?)(?:</section>|<strong>\s*(?:Screenshots|Notes))""", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex GetToContent = new("""<div\b[^>]*>\s*</p>(?<body>.*?)</div>""", RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static bool IsGetComics(Uri source) => source != null &&
        (IsPostVideoAddress(source, "getcomics.org") || IsPostVideoAddress(source, "getcomics.info"));

    private async Task<IReadOnlyList<Package>> DiscoverGetComics(Uri source, string destination, CancellationToken token)
    {
        if (!IsGetComics(source) || source.AbsolutePath == "/" || source.AbsolutePath.StartsWith("/page/", StringComparison.OrdinalIgnoreCase))
            return null;
        var root = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var pending = new Queue<(Uri Address, Uri Referrer)>();
        var seen = new HashSet<Uri>();
        var links = new HashSet<Uri>();
        var packages = new List<Package>();
        pending.Enqueue((root, null));
        string title = null;
        while (pending.Count > 0 && seen.Count < 60)
        {
            var (address, referrer) = pending.Dequeue();
            if (!seen.Add(address)) continue;
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            if (referrer != null) request.Headers.Referrer = referrer;
            if (GetComicsList.IsMatch(address.AbsolutePath))
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } redirect)
            {
                AddTarget(address, new Uri(address, redirect));
                continue;
            }
            if (!response.IsSuccessStatusCode) continue;
            if (!GetComicsList.IsMatch(address.AbsolutePath) && HasAnonymousAttachment(response))
            {
                var (_, name, size) = AnonymousAttachment(response);
                var package = new Package { Source = address, Destination = destination, Name = name };
                AddEGalleryFile(package, address, name, size);
                if (referrer != null)
                    package.Files[0].ProtectedHttpHeaders = ProtectSavedHttpRequest(address,
                        new Dictionary<string, string> { ["Referer"] = referrer.AbsoluteUri }, null);
                packages.Add(package);
                continue;
            }
            string html = await ReadText(response.Content, token);
            if (GetComicsList.IsMatch(address.AbsolutePath))
            {
                foreach (Match match in BundleUrl.Matches(WebUtility.HtmlDecode(html)))
                    if (Uri.TryCreate(match.Value, UriKind.Absolute, out var target)) AddTarget(address, target);
                continue;
            }
            if (ShareChallenge.IsMatch(html)) continue;
            title ??= EGalleryTitle(address, html).Replace(" | GetComics", "").Replace(" - GetComics", "");
            string content = GetComicsContent.Match(html).Groups["body"].Value;
            foreach (Match link in AlphaEpisodeAnchors.Matches(content.Length == 0 ? html : content))
            {
                string attrs = link.Groups["attributes"].Value;
                if (!Uri.TryCreate(address, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href")), out var target)) continue;
                if (content.Length == 0)
                {
                    string classes = ReadHtmlAttribute(attrs, "class");
                    if (classes.IndexOf("page-numbers", StringComparison.OrdinalIgnoreCase) < 0 &&
                        classes.IndexOf("pagination-button", StringComparison.OrdinalIgnoreCase) < 0 &&
                        !target.AbsolutePath.Contains("run.php-urls")) continue;
                }
                AddTarget(address, target);
            }
            if (html.IndexOf("redirected through this website from a suspicious source", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string encoded = address.Segments.Last().Trim('/');
                foreach (var target in ReadEncodedLinks(Uri.UnescapeDataString(encoded))) AddTarget(address, target);
            }
        }
        packages.AddRange(await DiscoverBundleTargets(links.Take(100), destination, token));
        foreach (var ftp in links.Where(uri => uri.Scheme == "ftp").Take(50))
        {
            try { packages.Add(await Discover(ftp, destination, null, token)); }
            catch (Exception error) when (!token.IsCancellationRequested && error is IOException or InvalidDataException or WebException) { }
        }
        foreach (var package in packages) if (!string.IsNullOrWhiteSpace(title)) package.Name = title;
        return packages;

        void AddTarget(Uri page, Uri target)
        {
            if (!IsPublicBundleTarget(target) || target == page || IsHost(target, "imgur.com") || IsHost(target, "windsplay.com") ||
                target.AbsolutePath is "/contact" or "/sitemap" or "/how-to-download") return;
            if (!IsGetComics(target)) links.Add(target);
            else if (target.Scheme == "https" && (target.AbsolutePath.Contains("run.php-urls") ||
                GetComicsList.IsMatch(target.AbsolutePath) || target.AbsolutePath.StartsWith("/page/", StringComparison.OrdinalIgnoreCase) ||
                FileNames.Category(target.AbsolutePath) != FileCategory.Other))
                pending.Enqueue((target, page));
        }
    }

    private async Task<IReadOnlyList<Package>> DiscoverGetTo(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, GetTo) || !GetToPage.IsMatch(source.AbsolutePath)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, GetTo, token);
        if (html == null) return null;
        Uri relay = ReadPublishedShortLink(page, html);
        if (relay != null && IsHost(relay, "ouo.io"))
        {
            if (RequestBrowserLink == null || source.Query.Length != 0) return null;
            var (selected, _) = await RequestBrowserLink(relay, token);
            if (!IsPublishedFileDelivery(selected)) return null;
            if (!IsHost(selected, GetTo)) return await DiscoverBundleTargets(new[] { selected }, destination, token);
            (page, html) = await ReadPublicVideoPost(selected, GetTo, token);
            if (html == null) return null;
        }
        string content = GetToContent.Match(html).Groups["body"].Value;
        var targets = new HashSet<Uri>();
        foreach (Match link in AlphaEpisodeAnchors.Matches(content.Length == 0 ? html : content))
        {
            var address = ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
            if (address != null && !IsHost(address, GetTo)) targets.Add(address);
        }
        foreach (Match link in BundleUrl.Matches(WebUtility.HtmlDecode(content)))
            if (Uri.TryCreate(link.Value, UriKind.Absolute, out var address) && IsDebridPublicLink(address) && !IsHost(address, GetTo))
                targets.Add(address);
        var packages = await DiscoverBundleTargets(targets.Take(60), destination, token);
        string name = EGalleryTitle(page, html);
        foreach (var package in packages) package.Name = name;
        return packages;
    }
}
