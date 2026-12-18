using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string FreeLoops = "free-loops.com";
    private const string FirstUrl = "firsturl.de";
    private const string FreeTp = "freetp.org";
    private const string Fstore = "fstore.biz";
    private const string FastCo = "fuckingfast.co";
    private const string FreeVidz = "freefuckvidz.com";
    private static readonly Regex LoopsPage = new(@"\A/(?<id>[0-9]{1,18})[a-z0-9-]{1,200}\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex FirstUrlPath = new(@"\A/[a-z0-9]{7}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FirstUrlDestination = new("""\blocation\.href\s*=\s*(?<q>["'])(?<link>https?://[^<>"'\s]+)\k<q>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FreeTpPage = new(@"\A/getfile-(?<id>[0-9]{1,20})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FreeTpName = new(@"Имя:\s*</b></font>\s*(?<value>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FreeTpSize = new(@"Размер:\s*</b></font>\s*(?<value>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FstorePage = new(@"\A/file/[a-z0-9]{12}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FstoreMeta = new(@"<title>\s*Download File\s+(?<title>[^<]+?)\s*\((?<size>[0-9][^()<]+)\)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FastCoPage = new(@"\A/(?<id>[a-z0-9]{12})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FastCoSize = new(@"Size\s*[:-]\s*(?<value>[^<|]+)\s*\|", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FastCoDirect = new("""\bwindow\.open\(\s*["'](?<url>https://[^"'\s<>]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FreeVidzPage = new(@"\A/free-porn/[0-9]{1,20}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FreeVidzMedia = new("""["'](?:[0-9]{3,4}p|hd|sd)["'](?:\s*,\s*url)?\s*:\s*["'](?<url>https://[^'<>"\s]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<IReadOnlyList<Package>> DiscoverOtherFLinks(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (expand && (IsPostVideoAddress(source, FirstUrl) || IsPostVideoAddress(source, "firsturl.net")) && FirstUrlPath.IsMatch(source.AbsolutePath) &&
            !source.AbsolutePath.Trim('/').Equals("kontakt", StringComparison.OrdinalIgnoreCase))
        {
            var start = new Uri("https://" + FirstUrl + source.AbsolutePath);
            using var request = new HttpRequestMessage(HttpMethod.Get, start);
            using var response = await SendForHeaders(request, token);
            Uri target = null;
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                Uri.TryCreate(start, location, out target);
            else if (response.IsSuccessStatusCode)
            {
                string redirectPage = await ReadText(response.Content, token);
                string value = FirstUrlDestination.Match(redirectPage).Groups["link"].Value;
                Uri.TryCreate(WebUtility.HtmlDecode(value), UriKind.Absolute, out target);
            }
            return IsDebridPublicLink(target) && !IsHost(target, FirstUrl) && !IsHost(target, "firsturl.net") ?
                await DiscoverBundleTargets(new[] { target }, destination, token) : null;
        }

        if (expand && IsPostVideoAddress(source, FreeLoops) && LoopsPage.Match(source.AbsolutePath) is { Success: true } loop)
        {
            var address = new Uri("https://" + FreeLoops + "/force-audio.php?id=" + loop.Groups["id"].Value);
            var package = await DiscoverHttpAttachment(source, address, destination, token,
                candidate => candidate.Scheme == "https" && IsPostVideoAddress(candidate, FreeLoops), preferGet: true, allowInline: true);
            return package == null ? null : new[] { package };
        }

        string site = OtherFFileProvider(source);
        if (site == null) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "", Host = site == Fstore ? Fstore : source.Host }.Uri;
        var (effective, html) = await ReadPublicVideoPost(page, site, token);
        if (html == null) return null;
        var fstore = FstoreMeta.Match(html);
        string name = site == FreeTp ? FilePageValue(FreeTpName, html) :
            site == Fstore && fstore.Success ? WebUtility.HtmlDecode(fstore.Groups["title"].Value).Trim() :
            site == FastCo && source.Fragment.Length > 1 ? Uri.UnescapeDataString(source.Fragment.Substring(1)) : EGalleryTitle(effective, html);
        if (name.Length == 0) name = EGalleryTitle(effective, html);
        string sizeLabel = site == FreeTp ? FilePageValue(FreeTpSize, html) :
            site == FastCo ? FilePageValue(FastCoSize, html) : site == Fstore ? fstore.Groups["size"].Value : "";
        long? size = ParseDataHuSize(sizeLabel);
        var result = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        if (site == FreeVidz)
        {
            var links = new HashSet<Uri>();
            foreach (Match tokenMatch in FreeVidzMedia.Matches(html).Cast<Match>().Concat(FilmMediaReference.Matches(html).Cast<Match>()))
                if (Uri.TryCreate(WebUtility.HtmlDecode(tokenMatch.Groups["url"].Value), UriKind.Absolute, out var direct) &&
                    IsPublishedFileDelivery(direct)) links.Add(direct);
            foreach (Match tag in FPublishedTags.Matches(html))
                if (Uri.TryCreate(effective, WebUtility.HtmlDecode(ReadHtmlAttribute(tag.Groups["attrs"].Value, "src")), out var direct) &&
                    IsPublishedFileDelivery(direct)) links.Add(direct);
            foreach (Uri direct in links.OrderByDescending(EMediaQuality))
            {
                string extension = FileNames.Extension(direct.AbsolutePath).ToLowerInvariant();
                if (extension == ".m3u8")
                {
                    var stream = await DiscoverHlsPackage(effective, direct, name, destination, token);
                    if (stream != null) return new[] { stream };
                }
                else if (extension is ".mp4" or ".webm")
                {
                    AddEGalleryFile(result, direct, name + extension);
                    return new[] { result };
                }
            }
            return null;
        }
        AddEGalleryFile(result, page, name, size);
        var file = result.Files[0];
        file.HasEstimatedSize = size.HasValue && IsFFileSizeEstimate(sizeLabel);
        file.FFilePage = new PublishedFilePage(site, page, null, null);
        file.HttpPolicy = new SavedHttpPolicy(true, site != FreeTp, 0);
        return new[] { result };
    }

    private static string OtherFFileProvider(Uri source) =>
        IsPostVideoAddress(source, FreeTp) && FreeTpPage.IsMatch(source.AbsolutePath) ? FreeTp :
            (IsPostVideoAddress(source, Fstore) || IsPostVideoAddress(source, "uploadfree.info") || IsPostVideoAddress(source, "2speed.net")) &&
                FstorePage.IsMatch(source.AbsolutePath) ? Fstore :
            IsPostVideoAddress(source, FastCo) && FastCoPage.IsMatch(source.AbsolutePath) ? FastCo :
            IsPostVideoAddress(source, FreeVidz) && FreeVidzPage.IsMatch(source.AbsolutePath) ? FreeVidz : null;
    private async Task<DownloadFile> ResolveQueuedFreeVidz(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        var page = OtherFFileProvider(saved.Url) == FreeVidz ? saved.Url : OtherFFileProvider(source) == FreeVidz ? source : null;
        if (page == null || saved.RequiresAccount) return null;
        var package = (await DiscoverOtherFLinks(page, destination, false, token))?.SingleOrDefault();
        if (package == null) return null;
        if (IsPublishedFileDelivery(saved.Url) && OtherFFileProvider(saved.Url) != FreeVidz)
            package.Files.RemoveAll(file => file.Url.AbsolutePath != saved.Url.AbsolutePath);
        return await MatchQueuedPublishedMedia(saved, package, IsPublishedFileDelivery, token, requireName: true);
    }

    private async Task<Uri> ResolveOtherFFile(PublishedFilePage saved, CancellationToken token)
    {
        var page = saved.Page;
        if (saved.Provider == FreeTp)
        {
            var match = FreeTpPage.Match(page.AbsolutePath);
            return match.Success ? new Uri(page, "/engine/download.php?id=" + match.Groups["id"].Value + "&area=") : null;
        }
        var (_, html) = await ReadPublicVideoPost(page, saved.Provider, token);
        if (html == null || ShareChallenge.IsMatch(html)) return null;
        if (saved.Provider == FastCo)
        {
            var match = FastCoPage.Match(page.AbsolutePath);
            if (!match.Success) return null;
            if (Uri.TryCreate(WebUtility.HtmlDecode(FastCoDirect.Match(html).Groups["url"].Value), UriKind.Absolute, out var publicLink) &&
                IsPublishedFileDelivery(publicLink)) return publicLink;
            string route = "/f/" + match.Groups["id"].Value + "/go";
            if (html.IndexOf(route, StringComparison.Ordinal) < 0) return null;
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(page, route)) { Content = new FormUrlEncodedContent(Array.Empty<KeyValuePair<string, string>>()) };
            request.Headers.Referrer = page;
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode || !response.Headers.TryGetValues("Hx-Redirect", out var headers)) return null;
            return Uri.TryCreate(page, headers.FirstOrDefault(), out var redirected) && IsPublishedFileDelivery(redirected) ? redirected : null;
        }
        foreach (Match item in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = item.Groups["attributes"].Value;
            string label = AlphaMarkupTags.Replace(item.Groups["label"].Value, "").Trim();
            if (!label.StartsWith("Download", StringComparison.OrdinalIgnoreCase)) continue;
            if (Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href")), out var delivery) &&
                IsPublishedFileDelivery(delivery) && delivery != page && !FstorePage.IsMatch(delivery.AbsolutePath)) return delivery;
        }
        return null;
    }
}
