using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string BitChute = "bitchute.com";
    private static readonly Uri BitChuteSite = new("https://www.bitchute.com/");
    private static readonly Uri BitChuteApi = new("https://api.bitchute.com/api/");
    private static readonly Regex BitChutePage = new(
        @"\A/(?<kind>video|embed|channel)/(?<id>[a-zA-Z0-9_-]{1,100})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex BitChuteId = new(@"\A[a-zA-Z0-9_-]{1,100}\z", RegexOptions.CultureInvariant);

    private static string BitChuteVideoId(Uri source)
    {
        if (!IsPostVideoAddress(source, BitChute)) return "";
        var match = BitChutePage.Match(source.AbsolutePath);
        return match.Groups["kind"].Value is "video" or "embed" ? match.Groups["id"].Value : "";
    }

    private async Task<Dictionary<string, object>> ReadBitChute(string path, object parameters, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BitChuteApi, path));
        request.Headers.Referrer = BitChuteSite;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("Origin", BitChuteSite.GetLeftPart(UriPartial.Authority));
        request.Content = new StringContent(new JavaScriptSerializer().Serialize(parameters), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new IOException("BitChute reported that this content is restricted.");
        if (!response.IsSuccessStatusCode) return null;
        string json = await ReadText(response.Content, token);
        return json.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(json) : null;
    }

    private async Task<Package> DiscoverBitChute(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, BitChute)) return null;
        var match = BitChutePage.Match(source.AbsolutePath);
        if (!match.Success) return null;
        string id = match.Groups["id"].Value;
        var package = new Package { Source = source, Destination = destination, Name = id };
        var videos = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!match.Groups["kind"].Value.Equals("channel", StringComparison.OrdinalIgnoreCase))
        {
            var metadata = await ReadBitChute("beta9/video", new { video_id = id }, token);
            string title = Get(metadata, "video_name") ?? Get(metadata, "name") ?? Get(metadata, "title");
            if (string.IsNullOrWhiteSpace(title)) return null;
            package.Name = FileNames.Safe(WebUtility.HtmlDecode(title));
            AddBitChuteVideo(package, videos, names, id, title);
        }
        else
        {
            const int limit = 10;
            int offset = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var metadata = await ReadBitChute("beta/channel/videos", new { channel_id = id, offset, limit }, token);
                var items = ArdObjects(metadata, "videos");
                int before = videos.Count;
                foreach (var row in items)
                    AddBitChuteVideo(package, videos, names, Get(row, "video_id"), Get(row, "video_name"));
                if (items.Length < limit || videos.Count == before) break;
                offset += items.Length;
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddBitChuteVideo(Package package, HashSet<string> seen, HashSet<string> names, string id, string title)
    {
        if (id == null || !BitChuteId.IsMatch(id) || !seen.Add(id)) return;
        string titleName = FileNames.Safe(WebUtility.HtmlDecode(string.IsNullOrWhiteSpace(title) ? id : title));
        if (titleName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) titleName = titleName.Substring(0, titleName.Length - 4);
        string name = titleName + ".mp4";
        for (int index = 2; !names.Add(name); index++) name = $"{titleName} ({index}).mp4";
        package.Files.Add(MakeBitChuteVideo(id, name));
    }

    private static DownloadFile MakeBitChuteVideo(string id, string name) => new()
    {
        Url = new Uri(BitChuteSite, "video/" + id + "/"), Name = name, Category = FileCategory.Video,
        HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
    };

    private static bool IsBitChuteDelivery(Uri uri) => uri is { Scheme: "https" } &&
        (IsPostVideoAddress(uri, BitChute) || IsPostVideoAddress(uri, "bitchute.net"));

    private static DownloadFile ResolveQueuedBitChute(DownloadFile file, Uri source)
    {
        string id = BitChuteVideoId(file.Url);
        string sourceId = BitChuteVideoId(source);
        if (id.Length == 0 && IsBitChuteDelivery(file.Url)) id = sourceId;
        if (id.Length == 0 || sourceId.Length > 0 && id != sourceId ||
            !FileNames.Extension(file.Name).Equals(".mp4", StringComparison.OrdinalIgnoreCase)) return null;
        var replacement = MakeBitChuteVideo(id, file.Name);
        replacement.Size = file.Size;
        replacement.HasEstimatedSize = file.HasEstimatedSize;
        replacement.Checksum = ReadQueuedChecksum(file);
        return replacement;
    }

    private async Task<HttpResponseMessage> OpenBitChute(DownloadFile file, string id, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var data = await ReadBitChute("beta/video/media", new { video_id = id }, token);
        if (!Uri.TryCreate(Get(data, "media_url"), UriKind.Absolute, out var delivery) || !IsBitChuteDelivery(delivery))
            throw new IOException("BitChute did not provide a file on its delivery servers.");
        var response = await GetFollowing(delivery, token, (request, address) =>
        {
            if (!IsBitChuteDelivery(address)) throw new InvalidDataException("The file redirected outside BitChute.");
            request.Headers.Referrer = file.Url;
            range(request, address);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("BitChute returned a page instead of the saved video.");
        }
        return response;
    }
}
