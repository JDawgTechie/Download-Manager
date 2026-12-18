using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string GayTube = "gaytube.com";
    private const string GayFilesMonster = "gayfilesmonster.com";
    private static readonly Regex GayTubePage = new(@"\A/media/[0-9]{1,18}(?:/[a-z0-9-]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GayTubeQuality = new("""\bflashvars\.quality_(?<height>[0-9]{2,4})p\s*=\s*["'](?<url>https?://[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GayFilesPost = new(@"\A/[^/]+/video/[^/]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex GayFilesId = new(@"\bdownload\.php\?id=(?<value>[a-z0-9_-]{1,200})\z", RegexOptions.IgnoreCase);
    private static readonly Regex GayFilesLinks = new("""(?:href|src)\s*=\s*["'](?<url>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<IReadOnlyList<Package>> DiscoverGayFilesMonster(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!expand || !IsPostVideoAddress(source, GayFilesMonster)) return null;
        if (DecodeGayFilesLink(source) is { } direct)
            return await DiscoverBundleTargets(new[] { direct }, destination, token);
        if (!GayFilesPost.IsMatch(source.AbsolutePath)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, markup) = await ReadPublicVideoPost(start, GayFilesMonster, token);
        if (markup == null) return null;

        var targets = new HashSet<Uri>();
        foreach (Match link in GayFilesLinks.Matches(markup))
        {
            var address = ReadMediaLink(page, link.Groups["url"].Value);
            if (address != null && DecodeGayFilesLink(address) is { } file) targets.Add(file);
        }
        foreach (Match frame in FilestoreFrame.Matches(markup))
        {
            var address = ReadMediaLink(page, ReadHtmlAttribute(frame.Groups["attrs"].Value, "src"));
            if (address != null && !IsHost(address, GayFilesMonster)) targets.Add(address);
        }
        return await DiscoverBundleTargets(targets.Take(100), destination, token);
    }

    private static Uri DecodeGayFilesLink(Uri address)
    {
        if (!IsPostVideoAddress(address, GayFilesMonster) || address.AbsolutePath is not ("/go.php" or "/video/go.php") ||
            !address.Query.StartsWith("?file=", StringComparison.OrdinalIgnoreCase) || address.Query.Length > 8192) return null;
        string value;
        try { value = Encoding.UTF8.GetString(DecodeBundleBase64(Uri.UnescapeDataString(address.Query.Substring(6)))); }
        catch (FormatException) { return null; }
        string id = GayFilesId.Match(value).Groups["value"].Value;
        if (id.Length == 0) return null;
        if (value.IndexOf("sptth", StringComparison.Ordinal) < 0)
        {
            if (id.Length < 6) return null;
            id = new string(id.Take(5).Reverse().ToArray()) + id.Substring(5);
        }
        return new Uri("https://filesmonster.com/download.php?id=" + Uri.EscapeDataString(id));
    }

    private async Task<DownloadFile> ResolveQueuedGayTube(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool IsVideo(Uri address) => IsPostVideoAddress(address, GayTube) && GayTubePage.IsMatch(address.AbsolutePath);
        var page = IsVideo(saved.Url) ? saved.Url : IsVideo(source) ? source : null;
        if (page == null || saved.RequiresAccount) return null;
        var package = await DiscoverGayTube(page, destination, token);
        if (package == null) return null;
        if (IsPublishedFileDelivery(saved.Url) && !IsVideo(saved.Url))
            package.Files.RemoveAll(file => file.Url.AbsolutePath != saved.Url.AbsolutePath);
        return await MatchQueuedPublishedMedia(saved, package, IsPublishedFileDelivery, token, requireName: true);
    }

    private async Task<Package> DiscoverGayTube(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, GayTube) || !GayTubePage.IsMatch(source.AbsolutePath)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, markup) = await ReadPublicVideoPost(start, GayTube, token);
        if (markup == null) return null;
        string title = EGalleryTitle(page, markup).Replace(" - Gaytube.com", "");
        var legacy = GayTubeQuality.Matches(markup).Cast<Match>().OrderByDescending(match => int.Parse(match.Groups["height"].Value))
            .Select(match => ReadMediaLink(page, match.Groups["url"].Value)).Where(address => address != null);
        var published = FVideoAbsolute.Matches(WebUtility.HtmlDecode(markup)).Cast<Match>()
            .Select(match => ReadMediaLink(page, match.Groups["url"].Value)).Where(address => address != null);
        foreach (var media in legacy.Concat(ReadPublishedEVideo(page, markup, GayTube)).Concat(published).Distinct())
        {
            string extension = FileNames.Extension(media.AbsolutePath).ToLowerInvariant();
            if (extension == ".m3u8")
            {
                var playlist = await DiscoverHlsPackage(page, media, title, destination, token);
                if (playlist != null) return playlist;
            }
            else if (extension is ".mp4" or ".webm" || extension.Length == 0)
            {
                var package = new Package { Source = source, Destination = destination, Name = title };
                AddEGalleryFile(package, media, title + (extension.Length == 0 ? ".mp4" : extension));
                package.Files[0].ProtectedHttpHeaders = ProtectSavedHttpRequest(media, new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, null);
                return package;
            }
        }
        return null;
    }
}
