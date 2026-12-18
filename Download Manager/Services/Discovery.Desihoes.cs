using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Desihoes = "desihoes.com";
    private static readonly Regex DesihoesPath = new(
        @"\A/(?:video/[0-9]+/[a-z0-9-]+|embed/[a-f0-9]+)/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DesihoesPublishedMp4 = new(
        """["'](?<url>https://[^"'\\\s<>]+\.mp4(?:\?[^"'\s<>]*)?)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DesihoesVideoId = new(@"\A/video/(?<id>[0-9]+)/", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static bool IsDesihoesPage(Uri address) => IsPostVideoAddress(address, Desihoes) && DesihoesPath.IsMatch(address.AbsolutePath);

    private async Task<(Uri Page, string Title, Uri Video)> ReadDesihoes(Uri source, CancellationToken token)
    {
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        string html;
        (page, html) = await ReadPublicVideoPost(page, Desihoes, token);
        if (html == null) return default;
        if (page.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match item in AlphaEpisodeAnchors.Matches(html))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(item.Groups["attributes"].Value, "href"));
                if (!Uri.TryCreate(page, href, out var post) || !IsDesihoesPage(post) ||
                    !post.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase)) continue;
                var (resolved, postHtml) = await ReadPublicVideoPost(new UriBuilder(post) { Scheme = "https", Port = -1 }.Uri, Desihoes, token);
                if (postHtml != null) (page, html) = (resolved, postHtml);
                break;
            }
        }
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        if (title.Length == 0) title = page.Segments.Last().Trim('/').Replace('-', ' ');
        foreach (Match item in PostMediaTags.Matches(html))
        {
            string tag = item.Groups["tag"].Value.ToLowerInvariant();
            string value = WebUtility.HtmlDecode(ReadHtmlAttribute(item.Groups["attributes"].Value, "src"));
            if (tag is "source" or "video" && Uri.TryCreate(page, value, out var address) && IsDesihoesDelivery(address))
                return (page, FileNames.Safe(title), address);
        }
        string published = DesihoesPublishedMp4.Match(WebUtility.HtmlDecode(html)).Groups["url"].Value;
        return Uri.TryCreate(published, UriKind.Absolute, out var media) && IsDesihoesDelivery(media)
            ? (page, FileNames.Safe(title), media) : default;
    }

    private static bool IsDesihoesDelivery(Uri address) => address is { Scheme: "https" } &&
        IsDebridPublicLink(address) && address.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);

    private async Task<Package> DiscoverDesihoes(Uri source, string destination, CancellationToken token)
    {
        if (!IsDesihoesPage(source)) return null;
        var (page, title, video) = await ReadDesihoes(source, token);
        if (video == null) return null;
        var package = new Package { Source = page, Destination = destination };
        AddDirect(package, page, title + ".mp4", null);
        return package;
    }

    private async Task<HttpResponseMessage> OpenDesihoes(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, _, video) = await ReadDesihoes(file.Url, token);
        if (video == null) throw new IOException("The page did not return the saved video.");
        return await SendDesihoesVideo(file, page, video, range, token);
    }

    private async Task<HttpResponseMessage> SendDesihoesVideo(DownloadFile file, Uri page, Uri video,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await GetFollowing(video, token, (request, target) =>
        {
            if (!IsDesihoesDelivery(target)) throw new InvalidDataException("The video redirected outside its download service.");
            request.Headers.Referrer = new Uri(page.GetLeftPart(UriPartial.Authority));
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The video provider returned a page instead of a file.");
        }
        return RequireSavedDeliverySize(response, file, Desihoes);
    }

    private async Task<DownloadFile> ResolveQueuedDesihoes(DownloadFile file, Uri source, CancellationToken token)
    {
        if (file.Size is not > 0 || file.HasEstimatedSize || file.RequiresAccount) return null;
        var properties = ReadQueuedProperties(file);
        var pages = ReadQueuedStreamPages(file, source, IsDesihoesPage)
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        if (pages.Length != 1) return null;
        var original = pages[0].First();
        var (page, title, video) = await ReadDesihoes(original, token);
        if (video == null) return null;
        string savedId = Get(properties, "video_id");
        string currentId = DesihoesVideoId.Match(page.AbsolutePath).Groups["id"].Value;
        var savedVideo = DirectHttpAddress(file.Url?.OriginalString);
        string slugName = FileNames.Safe(page.Segments.Last().Trim('/').Replace('-', ' ')) + ".mp4";
        if (!string.IsNullOrEmpty(savedId) && savedId != currentId ||
            !string.Equals(file.Name, title + ".mp4", StringComparison.OrdinalIgnoreCase) &&
                (currentId.Length == 0 || !string.Equals(file.Name, slugName, StringComparison.OrdinalIgnoreCase)) ||
            IsDesihoesDelivery(savedVideo) && savedVideo.GetLeftPart(UriPartial.Path) != video.GetLeftPart(UriPartial.Path))
            return null;
        var candidate = new DownloadFile
        {
            Name = file.Name,
            Url = page,
            Category = FileCategory.Video,
            RelativeFolder = file.RelativeFolder
        };
        using var response = await SendDesihoesVideo(candidate, page, video, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        if (response.StatusCode != HttpStatusCode.PartialContent ||
            response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
            response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0, Length: > 0 } range)
            return null;
        candidate.Size = range.Length;
        return RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file));
    }
}
