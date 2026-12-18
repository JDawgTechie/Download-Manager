using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string FiveHundred = "500px.com";
    private static readonly Uri FiveHundredApi = new("https://api.500px.com/v1/");
    private static readonly Regex FiveHundredPhoto = new(@"\A/photo/(?<id>[0-9]{1,20})(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FiveHundredGallery = new(@"\A/p/(?<user>[a-z0-9_-]{1,150})(?:/galleries/(?<gallery>[a-z0-9_-]{1,160}))?/?\z", RegexOptions.IgnoreCase);
    private const string FiveHundredSizes = "&image_size%5B%5D=2048&image_size%5B%5D=36&image_size%5B%5D=4";

    private async Task<Dictionary<string, object>> ReadFiveHundred(string route, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(FiveHundredApi, route));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        string body = (await ReadText(response.Content, token)).TrimStart();
        return body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
    }

    private static bool IsFiveHundredImage(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (IsHost(address, FiveHundred) || IsHost(address, "500px.org"));

    private static bool AddFiveHundredImage(Package package, Dictionary<string, object> photo, string fallback)
    {
        var images = ArdObjects(photo, "images").OrderByDescending(value => Number(value, "size") ?? 0);
        var delivery = images.Select(value => Uri.TryCreate(Get(value, "https_url") ?? Get(value, "url"), UriKind.Absolute,
            out var image) && IsFiveHundredImage(image) ? image : null).FirstOrDefault(image => image != null);
        if (delivery == null && Uri.TryCreate(Get(photo, "image_url"), UriKind.Absolute, out var alternate) &&
            IsFiveHundredImage(alternate)) delivery = alternate;
        if (delivery == null) return false;
        string title = WebUtility.HtmlDecode(Get(photo, "name") ?? fallback);
        string owner = Get(Map(photo, "user"), "username");
        AddEGalleryFile(package, delivery, (string.IsNullOrEmpty(owner) ? "" : owner + " - ") + title + ".jpg");
        return true;
    }

    private async Task<DownloadFile> ResolveQueuedFiveHundred(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool IsPhoto(Uri address) => IsPostVideoAddress(address, FiveHundred) && FiveHundredPhoto.IsMatch(address.AbsolutePath);
        var page = IsPhoto(saved.Url) ? saved.Url : IsPhoto(source) ? source : null;
        if (page == null || saved.RequiresAccount) return null;
        var package = (await DiscoverFiveHundred(page, destination, false, token))?.SingleOrDefault();
        if (package == null) return null;
        if (IsFiveHundredImage(saved.Url) && !IsPhoto(saved.Url))
            package.Files.RemoveAll(file => file.Url.AbsolutePath != saved.Url.AbsolutePath);
        return await MatchQueuedPublishedMedia(saved, package, IsFiveHundredImage, token, requireName: true);
    }

    private async Task<IReadOnlyList<Package>> DiscoverFiveHundred(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, FiveHundred)) return null;
        var photoPath = FiveHundredPhoto.Match(source.AbsolutePath);
        if (photoPath.Success)
        {
            string id = photoPath.Groups["id"].Value;
            var data = await ReadFiveHundred("photos?ids=" + id + FiveHundredSizes, token);
            var photo = Map(Map(data, "photos"), id);
            var package = new Package { Source = source, Destination = destination, Name = Get(photo, "name") ?? id };
            if (AddFiveHundredImage(package, photo, id)) return new[] { package };
            var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            var (_, html) = await ReadPublicVideoPost(page, FiveHundred, token);
            if (html == null) return null;
            foreach (Match match in FiledonMeta.Matches(html))
            {
                string attrs = match.Groups["attrs"].Value;
                if (ReadHtmlAttribute(attrs, "property") is not ("og:image" or "og:image:secure_url") ||
                    !Uri.TryCreate(WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "content")), UriKind.Absolute, out var image) ||
                    !IsFiveHundredImage(image)) continue;
                package.Name = EGalleryTitle(page, html);
                AddEGalleryFile(package, image, package.Name + ".jpg");
                return new[] { package };
            }
            return null;
        }

        var profile = FiveHundredGallery.Match(source.AbsolutePath);
        if (!profile.Success || !expand) return null;
        string user = profile.Groups["user"].Value;
        string gallery = profile.Groups["gallery"].Value;
        if (gallery.Length == 0 && System.Web.HttpUtility.ParseQueryString(source.Query)["view"] != "galleries")
        {
            var userPhotos = await ReadFiveHundredPages(source, destination, user, "photos?feature=user&stream=photos&username=" + user, token);
            return userPhotos == null ? null : new[] { userPhotos };
        }
        var users = await ReadFiveHundred("users/search?term=" + user, token);
        long? userId = Number(ArdObjects(users, "users").FirstOrDefault(entry => string.Equals(Get(entry, "username"), user, StringComparison.OrdinalIgnoreCase)), "id");
        if (userId == null) return null;
        string root = "users/" + userId.Value + "/galleries";
        if (gallery.Length > 0)
        {
            var detail = await ReadFiveHundred(root + "/" + gallery + "?include_user=true", token);
            var info = Map(detail, "gallery") ?? detail;
            long? id = Number(info, "id");
            if (id == null) return null;
            var result = await ReadFiveHundredPages(source, destination, Get(info, "name") ?? gallery, root + "/" + id.Value + "/items?sort=position", token);
            return result == null ? null : new[] { result };
        }
        var packages = new List<Package>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int page = 1; page <= 100; page++)
        {
            var result = await ReadFiveHundred(root + "?rpp=50&page=" + page, token);
            var galleries = ArdObjects(result, "galleries");
            int before = paths.Count;
            foreach (var item in galleries)
            {
                string path = Get(item, "custom_path");
                if (string.IsNullOrWhiteSpace(path) || path.Any(character => !char.IsLetterOrDigit(character) && character is not ('-' or '_')) ||
                    !paths.Add(path)) continue;
                long? id = Number(item, "id");
                if (id == null) continue;
                var url = new Uri("https://500px.com/p/" + user + "/galleries/" + path);
                var package = await ReadFiveHundredPages(url, destination, Get(item, "name") ?? path, root + "/" + id.Value + "/items?sort=position", token);
                if (package != null) packages.Add(package);
            }
            if (paths.Count == before || galleries.Length < 50) break;
        }
        return packages.Count == 0 ? null : packages;
    }

    private async Task<Package> ReadFiveHundredPages(Uri source, string destination, string title, string route, CancellationToken token)
    {
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title) };
        var seen = new HashSet<long>();
        for (int page = 1; page <= 100; page++)
        {
            var data = await ReadFiveHundred(route + "&rpp=50&page=" + page + FiveHundredSizes, token);
            var photos = ArdObjects(data, "photos");
            int before = seen.Count;
            foreach (var photo in photos)
                if (Number(photo, "id") is long id && seen.Add(id)) AddFiveHundredImage(package, photo, id.ToString());
            if (photos.Length < 50 || seen.Count == before || Number(data, "total_pages") == page) break;
        }
        return package.Files.Count == 0 ? null : package;
    }
}
