using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri BrOrigin = new("https://www.br.de/");
    private static readonly Regex BrPodcastPath = new(
        @"\A/mediathek/podcast/[a-z0-9_-]+/(?:(?<slug>[a-z0-9_-]+)/)?(?<id>[0-9]{1,18})/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BrMediathekPage = new(@"\A/mediathek/(?:video|audio|sendung)/[^/].*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsBrAudio(Uri address) => address is { Scheme: "https" } &&
        (IsPostVideoAddress(address, "br.de") || IsPostVideoAddress(address, "ard.de") ||
            IsPostVideoAddress(address, "ardaudiothek.de") || IsPostVideoAddress(address, "ardsounds.de"));

    private static bool IsBrMediaPage(Uri address) => IsPostVideoAddress(address, "br.de") &&
        (BrPodcastPath.IsMatch(address.AbsolutePath) || BrMediathekPage.IsMatch(address.AbsolutePath));

    private async Task<IReadOnlyList<Package>> DiscoverBrMediathek(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "br.de") || !BrMediathekPage.IsMatch(source.AbsolutePath)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var response = await GetFollowing(start, token, (_, target) =>
        {
            if (target.Scheme != "https" || !(IsBrAudio(target) || IsPostVideoAddress(target, ArdMediathek)))
                throw new InvalidDataException("The BR media page redirected outside BR and ARD.");
        });
        if (!response.IsSuccessStatusCode) return null;
        var page = response.RequestMessage.RequestUri;
        if (IsPostVideoAddress(page, ArdMediathek) || IsArdShortLink(page))
            return await DiscoverArdPackages(page, destination, null, expand, token);
        if (IsPostVideoAddress(page, "ardaudiothek.de") || IsPostVideoAddress(page, "ardsounds.de"))
            return await DiscoverArdAudio(page, destination, token) is { } audio ? new[] { audio } : null;
        if (!IsPostVideoAddress(page, "br.de") || response.Content.Headers.ContentType?.MediaType != "text/html") return null;

        string html = await ReadText(response.Content, token);
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        var package = new Package { Source = page, Destination = destination, Name = title.Length == 0 ? "BR Media" : FileNames.Safe(title) };
        var known = new HashSet<Uri>();
        var embeds = new HashSet<Uri>(await AddPublicPostMedia(package, page, html, "br.de", known, token));
        foreach (Match tag in PublishedAudioTags.Matches(html))
        {
            string attributes = tag.Groups["attributes"].Value;
            if (ReadHtmlAttribute(attributes, "property") is "og:audio" or "og:audio:secure_url")
                AddBrAudio(package, page, ReadHtmlAttribute(attributes, "content"), null, null, known);
        }
        if (package.Files.Count > 0) return new[] { package };

        foreach (Match tag in ArdEmbeddedMedia.Matches(html))
        {
            string attributes = tag.Groups["attrs"].Value;
            string link = ReadHtmlAttribute(attributes, "src");
            if (link.Length == 0) link = ReadHtmlAttribute(attributes, "data-src");
            if (link.Length == 0) link = ReadHtmlAttribute(attributes, "href");
            if (link.Length > 0 && Uri.TryCreate(page, WebUtility.HtmlDecode(link), out var url)) embeds.Add(url);
        }
        var linked = new List<Package>();
        foreach (var address in embeds.Where(url => ArdVideoPage(url) != null || IsArdShortLink(url) ||
            expand && ArdCollectionId(url).Length > 0))
        {
            if (await DiscoverArdPackages(address, destination, null, expand, token) is { } packages)
                linked.AddRange(packages.Where(item => known.Add(item.Source)));
        }
        return linked.Count > 0 ? linked : null;
    }

    private async Task<DownloadFile> ResolveQueuedBrMedia(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        var properties = ReadQueuedProperties(file);
        if (file.RequiresAccount) return null;
        var watch = IsBrMediaPage(file.Url) ? file.Url : IsBrMediaPage(source) ? source :
            (ReadQueuedStreamPages(file, source, IsBrMediaPage) is { Length: 1 } originals ? originals[0] : null);
        bool IsDelivery(Uri address) => IsBrAudio(address) || IsArdDelivery(address);
        var direct = DirectHttpAddress(Get(properties, "directurl")) ?? DirectHttpAddress(file.Url?.OriginalString);
        if (IsDelivery(direct) && !IsBrMediaPage(direct) && file.Size is > 0 && !file.HasEstimatedSize &&
            FileNames.Extension(direct.AbsolutePath).Equals(FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
        {
            var cached = new Package { Source = watch ?? BrOrigin };
            cached.Files.Add(new DownloadFile { Url = direct, Name = file.Name, Category = file.Category });
            try
            {
                if (await MatchQueuedPublishedMedia(file, cached, IsDelivery, token) is { } saved) return saved;
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is IOException or System.Net.Http.HttpRequestException)
            { }
        }
        if (watch == null) return null;
        var packages = BrPodcastPath.IsMatch(watch.AbsolutePath)
            ? new[] { await DiscoverBrPodcast(watch, destination, token) }
            : await DiscoverBrMediathek(watch, destination, expand: false, token);
        if (packages == null) return null;
        if (file.Hls != null || IsDelivery(direct) && FileNames.Extension(direct.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var compatible = packages.Where(package => package != null).SelectMany(package => package.Files)
                .Where(item => IsMatchingPublishedHls(item.Hls, file.Hls, direct)).Take(2).ToArray();
            if (compatible.Length != 1) return null;
            compatible[0].Name = file.Name;
            compatible[0].RelativeFolder = file.RelativeFolder;
            compatible[0].Checksum = ReadQueuedChecksum(file);
            return compatible[0];
        }
        if (file.Size is not > 0 || file.HasEstimatedSize) return null;
        var media = new Package { Source = watch };
        var seen = new HashSet<Uri>();
        foreach (var item in packages.Where(package => package != null).SelectMany(package => package.Files))
            if (IsDelivery(item.Url) && seen.Add(item.Url)) media.Files.Add(item);
        return await MatchQueuedPublishedMedia(file, media, IsDelivery, token);
    }

    private async Task<Package> DiscoverBrPodcast(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "br.de")) return null;
        var match = BrPodcastPath.Match(source.AbsolutePath);
        if (!match.Success) return null;
        var address = new Uri(BrOrigin, source.AbsolutePath);
        var package = new Package { Source = address, Destination = destination };
        var known = new HashSet<Uri>();
        string id = match.Groups["id"].Value;
        bool series = !match.Groups["slug"].Success || match.Groups["slug"].Value.Equals("alle", StringComparison.OrdinalIgnoreCase);
        if (series)
        {
            for (int index = 1; ; index++)
            {
                var listing = new Uri(BrOrigin, $"mediathek/podcast/api/podcasts/{id}/episodes?items_per_page=24&page={index}");
                using var response = await GetFollowing(listing, token, (_, target) =>
                {
                    if (!IsTakefileOrigin(BrOrigin, target)) throw new InvalidDataException("The BR listing redirected outside its service.");
                });
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") break;
                var result = Map(Parse(await ReadText(response.Content, token)), "result");
                int before = known.Count;
                foreach (var episode in ArdObjects(result, "episodes"))
                {
                    var info = Map(episode, "enclosure");
                    package.Name ??= FileNames.Safe(Get(Map(episode, "podcast"), "title") ?? "BR Podcast");
                    AddBrAudio(package, listing, Get(info, "url"), Get(info, "filename"), Number(info, "length"), known);
                }
                if (before == known.Count || Number(Map(Map(result, "meta"), "episodes"), "pages") is not long pages || index >= pages) break;
            }
        }
        if (package.Files.Count > 0) return package;

        using var page = await GetFollowing(address, token, (_, target) =>
        {
            if (!IsBrAudio(target)) throw new InvalidDataException("The podcast redirected outside BR and ARD.");
        });
        if (!page.IsSuccessStatusCode) return null;
        var resolved = page.RequestMessage.RequestUri;
        if (IsPostVideoAddress(resolved, "ardaudiothek.de") || IsPostVideoAddress(resolved, "ardsounds.de"))
            return await DiscoverArdAudio(resolved, destination, token);
        if (page.Content.Headers.ContentType?.MediaType != "text/html") return null;
        string html = await ReadText(page.Content, token);
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        package.Name = title.Length == 0 ? "BR Podcast" : FileNames.Safe(title);
        foreach (Match tag in PublishedAudioTags.Matches(html))
        {
            string attributes = tag.Groups["attributes"].Value;
            if (ReadHtmlAttribute(attributes, "property") is "og:audio" or "og:audio:secure_url")
                AddBrAudio(package, resolved, ReadHtmlAttribute(attributes, "content"), null, null, known);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddBrAudio(Package package, Uri page, string value, string name, long? size, HashSet<Uri> known)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(page, WebUtility.HtmlDecode(value), out var audio) ||
            !IsBrAudio(audio)) return;
        string filename = FileNames.Safe(name ?? Uri.UnescapeDataString(audio.Segments.Last().Trim('/')));
        if (FileNames.Category(filename) != FileCategory.Audio || !known.Add(audio)) return;
        package.Files.Add(new DownloadFile { Url = audio, Name = filename, Category = FileCategory.Audio, Size = size });
    }
}
