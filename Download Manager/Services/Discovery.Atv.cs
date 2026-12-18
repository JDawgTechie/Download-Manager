using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Atv = "atv.at";
    private static readonly Regex AtvPath = new(
        @"\A/(?:[a-z0-9_-]+/[a-z0-9_-]+/[dv][0-9]+|tv/(?:[a-z0-9-]+/){3}[a-z0-9-]+)/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AtvPlayerArrays = new(
        @"\bvar\s+(?:playlist|contentResource)\s*=\s*(?<json>\[.*?\])\s*;",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex AtvPlayerOptions = new(
        """\bflashPlayerOptions\s*=\s*(?<json>"(?:\\.|[^"\\])*")|<div\b(?<attributes>[^>]*\bdata-jsb\s*=\s*[^>]+)>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex AtvProgressivePart = new(
        @"\A(?<base>/.*/hbbtv/[0-9]+)(?:_(?<part>[0-9]+))?\.mp4\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsAtvPage(Uri address) => IsPostVideoAddress(address, Atv) && AtvPath.IsMatch(address.AbsolutePath);

    private static bool IsAtvDelivery(Uri address) =>
        address is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        (IsHost(address, Atv) || address.Host == "multiscreen.atv.cdn.tvnext.tv");

    private async Task<Package> DiscoverAtv(Uri source, string destination, CancellationToken token)
    {
        if (!IsAtvPage(source)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var response = await GetFollowing(address, token, (_, target) =>
        {
            if (target.Scheme != "https" || !(IsPostVideoAddress(target, Atv) || IsPostVideoAddress(target, "joyn.at")))
                throw new InvalidDataException("The ATV page redirected outside the broadcaster's sites.");
        });
        if (IsHost(response.RequestMessage.RequestUri, "joyn.at"))
        {
            throw new IOException("ATV moved this video to Joyn. Open the original URL in your browser to continue.");
        }
        if (!response.IsSuccessStatusCode) return null;
        var page = response.RequestMessage.RequestUri;
        string html = await ReadText(response.Content, token);
        string title = FileNames.Safe(WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim());
        var package = new Package { Source = page, Name = title, Destination = destination };
        var known = new HashSet<Uri>();
        foreach (var parts in ReadAtvPlayerParts(html))
        {
            var titles = new Package[parts.Count];
            var progressive = new HashSet<Uri>();
            for (int index = 0; index < parts.Count; index++)
            {
                if (parts[index] is not Dictionary<string, object> part) continue;
                var item = new Package
                {
                    Source = page, Destination = destination,
                    Name = parts.Count == 1 ? title : $"{title} - Part {index + 1}"
                };
                titles[index] = item;
                var sources = part.TryGetValue("sources", out var entries) && entries is IList list
                    ? list.OfType<Dictionary<string, object>>() : new[] { part };
                foreach (var entry in sources)
                {
                    string raw = Get(entry, "src") ?? Get(entry, "url");
                    if (Uri.TryCreate(page, raw, out var media) && IsAtvDelivery(media))
                    {
                        if (media.Host == "multiscreen.atv.cdn.tvnext.tv" && media.Query.Length == 0 &&
                            AtvProgressivePart.Match(media.AbsolutePath) is { Success: true } partPath &&
                            (partPath.Groups["part"].Success ? partPath.Groups["part"].Value : "1") ==
                                (index + 1).ToString(CultureInfo.InvariantCulture))
                            progressive.Add(new Uri(media, partPath.Groups["base"].Value));
                        await AddPostVideoResource(item, media, known, token, referrer: page);
                    }
                }
            }
            if (progressive.Count == 1)
                for (int index = 0; index < titles.Length; index++)
                {
                    if (titles[index] is not { Files.Count: 0 } missing ||
                        parts[index] is Dictionary<string, object> metadata && ArdFlag(metadata, "is_geo_ip_blocked"))
                        continue;
                    var basis = progressive.First();
                    string suffix = index == 0 ? "" : "_" + (index + 1).ToString(CultureInfo.InvariantCulture);
                    var sibling = new Uri(basis, basis.AbsolutePath + suffix + ".mp4");
                    if (!known.Contains(sibling) && await ReadAtvPartSize(sibling, page, token) is long size)
                    {
                        known.Add(sibling);
                        missing.Files.Add(new DownloadFile
                        {
                            Name = missing.Name + ".mp4", Url = sibling, Category = FileCategory.Video, Size = size
                        });
                    }
                }
            foreach (var item in titles)
                if (item != null) package.Files.AddRange(item.Files);
        }
        var published = new Package();
        AddPublishedMedia(published, html, page, new HashSet<Uri>());
        foreach (var file in published.Files)
            if (IsAtvDelivery(file.Url) && file.Category == FileCategory.Video && known.Add(file.Url))
                package.Files.Add(file);
        foreach (Match tag in PostMediaTags.Matches(html))
        {
            if (tag.Groups["tag"].Value.ToLowerInvariant() is not ("video" or "source")) continue;
            string raw = WebUtility.HtmlDecode(ReadHtmlAttribute(tag.Groups["attributes"].Value, "src"));
            if (raw.Length > 0 && Uri.TryCreate(page, raw, out var media) && IsAtvDelivery(media))
                await AddPostVideoResource(package, media, known, token, referrer: page);
        }
        foreach (var file in package.Files.Where(file => file.Hls == null))
            file.SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<long?> ReadAtvPartSize(Uri address, Uri page, CancellationToken token)
    {
        try
        {
            using var response = await GetFollowing(address, token, (request, target) =>
            {
                if (!IsAtvDelivery(target) || target.Host != address.Host || target.AbsolutePath != address.AbsolutePath)
                    throw new InvalidDataException("ATV redirected outside the selected video part.");
                request.Headers.Referrer = page;
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            });
            var headers = response.Content?.Headers;
            return response.StatusCode == HttpStatusCode.PartialContent && headers?.ContentType?.MediaType == "video/mp4" &&
                headers.ContentRange is { Unit: "bytes", From: 0, To: 0, Length: > 0 } range &&
                headers.ContentLength is null or 1 && headers.ContentEncoding.All(value => value == "identity")
                ? range.Length : null;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException)
        {
            return null;
        }
    }

    private static IEnumerable<IList> ReadAtvPlayerParts(string html)
    {
        foreach (Match match in AtvPlayerArrays.Matches(html))
        {
            string json = match.Groups["json"].Value;
            var data = ReadProviderJsonObject("{\"parts\":" + json + "}");
            if (data != null && data.TryGetValue("parts", out var parts) && parts is IList list) yield return list;
        }
        foreach (Match match in AtvPlayerOptions.Matches(html))
        {
            string attributes = match.Groups["attributes"].Value;
            string json = attributes.Length == 0
                ? Get(ReadProviderJsonObject("{\"player\":" + match.Groups["json"].Value + "}"), "player")
                : ReadHtmlAttribute(attributes, "data-jsb");
            var config = Map(ReadProviderJsonObject(WebUtility.HtmlDecode(json)), "config");
            var initial = Map(config, "initial_video");
            if (initial != null && initial.TryGetValue("parts", out var parts) && parts is IList list) yield return list;
        }
    }

    private async Task<DownloadFile> ResolveQueuedAtv(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        var originals = ReadQueuedStreamPages(file, source, IsAtvPage).Concat(ReadQueuedDescriptorPages(file, IsAtvPage))
            .GroupBy(address => JPublicAddress(address).AbsoluteUri, StringComparer.Ordinal).Take(2).ToArray();
        if (originals.Length != 1) return null;
        var page = originals[0].First();
        try
        {
            var package = await DiscoverAtv(page, destination, token);
            if (file.Hls == null && TryRestoreRetainedHls(file, package, out var retained)) return retained;
            if (file.Hls != null || IsAtvDelivery(file.Url) &&
                FileNames.Extension(file.Url.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var matches = package?.Files.Where(candidate => IsMatchingPublishedHls(candidate.Hls, file.Hls, file.Url)).Take(2).ToArray();
                if (matches?.Length != 1) return null;
                matches[0].Name = file.Name;
                matches[0].RelativeFolder = file.RelativeFolder;
                matches[0].Checksum = ReadQueuedChecksum(file);
                return matches[0];
            }
            return await MatchQueuedPublishedMedia(file, package, IsAtvDelivery, token);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
