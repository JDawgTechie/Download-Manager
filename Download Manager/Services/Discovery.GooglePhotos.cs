using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string GooglePhotos = "photos.google.com";
    private static readonly Regex PhotosPath = new(@"\A/share/(?<album>[a-z0-9_-]{1,200})(?:/photo/(?<photo>[a-z0-9_-]{1,200}))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex PhotosKey = new(@"\A[a-z0-9_-]{1,240}\z", RegexOptions.IgnoreCase);
    private static readonly Regex PhotosEntry = new("""\[\s*"(?<id>[a-zA-Z0-9_-]{22,200})"\s*,\s*\[\s*"https""", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex PhotosOriginal = new("""["'](?<url>https://[a-z0-9.-]+\.(?:googleusercontent\.com|ggpht\.com)/pw/[^"'<>\\\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PhotosVideo = new("""["'](?<url>https://video(?:-downloads)?\.googleusercontent\.com/[^"'<>\\\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PhotosDimensions = new("""\bdata-(?<key>width|height)\s*=\s*["'](?<value>[0-9]{1,5})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GoogleGroupHost = new(@"\A(?<group>[a-z0-9_-]{1,120})\.googlegroups\.com\z", RegexOptions.IgnoreCase);

    private static bool IsPhotosPage(Uri address) => IsPostVideoAddress(address, GooglePhotos) && address.Host == GooglePhotos;
    private static bool IsPhotosMedia(Uri address) => IsDebridPublicLink(address) && address.Scheme == "https" &&
        (IsHost(address, "googleusercontent.com") || IsHost(address, "ggpht.com"));

    private async Task<Package> DiscoverGooglePhotos(Uri source, string destination, bool expand, CancellationToken token)
    {
        bool shortLink = source.Host == "photos.app.goo.gl" && expand;
        if (!shortLink && (!IsPhotosPage(source) || !PhotosPath.IsMatch(source.AbsolutePath))) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var response = await GetFollowing(start, token, (request, address) =>
        {
            if (address.Scheme != "https" || !(address.Host == "photos.app.goo.gl" || IsPhotosPage(address)))
                throw new InvalidDataException("The shared album redirected outside Google Photos.");
            request.Headers.AcceptLanguage.ParseAdd("en-US, en;q=0.8");
        });
        if (!response.IsSuccessStatusCode) return null;
        Uri page = response.RequestMessage.RequestUri;
        var route = PhotosPath.Match(page.AbsolutePath);
        string key = HttpUtility.ParseQueryString(page.Query)["key"];
        if (!route.Success || !PhotosKey.IsMatch(key ?? "")) return null;
        string album = route.Groups["album"].Value;
        string photo = route.Groups["photo"].Value;
        string markup = await ReadText(response.Content, token);
        string title = EGalleryTitle(page, markup).Replace(" - Google Photos", "");
        var package = new Package { Source = source, Destination = destination, Name = title };
        if (photo.Length > 0)
        {
            var (address, video) = FindGooglePhotosMedia(page, markup);
            if (address == null) return null;
            string name = title.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || title.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ?
                title : title + (video ? ".mp4" : ".jpg");
            AddPhoto(page, name);
        }
        else if (expand)
        {
            var ids = new HashSet<string>();
            foreach (Match entry in PhotosEntry.Matches(markup))
                ids.Add(entry.Groups["id"].Value);
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(markup))
            {
                if (!Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href")), out var address) ||
                    !IsPhotosPage(address)) continue;
                var item = PhotosPath.Match(address.AbsolutePath);
                if (item.Success && item.Groups["album"].Value == album && item.Groups["photo"].Length > 0) ids.Add(item.Groups["photo"].Value);
            }
            foreach (string id in ids.Take(10000))
                AddPhoto(new Uri($"https://photos.google.com/share/{album}/photo/{id}?key={Uri.EscapeDataString(key)}"), id);
        }
        return package.Files.Count == 0 ? null : package;

        void AddPhoto(Uri item, string name)
        {
            AddEGalleryFile(package, item, name);
            var file = package.Files.Last();
            file.FFilePage = new PublishedFilePage(GooglePhotos, item, null, null);
            file.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        }
    }

    private static (Uri Address, bool Video) FindGooglePhotosMedia(Uri page, string markup)
    {
        string html = WebUtility.HtmlDecode(markup).Replace(@"\u003d", "=").Replace(@"\u0026", "&").Replace(@"\/", "/");
        var video = ReadMediaLink(page, PhotosVideo.Match(html).Groups["url"].Value);
        if (IsPhotosMedia(video)) return (video, true);
        foreach (Match tag in GelbooruSource.Matches(html).Cast<Match>().Concat(RefreshMeta.Matches(html).Cast<Match>()))
        {
            string attrs = tag.Groups["attrs"].Success ? tag.Groups["attrs"].Value : tag.Groups["attributes"].Value;
            string property = ReadHtmlAttribute(attrs, "property");
            bool isVideo = property is "og:video" or "og:video:secure_url" ||
                ReadHtmlAttribute(attrs, "data-isvideo").Equals("true", StringComparison.OrdinalIgnoreCase);
            if (!isVideo) continue;
            var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, property.Length > 0 ? "content" : "data-url"));
            if (IsPhotosMedia(address)) return (address, true);
        }
        Uri original = ReadMediaLink(page, PhotosOriginal.Match(html).Groups["url"].Value);
        if (IsPhotosMedia(original))
        {
            var ext = PhotosDimensions.Matches(html).Cast<Match>().GroupBy(match => match.Groups["key"].Value)
                .ToDictionary(group => group.Key, group => group.First().Groups["value"].Value, StringComparer.OrdinalIgnoreCase);
            if (original.AbsolutePath.IndexOf('=') < 0 && ext.TryGetValue("width", out string width) && ext.TryGetValue("height", out string height))
                original = new UriBuilder(original) { Path = original.AbsolutePath + "=w" + width + "-h" + height + "-no" }.Uri;
            return (original, false);
        }
        foreach (Match tag in Regex.Matches(html, """<[^>]+\bdata-url\s*=\s*["'][^"']+["'][^>]*>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
        {
            var asset = ReadMediaLink(page, ReadHtmlAttribute(tag.Value, "data-url"));
            if (IsPhotosMedia(asset)) return (asset, ReadHtmlAttribute(tag.Value, "data-isvideo") == "true");
        }
        return default;
    }

    private async Task<Uri> ResolveGooglePhoto(DownloadFile file, CancellationToken token)
    {
        var source = file.FFilePage.Page;
        if (!IsPhotosPage(source) || !PhotosPath.Match(source.AbsolutePath).Groups["photo"].Success) return null;
        var (page, html) = await ReadPublicVideoPost(source, GooglePhotos, token);
        if (html == null) return null;
        var (address, video) = FindGooglePhotosMedia(page, html);
        if (address != null && !file.Name.Contains("."))
        {
            string name = EGalleryTitle(page, html).Replace(" - Google Photos", "");
            string extension = video ? ".mp4" : ".jpg";
            if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name += extension;
            file.Name = FileNames.Safe(name);
            file.Category = video ? FileCategory.Video : FileCategory.Images;
        }
        return address;
    }

    private async Task<Package> DiscoverGoogleGroupAttachment(Uri source, string destination, CancellationToken token)
    {
        if (!source.AbsolutePath.StartsWith("/web/", StringComparison.OrdinalIgnoreCase)) return null;
        string group = GoogleGroupHost.Match(source.Host).Groups["group"].Value;
        if (group.Length == 0 || source.AbsolutePath.Length <= 5 || source.UserInfo.Length != 0 || !source.IsDefaultPort) return null;
        string filename = Uri.UnescapeDataString(source.AbsolutePath.Substring(5));
        var index = await DiscoverGoogleGroupFiles(new Uri("https://groups.google.com/group/" + group + "/files/"), destination, token);
        var matching = index?.Files.FirstOrDefault(file => file.Name.Equals(filename, StringComparison.OrdinalIgnoreCase) ||
            file.Url.Host == source.Host && Uri.UnescapeDataString(file.Url.AbsolutePath) == Uri.UnescapeDataString(source.AbsolutePath));
        var package = new Package { Source = source, Destination = destination, Name = matching?.Name ?? filename };
        if (matching != null)
            package.Files.Add(matching);
        else
        {
            var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            AddEGalleryFile(package, address, filename);
        }
        return package;
    }
}
