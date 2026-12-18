using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Icloud = "icloud.com";
    private const string IcloudDefaultHost = "p135-sharedstreams.icloud.com";
    private static readonly Regex IcloudAlbum = new(@"\A/sharedalbum(?:/[a-z-]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex IcloudShareId = new(@"\A[A-Za-z0-9_-]{1,120}\z");
    private static readonly Regex IcloudPhotoId = new(@"\A[a-z0-9-]{1,100}\z", RegexOptions.IgnoreCase);
    private static readonly Regex IcloudChecksum = new(@"\A[a-f0-9]{32,128}\z", RegexOptions.IgnoreCase);
    private static readonly Regex IcloudStreamHost = new(@"\Ap[0-9]{1,6}-sharedstreams\.icloud\.com\z", RegexOptions.IgnoreCase);
    private static readonly Regex IcloudLegacyPhoto = new(@"\A/(?<photo>[a-z0-9-]{1,100})_(?<hash>[a-f0-9]{42})/?\z", RegexOptions.IgnoreCase);

    private sealed record IcloudAsset(string Photo, string Hash, long Size, bool Video);

    private static bool IsIcloudAlbum(Uri address) => IsPostVideoAddress(address, Icloud) &&
        IcloudAlbum.IsMatch(address.AbsolutePath) && IcloudShareId.IsMatch(address.Fragment.TrimStart('#').Split(';')[0]);

    private static bool IsIcloudDelivery(Uri address) => IsPublishedFileDelivery(address) &&
        (IsHost(address, "icloud-content.com") || IsHost(address, Icloud) || IsHost(address, "apple-cloudkit.com"));

    private async Task<(string Host, Dictionary<string, object> Data)> ReadIcloud(string host, string album, string operation,
        object payload, CancellationToken token)
    {
        if (!IcloudShareId.IsMatch(album)) throw new InvalidDataException("The iCloud album identifier is invalid.");
        string body = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(payload);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!IcloudStreamHost.IsMatch(host)) throw new InvalidDataException("iCloud returned an invalid album server.");
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://" + host + "/" + album + "/sharedstreams/" + operation)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            request.Headers.Referrer = new Uri("https://www.icloud.com/sharedalbum/");
            request.Headers.TryAddWithoutValidation("Origin", "https://www.icloud.com");
            using var reply = await SendForHeaders(request, token);
            if (reply.StatusCode is HttpStatusCode.Gone or HttpStatusCode.NotFound)
                throw new FileNotFoundException("The iCloud shared album is unavailable.");
            string next = reply.Headers.TryGetValues("X-Apple-MMe-Host", out var values) ? values.FirstOrDefault() : null;
            Dictionary<string, object> data = null;
            if (string.IsNullOrWhiteSpace(next) || string.Equals(next, host, StringComparison.OrdinalIgnoreCase))
            {
                data = Parse(await ReadText(reply.Content, token));
                next = Get(data, "X-Apple-MMe-Host");
            }
            if (next != null && !next.Equals(host, StringComparison.OrdinalIgnoreCase))
            {
                host = next;
                continue;
            }
            reply.EnsureSuccessStatusCode();
            return (host, data ?? Parse(await ReadText(reply.Content, token)));
        }
        throw new IOException("iCloud did not resolve the shared album server.");
    }

    private static IEnumerable<IcloudAsset> IcloudAssets(Dictionary<string, object> album, string requestedHash = null,
        long? requestedSize = null)
    {
        foreach (var entry in ArdObjects(album, "photos"))
        {
            string photo = Get(entry, "photoGuid");
            var derivatives = Map(entry, "derivatives");
            if (photo == null || !IcloudPhotoId.IsMatch(photo) || derivatives == null) continue;
            bool video = string.Equals(Get(entry, "mediaAssetType"), "video", StringComparison.OrdinalIgnoreCase);
            var candidates = derivatives.Values.OfType<Dictionary<string, object>>()
                .Select(item => (Hash: Get(item, "checksum"), Size: Number(item, "fileSize") ?? 0))
                .Where(item => IcloudChecksum.IsMatch(item.Hash ?? "") && (requestedHash == null ||
                    string.Equals(item.Hash, requestedHash, StringComparison.OrdinalIgnoreCase)) &&
                    (requestedSize == null || item.Size == requestedSize))
                .OrderByDescending(item => item.Size);
            foreach (var selected in requestedSize == null ? candidates.Take(1) : candidates)
                yield return new IcloudAsset(photo, selected.Hash, selected.Size, video);
        }
    }

    private async Task<Dictionary<string, object>> ReadIcloudAssets(string host, string album, IEnumerable<IcloudAsset> members,
        CancellationToken token)
    {
        var keys = members.GroupBy(member => member.Photo, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(member => member.Hash).Distinct().ToArray());
        var (_, metadata) = await ReadIcloud(host, album, "webasseturls", new { photoGuids = keys.Keys.ToArray(), derivatives = keys }, token);
        return Map(metadata, "items");
    }

    private static Uri IcloudDownload(Dictionary<string, object> item)
    {
        string host = Get(item, "url_location");
        string path = Get(item, "url_path");
        if (string.IsNullOrWhiteSpace(host) || Uri.CheckHostName(host) != UriHostNameType.Dns ||
            string.IsNullOrWhiteSpace(path) || !path.StartsWith("/", StringComparison.Ordinal) ||
            !Uri.TryCreate("https://" + host + path, UriKind.Absolute, out var address) || !IsIcloudDelivery(address)) return null;
        return address;
    }

    private async Task<Package> DiscoverIcloud(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsIcloudAlbum(source)) return null;
        string[] id = source.Fragment.Substring(1).Split(';');
        if (!expand && id.Length == 1 || id.Length > 3 ||
            id.Length > 1 && !IcloudPhotoId.IsMatch(id[1]) ||
            id.Length > 2 && !IcloudChecksum.IsMatch(id[2])) return null;
        string album = id[0];
        var (host, data) = await ReadIcloud(IcloudDefaultHost, album, "webstream",
            new Dictionary<string, object> { ["streamCtag"] = null }, token);
        var assets = IcloudAssets(data, id.Length == 3 ? id[2] : null).Where(asset =>
            (id.Length == 1 || asset.Photo.Equals(id[1], StringComparison.OrdinalIgnoreCase)) &&
            (id.Length < 3 || asset.Hash.Equals(id[2], StringComparison.OrdinalIgnoreCase))).ToArray();
        var package = new Package { Source = source, Destination = destination, Name = Get(data, "streamName") ?? album };
        for (int index = 0; index < assets.Length; index += 100)
        {
            var batch = assets.Skip(index).Take(100).ToArray();
            var items = await ReadIcloudAssets(host, album, batch, token);
            foreach (var asset in batch)
            {
                var media = IcloudDownload(Map(items, asset.Hash));
                string name = media == null ? asset.Photo + (asset.Video ? ".mp4" : ".jpg") :
                    Uri.UnescapeDataString(media.Segments.Last().Trim('/'));
                if (FileNames.Extension(name).Length == 0) name += asset.Video ? ".mp4" : ".jpg";
                var page = new Uri("https://www.icloud.com/sharedalbum/#" + album + ";" + asset.Photo + ";" + asset.Hash);
                AddEGalleryFile(package, page, name, asset.Size > 0 ? asset.Size : (long?)null);
                package.Files.Last().FFilePage = new PublishedFilePage(Icloud, page, null, null);
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static bool TryReadQueuedIcloudSelection(DownloadFile saved, Uri source, out Uri share, out Uri exact)
    {
        share = null;
        exact = null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var references = new[] { "URL", "url", "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER", "mainlink" }
            .SelectMany(key => new[] { Get(descriptor, key), Get(properties, key) })
            .Select(DirectHttpAddress).Prepend(saved.Url).Prepend(source).Prepend(saved.FFilePage?.Page).ToArray();
        var albums = references.Where(IsIcloudAlbum)
            .Select(page => (Page: page, Fields: page.Fragment.TrimStart('#').Split(';')))
            .Where(item => item.Fields.Length <= 3 &&
                (item.Fields.Length < 2 || IcloudPhotoId.IsMatch(item.Fields[1])) &&
                (item.Fields.Length < 3 || IcloudChecksum.IsMatch(item.Fields[2]))).ToArray();
        var legacy = references.Where(address => IsPostVideoAddress(address, "iclouddecrypted.com"))
            .Select(address => IcloudLegacyPhoto.Match(address.AbsolutePath)).Where(match => match.Success).ToArray();
        var albumIds = albums.Select(item => item.Fields[0])
            .Append(Get(properties, "folderid")).Append(Get(descriptor, "folderid"))
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        var photos = legacy.Select(match => match.Groups["photo"].Value)
            .Concat(albums.Where(item => item.Fields.Length >= 2).Select(item => item.Fields[1]))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        var hashes = legacy.Select(match => match.Groups["hash"].Value)
            .Concat(albums.Where(item => item.Fields.Length == 3).Select(item => item.Fields[2]))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (albumIds.Length > 1 || photos.Length > 1 || hashes.Length > 1) return false;

        share = albums.OrderByDescending(item => item.Fields.Length).FirstOrDefault().Page;
        if (albumIds.Length == 1 && IcloudShareId.IsMatch(albumIds[0]) && photos.Length == 1 && hashes.Length == 1)
            exact = new Uri("https://www.icloud.com/sharedalbum/#" + albumIds[0] + ";" + photos[0] + ";" + hashes[0]);
        return true;
    }

    internal static Uri ReadSavedIcloudJobAddress(DownloadFile saved, Uri source)
    {
        if (saved.RequiresAccount || saved.FileAccount != null || saved.Offline || saved.DisabledByCrawler ||
            saved.EngineHost is not (Icloud or "icloudcom") && saved.FFilePage?.Provider != Icloud) return null;
        return TryReadQueuedIcloudSelection(saved, source, out _, out var exact) ? exact : null;
    }

    private async Task<DownloadFile> ResolveQueuedIcloud(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.FileAccount != null ||
            !TryReadQueuedIcloudSelection(saved, source, out var share, out var page)) return null;
        if (page == null && share?.Fragment.TrimStart('#').Split(';') is { Length: 2 } identity &&
            saved.Size is > 0 && !saved.HasEstimatedSize)
        {
            var (_, listing) = await ReadIcloud(IcloudDefaultHost, identity[0], "webstream",
                new Dictionary<string, object> { ["streamCtag"] = null }, token);
            var hashes = IcloudAssets(listing, requestedSize: saved.Size)
                .Where(asset => asset.Photo.Equals(identity[1], StringComparison.OrdinalIgnoreCase))
                .Select(asset => asset.Hash).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            if (hashes.Length != 1) return null;
            page = new Uri("https://www.icloud.com/sharedalbum/#" + identity[0] + ";" + identity[1] + ";" + hashes[0]);
        }
        if (page == null)
            return await ResolveQueuedPublishedFile(saved, share ?? source, destination, null, token);
        var current = new DownloadFile
        {
            Url = page, Name = saved.Name, Category = saved.Category, RelativeFolder = saved.RelativeFolder,
            FFilePage = new PublishedFilePage(Icloud, page, null, null)
        };
        using var response = await OpenFFilePage(current, null, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token, allowBrowser: false);
        if (response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return null;
        current.Size = response.StatusCode switch
        {
            HttpStatusCode.PartialContent when response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
            HttpStatusCode.OK when response.Content.Headers.ContentRange == null => response.Content.Headers.ContentLength,
            _ => null
        };
        if (current.Size is not > 0 || saved.Size is > 0 && !saved.HasEstimatedSize && current.Size != saved.Size) return null;
        current.Checksum = ReadQueuedChecksum(saved);
        return current;
    }

    private async Task<Uri> ResolveIcloud(Uri page, CancellationToken token)
    {
        if (!IsIcloudAlbum(page)) return null;
        string[] id = page.Fragment.Substring(1).Split(';');
        if (id.Length != 3 || !IcloudPhotoId.IsMatch(id[1]) || !IcloudChecksum.IsMatch(id[2])) return null;
        var files = await ReadIcloudAssets(IcloudDefaultHost, id[0], new[] { new IcloudAsset(id[1], id[2], 0, false) }, token);
        return IcloudDownload(Map(files, id[2]));
    }
}
