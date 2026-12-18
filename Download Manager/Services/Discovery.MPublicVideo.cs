using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string ManHub = "manhub.com";
    private const string MathWorks = "mathworks.com";
    private static readonly Regex ManHubRoute = new(@"\A/watch/[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex ManHubTitle = new("""<h2\b[^>]*class\s*=\s*["']h2-head["'][^>]*>(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex ManHubSource = new(
        """(?:\bvar\s+url\s*=|["']?\b(?:file|video)["']?\s*:)\s*["'](?<url>https?://[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MathWorksRoute = new(@"\A/videos/[a-z0-9-]+-[0-9]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex MathWorksPlayers = new("""<(?:video-js|video|iframe|div)\b(?<attributes>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex BrightcoveName = new(@"\A[A-Za-z0-9_-]{1,100}\z");

    private static bool IsManHub(Uri source) => IsPostVideoAddress(source, ManHub) && ManHubRoute.IsMatch(source.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedMPublicVideo(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        bool manHub = saved.EngineHost is ManHub or "manhubcom";
        bool IsPage(Uri address) => manHub ? IsManHub(address) : IsMediaDelivery(address);
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = manHub ? await DiscoverManHub(page, destination, token) : await DiscoverMediaDelivery(page, destination, token);
        if (package == null) return null;
        if (!manHub || saved.Hls != null || package.Files.Any(file => file.Hls != null))
            return MatchQueuedHlsVariant(saved, package);
        var previousAsset = !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(), OpenManHub, token, previousAsset);
    }

    private async Task<(Uri Page, Uri Delivery, string Title)> ReadManHub(Uri address, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(address), ManHub, token);
        if (html == null || !IsManHub(page)) return default;
        string name = FilePageValue(ManHubTitle, html);
        var video = ReadMediaLink(page, ManHubSource.Match(html).Groups["url"].Value) ??
            HPublishedVideo(page, html).FirstOrDefault();
        return (page, video, name.Length == 0 ? EGalleryTitle(page, html) : FileNames.Safe(name));
    }

    private async Task<Package> DiscoverManHub(Uri source, string destination, CancellationToken token)
    {
        if (!IsManHub(source)) return null;
        var (page, media, title) = await ReadManHub(source, token);
        if (media == null) return null;
        if (FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            return await DiscoverHlsPackage(page, media, title, destination, token, page);
        var package = new Package { Source = source, Name = title, Destination = destination };
        string suffix = FileNames.Extension(media.AbsolutePath).Equals(".flv", StringComparison.OrdinalIgnoreCase) ? ".flv" : ".mp4";
        AddEGalleryFile(package, page, title + suffix);
        return package;
    }

    private async Task<HttpResponseMessage> OpenManHub(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _) = await ReadManHub(file.Url, token);
        if (media == null) throw new IOException("The site did not renew the video file.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedMathWorks(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        bool IsPage(Uri address) => IsPostVideoAddress(address, MathWorks) && MathWorksRoute.IsMatch(address.AbsolutePath);
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverMathWorks(page, destination, token, preferBest: false);
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (package.Files.Any(file => file.Dash != null)) return MatchQueuedDashTracks(saved, package);
        if (saved.Size is not > 0 || saved.HasEstimatedSize || saved.Hls != null || saved.Dash != null) return null;
        var matches = package.Files.Where(file => file.BrightcoveRendition != null && file.Size == saved.Size &&
            (saved.BrightcoveRendition == null || file.BrightcoveRendition == saved.BrightcoveRendition) &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved)) : null;
    }

    private async Task<Package> DiscoverMathWorks(Uri source, string destination, CancellationToken token, bool preferBest = true)
    {
        if (!IsPostVideoAddress(source, MathWorks) || !MathWorksRoute.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), MathWorks, token);
        if (html == null) return null;
        foreach (Match match in MathWorksPlayers.Matches(html))
        {
            string attributes = match.Groups["attributes"].Value;
            var player = ReadBrightcoveEmbed(page, attributes);
            if (!TryBrightcovePlayer(player, out var configured)) continue;
            var result = await DiscoverBrightcove(player, configured, destination, token);
            result.Source = source;
            if (preferBest && result.Files.All(file => file.BrightcoveRendition != null))
            {
                var best = result.Files.OrderByDescending(file => int.TryParse(Regex.Match(file.BrightcoveRendition, @"x(?<height>[0-9]+):").Groups["height"].Value, out int height) ? height : 0)
                    .ThenByDescending(file => file.Size ?? 0).First();
                result.Files.RemoveAll(file => !ReferenceEquals(file, best));
            }
            return result;
        }
        return null;
    }
}
