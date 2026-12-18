using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex MetArtCollectionPath = new(@"\A/model/(?<model>[^/]+)/(?<kind>gallery|movie)/(?<date>[0-9]{6,12})/(?<title>[\w-]+)/?\z",
        RegexOptions.IgnoreCase);
    private static readonly Regex MetArtIdentifier = new(@"\A[a-f0-9]{32}\z", RegexOptions.IgnoreCase);
    private static readonly Regex MetArtQualityKey = new(@"\A[a-z0-9_-]{1,35}\z", RegexOptions.IgnoreCase);
    private static readonly Regex MetArtImageMarker = new(@"\A#dm-metart-image-(?<id>[a-f0-9]{32})-(?<quality>[a-z0-9_-]{1,35})\z", RegexOptions.IgnoreCase);

    private async Task<DownloadFile> ResolveQueuedMetArtCollection(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        string provider = MetArtProvider(saved.Url) ?? MetArtProvider(source);
        if (provider == null || saved.RequiresAccount && account?.Provider != provider ||
            saved.MetArtAccountName != null && !string.Equals(saved.MetArtAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        if (MetArtFileAddress(saved.Url) != null) return await ResolveQueuedMetArt(saved, destination, account, token);
        bool IsCollection(Uri address) => MetArtProvider(address) == provider && MetArtCollectionPath.IsMatch(address.AbsolutePath);
        var page = IsCollection(saved.Url) ? saved.Url : IsCollection(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverMetArtCollection(page, destination, account, token);
        if (package == null) return null;
        if (saved.Hls != null || !saved.RequiresAccount && (saved.Size == null || saved.HasEstimatedSize))
            return MatchQueuedHlsVariant(saved, package);
        var candidates = package.Files.Where(file =>
            (!MetArtImageMarker.IsMatch(page.Fragment) || file.Url.Fragment == page.Fragment) &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (candidates.Length != 1) return null;
        return await ProbeQueuedFile(saved, candidates[0], (file, range, cancellation) =>
            MetArtImageMarker.IsMatch(file.Url.Fragment) ? OpenMetArtCollectionImage(file, account, range, cancellation) :
                OpenMetArt(file, account, range, cancellation), token,
            !IsCollection(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<Dictionary<string, object>> ReadMetArtCollection(Uri page, string scope, string cookie, CancellationToken token)
    {
        var route = MetArtCollectionPath.Match(page.AbsolutePath);
        string name = Uri.EscapeDataString(route.Groups["title"].Value);
        string date = route.Groups["date"].Value;
        string query = scope switch { "gallery" => "&mediaFirst=42&page=1", "image" => "&order=5&mediaType=gallery", _ => "" };
        var endpoint = new Uri(page, "/api/" + scope + "?name=" + name + "&date=" + date + query);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = page;
        if (!string.IsNullOrEmpty(cookie)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        string body = (await ReadText(response.Content, token)).TrimStart();
        return body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
    }

    private async Task<Package> DiscoverMetArtCollection(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string provider = MetArtProvider(source);
        if (provider == null || account != null && account.Provider != provider) return null;
        var route = MetArtCollectionPath.Match(source.AbsolutePath);
        if (!route.Success) return null;
        var page = new UriBuilder(JPublicAddress(source)) { Host = "www." + provider }.Uri;
        string type = route.Groups["kind"].Value.ToLowerInvariant();
        string cookie = MetArtSession(account);
        var data = await ReadMetArtCollection(page, type, cookie, token);
        string uuid = Get(data, "UUID");
        if (!MetArtIdentifier.IsMatch(uuid ?? "")) return null;
        string title = FileNames.Safe(WebUtility.HtmlDecode(Get(data, "name") ?? route.Groups["title"].Value));
        var files = Map(data, "files");
        var sizes = Map(files, "sizes");
        bool gallery = type == "gallery";
        var possible = ArdObjects(sizes, gallery ? "zips" : "videos");
        if (cookie == null)
        {
            if (gallery || files == null || !files.TryGetValue("teasers", out var raw) ||
                raw is not System.Collections.IEnumerable list || raw is string || !list.Cast<object>().Any()) return null;
            return await DiscoverHlsPackage(page, new Uri(page, "/api/m3u8/" + uuid + "/720.m3u8"), title + " - teaser", destination, token, page);
        }

        var package = new Package { Source = source, Name = title, Destination = destination, Account = account };
        foreach (var item in possible)
        {
            string quality = Get(item, gallery ? "quality" : "id");
            if (!MetArtQualityKey.IsMatch(quality ?? "")) continue;
            var download = new Uri(page, "/api/download-media/" + uuid + (gallery ? "/photos/" : "/film/") + quality);
            string suffix = gallery ? ".zip" : quality.Equals("avi", StringComparison.OrdinalIgnoreCase) ? ".avi" :
                quality.Equals("wmv", StringComparison.OrdinalIgnoreCase) ? ".wmv" : ".mp4";
            string name = Get(item, "fileName") ?? title + " - " + quality;
            if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) name += suffix;
            AddEGalleryFile(package, download, name, ParseDataHuSize(Get(item, "size")));
            SetMetArtCollectionPolicy(package.Files.Last(), account);
        }
        if (package.Files.Count == 0 && gallery)
        {
            var images = await ReadMetArtCollection(page, "image", cookie, token);
            foreach (var image in ArdObjects(images, "media"))
            {
                string id = Get(image, "UUID");
                if (!MetArtIdentifier.IsMatch(id ?? "") || Map(image, "src_downloadable") is not { } links) continue;
                foreach (var pair in links)
                {
                    if (!MetArtQualityKey.IsMatch(pair.Key) || pair.Value is not string url) continue;
                    var asset = ReadMediaLink(page, url);
                    if (!IsMetArtImageServer(asset, provider)) continue;
                    var saved = new UriBuilder(page) { Fragment = "dm-metart-image-" + id + "-" + pair.Key }.Uri;
                    string name = HttpUtility.ParseQueryString(asset.Query)["filename"] ?? id + "-" + pair.Key + ChapterImageExtension(asset);
                    AddEGalleryFile(package, saved, name);
                    SetMetArtCollectionPolicy(package.Files.Last(), account);
                }
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static void SetMetArtCollectionPolicy(DownloadFile file, SavedAccount account)
    {
        file.MetArtAccountName = account.Name;
        file.RequiresAccount = true;
        file.HttpPolicy = new SavedHttpPolicy(true, false, 0, ProbeRanges: false, MaximumChunks: 1);
    }

    private static bool IsMetArtImageServer(Uri address, string provider) => IsPublishedFileDelivery(address) &&
        (IsHost(address, provider) || IsHost(address, "metartnetwork.com") || IsHost(address, "metart.network"));

    private async Task<HttpResponseMessage> OpenMetArtCollectionImage(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        string provider = MetArtProvider(file.Url);
        if (provider == null || provider != account?.Provider || file.MetArtAccountName != account.Name || MetArtSession(account) is not { } cookie)
            throw new IOException("Select the saved MetArt account for this image.");
        var page = JPublicAddress(file.Url);
        var marker = MetArtImageMarker.Match(file.Url.Fragment);
        var list = await ReadMetArtCollection(page, "image", cookie, token);
        var image = ArdObjects(list, "media").FirstOrDefault(item => Get(item, "UUID") == marker.Groups["id"].Value);
        var address = ReadMediaLink(page, Get(Map(image, "src_downloadable"), marker.Groups["quality"].Value));
        if (!IsMetArtImageServer(address, provider)) throw new IOException("MetArt did not renew the selected image.");
        return await GetFollowing(address, token, (request, target) =>
        {
            if (!IsMetArtImageServer(target, provider)) throw new InvalidDataException("MetArt redirected outside its media delivery service.");
            if (IsTakefileOrigin(page, target)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            request.Headers.Referrer = page;
            range(request, target);
        });
    }
}
