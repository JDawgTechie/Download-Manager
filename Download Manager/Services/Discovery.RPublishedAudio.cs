using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string ReverbNation = "reverbnation.com";
    private const string Rozhlas = "rozhlas.cz";
    private static readonly Uri RokfinApi = new("https://prod-api-v2.production.rokfin.com/api/v2/public/");
    private static readonly Regex ReverbSong = Route(@"/[a-z0-9_-]+/song/[0-9]+-[a-z0-9-]+");
    private static readonly Regex ReverbCatalog = Route(@"/[a-z0-9_-]+/songs");
    private static readonly Regex ReverbConfig = new(
        """\bvar\s+config\s*=\s*(?<value>\{.*?\})\s*;""", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex RozhlasPage = Route(@"/[a-z0-9-]+-[0-9]+");
    private static readonly Regex RozhlasPlayer = new(
        """\bdata-player\s*=\s*(?<quote>["'])(?<value>.*?)\k<quote>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex RozhlasAudioEmbed = new(
        """https://prehravac\.rozhlas\.cz/audio/[0-9]+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RokfinPage = Route(@"/(?<kind>post|stream)/(?<value>[0-9]+)(?:/[^/]+)?");
    private sealed record RAudio(Uri Source, string Title, Uri Address);

    private static bool IsReverbSong(Uri source) => IsPostVideoAddress(source, ReverbNation) && ReverbSong.IsMatch(source.AbsolutePath);
    private static bool IsRokfin(Uri source) => IsPostVideoAddress(source, "rokfin.com") && RokfinPage.IsMatch(source.AbsolutePath);

    private async Task<RAudio> ReadReverbSong(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), ReverbNation, token);
        if (html == null) return null;
        var song = Map(ReadProviderJsonObject(FilePageValue(ReverbConfig, html)), "PRIMARY_SONG");
        var media = ReadMediaLink(page, Get(song, "url"));
        if (!IsPublishedFileDelivery(media)) return null;
        string title = Get(song, "name") ?? EGalleryTitle(page, html);
        string artist = Get(Map(song, "artist"), "name");
        return new(page, string.IsNullOrWhiteSpace(artist) ? title : artist + " - " + title, media);
    }

    private async Task<Package> DiscoverReverb(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, ReverbNation)) return null;
        if (IsReverbSong(source))
        {
            var song = await ReadReverbSong(source, token);
            if (song == null) return null;
            var result = new Package { Source = song.Source, Destination = destination, Name = song.Title };
            AddEGalleryFile(result, song.Source, song.Title + ".mp3");
            return result;
        }
        if (!expand || !ReverbCatalog.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), ReverbNation, token);
        if (html == null) return null;
        var list = Map(ReadProviderJsonObject(FilePageValue(ReverbConfig, html)), "SONGS_WITH_PAGINATION");
        if (list == null) return null;
        var package = new Package { Source = page, Destination = destination, Name = EGalleryTitle(page, html) };
        var seen = new HashSet<Uri>();
        foreach (var song in AlfafileRows(list, "results"))
        {
            var address = ReadMediaLink(page, Get(song, "homepage_url"));
            if (!IsReverbSong(address) || !seen.Add(address)) continue;
            string title = Get(song, "name") ?? Uri.UnescapeDataString(address.Segments.Last());
            AddEGalleryFile(package, address, FileNames.Safe(title) + ".mp3");
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverRozhlas(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Rozhlas) || !RozhlasPage.IsMatch(source.AbsolutePath)) return null;
        string domain = source.Host;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), domain, token);
        if (html == null) return null;
        string title = EGalleryTitle(page, html);
        var package = new Package { Source = page, Destination = destination, Name = title };
        var results = new List<Package>();
        var seen = new HashSet<Uri>();
        await AddTracks(page, html);
        foreach (Match frame in RozhlasAudioEmbed.Matches(html))
        {
            if (!Uri.TryCreate(frame.Value, UriKind.Absolute, out var player) || !seen.Add(player)) continue;
            var (address, content) = await ReadPublicVideoPost(player, "prehravac.rozhlas.cz", token);
            if (content != null) await AddTracks(address, content);
        }
        if (package.Files.Count > 0) results.Insert(0, package);
        return results.Count > 0 ? results : null;

        async Task AddTracks(Uri parent, string markup)
        {
            foreach (Match player in RozhlasPlayer.Matches(markup))
            {
                var data = Map(ReadProviderJsonObject(WebUtility.HtmlDecode(player.Groups["value"].Value)), "data");
                if (data == null) continue;
                foreach (var row in AlfafileRows(data, "playlist"))
                {
                    string name = Get(row, "title") ?? title;
                    foreach (var link in AlfafileRows(row, "audioLinks"))
                    {
                        var media = ReadMediaLink(parent, Get(link, "url"));
                        if (!IsPublishedFileDelivery(media) || !seen.Add(media)) continue;
                        if (IsPlaylist(media))
                        {
                            var hls = await DiscoverHlsPackage(media, media, name, destination, token, parent);
                            if (hls != null) results.Add(hls);
                        }
                        else if (FileNames.Category(media.AbsolutePath) == FileCategory.Audio)
                            AddEGalleryFile(package, media, name + FileNames.Extension(media.AbsolutePath));
                    }
                }
            }
        }
    }

    private async Task<RAudio> ReadRokfin(Uri source, CancellationToken token)
    {
        var match = RokfinPage.Match(source.AbsolutePath);
        string kind = match.Groups["kind"].Value;
        var page = JPublicAddress(source);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(RokfinApi, kind + "/" + match.Groups["value"].Value));
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
        bool post = kind == "post";
        if (ArdFlag(data, post ? "premiumPlan" : "premium"))
            throw new IOException("Rokfin marks this program as subscriber-only.");
        var content = post ? Map(data, "content") : data;
        if (post && Get(content, "contentType")?.ToLowerInvariant() is not ("audio" or "video")) return null;
        string title = Get(content, post ? "contentTitle" : "title");
        var media = ReadMediaLink(page, Get(content, post ? "contentUrl" : "vodUrl"));
        return IsPublishedFileDelivery(media) && !media.AbsolutePath.EndsWith("/fake.m3u8", StringComparison.OrdinalIgnoreCase) && title != null
            ? new(page, title, media) : null;
    }

    private async Task<Package> DiscoverRokfin(Uri source, string destination, CancellationToken token)
    {
        if (!IsRokfin(source)) return null;
        var media = await ReadRokfin(source, token);
        if (media == null) return null;
        if (IsPlaylist(media.Address))
            return await DiscoverHlsPackage(media.Source, media.Address, media.Title, destination, token, media.Source);
        var package = new Package { Source = media.Source, Destination = destination, Name = media.Title };
        string extension = FileNames.Extension(media.Address.AbsolutePath);
        AddEGalleryFile(package, media.Source, media.Title + (extension.Length > 0 ? extension : ".mp4"));
        return package;
    }

    private async Task<HttpResponseMessage> OpenRPublishedMedia(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var source = IsReverbSong(file.Url) ? await ReadReverbSong(file.Url, token) : await ReadRokfin(file.Url, token);
        if (source == null) throw new IOException("The provider did not renew the published media.");
        return await OpenKFileDelivery(file, source.Address, range, token, source.Source);
    }

    private async Task<DownloadFile> ResolveQueuedRPublishedMedia(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null) return null;
        bool rokfin = saved.EngineHost == "rokfincom";
        Func<Uri, bool> isItem = rokfin ? IsRokfin : IsReverbSong;
        var page = isItem(saved.Url) ? saved.Url : isItem(source) ? source : null;
        if (page == null) return null;
        var package = rokfin ? await DiscoverRokfin(page, destination, token) : await DiscoverReverb(page, destination, false, token);
        if (package?.Files.Any(file => file.Hls != null) == true) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null) return null;
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), OpenRPublishedMedia, token,
            !isItem(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}
