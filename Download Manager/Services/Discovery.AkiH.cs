using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string AkiH = "aki-h.com";
    private static readonly Regex AkiHVideo = new(
        @"\A/(?:watch|videos)/(?<id>[A-Za-z0-9]{1,100})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex AkiHPlayback = new(
        @"\A/playback/v/[A-Za-z0-9]{1,100}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex AkiHStream = new(
        @"\A/v/(?<id>[A-Za-z0-9]{1,100})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex AkiHReferences = new(
        """["'](?<address>(?:https?://|/)[^\s"'<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AkiHTitle = new(
        @"<title\b[^>]*>(?<title>[^<]+)</title>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsAkiHAddress(Uri address) => address is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(address) && IsHost(address, AkiH);

    private static string AkiHVideoId(Uri address) => IsAkiHAddress(address) && address.Host is (AkiH or "www.aki-h.com")
        ? AkiHVideo.Match(address.AbsolutePath).Groups["id"].Value : "";

    private static Uri AkiHReferrer(Uri source) => new UriBuilder(source)
    {
        Scheme = "https", Port = -1, Query = "", Fragment = ""
    }.Uri;

    private static bool MatchesAkiHRenewedRendition(string original, string current)
    {
        var saved = original?.Split('|');
        var updated = current?.Split('|');
        return saved?.Length == 4 && updated?.Length == 4 &&
            Regex.IsMatch(saved[0], @"\A[0-9]+x[0-9]+\z") && long.TryParse(saved[1], out long bandwidth) && bandwidth > 0 &&
            saved[2].Length != 0 &&
            saved.Take(3).SequenceEqual(updated.Take(3), StringComparer.Ordinal);
    }

    private static IEnumerable<Uri> AkiHLinks(Uri origin, string html) =>
        AkiHReferences.Matches(html.Replace(@"\/", "/")).Cast<Match>()
            .Select(match => MediaResource(origin, WebUtility.HtmlDecode(match.Groups["address"].Value)))
            .Where(IsAkiHAddress);

    private async Task<(Uri Page, string Html)> ReadAkiHPlayer(Uri address, CancellationToken token)
    {
        using var response = await GetFollowing(address, token, (request, target) =>
        {
            if (target.Scheme != Uri.UriSchemeHttps || !IsAkiHAddress(target))
                throw new InvalidDataException("Aki-H redirected outside its player service.");
            request.Headers.Accept.ParseAdd("*/*");
        });
        return response.IsSuccessStatusCode ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
    }

    private async Task<(Uri Playlist, string Name)> ReadAkiHVideo(Uri source, CancellationToken token)
    {
        string id = AkiHVideoId(source);
        if (id.Length == 0) return default;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadAkiHPlayer(address, token);
        if (AkiHVideoId(page) != id || string.IsNullOrWhiteSpace(html)) return default;

        string name = WebUtility.HtmlDecode(AkiHTitle.Match(html).Groups["title"].Value).Trim();
        if (name.EndsWith(" - Aki-H Hentai", StringComparison.OrdinalIgnoreCase))
            name = name.Substring(0, name.Length - " - Aki-H Hentai".Length).TrimEnd();
        string title = FileNames.Safe(name.Length == 0 ? id : name);
        var links = AkiHLinks(page, html).ToArray();
        var playlist = links.FirstOrDefault(AkiHPlaylist);
        if (playlist != null) return (playlist, title);

        var playback = links.FirstOrDefault(link => AkiHPlayback.IsMatch(link.AbsolutePath));
        if (playback == null)
        {
            var (player, markup) = await ReadAkiHPlayer(new Uri("https://v.aki-h.com/f/" + id), token);
            if (string.IsNullOrWhiteSpace(markup)) return default;
            playback = AkiHLinks(player, markup).FirstOrDefault(link => AkiHPlayback.IsMatch(link.AbsolutePath));
        }

        if (playback == null) return default;
        var (embed, document) = await ReadAkiHPlayer(playback, token);
        if (string.IsNullOrWhiteSpace(document)) return default;
        var resources = AkiHLinks(embed, document).ToArray();
        playlist = resources.FirstOrDefault(AkiHPlaylist);
        if (playlist != null) return (playlist, title);
        var stream = resources.FirstOrDefault(link => AkiHStream.IsMatch(link.AbsolutePath));
        if (stream == null) return default;
        string streamId = AkiHStream.Match(stream.AbsolutePath).Groups["id"].Value;
        return (new UriBuilder(stream) { Path = "/file/" + streamId + "/", Fragment = "" }.Uri, title);
    }

    private static bool AkiHPlaylist(Uri address) => address.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    private async Task<Package> DiscoverAkiH(Uri source, string destination, CancellationToken token, string savedVariant = null)
    {
        var (playlist, title) = await ReadAkiHVideo(source, token);
        if (playlist == null) return null;
        var referrer = AkiHReferrer(source);
        var manifest = await ReadHlsManifest(playlist, token, referrer);
        var variants = ReadHlsVariants(manifest).OrderByDescending(item => item.Bandwidth).ToArray();
        if (savedVariant != null)
        {
            var exact = variants.Where(item => item.Id == savedVariant).Take(2).ToArray();
            if (exact.Length == 0)
                exact = variants.Where(item => MatchesAkiHRenewedRendition(savedVariant, item.Id)).Take(2).ToArray();
            if (exact.Length != 1) return null;
            variants = exact;
        }
        foreach (var variant in variants)
        {
            var sequence = await ReadHlsSequence(manifest, variant, token);
            if (sequence == null || sequence.TransportStream && !await ProbeTransportStream(sequence.Parts[0], token))
                continue;
            var package = new Package { Source = source, Name = title, Destination = destination };
            package.Files.Add(new DownloadFile
            {
                Url = source, Name = title + ".mp4", Category = FileCategory.Video,
                Hls = new HlsFile(playlist, variant.Id) { Referrer = referrer }
            });
            return package;
        }
        return null;
    }

    private async Task<DownloadFile> ResolveQueuedAkiH(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount) return null;
        string fileId = AkiHVideoId(file.Url);
        string sourceId = AkiHVideoId(source);
        if (fileId.Length > 0 && sourceId.Length > 0 && fileId != sourceId) return null;
        var page = fileId.Length > 0 ? file.Url : sourceId.Length > 0 ? source : null;
        if (page == null) return null;
        try
        {
            var package = await DiscoverAkiH(page, destination, token, file.Hls?.Variant);
            var candidate = package?.Files.SingleOrDefault();
            if (candidate == null || fileId.Length == 0 && file.Hls?.Variant == null &&
                !string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)) return null;
            candidate.Name = file.Name;
            candidate.Checksum = ReadQueuedChecksum(file);
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or HttpRequestException or InvalidDataException or TimeoutException or ArgumentException)
        {
            return null;
        }
    }

    internal static bool IsRestartableLegacyAkiH(DownloadFile original, DownloadFile current) =>
        original.EngineHost is AkiH or "akihcom" && current.Hls != null && AkiHVideoId(current.Url).Length > 0;
}
