using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static Uri AnafastDownloadPage(Uri source)
    {
        string id = AnafastPostPath.Match(source.AbsolutePath).Groups["id"].Value;
        return new Uri("https://" + Anafast + "/" + id);
    }

    private static bool IsRenewablePublicVideoPage(Uri address, string domain)
    {
        if (BiqleVideoDomains.Contains(domain)) return IsBiqlePage(address);
        if (domain == null || !IsPostVideoAddress(address, domain)) return false;
        if (domain == "biguz.net") return IsBiguzVideoPage(address);
        if (domain == BigCamTube) return IsBigCamTubeVideo(address);
        var route = domain switch
        {
            "anafast.org" or "ani-stream.com" => AnafastPostPath,
            "ancensored.com" => AncensoredPostPath,
            "animegg.org" => AnimeggWatchPath,
            "anyporn.com" or "bestcam.tv" => NumberedVideoPath,
            "anysex.com" => AnysexVideoPath.IsMatch(address.AbsolutePath) ? AnysexVideoPath : NumberedVideoPath,
            "aporntv.com" => AporntvVideoPath,
            "bdsmstreak.com" => BdsmstreakPath,
            "bigholestube.com" => BrowserPostLink,
            "bigshare.io" => BigsharePath,
            "collectionofbestporn.com" => CollectionVideoPath,
            "crazyshit.com" => CrazyShitPath,
            "archivebate.com" or "archivebate.cc" => ArchivebateVideoPath,
            AshemaleTube => NumberedVideoSlug,
            _ => null
        };
        return route?.IsMatch(address.AbsolutePath) == true;
    }

    private async Task<Uri> RenewPublicVideoPlaylist(DownloadFile file, CancellationToken token)
    {
        var referrer = file.Hls.Referrer;
        var package = IsAtvPage(file.Url) ? await DiscoverAtv(file.Url, "", token) :
            IsBangPublicWatchPage(file.Url) ? await DiscoverMemberMedia(file.Url, "", null, token) :
            IsBoysfoodVideo(file.Url) ? await DiscoverBoysfood(file.Url, "", token, includeExternal: false) :
            IsBrighteonPage(file.Url) ? await DiscoverBrighteon(file.Url, "", token) :
            IsBundestagPage(file.Url) ? await DiscoverBundestag(file.Url, "", token, allowBrowser: false) :
            IsCamInspectorListing(file.Url) ? await DiscoverCamVideoListing(file.Url, "", null, token, includeExternal: false) :
            IsCdVsEmbed(file.Url) ? (await DiscoverCdVs(file.Url, "", token, expandDestinations: false))?.SingleOrDefault() :
            ChipKind(file.Url) == "video" ? await DiscoverChip(file.Url, "", token) :
            IsDctpPage(file.Url) ? await DiscoverDctp(file.Url, "", token) :
            IsDliveReplay(file.Url) ? await DiscoverDlive(file.Url, "", token) :
            IsDoubleJProgram(file.Url) ? await DiscoverAbcAustralia(file.Url, "", token) :
            IsEltrecePage(file.Url) ? await DiscoverEltrece(file.Url, "", token, file) :
            IsEmpflixPage(file.Url) ? await DiscoverEmpflix(file.Url, "", token, file) :
            IsCrackedVideo(file.Url) ? (await DiscoverCracked(file.Url, "", token, includeExternal: false))?.SingleOrDefault() :
            IsBibelTvPage(file.Url) ? await DiscoverBibelTv(file.Url, "", token) :
            IsBeegVideoPage(file.Url) ? await DiscoverBeeg(file.Url, "", token) :
            IsAvPlayerPage(file.Url) ? await ReadAvPlayer(file.Url, AvPlayerSite(file.Url), "",
                AvArticleSites.Any(site => IsPostVideoAddress(referrer, site)) ? referrer : null, null, token) :
            await DiscoverPublicVideoPost(file.Url, "", token);
        if (IsEltrecePage(file.Url) || IsEmpflixPage(file.Url))
        {
            if (TryRestoreRetainedHls(file, package, out var exact) && exact != null) return exact.Hls.Playlist;
            throw new IOException("The selected video quality is no longer available.");
        }
        var matches = package?.Files.Where(item => item.Hls != null && item.Hls.Variant == file.Hls.Variant).ToArray();
        if (matches?.Length > 1)
            matches = matches.Where(item => string.Equals(item.Name, file.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches?.Length != 1)
            throw new IOException("The selected video quality is no longer available.");
        if (IsBangPublicWatchPage(file.Url) || IsBoysfoodVideo(file.Url) || IsBrighteonPage(file.Url) || IsCamInspectorListing(file.Url))
            file.Hls = file.Hls with { Referrer = matches[0].Hls.Referrer };
        return matches[0].Hls.Playlist;
    }

    private static bool IsMatchingPublishedHls(HlsFile candidate, HlsFile saved, Uri originalPlaylist)
    {
        if (candidate == null) return false;
        if (saved != null) return candidate.Variant == saved.Variant;
        if (originalPlaylist == null || originalPlaylist.Host != candidate.Playlist.Host) return false;
        if (originalPlaylist.AbsolutePath == candidate.Playlist.AbsolutePath) return true;
        var parts = candidate.Variant?.Split('|');
        return parts is { Length: >= 4 } && parts[3] == originalPlaylist.AbsolutePath;
    }

    private async Task<DownloadFile> ResolveQueuedPublicVideo(DownloadFile file, string destination, CancellationToken token,
        Uri savedPage = null)
    {
        string domain = file.EngineHost is ("archivebate.com" or "archivebate.cc")
            ? ArchivebateSite(file.Url) : file.EngineHost;
        bool IsDelivery(Uri address) => BiqleVideoDomains.Contains(domain)
            ? BiqleSite(address) != null : IsPostVideoAddress(address, domain);
        var page = IsRenewablePublicVideoPage(file.Url, domain) ? file.Url :
            savedPage != null && IsDelivery(file.Url) ? savedPage : null;
        if (file.Size is not > 0 || file.HasEstimatedSize || !IsRenewablePublicVideoPage(page, domain))
            return null;

        try
        {
            var package = await DiscoverPublicVideoPost(page, destination, token);
            return await MatchQueuedPublishedMedia(file, package, IsDelivery, token);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private async Task<DownloadFile> ResolveQueuedBdsmstreak(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        const string site = "bdsmstreak.com";
        bool IsPost(Uri address) => IsPostVideoAddress(address, site) && BdsmstreakPath.IsMatch(address.AbsolutePath);
        var properties = ReadQueuedProperties(file);
        var posts = ReadQueuedStreamPages(file, source, IsPost)
            .Concat(ReadQueuedDescriptorPages(file, IsPost))
            .GroupBy(address => BdsmstreakPath.Match(address.AbsolutePath).Groups["id"].Value, StringComparer.Ordinal).Take(2).ToArray();
        string linkId = Get(properties, "LINKDUPEID") ?? "";
        string id = linkId.StartsWith(site + "://", StringComparison.OrdinalIgnoreCase) ? linkId.Substring(site.Length + 3) : null;
        if (id is not { Length: > 0 and <= 18 } || !id.All(character => character is >= '0' and <= '9')) id = null;
        if (posts.Length > 1 || posts.Length == 1 && id != null && posts[0].Key != id) return null;
        var page = posts.Length == 1 ? posts[0].First() : id != null ? new Uri("https://" + site + "/video/" + id) : null;
        if (page == null) return null;
        try
        {
            var package = await DiscoverPublicVideoPost(page, destination, token);
            if (TryRestoreRetainedHls(file, package, out var stream)) return stream;
            if (IsDebridPublicLink(file.Url) && !IsPost(file.Url) &&
                FileNames.Extension(file.Url.AbsolutePath).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                package?.Files.RemoveAll(item => item.Url?.GetLeftPart(UriPartial.Path) != file.Url.GetLeftPart(UriPartial.Path));
            var hosts = package?.Files.Where(item => IsDebridPublicLink(item.Url) && item.Hls == null)
                .Select(item => item.Url.Host).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return await MatchQueuedPublishedMedia(file, package, address => IsDebridPublicLink(address) &&
                hosts?.Contains(address.Host) == true, token, allowUnknownSize: true);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private async Task<DownloadFile> MatchQueuedPublishedMedia(DownloadFile file, Package package,
        Func<Uri, bool> allowed, CancellationToken token, bool requireName = false, bool allowUnknownSize = false)
    {
        long? expectedSize = file.Size is > 0 && !file.HasEstimatedSize ? file.Size : null;
        if (package == null || !allowUnknownSize && expectedSize == null) return null;
        string extension = FileNames.Extension(file.Name);
        var category = FileNames.Category(file.Name);
        bool IsMediaType(string type) => type == "application/octet-stream" || (category switch
        {
            FileCategory.Audio => type?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true,
            FileCategory.Images => type?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true,
            FileCategory.Archives => type is "application/zip" or "application/x-zip-compressed",
            FileCategory.Subtitles => type is "text/vtt" or "application/ttml+xml" ||
                extension.Equals(".ttml", StringComparison.OrdinalIgnoreCase) && type is "application/xml" or "text/xml",
            _ => type?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true
        });
        DownloadFile selected = null;
        long? selectedLength = null;
        Uri selectedReferrer = null;
        foreach (var candidate in package.Files.Where(item => item.Hls == null &&
            FileNames.Extension(item.Name).Equals(extension, StringComparison.OrdinalIgnoreCase) &&
            (!requireName || item.Name.Equals(file.Name, StringComparison.OrdinalIgnoreCase))))
        {
            var referrer = candidate.SavedHttpHeaders?.TryGetValue("Referer", out string header) == true &&
                Uri.TryCreate(header, UriKind.Absolute, out var publishedReferrer) && IsDebridPublicLink(publishedReferrer)
                ? publishedReferrer : package.Source;
            using var response = await GetFollowing(candidate.Url, token, (request, address) =>
            {
                if (address.Scheme != "https" || !allowed(address))
                    throw new InvalidDataException("The media redirected outside its delivery site.");
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
                request.Headers.Referrer = referrer;
            });
            var headers = response.Content.Headers;
            if (response.StatusCode != HttpStatusCode.PartialContent ||
                headers.ContentRange is not { Unit: "bytes", From: 0, To: 0, Length: > 0 } range ||
                expectedSize.HasValue && range.Length != expectedSize ||
                headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
                !IsMediaType(headers.ContentType?.MediaType))
                continue;
            if (selected != null) return null;
            selected = candidate;
            selectedLength = range.Length;
            selectedReferrer = referrer;
        }
        if (selected == null) return null;
        selected.Name = file.Name;
        selected.Size = selectedLength;
        selected.HasEstimatedSize = false;
        selected.RelativeFolder = file.RelativeFolder ?? selected.RelativeFolder;
        selected.Checksum = ReadQueuedChecksum(file);
        selected.SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = selectedReferrer.AbsoluteUri };
        return selected;
    }
}
