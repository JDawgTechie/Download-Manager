using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri ArdAudioApi = new("https://api.ardaudiothek.de/graphql");
    private static readonly Regex ArdAudioPath = new(
        @"\A/(?<type>sendung|episode)/(?:[^/]+/)*(?<id>[0-9]+|urn:ard:[a-z]+:[a-f0-9]+)/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private const string ArdAudioFields = "id title audioList { href distributionType audioBitrate }";
    private const string ArdEpisodeQuery = "query Episode($id: ID!) { item(id: $id) { " + ArdAudioFields + " } }";
    private const string ArdShowQuery = "query Episodes($id: ID!, $cursor: Cursor) { show(id: $id) { title items(first: 50, " +
        "after: $cursor, filter: { isPublished: { equalTo: true } }) { pageInfo { hasNextPage endCursor } nodes { " +
        ArdAudioFields + " } } } }";
    private static readonly Regex ArdEpisodeId = new(
        @"\A(?:[0-9]+|urn:ard:episode:[a-f0-9]+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private async Task<Dictionary<string, object>> ReadArdAudio(string id, bool show, string cursor, CancellationToken token)
    {
        object variables = show ? new { id, cursor } : new { id };
        string body = new JavaScriptSerializer().Serialize(new { query = show ? ArdShowQuery : ArdEpisodeQuery, variables });
        using var request = new HttpRequestMessage(HttpMethod.Post, ArdAudioApi);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw new IOException("ARD Audiothek did not return the requested audio listing.");
        var data = Map(Parse(await ReadText(response.Content, token)), "data");
        return Map(data, show ? "show" : "item");
    }

    private async Task<Package> DiscoverArdAudio(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "ardaudiothek.de") && !IsPostVideoAddress(source, "ardsounds.de")) return null;
        var match = ArdAudioPath.Match(Uri.UnescapeDataString(source.AbsolutePath));
        if (!match.Success) return null;
        string id = match.Groups["id"].Value;
        bool show = id.StartsWith("urn:ard:", StringComparison.OrdinalIgnoreCase)
            ? id.StartsWith("urn:ard:show:", StringComparison.OrdinalIgnoreCase)
            : match.Groups["type"].Value.Equals("sendung", StringComparison.OrdinalIgnoreCase);
        var package = new Package { Source = source, Destination = destination };
        var known = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string cursor = null;
        do
        {
            var record = await ReadArdAudio(id, show, cursor, token);
            if (record == null)
            {
                if (package.Files.Count > 0) throw new IOException("ARD Audiothek returned an incomplete show listing.");
                return null;
            }
            package.Name ??= FileNames.Safe(Get(record, "title") ?? "ARD Audiothek");
            if (!show)
            {
                AddArdEpisode(package, record, known, id);
                break;
            }

            var items = Map(record, "items");
            if (items == null || !items.TryGetValue("nodes", out var nodes) || nodes is not IList episodes)
                throw new IOException("ARD Audiothek did not return the show's episodes.");
            foreach (var episode in episodes.OfType<Dictionary<string, object>>())
                AddArdEpisode(package, episode, known);
            var page = Map(items, "pageInfo");
            bool hasNext = ArdFlag(page, "hasNextPage");
            cursor = hasNext ? Get(page, "endCursor") : null;
            if (hasNext && (string.IsNullOrEmpty(cursor) || !cursors.Add(cursor)))
                throw new IOException("ARD Audiothek returned an invalid episode page cursor.");
        } while (cursor != null);
        return package.Files.Count > 0 ? package : null;
    }

    private static bool IsArdAudioDelivery(Uri uri) => IsDebridPublicLink(uri) && uri.Scheme == "https";

    private static IEnumerable<(Uri Address, string Extension, string Distribution, long? Bitrate)> ArdAudioSources(Dictionary<string, object> episode)
    {
        if (episode?.TryGetValue("audioList", out var audioList) != true || audioList is not IList sources) yield break;
        foreach (var source in sources.OfType<Dictionary<string, object>>()
            .OrderByDescending(audio => Get(audio, "distributionType") == "download")
            .ThenByDescending(audio => Number(audio, "audioBitrate") ?? 0))
        {
            if (!Uri.TryCreate(Get(source, "href"), UriKind.Absolute, out var address) ||
                !IsArdAudioDelivery(address)) continue;
            string extension = FileNames.Extension(address.AbsolutePath).ToLowerInvariant();
            if (extension is not (".mp3" or ".m4a" or ".aac" or ".opus" or ".ogg")) continue;
            yield return (address, extension, Get(source, "distributionType"), Number(source, "audioBitrate"));
        }
    }

    private static void AddArdEpisode(Package package, Dictionary<string, object> episode, HashSet<string> known, string requestedId = null)
    {
        var source = ArdAudioSources(episode).FirstOrDefault();
        string id = Get(episode, "id");
        if (source.Address == null || !known.Add(id ?? source.Address.AbsoluteUri)) return;
        if (!ArdEpisodeId.IsMatch(id ?? "")) id = requestedId;
        string title = FileNames.Safe(Get(episode, "title") ?? Uri.UnescapeDataString(source.Address.Segments.Last()));
        string name = title.EndsWith(source.Extension, StringComparison.OrdinalIgnoreCase) ? title : title + source.Extension;
        package.Files.Add(new DownloadFile
        {
            Name = name, Url = source.Address, Category = FileCategory.Audio,
            ArdAudioFile = ArdEpisodeId.IsMatch(id ?? "")
                ? new ArdAudioSelection(id, source.Extension, source.Distribution, source.Bitrate) : null
        });
    }

    private async Task<HttpResponseMessage> OpenArdAudio(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        Task<HttpResponseMessage> Open(Uri address) => GetFollowing(address, token, (request, target) =>
        {
            if (!IsArdAudioDelivery(target))
                throw new InvalidDataException("ARD Sounds redirected outside its published audio delivery.");
            range(request, target);
        });

        var response = await Open(file.Url);
        if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone))
        {
            if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
            {
                using (response) throw new IOException("ARD Sounds returned a page instead of the selected audio.");
            }
            return response;
        }
        response.Dispose();
        var saved = file.ArdAudioFile;
        if (!ArdEpisodeId.IsMatch(saved.EpisodeId ?? "")) throw new InvalidDataException("The saved ARD episode ID is invalid.");
        var current = await ReadArdAudio(saved.EpisodeId, false, null, token);
        var matches = ArdAudioSources(current).Where(source => source.Extension == saved.Extension &&
            source.Distribution == saved.Distribution && source.Bitrate == saved.Bitrate)
            .Select(source => source.Address).Distinct().Take(2).ToArray();
        if (matches.Length != 1 || matches[0] == file.Url)
            throw new IOException("ARD Sounds did not renew the selected audio rendition.");
        response = await Open(matches[0]);
        if (response.IsSuccessStatusCode)
        {
            long? length = response.StatusCode == HttpStatusCode.PartialContent
                ? response.Content.Headers.ContentRange?.Length : response.Content.Headers.ContentLength;
            if (IsUnexpectedHtml(response, file) || file.Size.HasValue && !file.HasEstimatedSize && length != file.Size)
            {
                using (response) throw new IOException("ARD Sounds returned a different file for this episode.");
            }
            file.Url = matches[0];
        }
        return response;
    }
}
