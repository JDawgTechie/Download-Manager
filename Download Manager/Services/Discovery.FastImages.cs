using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string FestivalPictures = "festivalohnebands.de";
    private static readonly Regex FastPicView = new(@"\A/(?:full)?view/(?:[^/]+/)*[^/]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex FastPicImage = new(@"\A/big/[^/]+/[^/]+/[^/]+/_?[0-9a-f]{32}\.[a-z]+\z", RegexOptions.IgnoreCase);
    private static readonly Regex FestivalPath = new(@"\A/bilder(?:/(?<gallery>[\w-]{1,150}))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FestivalGrid = new("""\bdata-vc-grid-settings\s*=\s*(?<q>["'])(?<settings>.*?)\k<q>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FestivalNonce = new("""\bdata-vc-public-nonce\s*=\s*["'](?<nonce>[A-Za-z0-9]{1,64})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FestivalUploads = new("""/wp-content/uploads/[^<>"'\s?#,]+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsFastPic(Uri address) => IsPostVideoAddress(address, "fastpic.org") || IsPostVideoAddress(address, "fastpic.ru");

    private async Task<DownloadFile> ResolveQueuedFastPic(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        bool IsPage(Uri address) => IsFastPic(address) && FastPicView.IsMatch(address.AbsolutePath);
        bool IsImage(Uri address) => IsFastPic(address) && FastPicImage.IsMatch(address.AbsolutePath);
        var original = IsPage(file.Url) ? file.Url : IsPage(source) ? source : IsImage(file.Url) ? file.Url : null;
        if (original == null || file.RequiresAccount) return null;
        var current = (await DiscoverFastImages(original, destination, false, token))?.Files.SingleOrDefault();
        if (current == null || !IsImage(current.Url) || IsImage(file.Url) && current.Url.AbsolutePath != file.Url.AbsolutePath ||
            !string.Equals(file.Name, current.Name, StringComparison.OrdinalIgnoreCase)) return null;
        return RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file));
    }

    private async Task<Package> DiscoverFastImages(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (IsFastPic(source) && (FastPicView.IsMatch(source.AbsolutePath) || FastPicImage.IsMatch(source.AbsolutePath)))
        {
            Uri page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            var visited = new HashSet<Uri>();
            while (page != null && visited.Count < 4 && visited.Add(page))
            {
                using var response = await GetFollowing(page, token, (_, target) =>
                {
                    if (target.Scheme != "https" || !IsFastPic(target)) throw new InvalidDataException("FastPic redirected outside its image service.");
                });
                if (!response.IsSuccessStatusCode) return null;
                page = response.RequestMessage.RequestUri;
                string media = response.Content.Headers.ContentType?.MediaType;
                if (media?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true && FastPicImage.IsMatch(page.AbsolutePath))
                {
                    var package = new Package { Source = source, Destination = destination };
                    AddEGalleryFile(package, page, size: response.Content.Headers.ContentLength);
                    return package;
                }
                if (media != "text/html") return null;
                string html = await ReadText(response.Content, token);
                Uri next = null;
                foreach (Match match in AlphaEpisodeAnchors.Matches(html))
                {
                    string link = ReadHtmlAttribute(match.Groups["attributes"].Value, "href");
                    if (Uri.TryCreate(page, WebUtility.HtmlDecode(link), out var target) && IsFastPic(target) &&
                        (FastPicImage.IsMatch(target.AbsolutePath) || FastPicView.IsMatch(target.AbsolutePath) && !visited.Contains(target)))
                    {
                        next = target;
                        if (FastPicImage.IsMatch(target.AbsolutePath)) break;
                    }
                }
                foreach (Match match in EhTags.Matches(html))
                {
                    string image = ReadHtmlAttribute(match.Groups["attrs"].Value, "src");
                    if (!Uri.TryCreate(page, WebUtility.HtmlDecode(image), out var target) || !IsFastPic(target) || !FastPicImage.IsMatch(target.AbsolutePath)) continue;
                    next = target;
                    break;
                }
                page = next == null ? null : new UriBuilder(next) { Scheme = "https", Port = -1 }.Uri;
            }
            return null;
        }

        if (!expand || !IsPostVideoAddress(source, FestivalPictures) || !FestivalPath.IsMatch(source.AbsolutePath)) return null;
        Uri start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (index, indexHtml) = await ReadPublicVideoPost(start, FestivalPictures, token);
        if (indexHtml == null) return null;
        var galleries = new HashSet<Uri> { index };
        if (!FestivalPath.Match(index.AbsolutePath).Groups["gallery"].Success)
        {
            foreach (Match match in AlphaEpisodeAnchors.Matches(indexHtml))
            {
                var gallery = PublicPostMediaLink(index, ReadHtmlAttribute(match.Groups["attributes"].Value, "href"), FestivalPictures);
                if (gallery != null && FestivalPath.Match(gallery.AbsolutePath).Groups["gallery"].Success) galleries.Add(gallery);
            }
        }
        var result = new Package { Source = source, Destination = destination, Name = "FoB" };
        var images = new HashSet<Uri>();
        foreach (Uri gallery in galleries.Take(100))
        {
            var (page, html) = gallery == index ? (index, indexHtml) : await ReadPublicVideoPost(gallery, FestivalPictures, token);
            if (html == null) continue;
            string slug = FestivalPath.Match(page.AbsolutePath).Groups["gallery"].Value;
            string year = Regex.Match(slug, @"[0-9]{4}").Value;
            string folder = year.Length == 0 ? slug.Replace('-', ' ') : year;
            AddImages(html);
            string nonce = FestivalNonce.Match(html).Groups["nonce"].Value;
            if (nonce.Length == 0) continue;
            foreach (Match grid in FestivalGrid.Matches(html).Cast<Match>().Take(100))
            {
                var settings = Parse(WebUtility.HtmlDecode(grid.Groups["settings"].Value));
                string action = Get(settings, "action");
                string post = Get(settings, "page_id");
                if (action is not ("vc_get_vc_grid_data" or "vc_get_vc_grid_data_ajax") || !long.TryParse(post, out _)) continue;
                var fields = new Dictionary<string, string>
                {
                    ["action"] = action, ["vc_action"] = "vc_get_vc_grid_data", ["vc_post_id"] = post,
                    ["_vcnonce"] = nonce, ["data[visible_pages]"] = "5", ["tag"] = Get(settings, "tag") ?? ""
                };
                foreach (string key in new[] { "page_id", "style", "action", "shortcode_id", "items_per_page", "tag" })
                    fields["data[" + key + "]"] = Get(settings, key) ?? "";
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(page, "/wp-admin/admin-ajax.php"))
                {
                    Content = new FormUrlEncodedContent(fields)
                };
                request.Headers.Referrer = page;
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                request.Headers.TryAddWithoutValidation("Origin", page.GetLeftPart(UriPartial.Authority));
                using var response = await SendForHeaders(request, token);
                if (response.IsSuccessStatusCode) AddImages(await ReadText(response.Content, token));
            }

            void AddImages(string markup)
            {
                foreach (Match match in FestivalUploads.Matches(WebUtility.HtmlDecode(markup).Replace(@"\/", "/")))
                {
                    if (!Uri.TryCreate(page, match.Value, out var asset) || FileNames.Category(asset.AbsolutePath) != FileCategory.Images || !images.Add(asset)) continue;
                    AddEGalleryFile(result, asset);
                    result.Files[result.Files.Count - 1].RelativeFolder = folder.Length == 0 ? "FoB" : Path.Combine("FoB", FileNames.Safe(folder));
                }
            }
        }
        return result.Files.Count == 0 ? null : result;
    }
}
