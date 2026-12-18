using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private async Task<DownloadFile> ResolveQueuedJFile(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.RequiresAccount && account == null || saved.FileAccount?.Matches(account) == false) return null;
        if (saved.EngineHost == JdLog)
        {
            if (account != null && account is not { Enabled: true, Provider: JdLog }) return null;
            var descriptor = ReadProviderJsonObject(saved.EngineLink);
            var properties = ReadQueuedProperties(saved);
            var logs = new[] { "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER", "mainlink" }
                .SelectMany(key => new[] { Get(properties, key), Get(descriptor, key) })
                .Select(value => Uri.TryCreate(value, UriKind.Absolute, out var url) ? url : null)
                .Prepend(source).Prepend(saved.Url).Where(IsJdLogAddress).ToArray();
            if (logs.Length == 0 || logs.Select(log => JdLogLink.Match(log.OriginalString).Groups["id"].Value)
                    .Distinct(StringComparer.Ordinal).Skip(1).Any()) return null;
            var file = DiscoverJdLog(logs[0], destination, account).Files.Single();
            if (!string.Equals(saved.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
            file.Size = saved.Size;
            file.HasEstimatedSize = saved.HasEstimatedSize;
            file.RelativeFolder = saved.RelativeFolder;
            file.Checksum = ReadQueuedChecksum(saved);
            return file;
        }
        if (saved.EngineHost is Nutstore or JumpLoads or GoLoady)
            return await ResolveQueuedJShare(saved, source, destination, account, token);
        if (JordanSites.Contains(saved.EngineHost) || saved.EngineHost == "julesjordancom")
            return await ResolveQueuedJordan(saved, source, destination, account, token);
        if (account != null) return null;

        var address = saved.Url;
        Uri SelectPage(Func<Uri, bool> matches) => matches(address) ? address : matches(source) ? source : null;
        switch (saved.EngineHost)
        {
            case "jamendocom":
            case "jamendocomcrawler":
            case "jamendo.com":
                var track = SelectPage(url => JamendoRoute(url)?.Groups["kind"].Value is "track" or "t");
                if (track == null) return null;
                var tracks = await DiscoverJamendo(track, destination, false, token);
                var audio = tracks?.SingleOrDefault()?.Files.SingleOrDefault();
                if (audio != null && Regex.Replace(saved.Name ?? "", @"\A[0-9]+\. ", "") == audio.Name)
                    audio.Name = saved.Name;
                return await ProbeQueuedFile(saved, audio, OpenJamendoTrack, token);
            case Jumpshare:
            case "jumpsharecom":
            case "jumpsharecomcrawler":
            case "jmp.sh":
                var jump = SelectPage(url => JumpshareFileId(url).Length > 0 ||
                    IsPostVideoAddress(url, "jmp.sh") && JFolderId.IsMatch(url.AbsolutePath.Trim('/')));
                if (jump == null) return null;
                var shared = await DiscoverJumpshare(jump, destination, false, token);
                return await ProbeQueuedFile(saved, shared?.Files.SingleOrDefault(), OpenJumpshareFile, token,
                    IsPublishedFileDelivery(address) && IsJumpshareDelivery(address) ? address : null);
            case "jpgchurch":
            case "jpgchurchcrawler":
            case "jpg.church":
            case "goonbox.cr":
                return await ResolveQueuedJpgShare(saved, source, destination, token);
            case "jioupload.xyz":
            case "jiouploadxyz":
                var upload = SelectPage(url => JioUploadId(url).Length > 0);
                if (upload == null) return null;
                var metadata = await DiscoverJioUpload(upload, destination, token);
                return await ProbeQueuedFile(saved, metadata?.Files.SingleOrDefault(),
                    (file, range, cancellation) => OpenJioUpload(file, range, cancellation, allowBrowser: false), token,
                    IsPublishedFileDelivery(address) && JioUploadId(address).Length == 0 ? address : null);
            case "jizzbunkercom":
            case "jizzbunker.com":
                var clip = SelectPage(url => IsPostVideoAddress(url, "jizzbunker.com") && JizzbunkerPath.IsMatch(url.AbsolutePath));
                if (clip == null) return null;
                var video = (await DiscoverJPublishedVideo(clip, destination, token))?.Files.SingleOrDefault();
                if (video == null || !string.Equals(saved.Name, video.Name, StringComparison.OrdinalIgnoreCase) ||
                    IsPublishedFileDelivery(address) && address != clip &&
                        (address.Host != video.Url.Host || address.AbsolutePath != video.Url.AbsolutePath)) return null;
                return RestoreIdentifiedQueuedFile(saved, video, ReadQueuedChecksum(saved));
            case "joyreactor":
                var post = SelectPage(url => JoyReactorSite(url) != null && JoyReactorPath.IsMatch(url.AbsolutePath));
                if (post == null || !IsPublishedFileDelivery(address)) return null;
                var media = await DiscoverJPublicLinks(post, destination, token, followMirrors: false);
                var asset = media?.SingleOrDefault()?.Files.SingleOrDefault(file => file.Url == address);
                return await RestorePublicListedFile(saved, asset, post, target => target == address, token);
            default:
                bool stream = saved.EngineHost is JavyNow or "javynowcom";
                var descriptor = ReadProviderJsonObject(saved.EngineLink);
                var properties = Map(descriptor, "properties");
                var streamPages = stream ? ReadQueuedStreamPages(saved, source, IsJavyNowPage)
                    .Concat(ReadQueuedDescriptorPages(saved, IsJavyNowPage))
                    .Append(DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink")))
                    .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"))).Where(IsJavyNowPage).ToArray() :
                    Array.Empty<Uri>();
                if (streamPages.Select(JavyNowId).Distinct(StringComparer.Ordinal).Skip(1).Any()) return null;
                var page = stream ? streamPages.FirstOrDefault() : SelectPage(IsJavHdPage);
                if (page == null) return null;
                var packages = await DiscoverJVideoPages(page, destination, !stream, token, stream ? saved : null);
                var package = packages?.SingleOrDefault();
                if (stream) return package?.Files.SingleOrDefault();
                var selected = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
                    (IsJavHdPage(file.Url) || file.Url == address)).Take(2).ToArray();
                if (selected?.Length != 1) return null;
                var item = selected[0];
                if (!IsJavHdPage(item.Url))
                    return await RestorePublicListedFile(saved, item, page, target => target == address, token);
                return await ProbeQueuedFile(saved, item, OpenJavHdTrailer, token,
                    IsPublishedFileDelivery(address) && !IsJavHdPage(address) ? address : null);
        }
    }

    private async Task<DownloadFile> ResolveQueuedJpgShare(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        bool IsImagePage(Uri address) => JpgFileId(address).Length > 0;
        var pages = ReadQueuedStreamPages(saved, source, IsImagePage)
            .Concat(ReadQueuedDescriptorPages(saved, IsImagePage))
            .Prepend(saved.FFilePage?.Page).Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")))
            .Where(url => JpgFileId(url).Length > 0).ToArray();
        if (pages.Length == 0 || pages.Select(JpgFileId).Distinct(StringComparer.Ordinal).Skip(1).Any() ||
            pages.Select(page => JpgOrigin(page).Host).Distinct(StringComparer.Ordinal).Skip(1).Any()) return null;
        var image = pages[0];
        var passwordPage = saved.FFilePage?.Page;
        string password = IsImagePage(passwordPage) && JpgFileId(passwordPage) == JpgFileId(image) &&
            JpgOrigin(passwordPage) == JpgOrigin(image) ? saved.FFilePage.ProtectedPassword : null;
        if (password == null && (Get(properties, "downloadPassword") ?? Get(descriptor, "downloadPassword") ??
            Get(properties, "pass") ?? Get(descriptor, "pass")) is { Length: > 0 and <= 4096 } oldPassword)
            password = SavedAccount.ProtectValue(oldPassword);
        var origin = JpgOrigin(image);
        string session = Get(properties, "phpsessid") ?? Get(descriptor, "phpsessid");
        string cookie = IsTakefileOrigin(origin, image) && !string.IsNullOrWhiteSpace(session) ? "PHPSESSID=" + session : null;
        if (saved.ProtectedHttpHeaders != null && IsTakefileOrigin(origin, saved.Url))
        {
            var (headers, _) = ReadSavedHttpRequest(saved);
            if (headers?.TryGetValue("Cookie", out string retainedCookie) == true) cookie = retainedCookie;
        }
        if (!IsJpgSessionCookie(cookie)) cookie = null;
        var gallery = await DiscoverJpgShare(image, destination, false, token, password, cookie);
        var asset = DirectHttpAddress(saved.Url?.OriginalString);
        return await ProbeQueuedFile(saved, gallery?.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenJpgShare(file, range, cancellation, allowPrompt: false), token,
            IsPublishedFileDelivery(asset) && JpgFileId(asset).Length == 0 ? asset : null, allowUnknownSize: true);
    }

    private async Task<DownloadFile> ResolveQueuedJShare(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.EngineHost == Nutstore)
        {
            if (account != null && account is not { Enabled: true, Provider: Nutstore } ||
                saved.FFilePage?.AccountName is { } name && !string.Equals(name, account?.Name, StringComparison.OrdinalIgnoreCase))
                return null;
            var descriptor = ReadProviderJsonObject(saved.EngineLink);
            var properties = Map(descriptor, "properties");
            if (account == null && (ArdFlag(properties, "download_need_signin") || ArdFlag(descriptor, "download_need_signin"))) return null;
            bool IsShare(Uri address) => NutstoreShareId(address).Length > 0;
            var pages = ReadQueuedStreamPages(saved, source, IsShare).Concat(ReadQueuedDescriptorPages(saved, IsShare))
                .Prepend(saved.FFilePage?.Page).Append(DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink")))
                .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")))
                .Where(address => NutstoreShareId(address).Length > 0).ToArray();
            var ids = pages.Select(NutstoreShareId).Append(Get(properties, "folderid")).Append(Get(descriptor, "folderid"))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal).Take(2).ToArray();
            if (ids.Length != 1) return null;
            var page = new Uri(NutstoreOrigin, "p/" + Uri.EscapeDataString(ids[0]));
            if (NutstoreShareId(page) != ids[0]) return null;
            bool single = ArdFlag(properties, "singlefile") || ArdFlag(descriptor, "singlefile");
            var paths = pages.Select(address => HttpUtility.ParseQueryString(address.Fragment.TrimStart('#'))["file"])
                .Append(single ? null : Get(properties, "relPath")).Append(single ? null : Get(descriptor, "relPath"))
                .Where(value => !string.IsNullOrEmpty(value)).Distinct(StringComparer.Ordinal).Take(2).ToArray();
            if (paths.Length > 1) return null;
            string path = paths.FirstOrDefault();
            if (path != null)
            {
                if (!IsNutstorePath(path) || path.EndsWith("/", StringComparison.Ordinal)) return null;
                page = new UriBuilder(page) { Fragment = "file=" + Uri.EscapeDataString(path) }.Uri;
            }
            string protectedPassword = saved.FFilePage is { Provider: Nutstore } retained &&
                NutstoreShareId(retained.Page) == ids[0] ? retained.ProtectedPassword : null;
            if (protectedPassword == null && (Get(properties, "downloadPassword") ?? Get(descriptor, "downloadPassword") ??
                Get(properties, "pass") ?? Get(descriptor, "pass")) is { Length: > 0 and <= 4096 } legacyPassword)
                protectedPassword = SavedAccount.ProtectValue(legacyPassword);
            var share = await DiscoverNutstore(page, destination, account, path != null, token, allowPrompt: false,
                protectedPassword: protectedPassword);
            var candidates = share?.Files.Where(file =>
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
                HttpUtility.ParseQueryString(file.Url.Fragment.TrimStart('#'))["file"] == path).Take(2).ToArray();
            if (candidates?.Length != 1) return null;
            candidates[0].RequiresAccount |= saved.RequiresAccount;
            candidates[0].FileAccount = account == null ? null : new DownloadAccount(account.Provider, account.Name);
            candidates[0].RelativeFolder = saved.RelativeFolder ?? candidates[0].RelativeFolder;
            var currentFile = candidates[0];
            if (currentFile.Size is not > 0)
            {
                using var response = await OpenNutstoreFile(currentFile, account, token, allowPrompt: false);
                if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange != null ||
                    response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))) return null;
                currentFile.Size = response.Content.Headers.ContentLength;
            }
            if (currentFile.Size is not > 0 || saved.Size is > 0 && !saved.HasEstimatedSize && currentFile.Size != saved.Size)
                return null;
            currentFile.Checksum = ReadQueuedChecksum(saved);
            return currentFile;
        }

        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        if (account != null && account.Provider is not (JumpLoads or GoLoady)) return null;
        var jump = JumpLoadsId(saved.Url, "file").Length > 0 ? saved.Url : source;
        if (JumpLoadsId(jump, "file").Length == 0) return null;
        var package = await DiscoverJumpLoads(jump, destination, account, false, token);
        var current = package?.Files.SingleOrDefault();
        if (!string.Equals(saved.Name, current?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RequiresAccount = saved.RequiresAccount;
        current.FileAccount = account == null ? null : new DownloadAccount(account.Provider, account.Name);
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private static bool IsRestartableLegacyNutstore(DownloadFile saved, DownloadFile current)
    {
        string currentShare = NutstoreShareId(current.Url);
        if (currentShare.Length == 0) return false;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        bool IsShare(Uri address) => NutstoreShareId(address).Length > 0;
        var pages = ReadQueuedStreamPages(saved, null, IsShare).Concat(ReadQueuedDescriptorPages(saved, IsShare))
            .Append(saved.FFilePage?.Page).Where(IsShare).ToArray();
        var shares = pages.Select(NutstoreShareId).Append(Get(properties, "folderid")).Append(Get(descriptor, "folderid"))
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray();
        if (shares.Length != 1 || shares[0] != currentShare) return false;
        bool single = ArdFlag(properties, "singlefile") || ArdFlag(descriptor, "singlefile");
        string selected = HttpUtility.ParseQueryString(current.Url.Fragment.TrimStart('#'))["file"];
        if (single) return selected == null;
        var paths = pages.Select(address => HttpUtility.ParseQueryString(address.Fragment.TrimStart('#'))["file"])
            .Append(Get(properties, "relPath")).Append(Get(descriptor, "relPath"))
            .Where(value => !string.IsNullOrEmpty(value)).Distinct(StringComparer.Ordinal).ToArray();
        return paths.Length == 1 && paths[0] == selected;
    }

    private async Task<DownloadFile> ResolveQueuedJordan(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        bool IsScene(Uri address) => JordanSite(address) != null && JordanScene.IsMatch(address.AbsolutePath);
        var page = IsScene(saved.Url) ? saved.Url : IsScene(source) ? source : null;
        if (page == null || account != null && account.Provider != JordanSite(page)) return null;
        string key = HttpUtility.ParseQueryString(page.Fragment.TrimStart('#'))["asset"];
        var package = await DiscoverJordanMedia(page, destination, account, token);
        var media = package?.Files.Where(file => string.Equals(saved.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
            (key == null || HttpUtility.ParseQueryString(file.Url.Fragment.TrimStart('#'))["asset"] == key)).Take(2).ToArray();
        if (media?.Length != 1) return null;
        media[0].FileAccount = account == null ? null : new DownloadAccount(account.Provider, account.Name);
        return await ProbeQueuedFile(saved, media[0], (file, range, cancellation) => OpenJordanMedia(file, account, range, cancellation),
            token, IsPublishedFileDelivery(saved.Url) && !IsScene(saved.Url) ? saved.Url : null);
    }

    private async Task<DownloadFile> ProbeQueuedFile(DownloadFile saved, DownloadFile current,
        Func<DownloadFile, Action<HttpRequestMessage, Uri>, CancellationToken, Task<HttpResponseMessage>> open,
        CancellationToken token, Uri expectedAsset = null, bool allowUnknownSize = false)
    {
        bool exactSize = saved.Size is > 0 && !saved.HasEstimatedSize;
        if (current == null || !exactSize && !allowUnknownSize ||
            !string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase)) return null;
        using var response = await open(current, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        var target = response.RequestMessage.RequestUri;
        if (expectedAsset != null && (target.Host != expectedAsset.Host || target.AbsolutePath != expectedAsset.AbsolutePath) ||
            IsUnexpectedHtml(response, current) ||
            response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return null;
        current.Size = response.StatusCode switch
        {
            HttpStatusCode.PartialContent when response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
            HttpStatusCode.OK when response.Content.Headers.ContentRange == null => response.Content.Headers.ContentLength,
            _ => null
        };
        current.HasEstimatedSize = false;
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (!exactSize && current.Size is > 0)
        {
            current.Checksum = ReadQueuedChecksum(saved);
            return current;
        }
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }
}
