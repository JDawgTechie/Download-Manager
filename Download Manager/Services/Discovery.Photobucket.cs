using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Photobucket = "photobucket.com";
    private static readonly Uri PhotobucketOrigin = new("https://next.photobucket.com/");
    private static readonly Uri PhotobucketApi = new("https://app.photobucket.com/api/graphql/v2");
    private static readonly Regex PhotobucketPage = Route(
        @"/(?:u/(?<owner>[a-z0-9_.-]+)(?:/a/(?<album>[a-f0-9-]+)(?:/p/(?<item>[a-f0-9-]+))?)?|user/(?<owner>[a-z0-9_.-]+))");
    private static readonly Regex PhotobucketLegacyPath = Route(@"/albums/\w+/\w+/[^/]+\.(?:jpe?g|png|gif|webp)");
    private const string PhotobucketImageFields = "id title originalFilename isVideoType originalImage { url size }";

    private static Match PhotobucketSelection(Uri address) =>
        IsPostVideoAddress(address, Photobucket) ? PhotobucketPage.Match(address.AbsolutePath) : null;

    private static bool IsPhotobucketLegacyImage(Uri address) => IsPostVideoAddress(address, Photobucket) &&
        Regex.IsMatch(address.Host, @"\A(?:i[0-9]+|hosting)\.photobucket\.com\z", RegexOptions.IgnoreCase) &&
        PhotobucketLegacyPath.IsMatch(address.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedPhotobucket(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        bool IsFile(Uri address) => IsPhotobucketLegacyImage(address) ||
            PhotobucketSelection(address)?.Groups["item"].Success == true;

        var page = IsFile(saved.Url) ? saved.Url : IsFile(source) ? source : null;
        if (page == null) return null;

        var package = await DiscoverPhotobucket(page, destination, token);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<Dictionary<string, object>> QueryPhotobucket(string operation, string query, object variables, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, PhotobucketApi)
        {
            Content = new StringContent(new JavaScriptSerializer().Serialize(new { operationName = operation, variables, query }),
                Encoding.UTF8, "application/json")
        };
        request.Headers.Referrer = PhotobucketOrigin;
        request.Headers.TryAddWithoutValidation("Origin", PhotobucketOrigin.GetLeftPart(UriPartial.Authority));
        request.Headers.TryAddWithoutValidation("apollographql-client-name", "photobucket-web");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException("Photobucket no longer has this item.");
        if (!response.IsSuccessStatusCode) throw new IOException($"Photobucket returned HTTP {(int)response.StatusCode}.");
        var result = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (result == null || AlfafileRows(result, "errors").Any())
            throw new IOException("Photobucket did not provide this public item.");
        return Map(result, "data") ?? new Dictionary<string, object>();
    }

    private async Task<Dictionary<string, object>> PhotobucketImage(string id, CancellationToken token)
    {
        var result = await QueryPhotobucket("GetPublicImage",
            "query GetPublicImage($imageId:String!, $password:String) { getPublicImage(imageId:$imageId,password:$password) { " +
            PhotobucketImageFields + " } }", new { imageId = id, password = "" }, token);
        return Map(result, "getPublicImage");
    }

    private static Uri PhotobucketAddress(string owner, string album, string item = null) => new(PhotobucketOrigin,
        "u/" + Uri.EscapeDataString(owner) + "/a/" + Uri.EscapeDataString(album) +
        (item == null ? "" : "/p/" + Uri.EscapeDataString(item)));

    private static void AddPhotobucketFile(Package package, Uri address, Dictionary<string, object> image, string folder)
    {
        string fallback = address.Segments.Last().Trim('/');
        string name = Get(image, "originalFilename");
        if (string.IsNullOrWhiteSpace(name))
            name = fallback + (string.Equals(Get(image, "isVideoType"), "true", StringComparison.OrdinalIgnoreCase) ? ".mp4" : ".jpg");
        AddEGalleryFile(package, address, FileNames.Safe(name), Number(Map(image, "originalImage"), "size"));
        package.Files.Last().RelativeFolder = folder;
    }

    private async Task<Package> DiscoverPhotobucket(Uri source, string destination, CancellationToken token)
    {
        if (IsPhotobucketLegacyImage(source))
        {
            var address = JPublicAddress(source);
            using var response = await GetFollowing(address, token, (request, target) =>
            {
                if (!IsPhotobucketLegacyImage(target) || target.Scheme != "https")
                    throw new InvalidDataException("Photobucket redirected outside its legacy image service.");
                request.Headers.Referrer = address;
            }, HttpMethod.Head);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType.StartsWith("image/", StringComparison.Ordinal) != true)
                return null;
            var legacy = new Package { Source = source, Name = FileNames.Safe(Uri.UnescapeDataString(address.Segments.Last())), Destination = destination };
            AddEGalleryFile(legacy, address, legacy.Name, response.Content.Headers.ContentLength);
            return legacy;
        }

        var selection = PhotobucketSelection(source);
        if (selection?.Success != true) return null;
        string owner = selection.Groups["owner"].Value;
        string album = selection.Groups["album"].Value;
        string id = selection.Groups["item"].Value;
        var package = new Package { Source = source, Name = FileNames.Safe(owner), Destination = destination };
        if (id.Length > 0)
        {
            var image = await PhotobucketImage(id, token);
            if (image == null) return null;
            AddPhotobucketFile(package, PhotobucketAddress(owner, album, id), image, "");
            package.Name = package.Files[0].Name;
            return package;
        }

        var pending = new Queue<(string Id, string Parent, bool Root)>();
        if (album.Length > 0) pending.Enqueue((album, "", true));
        else
        {
            var albums = await QueryPhotobucket("GetAllPublicAlbums",
                "query GetAllPublicAlbums($sortBy:Sorter!, $owner:String!) { getAllPublicAlbums(sortBy:$sortBy,owner:$owner) { id parentAlbumId } }",
                new { owner, sortBy = new { field = "TITLE", desc = false } }, token);
            var entries = AlfafileRows(albums, "getAllPublicAlbums").ToArray();
            var known = new HashSet<string>(entries.Select(entry => Get(entry, "id")));
            foreach (var entry in entries)
                if (Get(entry, "id") is { Length: > 0 } key && !known.Contains(Get(entry, "parentAlbumId")))
                    pending.Enqueue((key, "", false));
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.Count > 0 && visited.Count < 500 && package.Files.Count < 10000)
        {
            var (albumId, parent, isRoot) = pending.Dequeue();
            if (!visited.Add(albumId)) continue;
            var details = await QueryPhotobucket("GetPublicAlbumDetails",
                "query GetPublicAlbumDetails($owner:String!, $albumId:String!, $password:String) {" +
                " getPublicAlbumDetails(owner:$owner,albumId:$albumId,password:$password) { title nestedAlbumsCount } }",
                new { owner, albumId, password = "" }, token);
            var metadata = Map(details, "getPublicAlbumDetails");
            if (metadata == null) continue;
            string title = FileNames.Safe(Get(metadata, "title") ?? albumId);
            if (isRoot) package.Name = title;
            string folder = isRoot ? parent : Path.Combine(parent, title);
            string scrollPointer = null;
            for (int page = 0; page < 250 && package.Files.Count < 10000; page++)
            {
                var result = await QueryPhotobucket("GetPublicAlbumImagesV2",
                    "query GetPublicAlbumImagesV2($albumId:String!, $scrollPointer:String, $pageSize:Int, $password:String) {" +
                    " getPublicAlbumImagesV2(albumId:$albumId,scrollPointer:$scrollPointer,pageSize:$pageSize,password:$password) {" +
                    " scrollPointer items { " + PhotobucketImageFields + " } } }",
                    new { albumId, scrollPointer, pageSize = 40, password = "" }, token);
                var items = Map(result, "getPublicAlbumImagesV2");
                if (items == null) break;
                foreach (var item in AlfafileRows(items, "items"))
                    if (Get(item, "id") is { Length: > 0 } itemId && files.Add(albumId + "/" + itemId))
                        AddPhotobucketFile(package, PhotobucketAddress(owner, albumId, itemId), item, folder);
                string next = Get(items, "scrollPointer");
                if (string.IsNullOrEmpty(next) || next == scrollPointer) break;
                scrollPointer = next;
            }

            if (Number(metadata, "nestedAlbumsCount") is not > 0) continue;
            scrollPointer = null;
            for (int page = 0; page < 100; page++)
            {
                var result = await QueryPhotobucket("GetPublicSubAlbumsV2",
                    "query GetPublicSubAlbumsV2($albumId:String!, $username:String!, $scrollPointer:String, $pageSize:Int) {" +
                    " getPublicSubAlbumsV2(albumId:$albumId,username:$username,scrollPointer:$scrollPointer,pageSize:$pageSize) {" +
                    " scrollPointer items { id } } }",
                    new { albumId, username = owner, scrollPointer, pageSize = 40 }, token);
                var items = Map(result, "getPublicSubAlbumsV2");
                if (items == null) break;
                foreach (var item in AlfafileRows(items, "items"))
                    if (Get(item, "id") is { Length: > 0 } child && !visited.Contains(child) && pending.Count < 500)
                        pending.Enqueue((child, folder, false));
                string next = Get(items, "scrollPointer");
                if (string.IsNullOrEmpty(next) || next == scrollPointer) break;
                scrollPointer = next;
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenPhotobucketFile(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (IsPhotobucketLegacyImage(file.Url))
            return await OpenKFileDelivery(file, file.Url, range, token, file.Url);
        string id = PhotobucketSelection(file.Url).Groups["item"].Value;
        var image = await PhotobucketImage(id, token);
        string value = Get(Map(image, "originalImage"), "url");
        if (string.Equals(Get(image, "isVideoType"), "true", StringComparison.OrdinalIgnoreCase))
        {
            var data = await QueryPhotobucket("GetDirectVideoLinks",
                "query GetDirectVideoLinks($ids:[String]!, $password:String) { getDirectVideoLinks(ids:$ids,password:$password) }",
                new { ids = new[] { id }, password = "" }, token);
            if (data.TryGetValue("getDirectVideoLinks", out var links) && links is System.Collections.IList sequence)
                value = sequence.OfType<string>().FirstOrDefault();
        }
        var address = ReadMediaLink(PhotobucketOrigin, value);
        if (!IsPublishedFileDelivery(address)) throw new IOException("Photobucket did not provide this file's original URL.");
        return await OpenKFileDelivery(file, address, range, token, PhotobucketOrigin);
    }
}
