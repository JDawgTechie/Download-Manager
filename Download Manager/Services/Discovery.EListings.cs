using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string EroVideo = "ero-video.net";
    private const string Erotelki = "erotelki.org";
    private const string Etsy = "etsy.com";
    private static readonly Regex EroVideoId = new(@"\A[a-zA-Z0-9]{1,80}\z", RegexOptions.CultureInvariant);
    private static readonly Regex EroVideoPlaylist = new("""\bwindow\.NMA\.video\.url\s*=\s*['"](?<url>/movie/hls[^'"<>\s]+)['"]""", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex ErotelkiPage = new(@"\A/(?:(?:photos|videos)/)?[a-zA-Z0-9_-]+/[0-9]{1,18}-[-+a-zA-Z0-9_]+\.html\z", RegexOptions.CultureInvariant);
    private static readonly Regex EtsyListing = new(@"\A/(?:[a-zA-Z]{2}(?:-[a-zA-Z]{2})?/)?listing/[0-9]{1,18}(?:/[-a-z0-9]+)?/?\z", RegexOptions.IgnoreCase);

    private static bool IsEroVideoPage(Uri source) => IsPostVideoAddress(source, EroVideo) &&
        source.AbsolutePath.TrimEnd('/') == "/movie" &&
        EroVideoId.IsMatch(HttpUtility.ParseQueryString(source.Query)["mcd"] ?? "");

    private async Task<IReadOnlyList<Package>> DiscoverEroVideo(Uri source, string destination, CancellationToken token,
        bool includeExternal = true)
    {
        if (!IsEroVideoPage(source)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, EroVideo, token);
        if (html == null || !IsEroVideoPage(page) || HttpUtility.ParseQueryString(page.Query)["mcd"] !=
            HttpUtility.ParseQueryString(start.Query)["mcd"]) return null;
        string title = EGalleryTitle(page, html);
        var package = new Package { Source = source, Destination = destination, Name = title };
        string playlist = WebUtility.HtmlDecode(EroVideoPlaylist.Match(html).Groups["url"].Value);
        Uri preferred = null;
        if (playlist.Length > 0 && Uri.TryCreate(page, playlist, out var manifest) && IsEMediaAsset(manifest, EroVideo))
        {
            preferred = manifest;
            var stream = await DiscoverHlsPackage(page, manifest, title, destination, token, page, EroVideoPlaylistScope);
            if (stream != null)
            {
                if (includeExternal) return new[] { stream };
                package.Files.AddRange(stream.Files);
            }
        }
        int progressive = 0;
        foreach (var media in ReadPublishedEVideo(page, html, EroVideo))
        {
            if (media == preferred) continue;
            string extension = FileNames.Extension(media.AbsolutePath);
            if (extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var stream = await DiscoverHlsPackage(page, media, title, destination, token, page, EroVideoPlaylistScope);
                if (stream != null) package.Files.AddRange(stream.Files);
            }
            else
            {
                progressive++;
                int number = preferred != null && !includeExternal ? progressive : package.Files.Count + 1;
                AddEGalleryFile(package, media, title + $"-{number}" + extension);
            }
        }
        if (package.Files.Count > 0) return new[] { package };
        if (!includeExternal) return Array.Empty<Package>();
        var external = new HashSet<Uri>();
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            if (!AlphaMarkupTags.Replace(link.Groups["label"].Value, "").Trim().Equals("Original URL", StringComparison.OrdinalIgnoreCase)) continue;
            TryAddExternal(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
        }
        foreach (Match link in PostMediaTags.Matches(html))
            if (link.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase))
                TryAddExternal(ReadHtmlAttribute(link.Groups["attributes"].Value, "src"));
        return await DiscoverBundleTargets(external.Take(16), destination, token);

        void TryAddExternal(string raw)
        {
            if (Uri.TryCreate(page, WebUtility.HtmlDecode(raw), out var address) && IsDebridPublicLink(address) && !IsHost(address, EroVideo))
                external.Add(address);
        }
    }

    private static void EroVideoPlaylistScope(System.Net.Http.HttpRequestMessage request, Uri target)
    {
        if (!IsEMediaAsset(target, EroVideo)) throw new InvalidDataException("The playlist redirected outside its media service.");
    }

    private async Task<DownloadFile> ResolveQueuedEroVideo(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var pages = ReadQueuedStreamPages(saved, source, IsEroVideoPage)
            .Concat(ReadQueuedDescriptorPages(saved, IsEroVideoPage))
            .GroupBy(address => HttpUtility.ParseQueryString(address.Query)["mcd"], StringComparer.Ordinal).Take(2).ToArray();
        var page = pages.Length == 1 ? pages[0].First() : null;
        if (page == null) return null;
        var package = (await DiscoverEroVideo(page, destination, token, includeExternal: false))?.SingleOrDefault();
        if (TryRestoreRetainedHls(saved, package, out var stream)) return stream;
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        return await MatchQueuedPublishedMedia(saved, package, uri => IsEMediaAsset(uri, EroVideo), token, requireName: true);
    }

    private static Uri ReadErotelkiTarget(Uri page, string raw)
    {
        if (raw.Length == 0 || !Uri.TryCreate(page, WebUtility.HtmlDecode(raw), out var target)) return null;
        if (IsHost(target, Erotelki) && target.AbsolutePath == "/engine/go.php")
        {
            string encoded = HttpUtility.ParseQueryString(target.Query)["url"];
            if (string.IsNullOrWhiteSpace(encoded) || encoded.Length > 8192) return null;
            try
            {
                string decoded = new UTF8Encoding(false, true).GetString(DecodeBundleBase64(encoded.Replace(' ', '+')));
                if (!Uri.TryCreate(decoded, UriKind.Absolute, out target)) return null;
            }
            catch (Exception error) when (error is FormatException or DecoderFallbackException) { return null; }
        }
        return IsDebridPublicLink(target) && (!IsHost(target, Erotelki) || target.AbsolutePath.StartsWith("/uploads/", StringComparison.Ordinal)) ? target : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverErotelki(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Erotelki)) return null;
        if (source.AbsolutePath == "/engine/go.php")
        {
            var link = ReadErotelkiTarget(source, source.AbsoluteUri);
            return link == null ? Array.Empty<Package>() : await DiscoverBundleTargets(new[] { link }, destination, token);
        }
        if (!ErotelkiPage.IsMatch(source.AbsolutePath)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, Erotelki, token);
        if (html == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        var images = new HashSet<Uri>();
        var mirrors = new HashSet<Uri>();
        foreach (Match match in AlphaEpisodeAnchors.Matches(html).Cast<Match>().Concat(EhTags.Matches(html).Cast<Match>()))
        {
            bool anchor = match.Groups["attributes"].Success;
            string attributes = anchor ? match.Groups["attributes"].Value : match.Groups["attrs"].Value;
            string value = ReadHtmlAttribute(attributes, anchor ? "href" : "src");
            var target = ReadErotelkiTarget(page, value);
            if (target == null) continue;
            if (IsHost(target, Erotelki))
            {
                var secure = new UriBuilder(target) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
                if (images.Add(secure)) AddEGalleryFile(package, secure);
            }
            else if (anchor && (ReadHtmlAttribute(attributes, "target") == "_blank" || value.IndexOf("/engine/go.php", StringComparison.Ordinal) >= 0))
                mirrors.Add(target);
        }
        var packages = new List<Package>();
        if (package.Files.Count > 0) packages.Add(package);
        packages.AddRange(await DiscoverBundleTargets(mirrors.Take(48), destination, token));
        return packages;
    }

    private async Task<Package> DiscoverEtsy(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Etsy) || !EtsyListing.IsMatch(source.AbsolutePath)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, Etsy, token);
        if (html == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        var images = new List<Uri>();
        var videos = new HashSet<Uri>();
        foreach (Match match in EhTags.Matches(html))
        {
            string attrs = match.Groups["attrs"].Value;
            string value = ReadHtmlAttribute(attrs, "data-src-zoom-image");
            if (value.Length == 0) continue;
            if (Uri.TryCreate(page, WebUtility.HtmlDecode(value), out var asset) && IsEtsyAsset(asset) &&
                FileNames.Category(asset.AbsolutePath) == FileCategory.Images) images.Add(asset);
        }
        foreach (Match match in PostMediaTags.Matches(html))
        {
            if (!match.Groups["tag"].Value.Equals("source", StringComparison.OrdinalIgnoreCase)) continue;
            string value = ReadHtmlAttribute(match.Groups["attributes"].Value, "src");
            if (value.Length > 0 && Uri.TryCreate(page, WebUtility.HtmlDecode(value), out var media) && IsEtsyAsset(media) &&
                FileNames.Extension(media.AbsolutePath).Equals(".mp4", StringComparison.OrdinalIgnoreCase)) videos.Add(media);
        }
        foreach (var asset in images.Distinct().Concat(videos)) AddEGalleryFile(package, asset);
        return package.Files.Count == 0 ? null : package;
    }

    private static bool IsEtsyAsset(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) && IsHost(address, "etsystatic.com");
}
