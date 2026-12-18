using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static long? BandcampShowId(Uri source) =>
        IsPostVideoAddress(source, Bandcamp) && source.AbsolutePath == "/" &&
        long.TryParse(HttpUtility.ParseQueryString(source.Query)["show"], NumberStyles.None,
            CultureInfo.InvariantCulture, out long id) && id > 0 ? id : null;

    private static Uri BandcampShowPage(long id) =>
        new("https://bandcamp.com/?show=" + id.ToString(CultureInfo.InvariantCulture));

    private async Task<Dictionary<string, object>> ReadBandcampShow(long id, CancellationToken token)
    {
        var endpoint = new Uri(BandcampShowPage(id),
            "api/bcweekly/2/get?id=" + id.ToString(CultureInfo.InvariantCulture) + "&lo=1&lo_action_url=https%3A%2F%2Fbandcamp.com");
        using var response = await GetFollowing(endpoint, token, (request, target) =>
        {
            if (target != endpoint) throw new InvalidDataException("Bandcamp redirected outside the selected show.");
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Referrer = BandcampShowPage(id);
        });
        if (!response.IsSuccessStatusCode) return null;
        var show = ReadProviderJsonObject(await ReadText(response.Content, token));
        return Get(show, "error") == null && (Number(show, "id") is not long returned || returned == id) ? show : null;
    }

    private static BandcampMedia ReadBandcampEpisode(Dictionary<string, object> show, long id)
    {
        const string format = "mp3-128";
        if (!Uri.TryCreate(BandcampShowPage(id), WebUtility.HtmlDecode(Get(Map(show, "audio_stream"), format)), out var audio) ||
            !IsBandcampAudio(audio)) return null;
        string title = FileNames.Safe(WebUtility.HtmlDecode(Get(show, "audio_title") ?? "Bandcamp Weekly"));
        return new BandcampMedia(title, audio, id, format);
    }

    private async Task<Package> DiscoverBandcampShow(long id, string destination, CancellationToken token)
    {
        var show = await ReadBandcampShow(id, token);
        if (show == null) return null;
        var page = BandcampShowPage(id);
        var episode = ReadBandcampEpisode(show, id);
        var package = new Package
        {
            Source = page, Name = episode?.Title ?? FileNames.Safe(Get(show, "audio_title") ?? "Bandcamp Weekly"),
            Destination = destination
        };
        if (episode != null)
            package.Files.Add(new DownloadFile
            {
                Name = episode.Title + ".mp3", Url = page, Category = FileCategory.Audio,
                BandcampTrack = new BandcampTrack(id, episode.Format)
            });
        var seen = new HashSet<long>();
        var names = new HashSet<string>(package.Files.Select(file => file.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var row in ArdObjects(show, "tracks"))
        {
            long? trackId = Number(row, "track_id");
            if (trackId is not > 0 || seen.Contains(trackId.Value) ||
                !Uri.TryCreate(page, Get(row, "track_url"), out var release) || !IsBandcampReleaseCandidate(release)) continue;
            try
            {
                var track = await DiscoverBandcampAlbum(release, destination, token, trackId);
                if (track?.Files.SingleOrDefault(file => file.BandcampTrack?.Id == trackId) is not { } file) continue;
                seen.Add(trackId.Value);
                if (!names.Add(file.Name))
                {
                    string extension = FileNames.Extension(file.Name);
                    file.Name = FileNames.Safe(Path.GetFileNameWithoutExtension(file.Name) + $" ({trackId})") + extension;
                    names.Add(file.Name);
                }
                package.Files.Add(file);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
            { }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<DownloadFile> ResolveQueuedBandcampEpisode(DownloadFile saved, long id, CancellationToken token)
    {
        var page = BandcampShowPage(id);
        var episode = ReadBandcampEpisode(await ReadBandcampShow(id, token), id);
        if (episode == null) return null;
        var package = new Package { Source = page };
        package.Files.Add(new DownloadFile
        {
            Name = saved.Name, Url = episode.Address, Category = FileCategory.Audio,
            BandcampTrack = new BandcampTrack(id, episode.Format)
        });
        var result = await MatchQueuedPublishedMedia(saved, package, IsBandcampAudio, token, allowUnknownSize: true);
        if (result != null)
        {
            result.Url = page;
            result.SavedHttpHeaders = null;
        }
        return result;
    }
}
