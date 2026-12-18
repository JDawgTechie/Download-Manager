using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri BeegMetadata = new("https://store.externulls.com/facts/file/");
    private static readonly Uri BeegPlayUrl = new("https://store.externulls.com/video/play_url/");
    private static readonly Uri BeegDelivery = new("https://video.beeg.com/");
    private const string Beeg = "beeg.com";
    private static readonly Regex BeegPath = new(@"\A/(?<id>-?[0-9]{1,20})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex BeegClip = new(
        @"(?:\?|&)t=(?<start>[0-9]{1,10})-(?<end>[0-9]{1,10})(?:&|\z)", RegexOptions.CultureInvariant);
    private static readonly Regex BeegQuality = new(@"(?:^|_)([0-9]{3,4})\z", RegexOptions.CultureInvariant);
    private static readonly Regex BeegLegacyQuality = new(@"\AQ(?<height>[0-9]{3,4})P\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BeegSavedId = new(@"\Abeeg\.com://(?<id>[0-9]{1,20})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsBeegVideoPage(Uri source) => IsPostVideoAddress(source, Beeg) && BeegPath.IsMatch(source.AbsolutePath);

    private async Task<Package> DiscoverBeeg(Uri source, string destination, CancellationToken token)
    {
        if (!IsBeegVideoPage(source)) return null;
        string id = BeegPath.Match(source.AbsolutePath).Groups["id"].Value.TrimStart('-', '0');
        if (id.Length == 0) return null;
        var clip = BeegClip.Match(source.Query);
        var times = System.Web.HttpUtility.ParseQueryString(source.Query).GetValues("t");
        if (times != null && (times.Length != 1 || !clip.Success ||
            !long.TryParse(clip.Groups["start"].Value, out long start) ||
            !long.TryParse(clip.Groups["end"].Value, out long end) || end <= start)) return null;
        var endpoint = new Uri(BeegMetadata, id + (clip.Success
            ? "?fc_start=" + clip.Groups["start"].Value + "&fc_end=" + clip.Groups["end"].Value : ""));
        using var response = await GetFollowing(endpoint, token, (request, address) =>
        {
            RequireBeegMetadataOrigin(address);
            request.Headers.Accept.ParseAdd("application/json");
        });
        if (!response.IsSuccessStatusCode) return null;
        string text = await ReadText(response.Content, token);
        if (!text.TrimStart().StartsWith("{", StringComparison.Ordinal)) return null;
        var result = ReadProviderJsonObject(text);
        if (result == null) return null;
        var file = Map(result, "file");
        var title = Get(Map(file, "stuff"), "sf_name") ?? Get(ArdObjects(file, "data").FirstOrDefault(), "cd_value") ?? id;
        var package = new Package { Name = FileNames.Safe(title), Source = source, Destination = destination };
        var found = new HashSet<Uri>();
        foreach (var entry in ArdObjects(result, "fc_facts").Append(file))
        {
            foreach (var attribute in new[] { "resources", "hls_resources" })
            {
                if (Map(entry, attribute) is not { } urls) continue;
                foreach (var item in urls)
                {
                    if (item.Value is not string path || !Uri.TryCreate(BeegDelivery, path, out var address) ||
                        address.Scheme != "https" || !IsPostVideoAddress(address, Beeg)) continue;
                    string quality = BeegQuality.Match(item.Key).Groups[1].Value;
                    string name = quality.Length > 0 ? package.Name + " - " + quality + "p" : package.Name;
                    if (attribute == "hls_resources")
                    {
                        if (!found.Add(address)) continue;
                        try
                        {
                            if (await DiscoverHlsPackage(source, address, name, destination, token, source) is { } streaming)
                                package.Files.AddRange(streaming.Files);
                        }
                        catch (Exception error) when (!token.IsCancellationRequested &&
                            error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
                        { }
                    }
                    else if (FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is "" or ".mp4" && found.Add(address))
                    {
                        package.Files.Add(new DownloadFile
                        {
                            Url = address, Name = name + ".mp4", Category = FileCategory.Video,
                            SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = source.AbsoluteUri }
                        });
                    }
                }
            }
        }
        if (package.Files.Count == 0 && !clip.Success)
        {
            using var play = await GetFollowing(new Uri(BeegPlayUrl, id), token, (request, address) =>
            {
                RequireBeegMetadataOrigin(address);
                request.Headers.Referrer = source;
                request.Headers.Accept.ParseAdd("text/plain");
            });
            if (play.IsSuccessStatusCode)
            {
                string path = (await ReadText(play.Content, token)).Trim();
                if (path is { Length: <= 3000 } && path.StartsWith("key=", StringComparison.Ordinal) &&
                    !path.Any(char.IsWhiteSpace) && Uri.TryCreate(BeegDelivery, path, out var playlist) &&
                    playlist.Host == BeegDelivery.Host && playlist.AbsolutePath.StartsWith("/key=", StringComparison.Ordinal) &&
                    await DiscoverHlsPackage(source, playlist, package.Name, destination, token, source) is { } streams)
                    package.Files.AddRange(streams.Files);
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static void RequireBeegMetadataOrigin(Uri address)
    {
        if (address.Scheme != "https" || address.Host != BeegMetadata.Host ||
            !address.IsDefaultPort || address.UserInfo.Length != 0)
            throw new InvalidDataException("The video metadata redirected outside its publishing service.");
    }

    private async Task<DownloadFile> ResolveQueuedBeeg(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        var properties = ReadQueuedProperties(file);
        var pages = ReadQueuedStreamPages(file, source, IsBeegVideoPage).Concat(ReadQueuedDescriptorPages(file, IsBeegVideoPage))
            .GroupBy(address => (Id: BeegPath.Match(address.AbsolutePath).Groups["id"].Value.TrimStart('-', '0'),
                Clip: System.Web.HttpUtility.ParseQueryString(address.Query)["t"]))
            .Take(2).ToArray();
        string savedId = BeegSavedId.Match(Get(properties, "LINKDUPEID") ?? "").Groups["id"].Value.TrimStart('0');
        if (pages.Length > 1 || pages.Length == 1 && savedId.Length > 0 && pages[0].Key.Id != savedId)
            return null;
        var page = pages.Length == 1 ? pages[0].First() : savedId.Length > 0 ? new Uri("https://" + Beeg + "/" + savedId) : null;
        if (page == null) return null;
        try
        {
            var package = await DiscoverBeeg(page, destination, token);
            if (package == null) return null;
            string height = BeegLegacyQuality.Match(Get(properties, "what_quality") ?? "").Groups["height"].Value;
            bool MatchesQuality(DownloadFile item)
            {
                if (height.Length == 0) return true;
                string label = package.Name + " - " + height + "p";
                if (item.Name == label + ".mp4" || item.Name.StartsWith(label + "_", StringComparison.Ordinal)) return true;
                string dimensions = item.Hls?.Variant?.Split('|')[0];
                return dimensions?.EndsWith("x" + height, StringComparison.Ordinal) == true;
            }
            if (file.Hls != null || SavedHttpFlag(properties, "is_hls") ||
                FileNames.Extension(file.Url?.AbsolutePath ?? "").Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var variants = package.Files.Where(item => IsMatchingPublishedHls(item.Hls, file.Hls, file.Url) &&
                    MatchesQuality(item)).Take(2).ToArray();
                if (variants.Length == 0 && file.Hls == null && height.Length > 0)
                    variants = package.Files.Where(item => item.Hls != null && MatchesQuality(item)).Take(2).ToArray();
                if (variants.Length != 1) return null;
                variants[0].Name = file.Name;
                variants[0].RelativeFolder = file.RelativeFolder;
                variants[0].Checksum = ReadQueuedChecksum(file);
                return variants[0];
            }
            package.Files.RemoveAll(item => !MatchesQuality(item));
            if (IsPostVideoAddress(file.Url, Beeg) && !IsBeegVideoPage(file.Url))
                package.Files.RemoveAll(item => item.Url?.GetLeftPart(UriPartial.Path) != file.Url.GetLeftPart(UriPartial.Path));
            return await MatchQueuedPublishedMedia(file, package, address => IsPostVideoAddress(address, Beeg), token,
                allowUnknownSize: height.Length > 0);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
