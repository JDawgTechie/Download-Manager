using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Abstream = "abstream.to";
    private static readonly Uri AbstreamOrigin = new("https://abstream.to/");
    private static readonly Regex AbstreamPath = new(
        @"\A/(?:embed-)?(?<id>[a-zA-Z0-9]{12})(?:\.html|/[^/]+\.html)?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex AbstreamKeyPattern = new(@"\A[A-Za-z0-9_-]{8,256}\z", RegexOptions.CultureInvariant);
    private static readonly Regex AbstreamVideoTag = new(
        @"<(?:video|source)\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AbstreamHeading = new(
        @"<h1\b[^>]*>(?<title>[^<]+)</h1>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AbstreamDownloadForm = new(
        """\bvalue\s*=\s*["']download[12]["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly string[] AbstreamQualities = { "o", "h", "n", "l" };

    internal static bool IsAbstreamKey(string value) => value != null && AbstreamKeyPattern.IsMatch(value);

    private static string AbstreamKey(SavedAccount account)
    {
        if (account?.Provider != Abstream || !account.Enabled) return null;
        string key = SavedAccount.ReadProtectedValue(account.ProtectedAbstreamKey);
        return IsAbstreamKey(key) ? key : null;
    }

    private static bool IsAbstreamWeb(Uri uri) => uri != null && IsWeb(uri) && uri.IsDefaultPort && uri.UserInfo.Length == 0;
    private static bool IsAbstreamStorage(Uri uri) => IsAbstreamWeb(uri) && uri.Scheme == "https" && IsHost(uri, Abstream);

    private static (Uri Page, string Id) AbstreamPage(Uri uri)
    {
        if (!IsAbstreamWeb(uri) || uri.Host is not (Abstream or "www.abstream.to")) return default;
        var match = AbstreamPath.Match(uri.AbsolutePath);
        if (!match.Success) return default;
        return (new UriBuilder(uri) { Scheme = "https", Port = -1, Fragment = "" }.Uri, match.Groups["id"].Value);
    }

    private async Task<object> ReadAbstreamApi(string path, string key, CancellationToken token, string id = null, bool hls = false)
    {
        var endpoint = new UriBuilder(new Uri(AbstreamOrigin, "api/" + path))
        {
            Query = "key=" + Uri.EscapeDataString(key) + (id == null ? "" : "&file_code=" + Uri.EscapeDataString(id)) +
                (hls ? "&hls=1" : "")
        }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("Abstream asked Download Manager to wait before retrying.");
        if (!response.IsSuccessStatusCode) return null;
        Dictionary<string, object> data;
        try { data = Parse(await ReadText(response.Content, token)); }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        return Number(data, "status") == 200 && data.TryGetValue("result", out var result) ? result : null;
    }

    private async Task CheckAbstreamAccount(SavedAccount account, string key, CancellationToken token)
    {
        if (await ReadAbstreamApi("account/info", key, token) is not Dictionary<string, object> data ||
            string.IsNullOrWhiteSpace(Get(data, "login")))
            throw new IOException("Abstream did not accept the saved API key.");
        account.EngineStatus = Number(data, "premium") == 1 ? "Premium account" : "Free account";
    }

    private sealed record AbstreamVariant(string Quality, long? Size, Uri Address);

    private static Uri AbstreamMedia(Uri page, string value, string extension)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(page, WebUtility.HtmlDecode(value), out var address) ||
            !IsAbstreamWeb(address) || !IsHost(address, Abstream) ||
            !address.AbsolutePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            return null;
        return new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
    }

    private async Task<AbstreamVariant[]> ReadAbstreamVariants(string id, string key, CancellationToken token)
    {
        if (await ReadAbstreamApi("file/direct_link", key, token, id) is not Dictionary<string, object> result ||
            !result.TryGetValue("versions", out var versions) || versions is not IList rows)
            return Array.Empty<AbstreamVariant>();
        return rows.OfType<Dictionary<string, object>>().Select(row => new AbstreamVariant(
                Get(row, "name"), Number(row, "size"), AbstreamMedia(AbstreamOrigin, Get(row, "url"), ".mp4")))
            .Where(item => item.Address != null && AbstreamQualities.Contains(item.Quality))
            .OrderBy(item => Array.IndexOf(AbstreamQualities, item.Quality)).ToArray();
    }

    private async Task<(string Title, Uri Address, bool HasDownloadForm)> ReadAbstreamPublicFile(Uri page, string id, CancellationToken token,
        string extension = ".mp4", CookieContainer session = null)
    {
        using var response = await GetFollowing(page, token, (request, address) =>
        {
            if (address.Scheme != "https" || AbstreamPage(address).Id != id)
                throw new IOException("Abstream redirected outside the selected file page.");
            AddAbstreamCookie(request, address, session);
        });
        if (!response.IsSuccessStatusCode) return default;
        string html = await ReadText(response.Content, token);
        string title = WebUtility.HtmlDecode(AbstreamHeading.Match(html).Groups["title"].Value).Trim();
        var target = AbstreamVideoTag.Matches(html).Cast<Match>()
            .Select(item => AbstreamMedia(page, ReadHtmlAttribute(item.Groups["attributes"].Value, "src"), extension))
            .FirstOrDefault(address => address != null);
        return (title, target, AbstreamDownloadForm.IsMatch(html));
    }

    private static void AddAbstreamCookie(HttpRequestMessage request, Uri target, CookieContainer session)
    {
        if (session == null || !IsTakefileOrigin(AbstreamOrigin, target)) return;
        string cookie = session.GetCookieHeader(target);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
    }

    private async Task<(string Title, Uri Address, long? Size)> ReadAbstreamWebDownload(Uri page, string id,
        CookieContainer session, CancellationToken token)
    {
        var start = new Uri(AbstreamOrigin, page.PathAndQuery);
        var (title, direct, hasForm) = await ReadAbstreamPublicFile(page, id, token, session: session);
        if (direct != null) return (title, direct, null);
        if (!hasForm) return (title, null, null);
        var (delivery, name, size) = await FollowPublishedShareForms(start, Abstream, session, token, expectedFileId: id);
        return IsAbstreamStorage(delivery) && delivery.AbsolutePath.Length > 1 && AbstreamPage(delivery).Id == null
            ? (string.IsNullOrWhiteSpace(name) ? title : name, delivery, size)
            : (title, null, null);
    }

    private async Task<DownloadFile> ReadAbstreamFile(Uri page, string id, SavedAccount account, CancellationToken token,
        long? preferredSize = null)
    {
        string title;
        string key = AbstreamKey(account);
        string quality = null;
        long? size = null;
        if (key != null)
        {
            if (await ReadAbstreamApi("file/info", key, token, id) is not IList rows) return null;
            var info = rows.OfType<Dictionary<string, object>>().FirstOrDefault(item =>
                Get(item, "file_code") == id && Number(item, "status") == 200);
            if (info == null) return null;
            var variants = await ReadAbstreamVariants(id, key, token);
            var matches = preferredSize.HasValue ? variants.Where(item => item.Size == preferredSize).Take(2).ToArray() : null;
            var selected = matches == null ? variants.FirstOrDefault() : matches.Length == 1 ? matches[0] : null;
            if (selected == null) return null;
            title = Get(info, "file_title");
            quality = selected.Quality;
            size = selected.Size;
        }
        else
        {
            var session = account == null ? new CookieContainer() : await OpenShareSiteSession(account, token);
            var result = await ReadAbstreamWebDownload(page, id, session, token);
            if (result.Address == null) return null;
            title = result.Title;
            size = result.Size;
        }
        string name = FileNames.Safe(string.IsNullOrWhiteSpace(title) ? id : title.Trim());
        if (!name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) name += ".mp4";
        return new DownloadFile
        {
            Name = name, Url = page, Size = size, Category = FileCategory.Video, RequiresAccount = account != null,
            AbstreamFile = new AbstreamDownload(quality, account?.Name),
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
        };
    }

    private async Task<Package> DiscoverAbstream(Uri source, string destination, SavedAccount account, CancellationToken token,
        bool playlistOnly = false)
    {
        var (page, id) = AbstreamPage(source);
        if (page == null || account != null && account.Provider != Abstream) return null;
        var file = playlistOnly ? null : await ReadAbstreamFile(page, id, account, token);
        if (file == null)
        {
            var playlist = await ReadAbstreamPlaylist(page, id, account, token);
            if (playlist.Address == null)
            {
                if (playlistOnly || account != null || RequestBrowserLink == null || !playlist.HasDownloadForm) return null;
                var (address, _) = await RequestBrowserLink(page, token);
                var delivery = IsAbstreamStorage(address) ? AbstreamMedia(page, address.AbsoluteUri, ".mp4") : null;
                return delivery == null ? null : await DiscoverHttpAttachment(page, delivery, destination, token,
                    target => IsAbstreamStorage(target) && AbstreamMedia(page, target.AbsoluteUri, ".mp4") != null,
                    allowInline: true, getOnUnsupportedHead: true);
            }
            string title = string.IsNullOrWhiteSpace(playlist.Title) ? id : FileNames.Safe(playlist.Title);
            var referrer = new UriBuilder(page) { Query = "" }.Uri;
            var stream = await DiscoverHlsPackage(page, playlist.Address, title, destination, token, referrer);
            if (stream == null) return null;
            stream.Account = account;
            foreach (var item in stream.Files)
            {
                item.AbstreamFile = new AbstreamDownload(null, account?.Name);
                item.RequiresAccount = account != null;
            }
            return stream;
        }
        var package = new Package { Source = page, Destination = destination, Name = file.Name, Account = account };
        package.Files.Add(file);
        return package;
    }

    private async Task<(string Title, Uri Address, bool HasDownloadForm)> ReadAbstreamPlaylist(Uri page, string id, SavedAccount account,
        CancellationToken token)
    {
        if (account == null) return await ReadAbstreamPublicFile(page, id, token, ".m3u8");
        string key = AbstreamKey(account);
        if (key == null)
        {
            var session = await OpenShareSiteSession(account, token);
            return await ReadAbstreamPublicFile(new Uri(AbstreamOrigin, page.PathAndQuery), id, token, ".m3u8", session);
        }
        if (await ReadAbstreamApi("file/direct_link", key, token, id, hls: true) is not Dictionary<string, object> result)
            return default;
        return (null, AbstreamMedia(AbstreamOrigin, Get(result, "hls_direct"), ".m3u8"), false);
    }

    private async Task<Uri> RenewAbstreamPlaylist(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var (page, id) = AbstreamPage(file.Url);
        string accountName = file.AbstreamFile.AccountName;
        if (page == null || accountName != null && (account?.Provider != Abstream ||
            !string.Equals(accountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved Abstream account for this playlist.");
        var playlist = await ReadAbstreamPlaylist(page, id, accountName == null ? null : account, token);
        return playlist.Address ?? throw new IOException("Abstream did not renew the saved playlist.");
    }

    private async Task<HttpResponseMessage> OpenAbstream(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var (page, id) = AbstreamPage(file.Url);
        if (page == null) throw new InvalidDataException("The saved Abstream file URL is invalid.");
        var entry = file.AbstreamFile;
        if (entry.AccountName != null && (account?.Provider != Abstream ||
            !string.Equals(account.Name, entry.AccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved Abstream account for this download.");
        Uri address;
        CookieContainer session = null;
        if (entry.Quality != null)
        {
            if (AbstreamKey(account) is not { } key)
                throw new IOException("The saved Abstream API account is unavailable.");
            var variants = await ReadAbstreamVariants(id, key, token);
            address = variants.FirstOrDefault(item => item.Quality == entry.Quality &&
                (!file.Size.HasValue || item.Size == file.Size))?.Address;
        }
        else
        {
            session = entry.AccountName == null ? new CookieContainer() : await OpenShareSiteSession(account, token);
            address = (await ReadAbstreamWebDownload(page, id, session, token)).Address;
        }
        if (address == null) throw new IOException("Abstream no longer offers the saved file version.");
        var response = await GetFollowing(address, token, (request, destination) =>
        {
            if (!IsAbstreamStorage(destination)) throw new IOException("Abstream redirected outside its delivery service.");
            AddAbstreamCookie(request, destination, session);
            request.Headers.Referrer = page;
            setRange(request, destination);
        });
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json"))
        {
            using (response) throw new IOException("Abstream returned a page instead of the selected video.");
        }
        return RequireSavedDeliverySize(response, file, Abstream);
    }

    private static (Uri Page, string Id) ReadSavedAbstreamPage(DownloadFile file, Uri source)
    {
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        var pages = new[] { "URL", "url", "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER", "mainlink" }
            .SelectMany(key => new[] { Get(descriptor, key), Get(properties, key) })
            .Select(DirectHttpAddress).Prepend(file.Url).Prepend(source).Select(AbstreamPage)
            .Where(item => item.Page != null).GroupBy(item => item.Id, StringComparer.Ordinal).Take(2).ToArray();
        return pages.Length == 1 ? pages[0].First() : default;
    }

    internal static Uri ReadSavedAbstreamJobAddress(DownloadFile file, Uri source) =>
        file.EngineHost is (Abstream or "abstreamto") && !file.Offline && !file.DisabledByCrawler
            ? ReadSavedAbstreamPage(file, source).Page : null;

    private static bool IsRestartableAbstreamHls(DownloadFile saved, DownloadFile current)
    {
        if (current.AbstreamFile == null || current.Hls is not { } track) return false;
        var original = ReadSavedAbstreamPage(saved, null);
        if (original.Page == null || original.Id != AbstreamPage(current.Url).Id ||
            saved.RequiresAccount && !current.RequiresAccount ||
            saved.AbstreamFile?.AccountName is { } account &&
            !string.Equals(account, current.AbstreamFile.AccountName, StringComparison.OrdinalIgnoreCase)) return false;

        var retained = saved.Hls == null ? ReadRetainedLegacyHls(saved) : [];
        if (retained.Length > 1 || saved.Hls != null && saved.Hls.Variant != track.Variant) return false;
        var previous = saved.Hls?.Playlist ?? retained.SingleOrDefault().Playlist;
        var referrer = saved.Hls?.Referrer ?? retained.SingleOrDefault().Referrer;
        return IsAbstreamStorage(previous) && (referrer == null || referrer == track.Referrer) &&
            (string.IsNullOrEmpty(track.Variant) && SameAbstreamPlaylistPath(previous, track.Playlist) ||
                SameAbstreamPlaylistPath(previous, track.RenditionPlaylist) ||
                saved.Hls != null && SameAbstreamPlaylistPath(previous, track.Playlist));
    }

    private async Task<DownloadFile> ResolveQueuedAbstream(DownloadFile file, Uri source, SavedAccount account, CancellationToken token)
    {
        try
        {
            var (page, id) = ReadSavedAbstreamPage(file, source);
            if (page == null || account != null && account.Provider != Abstream || file.RequiresAccount && account == null ||
                file.FileAccount?.Matches(account) == false ||
                file.AbstreamFile?.AccountName is { } savedName && !string.Equals(savedName, account?.Name, StringComparison.OrdinalIgnoreCase))
                return null;
            var retained = file.Hls == null ? ReadRetainedLegacyHls(file) : [];
            if (retained.Length > 1) return null;
            var savedDelivery = file.Hls?.Playlist ?? retained.SingleOrDefault().Playlist ?? HlsInput(file.Url).Playlist;
            if (file.Hls != null || savedDelivery != null && IsPlaylist(savedDelivery))
            {
                if (!IsAbstreamStorage(savedDelivery) || file.Hls is { Variant: null }) return null;
                var package = await DiscoverAbstream(page, null, account, token, playlistOnly: true);
                var matches = package?.Files.Where(item => item.Hls is { } track &&
                    (file.Hls == null || track.Variant == file.Hls.Variant) &&
                    (file.Hls?.Variant is { Length: > 0 } ||
                        SameAbstreamPlaylistPath(savedDelivery, track.Playlist) ||
                        track.Variant?.Split('|') is { Length: 4 } parts && savedDelivery.IdnHost == track.Playlist.IdnHost &&
                        parts[3] == savedDelivery.AbsolutePath)).Take(2).ToArray();
                if (matches?.Length != 1) return null;
                var recovered = matches[0];
                recovered.Name = file.Name;
                recovered.RelativeFolder = file.RelativeFolder;
                recovered.Checksum = ReadQueuedChecksum(file);
                BindFileToAccount(recovered, account);
                return recovered;
            }
            var candidate = await ReadAbstreamFile(page, id, account, token, file.HasEstimatedSize ? null : file.Size);
            if (candidate == null) return null;
            if (candidate.Size == null && file.Size.HasValue && !file.HasEstimatedSize)
            {
                using var probe = await OpenRepresentationProbe(candidate, account, token);
                var range = probe.Content?.Headers.ContentRange;
                candidate.Size = probe.StatusCode switch
                {
                    HttpStatusCode.OK => probe.Content?.Headers.ContentLength,
                    HttpStatusCode.PartialContent when range is { Unit: "bytes", From: 0, To: 0 } => range.Length,
                    _ => null
                };
            }
            candidate.RelativeFolder = file.RelativeFolder;
            BindFileToAccount(candidate, account);
            return RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file));
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or
            InvalidDataException or TimeoutException or ArgumentException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static bool SameAbstreamPlaylistPath(Uri saved, Uri current) => current != null &&
        saved.GetLeftPart(UriPartial.Path).Equals(current.GetLeftPart(UriPartial.Path), StringComparison.Ordinal);
}
