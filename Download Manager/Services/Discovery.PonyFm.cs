using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string PonyFm = "pony.fm";
    private static readonly Uri PonyOrigin = new("https://pony.fm/");
    private static readonly Regex PonyPath = Route(@"/(?<kind>albums|tracks|playlists?)/(?<id>[0-9]{1,18})(?:-[a-z0-9-]+)?");
    private static readonly Regex PonyItem = new(@"\A#pony=(?<value>(?:track|cover)-[0-9]{1,18}|collection-cover)\z");

    private static bool IsPonySource(Uri address) => IsPostVideoAddress(address, PonyFm) && PonyPath.IsMatch(address.AbsolutePath);

    private async Task<(Dictionary<string, object> Collection, Dictionary<string, object>[] Tracks)> ReadPony(Uri source, CancellationToken token)
    {
        var selection = PonyPath.Match(source.AbsolutePath);
        string kind = selection.Groups["kind"].Value;
        if (kind == "playlist") kind = "playlists";
        string id = selection.Groups["id"].Value;
        var address = new Uri(PonyOrigin, "api/web/" + kind + "/" + id);
        var (_, json) = await ReadScopedMemberPage(PonyOrigin, address, new CookieContainer(), token, siteName: "Pony.fm",
            headers: request => request.Headers.Accept.ParseAdd("application/json"));
        var result = ReadProviderJsonObject(json);
        if (result == null) return (null, Array.Empty<Dictionary<string, object>>());
        if (kind == "tracks") return Map(result, "track") is { } track ?
            (track, new[] { track }) : (null, Array.Empty<Dictionary<string, object>>());
        var collection = Map(result, kind == "albums" ? "album" : "playlist") ?? result;
        return (collection, AlfafileRows(collection, "tracks").ToArray());
    }

    private async Task<Package> DiscoverPony(Uri source, string destination, CancellationToken token)
    {
        if (!IsPonySource(source)) return null;
        var (collection, tracks) = await ReadPony(source, token);
        if (tracks.Length == 0) return null;
        string name = FileNames.Safe(Get(collection, "title") ?? "Pony.fm");
        var package = new Package { Source = source, Name = name, Destination = destination };
        foreach (var track in tracks)
        {
            string id = Get(track, "id") ?? PonyPath.Match(source.AbsolutePath).Groups["id"].Value;
            if (!PixivId.IsMatch(id)) continue;
            string title = FileNames.Safe(Get(track, "title") ?? id);
            Add("track-" + id, title, Get(Map(track, "streams"), "mp3"));
            Add("cover-" + id, title + "_cover", Get(Map(track, "covers"), "original"));
        }
        if (!source.AbsolutePath.StartsWith("/tracks/", StringComparison.OrdinalIgnoreCase))
            Add("collection-cover", name + "_cover", Get(Map(collection, "covers"), "original"));
        return package.Files.Count > 0 ? package : null;

        void Add(string item, string title, string value)
        {
            Uri media = ReadMediaLink(source, value);
            if (!IsPublishedFileDelivery(media)) return;
            string ext = FileNames.Extension(media.AbsolutePath);
            if (ext.Length == 0) ext = item.StartsWith("track-", StringComparison.Ordinal) ? ".mp3" : ".jpg";
            AddEGalleryFile(package, new UriBuilder(JPublicAddress(source)) { Fragment = "pony=" + item }.Uri, title + ext);
        }
    }

    private async Task<DownloadFile> ResolveQueuedPony(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var page = IsPonySource(saved.Url) ? saved.Url : IsPonySource(source) ? source : null;
        if (page == null) return null;
        var asset = !IsPonySource(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        if (!PonyItem.IsMatch(page.Fragment) && asset == null &&
            !page.AbsolutePath.StartsWith("/tracks/", StringComparison.OrdinalIgnoreCase)) return null;
        var package = await DiscoverPony(page, destination, token);
        var matches = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (!PonyItem.IsMatch(page.Fragment) || file.Url.Fragment == page.Fragment)).Take(2).ToArray();
        return matches?.Length != 1 ? null : await ProbeQueuedFile(saved, matches[0],
            (file, range, cancellation) => OpenPony(file, range, cancellation), token, asset);
    }

    private async Task<HttpResponseMessage> OpenPony(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string item = FilePageValue(PonyItem, file.Url.Fragment);
        var (collection, tracks) = await ReadPony(file.Url, token);
        string value;
        if (item == "collection-cover") value = Get(Map(collection, "covers"), "original");
        else
        {
            int separator = item.IndexOf('-');
            string id = item.Substring(separator + 1);
            var track = tracks.FirstOrDefault(row => Get(row, "id") == id);
            value = item.StartsWith("track-", StringComparison.Ordinal) ?
                Get(Map(track, "streams"), "mp3") : Get(Map(track, "covers"), "original");
        }
        var media = ReadMediaLink(file.Url, value);
        if (!IsPublishedFileDelivery(media)) throw new IOException("Pony.fm no longer publishes the selected file.");
        return await OpenKFileDelivery(file, media, range, token, file.Url);
    }
}
