using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Web.Script.Serialization;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string ComicWalker = "comic-walker.com";
    private static readonly Regex ComicEpisode = new(
        """(?:["'](?:episode_id|episodeId)["']\s*:\s*|\bdata-episode-id\s*=\s*)(?:["'](?<id>[a-zA-Z0-9_-]{1,100})["']|(?<id>[0-9]{1,20})(?=[,}\s]))""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex ComicEndpoint = new(
        """\bdata-api-endpoint-urls?\s*=\s*(?<quote>["'])(?<value>.*?)\k<quote>""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsComicWalkerPage(Uri address) => IsPostVideoAddress(address, ComicWalker) &&
        (address.AbsolutePath.StartsWith("/viewer/", StringComparison.Ordinal) ||
            address.AbsolutePath.StartsWith("/contents/detail/", StringComparison.Ordinal) ||
            address.AbsolutePath.StartsWith("/detail/", StringComparison.Ordinal));

    private async Task<IReadOnlyList<Package>> DiscoverComicWalker(Uri source, string destination, CancellationToken token)
    {
        if (!IsComicWalkerPage(source)) return null;
        var (page, html) = await ReadPublicVideoPost(new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri,
            ComicWalker, token);
        if (html == null) return null;
        var links = AlphaEpisodeAnchors.Matches(html).Cast<Match>()
            .Select(anchor => PublicPostMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"), ComicWalker))
            .Where(address => IsComicWalkerPage(address) && address.AbsolutePath.StartsWith("/viewer/", StringComparison.Ordinal))
            .Distinct().Where(address => address.AbsolutePath != page.AbsolutePath).ToArray();
        if (!page.AbsolutePath.StartsWith("/viewer/", StringComparison.Ordinal) && links.Length > 0)
        {
            var volumes = new List<Package>();
            foreach (var link in links)
            {
                var (reader, markup) = await ReadPublicVideoPost(link, ComicWalker, token);
                if (markup != null && await ReadComicFrames(reader, markup, destination, token) is { } volume) volumes.Add(volume);
            }
            return volumes;
        }
        var package = await ReadComicFrames(page, html, destination, token);
        return package == null ? null : new[] { package };
    }

    private async Task<Package> ReadComicFrames(Uri page, string html, string destination, CancellationToken token)
    {
        string endpoint = ComicEndpoint.Match(html).Groups["value"].Value;
        if (endpoint.Length == 0) return null;
        Dictionary<string, object> endpoints;
        try { endpoints = Parse(WebUtility.HtmlDecode(endpoint)); }
        catch (ArgumentException) { return null; }
        string episode = ComicEpisode.Match(html).Groups["id"].Value;
        if (episode.Length == 0 || !Uri.TryCreate(Get(endpoints, "nc"), UriKind.Absolute, out var origin) ||
            origin.Scheme != "https" || !IsPostVideoAddress(origin, ComicWalker)) return null;
        var address = new Uri(origin.AbsoluteUri.TrimEnd('/') + "/api/v1/comicwalker/episodes/" + episode + "/frames");
        using var response = await GetFollowing(address, token, (_, target) =>
        {
            if (target.Scheme != "https" || !IsPostVideoAddress(target, ComicWalker))
                throw new InvalidDataException("The comic reader redirected outside its site.");
        });
        if (!response.IsSuccessStatusCode) return null;
        object json;
        try { json = new JavaScriptSerializer().DeserializeObject(await ReadText(response.Content, token)); }
        catch (ArgumentException) { return null; }
        if (json is Dictionary<string, object> envelope)
        {
            if (!envelope.TryGetValue("frames", out json))
                Map(envelope, "data")?.TryGetValue("frames", out json);
        }
        if (json is not System.Collections.IList frames) return null;
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(title.Length > 0 ? title : episode) };
        foreach (var item in frames)
        {
            if (item is not Dictionary<string, object> frame ||
                !string.IsNullOrEmpty(Get(frame, "drm_hash")) ||
                frame.TryGetValue("encrypted", out var encrypted) && encrypted is not false ||
                frame.TryGetValue("encryption", out var encryption) && encryption != null ||
                Get(frame, "source_url") is not { Length: > 0 } url)
                return null;
            var image = PublicPostMediaLink(page, url, ComicWalker);
            if (image == null) return null;
            string extension = Path.GetExtension(image.AbsolutePath).ToLowerInvariant();
            if (extension is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".gif")) return null;
            AddDirect(package, image, $"{package.Files.Count + 1:D3}{extension}", null);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedComicWalker(DownloadFile saved, Uri reader, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var properties = ReadQueuedProperties(saved);
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var deliveries = new[] { Get(properties, "directurl"), Get(descriptor, "directurl"), saved.Url?.OriginalString }
            .Select(DirectHttpAddress).Where(address => IsPostVideoAddress(address, ComicWalker) && !IsComicWalkerPage(address))
            .GroupBy(address => (address.Host, address.AbsolutePath)).Take(2).ToArray();
        if (deliveries.Length != 1) return null;
        var direct = deliveries[0].First();
        reader = IsComicWalkerPage(reader) ? reader :
            (ReadQueuedStreamPages(saved, reader, IsComicWalkerPage).Concat(ReadQueuedDescriptorPages(saved, IsComicWalkerPage))
                .Distinct().Take(2).ToArray() is { Length: 1 } originals ? originals[0] : null);
        IReadOnlyList<Package> books = null;
        try
        {
            if (reader != null) books = await DiscoverComicWalker(reader, destination, token);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException) { }
        var matches = books?.SelectMany(book => book.Files)
            .Where(file => file.Url.Host == direct.Host && file.Url.AbsolutePath == direct.AbsolutePath).Take(2).ToArray();
        Uri delivery = matches?.Length == 1 ? matches[0].Url : direct;
        if (delivery.Scheme != "https" || !FileNames.Extension(delivery.AbsolutePath).Equals(FileNames.Extension(saved.Name), StringComparison.OrdinalIgnoreCase))
            return null;
        using var response = await GetFollowing(delivery, token, (request, address) =>
        {
            if (address.Scheme != "https" || !IsPostVideoAddress(address, ComicWalker))
                throw new InvalidDataException("The frame redirected outside ComicWalker.");
            if (reader != null) request.Headers.Referrer = reader;
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        });
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.PartialContent ||
            headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range || range.Length != saved.Size ||
            headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true ||
            headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))) return null;
        return new DownloadFile
        {
            Url = delivery, Size = range.Length, Name = saved.Name, Category = saved.Category,
            Checksum = ReadQueuedChecksum(saved), RelativeFolder = saved.RelativeFolder,
            SavedHttpHeaders = reader == null ? null : new Dictionary<string, string> { ["Referer"] = reader.AbsoluteUri }
        };
    }
}
