using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri CoubOrigin = new("https://coub.com/");
    private static readonly Regex CoubClip = new(@"\A/(?:view|embed)/(?<id>[a-zA-Z0-9]{1,40})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CoubChannel = new(@"\A/(?<id>[a-zA-Z0-9_.-]{1,100})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CoubSlug = new(@"\A[a-zA-Z0-9]{1,40}\z", RegexOptions.CultureInvariant);
    private static readonly Regex CoubDate = new(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}", RegexOptions.CultureInvariant);

    private static string CoubId(Uri source) => IsPostVideoAddress(source, "coub.com")
        ? CoubClip.Match(source.AbsolutePath).Groups["id"].Value : "";

    private async Task<Dictionary<string, object>> ReadCoub(string path, CancellationToken token)
    {
        using var response = await GetFollowing(new Uri(CoubOrigin, "api/v2/" + path), token, (_, address) =>
        {
            if (address.Scheme != "https" || !IsPostVideoAddress(address, "coub.com") ||
                !address.AbsolutePath.StartsWith("/api/v2/", StringComparison.Ordinal))
                throw new InvalidDataException("Coub redirected outside its API.");
        });
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        string json = await ReadText(response.Content, token);
        try { return Parse(json); }
        catch (ArgumentException) { return null; }
    }

    private static DownloadFile CoubVideo(string id, Dictionary<string, object> data)
    {
        string name = Get(data, "raw_video_title");
        if (string.IsNullOrWhiteSpace(name)) name = Get(data, "title");
        if (string.IsNullOrWhiteSpace(name)) name = id;
        if (!name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) name += ".mp4";
        string date = CoubDate.Match(Get(data, "created_at") ?? "").Value;
        return new DownloadFile
        {
            Url = new Uri(CoubOrigin, "view/" + id), Name = FileNames.Safe(date.Length == 0 ? name : date + "_" + name),
            Category = FileCategory.Video
        };
    }

    private async Task<Package> DiscoverCoub(Uri source, string destination, bool includeChannels, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "coub.com")) return null;
        var package = new Package { Source = source, Destination = destination };
        string id = CoubId(source);
        if (id.Length > 0)
        {
            var clip = await ReadCoub("coubs/" + id, token);
            if (clip == null) throw new IOException("This Coub is unavailable.");
            var file = CoubVideo(id, clip);
            package.Name = Path.GetFileNameWithoutExtension(file.Name);
            package.Files.Add(file);
            return package;
        }
        if (!includeChannels) return null;
        string channel = CoubChannel.Match(source.AbsolutePath).Groups["id"].Value;
        if (channel.Length == 0 || channel is "." or ".." or "view" or "embed") return null;
        package.Name = FileNames.Safe(channel);
        string slug = Uri.EscapeDataString(channel);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int pages = 1;
        for (int number = 1; number <= pages; number++)
        {
            token.ThrowIfCancellationRequested();
            var timeline = await ReadCoub($"timeline/channel/{slug}?per_page=100&permalink={slug}&order_by=newest&page={number}", token);
            if (timeline == null) break;
            var clips = ArdObjects(timeline, "coubs");
            if (clips.Length == 0) break;
            pages = (int)Math.Min(Number(timeline, "total_pages") ?? 1, 10000);
            foreach (var clip in clips)
            {
                string key = Get(clip, "permalink") ?? "";
                if (Get(clip, "type") == "Coub::Simple" && CoubSlug.IsMatch(key) && seen.Add(key))
                    package.Files.Add(CoubVideo(key, clip));
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<HttpResponseMessage> OpenCoub(DownloadFile file, string id, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var data = await ReadCoub("coubs/" + id, token);
        if (data == null) throw new IOException("This Coub is unavailable.");
        string link = Get(Map(Map(data, "file_versions"), "share"), "default")?.Replace("%{type}", "mp4").Replace("%{version}", "big");
        if (string.IsNullOrWhiteSpace(link))
        {
            var available = await ReadCoub("coubs/" + id + "/share_video_status", token);
            link = Get(available, "url");
            if (string.IsNullOrWhiteSpace(link) && Get(available, "status") is ("queued" or "working"))
                throw new IOException("Coub is preparing the video. Try the download again shortly.");
        }
        if (!Uri.TryCreate(CoubOrigin, link ?? "", out var download) || !IsCoubMedia(download))
            throw new IOException("Coub did not publish a downloadable video.");
        var response = await GetFollowing(download, token, (request, address) =>
        {
            if (!IsCoubMedia(address)) throw new InvalidDataException("The Coub download redirected outside its delivery network.");
            range(request, address);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Coub returned a page instead of the video.");
        }
        return response;
    }

    private static bool IsCoubMedia(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        address.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
        (IsHost(address, "coub.com") || address.Host is "coubsecure-s.akamaihd.net" or "coub-attachments.akamaized.net" or
            "coubsecure.akamaized.net" or "coub-videos.akamaized.net");

    private async Task<DownloadFile> ResolveQueuedCoub(DownloadFile saved, Uri source, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize ||
            !FileNames.Extension(saved.Name).Equals(".mp4", StringComparison.OrdinalIgnoreCase)) return null;
        string id = CoubId(saved.Url);
        string sourceId = CoubId(source);
        if (id.Length == 0 && IsCoubMedia(saved.Url)) id = sourceId;
        if (id.Length == 0 || sourceId.Length > 0 && sourceId != id) return null;
        var replacement = new DownloadFile
        {
            Url = new Uri(CoubOrigin, "view/" + id), Name = saved.Name, Size = saved.Size, Category = FileCategory.Video,
            Checksum = ReadQueuedChecksum(saved)
        };
        using var response = await OpenCoub(replacement, id, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        var headers = response.Content.Headers;
        return response.StatusCode == HttpStatusCode.PartialContent && headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range &&
            range.Length == saved.Size && headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase))
            ? replacement : null;
    }
}
