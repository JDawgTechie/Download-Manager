using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex DoubleJProgramPath = new(
        @"\A/(?:doublej/)?programs/[a-z0-9-]+/.+|\A/listen/programs/doublej-[a-z0-9-]+/.+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DoubleJAudio = new(
        """["'](?<url>https://[^"'\s<>]+\.(?:aac|mp3|m4a|m3u8)(?:\?[^"'\s<>]*)?)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DoubleJProgramId = new(
        """["']arid["']\s*:\s*["']papi:(?<id>[a-z0-9]{1,50})["']|On-demand\s*\((?<id>[a-z0-9]{1,50})\)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsDoubleJProgram(Uri page) => (IsPostVideoAddress(page, "doublej.net.au") ||
        IsPostVideoAddress(page, AbcAustralia) && (page.AbsolutePath.StartsWith("/doublej/", StringComparison.OrdinalIgnoreCase) ||
            page.AbsolutePath.StartsWith("/listen/programs/doublej-", StringComparison.OrdinalIgnoreCase))) &&
        DoubleJProgramPath.IsMatch(page.AbsolutePath);

    private async Task<Package> ReadDoubleJAudio(Package package, Uri page, string html, string title, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(title))
            title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        if (title.Length == 0) title = Uri.UnescapeDataString(page.Segments.Last().Trim('/')).Replace('-', ' ');
        package.Name = FileNames.Safe(title);
        var addresses = DoubleJAddresses(html).ToArray();
        if (addresses.Length == 0 && DoubleJProgramId.Match(html).Groups["id"].Value is { Length: > 0 } id)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                new Uri("https://program.abcradio.net.au/api/v1/programitems/" + id + ".json"));
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await SendForHeaders(request, token);
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                string data = await ReadText(response.Content, token);
                string label = Get(Parse(data), "title");
                if (!string.IsNullOrWhiteSpace(label)) package.Name = FileNames.Safe(label);
                addresses = DoubleJAddresses(data).ToArray();
            }
        }
        var progressive = addresses.FirstOrDefault(link => !link.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase));
        if (progressive != null)
        {
            AddAbcMedia(package, new HashSet<Uri>(), progressive, package.Name, null);
            if (package.Files.Count > 0)
            {
                package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0);
                return package;
            }
        }
        var playlist = addresses.FirstOrDefault(link => link.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase));
        if (playlist == null) return null;
        var stream = await DiscoverHlsPackage(page, playlist, package.Name, package.Destination, token);
        if (stream != null)
            foreach (var file in stream.Files)
            {
                file.Name = Path.ChangeExtension(file.Name, ".m4a");
                file.Category = FileCategory.Audio;
            }
        return stream;
    }

    private static IEnumerable<Uri> DoubleJAddresses(string text) =>
        DoubleJAudio.Matches(WebUtility.HtmlDecode(text)).Cast<Match>()
            .Select(match => Uri.TryCreate(match.Groups["url"].Value, UriKind.Absolute, out var result) ? result : null)
            .Where(address => address != null && IsAbcMedia(address))
            .Distinct();

    private async Task<DownloadFile> ResolveQueuedDoubleJ(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = IsDoubleJProgram(saved.Url) ? saved.Url :
            saved.Url != null && IsAbcMedia(saved.Url) && IsDoubleJProgram(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverAbcAustralia(page, destination, token);
        return await MatchQueuedPublishedMedia(saved, package, IsAbcMedia, token, requireName: true);
    }
}
