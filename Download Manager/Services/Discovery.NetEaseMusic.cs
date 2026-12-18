using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string NetEaseMusic = "music.163.com";
    private static readonly Uri NetEaseOrigin = new("https://music.163.com/");
    private static readonly Regex NetEaseId = new(@"\A[0-9]{1,18}\z");

    private static (string Kind, string Id) NetEaseSelection(Uri source)
    {
        if (!IsPostVideoAddress(source, NetEaseMusic)) return default;
        if (source.Fragment.StartsWith("#/", StringComparison.Ordinal))
            source = new Uri(NetEaseOrigin, source.Fragment.Substring(1));
        string kind = source.AbsolutePath.Trim('/');
        string id = HttpUtility.ParseQueryString(source.Query)["id"];
        return kind is "song" or "mv" or "album" or "playlist" or "artist/album" && NetEaseId.IsMatch(id ?? "")
            ? (kind, id) : default;
    }

    private static Uri NetEasePage(string kind, string id) => new(NetEaseOrigin, kind + "?id=" + id);

    private Task<Dictionary<string, object>> NetEaseJson(string route, Uri page, CancellationToken token) =>
        ReadMProviderJson(new Uri(NetEaseOrigin, route), page, token);

    private static string NetEaseSongName(Dictionary<string, object> song)
    {
        string title = Get(song, "name") ?? Get(song, "id");
        if (string.IsNullOrWhiteSpace(title)) return null;
        string artist = Get(ArdObjects(song, "artists").FirstOrDefault(), "name") ??
            Get(ArdObjects(song, "ar").FirstOrDefault(), "name");
        return FileNames.Safe(string.IsNullOrWhiteSpace(artist) ? title : artist + " - " + title);
    }

    private static Uri NetEaseSongMedia(Uri page, Dictionary<string, object> song)
    {
        var media = ReadMediaLink(page, Get(song, "mp3Url"));
        if (media != null) return media;
        foreach (string quality in new[] { "hMusic", "mMusic", "lMusic", "bMusic" })
        {
            media = ReadMediaLink(page, Get(Map(song, quality), "url"));
            if (media != null) return media;
        }
        return null;
    }

    private async Task<(Dictionary<string, object> Song, Uri Media)> ReadNetEaseSong(Uri page, string id, CancellationToken token)
    {
        var data = await NetEaseJson("api/song/detail/?id=" + id + "&ids=%5B" + id + "%5D", page, token);
        var song = ArdObjects(data, "songs").FirstOrDefault(item => Get(item, "id") == id);
        return (song, NetEaseSongMedia(page, song));
    }

    private async Task<(string Name, Uri Media)> ReadNetEaseVideo(Uri page, string id, CancellationToken token)
    {
        var data = Map(await NetEaseJson("api/mv/detail?id=" + id + "&type=mp4", page, token), "data");
        var renditions = Map(data, "brs");
        var media = renditions?.OrderByDescending(value => int.TryParse(value.Key, out int height) ? height : 0)
            .Select(value => ReadMediaLink(page, value.Value as string)).FirstOrDefault(address => address != null);
        string name = Get(data, "name");
        string artist = Get(data, "artistName");
        return (name == null ? null : FileNames.Safe(artist == null ? name : artist + " - " + name), media);
    }

    private async Task<Package> DiscoverNetEaseAlbum(Uri page, string kind, string id, string destination, CancellationToken token)
    {
        bool playlist = kind == "playlist";
        var data = await NetEaseJson(playlist ? "api/playlist/detail?id=" + id : "api/album/" + id + "/", page, token);
        var album = Map(data, playlist ? "result" : "album");
        string title = Get(album, "name") ?? id;
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(title) };
        var songs = playlist ? ArdObjects(album, "tracks") : ArdObjects(album, "songs");
        if (!playlist && songs.Length == 0) songs = ArdObjects(data, "songs");
        int index = 0;
        foreach (var song in songs)
        {
            string songId = Get(song, "id");
            string name = NetEaseSongName(song);
            if (!NetEaseId.IsMatch(songId ?? "") || name == null) continue;
            string track = (++index).ToString(songs.Length < 100 ? "D2" : "D3");
            AddEGalleryFile(package, NetEasePage("song", songId), track + " - " + name + ".mp3");
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<IReadOnlyList<Package>> DiscoverNetEaseMusic(Uri source, string destination, CancellationToken token)
    {
        var (kind, id) = NetEaseSelection(source);
        if (kind == null) return null;
        var page = NetEasePage(kind, id);
        if (kind == "artist/album")
        {
            var packages = new List<Package>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int offset = 0; ; offset += 100)
            {
                var data = await NetEaseJson("api/artist/albums/" + id + "?id=" + id + "&offset=" + offset + "&total=true&limit=100",
                    page, token);
                var albums = ArdObjects(data, "hotAlbums").Select(album => Get(album, "id"))
                    .Where(value => NetEaseId.IsMatch(value ?? "") && seen.Add(value)).ToArray();
                foreach (string album in albums)
                    if (await DiscoverNetEaseAlbum(NetEasePage("album", album), "album", album, destination, token) is { } result)
                        packages.Add(result);
                if (albums.Length == 0 || !ArdFlag(data, "more")) break;
            }
            return packages;
        }
        if (kind is "album" or "playlist")
            return await DiscoverNetEaseAlbum(page, kind, id, destination, token) is { } collection ? new[] { collection } : null;
        string title;
        if (kind == "song")
        {
            var (song, _) = await ReadNetEaseSong(page, id, token);
            title = NetEaseSongName(song);
        }
        else (title, _) = await ReadNetEaseVideo(page, id, token);
        if (title == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = title };
        AddEGalleryFile(package, page, title + (kind == "song" ? ".mp3" : ".mp4"));
        return new[] { package };
    }

    private async Task<DownloadFile> ResolveQueuedNetEaseMusic(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool IsTrack(Uri url) => NetEaseSelection(url).Kind is "song" or "mv";
        var page = IsTrack(saved.Url) ? saved.Url : IsTrack(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverNetEaseMusic(page, destination, token);
        var file = packages?.SingleOrDefault()?.Files.SingleOrDefault();
        if (file == null) return null;
        if (IsTrack(saved.Url) && Regex.IsMatch(saved.Name ?? "", @"\A[0-9]{2,3} - ") &&
            saved.Name.EndsWith(" - " + file.Name, StringComparison.OrdinalIgnoreCase)) file.Name = saved.Name;
        return await ProbeQueuedFile(saved, file, OpenNetEaseMusic, token,
            !IsTrack(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenNetEaseMusic(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (kind, id) = NetEaseSelection(file.Url);
        var page = NetEasePage(kind, id);
        Uri media;
        if (kind == "song")
        {
            var (song, published) = await ReadNetEaseSong(page, id, token);
            if (song == null) throw new FileNotFoundException("NetEase did not list the selected song.");
            media = published ?? new Uri(NetEaseOrigin, "song/media/outer/url?id=" + id + ".mp3");
        }
        else (_, media) = await ReadNetEaseVideo(page, id, token);
        if (media == null) throw new IOException("NetEase did not publish a downloadable rendition.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
