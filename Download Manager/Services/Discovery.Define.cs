using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] DefineDomains = { "definebabe.com", "definebabes.com", "definefetish.com" };
    private static readonly Regex DefinePath = new(@"\A/video/[a-zA-Z0-9]+/[a-zA-Z0-9-]+/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DefinePlayer = new(
        """(?<url>/player/get_video\.php\?q=(?<height>[0-9]{3,4})p(?:&[^"'<>\s]*)?)(?=["'<>\s]|\z)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DefineVideoId = new(
        """(?:\bvideo_id\s*=\s*|["']video_id["']\s*:\s*["']?|\bid\s*=\s*["']comment_object_id["']\s+value\s*=\s*["'])(?<id>[0-9]{1,18})(?![0-9])""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string DefineSite(Uri address) => DefineDomains.FirstOrDefault(domain => IsPostVideoAddress(address, domain));
    private static bool IsDefinePage(Uri address) => DefineSite(address) != null && DefinePath.IsMatch(address.AbsolutePath);

    private async Task<(Uri Page, string Title, Uri Media, HashSet<Uri> Embeds)> ReadDefineVideo(Uri source, CancellationToken token)
    {
        string domain = DefineSite(source);
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, domain, token);
        if (html == null) return default;
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        if (title.Length == 0) title = page.Segments.Last().Trim('/').Replace('-', ' ');
        title = FileNames.Safe(title);
        var embeds = new HashSet<Uri>();
        foreach (Match item in PostMediaTags.Matches(html))
        {
            string src = WebUtility.HtmlDecode(ReadHtmlAttribute(item.Groups["attributes"].Value, "src"));
            if (src.Length == 0 || !Uri.TryCreate(page, src, out var link) || link.Scheme != "https" || !IsDebridPublicLink(link)) continue;
            if (item.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase) && DefineSite(link) == null)
                embeds.Add(link);
            else if (link.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
                item.Groups["tag"].Value is "source" or "video")
                return (page, title, link, embeds);
        }
        string option = DefinePlayer.Matches(WebUtility.HtmlDecode(html)).Cast<Match>()
            .OrderByDescending(match => int.Parse(match.Groups["height"].Value, System.Globalization.CultureInfo.InvariantCulture))
            .Select(match => match.Groups["url"].Value).FirstOrDefault();
        if (option != null) return (page, title, new Uri(page, option), embeds);
        string id = DefineVideoId.Match(html).Groups["id"].Value;
        if (id.Length == 0) return (page, title, null, embeds);
        var config = new Uri(page, "/player/config.php?id=" + id);
        using var response = await GetFollowing(config, token, (request, target) =>
        {
            if (target.Scheme != "https" || DefineSite(target) != domain)
                throw new InvalidDataException("The player redirected outside the site.");
            request.Headers.Referrer = page;
        });
        if (!response.IsSuccessStatusCode) return (page, title, null, embeds);
        Dictionary<string, object> data;
        try { data = Parse(await ReadText(response.Content, token)); }
        catch (ArgumentException) { return (page, title, null, embeds); }
        string video = Get(data, "video_alt_url");
        if (string.IsNullOrWhiteSpace(video)) video = Get(data, "video_url");
        if (!string.IsNullOrWhiteSpace(video) && Uri.TryCreate(page, video, out var file) && file.Scheme == "https" &&
            IsDebridPublicLink(file)) return (page, title, file, embeds);
        return (page, title, null, embeds);
    }

    private async Task<IReadOnlyList<Package>> DiscoverDefine(Uri source, string destination, bool expandEmbeds, CancellationToken token)
    {
        if (!IsDefinePage(source)) return null;
        var (page, title, media, embeds) = await ReadDefineVideo(source, token);
        if (media == null)
            return expandEmbeds && embeds is { Count: > 0 } ? await DiscoverBundleTargets(embeds, destination, token) : null;
        var package = new Package { Source = page, Destination = destination };
        AddDirect(package, page, title + ".mp4", null);
        return new[] { package };
    }

    private async Task<HttpResponseMessage> OpenDefine(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, _, media, _) = await ReadDefineVideo(file.Url, token);
        if (media == null) throw new IOException("The provider did not return the saved video.");
        return await OpenDefineMedia(file, page, media, range, token);
    }

    private async Task<DownloadFile> ResolveQueuedDefine(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var pages = ReadQueuedStreamPages(saved, source, IsDefinePage)
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal)
            .Take(2).ToArray();
        if (pages.Length != 1) return null;
        var original = pages[0].First();
        var (page, title, media, _) = await ReadDefineVideo(original, token);
        if (media == null || !string.Equals(saved.Name, title + ".mp4", StringComparison.OrdinalIgnoreCase) ||
            !IsDefinePage(saved.Url) && (!IsDebridPublicLink(saved.Url) ||
                !string.Equals(saved.Url.GetLeftPart(UriPartial.Path), media.GetLeftPart(UriPartial.Path), StringComparison.Ordinal)))
            return null;
        var current = new DownloadFile
        {
            Url = page,
            Name = title + ".mp4",
            Category = FileCategory.Video,
            RelativeFolder = saved.RelativeFolder
        };
        using var response = await OpenDefineMedia(current, page, media, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        if (response.StatusCode != HttpStatusCode.PartialContent ||
            response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
            response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0, Length: > 0 } range)
            return null;
        current.Size = range.Length;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenDefineMedia(DownloadFile file, Uri page, Uri media,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await GetFollowing(media, token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsDebridPublicLink(target))
                throw new InvalidDataException("The video redirected to an unsupported download address.");
            request.Headers.Referrer = page;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The video provider returned a page instead of a file.");
        }
        return RequireSavedDeliverySize(response, file, "Define");
    }
}
