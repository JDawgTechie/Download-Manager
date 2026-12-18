using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Fapality = "fapality.com";
    private const string Fapbox = "fapbox.com";
    private static readonly Regex FapalityPath = new(@"\A/(?:videos|embed)/(?<id>[0-9]{1,18})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FapboxPath = new(@"\A/videos/(?<id>[0-9]{1,18})/[-_a-zA-Z0-9]+/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex FVideoSource = new("""\b(?:video_url(?:_\d+)?|video_alt_url(?:\d+)?)\s*:\s*['"](?<value>https?://[^'"<>\s]+)['"]""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string FPublishedVideoProvider(Uri source) =>
        IsPostVideoAddress(source, Fapality) && FapalityPath.IsMatch(source.AbsolutePath) ? Fapality :
        IsPostVideoAddress(source, Fapbox) && FapboxPath.IsMatch(source.AbsolutePath) ? Fapbox : null;

    private async Task<DownloadFile> ResolveQueuedFPublishedVideo(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        string provider = file.EngineHost is "fapalitycom" or Fapality ? Fapality : Fapbox;
        bool IsPage(Uri address) => FPublishedVideoProvider(address) == provider;
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var pages = ReadQueuedStreamPages(file, source, IsPage)
            .Concat(ReadQueuedDescriptorPages(file, IsPage))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"))).Where(IsPage)
            .GroupBy(address => FPublishedVideoIdentity(address, provider).Groups["id"].Value, StringComparer.Ordinal)
            .Take(2).ToArray();
        var page = pages.Length == 1 ? pages[0].First() : null;
        if (page == null || file.RequiresAccount) return null;
        var packages = await DiscoverFPublishedVideo(page, destination, token, allowFallback: false,
            savedMedia: provider == Fapality ? file : null);
        var package = packages?.SingleOrDefault();
        if (provider == Fapality && TryRestoreRetainedHls(file, package, out var rendition)) return rendition;
        var previous = file.Hls?.Playlist ?? file.Url;
        if (file.Hls != null || IsEMediaAsset(previous, provider) && IsPlaylist(previous))
        {
            return MatchQueuedHlsVariant(file, package);
        }
        return await MatchQueuedPublishedMedia(file, package, address => IsEMediaAsset(address, provider), token,
            requireName: true);
    }

    private async Task<Uri> RenewFPublishedVideoPlaylist(DownloadFile saved, CancellationToken token)
    {
        var package = (await DiscoverFPublishedVideo(saved.Url, "", token, allowFallback: false, savedMedia: saved))?.SingleOrDefault();
        if (!TryRestoreRetainedHls(saved, package, out var match) || match == null)
            throw new IOException("The video site did not renew the selected rendition.");
        saved.Hls = saved.Hls with { Referrer = match.Hls.Referrer };
        return match.Hls.Playlist;
    }

    private static Match FPublishedVideoIdentity(Uri page, string provider) =>
        (provider == Fapality ? FapalityPath : FapboxPath).Match(page.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverFPublishedVideo(Uri source, string destination, CancellationToken token,
        bool allowFallback = true, DownloadFile savedMedia = null)
    {
        string provider = FPublishedVideoProvider(source);
        if (provider == null) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, provider, token);
        if (html == null || FPublishedVideoProvider(page) != provider ||
            FPublishedVideoIdentity(page, provider).Groups["id"].Value != FPublishedVideoIdentity(source, provider).Groups["id"].Value)
            return null;
        string name = EGalleryTitle(page, html);
        var candidates = new HashSet<Uri>(ReadPublishedEVideo(page, html, provider));
        foreach (Match item in FVideoSource.Matches(html))
        {
            string raw = WebUtility.HtmlDecode(item.Groups["value"].Value);
            if (Uri.TryCreate(page, raw, out var link) && IsEMediaAsset(link, provider) &&
                FileNames.Extension(link.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm" or ".m3u8") candidates.Add(link);
        }
        var retained = savedMedia == null ? Array.Empty<(Uri Playlist, Uri Referrer)>() : ReadRetainedLegacyHls(savedMedia);
        if (retained.Length > 1 && savedMedia.Hls == null) return null;
        bool wantsHls = savedMedia?.Hls != null || retained.Length == 1;
        var previous = DirectHttpAddress(savedMedia?.Url?.OriginalString);
        if (wantsHls)
            candidates.RemoveWhere(candidate => !candidate.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase));
        else if (IsEMediaAsset(previous, provider) && IsPostVideoAddress(previous, provider) &&
            FileNames.Extension(previous.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm")
            candidates.RemoveWhere(candidate => candidate.GetLeftPart(UriPartial.Path) != previous.GetLeftPart(UriPartial.Path));
        var allStreams = wantsHls ? new Package { Source = page, Destination = destination, Name = name } : null;
        foreach (var selected in candidates.OrderByDescending(EMediaQuality))
        {
            string extension = FileNames.Extension(selected.AbsolutePath);
            if (extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var stream = await DiscoverHlsPackage(page, selected, name, destination, token, page);
                if (stream != null)
                {
                    if (!wantsHls) return new[] { stream };
                    allStreams.Files.AddRange(stream.Files);
                }
                if (!wantsHls) break;
            }
            else
            {
                var package = new Package { Source = source, Destination = destination, Name = name };
                AddEGalleryFile(package, selected, name + extension);
                package.Files[0].SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
                return new[] { package };
            }
        }
        if (wantsHls)
            return TryRestoreRetainedHls(savedMedia, allStreams, out var match) && match != null ? new[] { allStreams } : null;
        if (!allowFallback) return null;
        if (provider == Fapbox)
        {
            var external = new HashSet<Uri>();
            foreach (Match match in PostMediaTags.Matches(html))
            {
                if (!match.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase)) continue;
                string address = ReadHtmlAttribute(match.Groups["attributes"].Value, "src");
                if (Uri.TryCreate(page, WebUtility.HtmlDecode(address), out var target) && IsDebridPublicLink(target) && !IsHost(target, Fapbox))
                    external.Add(target);
            }
            if (external.Count > 0) return await DiscoverBundleTargets(external.Take(16), destination, token);
        }
        if (RequestBrowserLink != null)
        {
            var (chosen, _) = await RequestBrowserLink(page, token);
            if (!IsEMediaAsset(chosen, provider) || chosen == page) return null;
            if (FileNames.Extension(chosen.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var stream = await DiscoverHlsPackage(page, chosen, name, destination, token, page);
                return stream == null ? null : new[] { stream };
            }
            var accepted = await DiscoverHttpAttachment(page, chosen, destination, token,
                target => IsEMediaAsset(target, provider), getOnUnsupportedHead: true, allowInline: true);
            if (accepted != null) return new[] { accepted };
        }
        return null;
    }
}
