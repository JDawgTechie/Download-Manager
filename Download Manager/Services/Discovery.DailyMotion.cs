using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string DailyMotion = "dailymotion.com";
    private const string DailyMotionPublicMarker = "#download-manager-dailymotion-public";
    private static readonly Regex DailyMotionDownloadLink = new(
        """<a\b(?<attrs>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DailyMotionDownloadAttribute = new(
        """(?:"[^"]*"|'[^']*')|(?<download>\sdownload)(?=\s|=|$)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Uri DailyMotionApi = new("https://api.dailymotion.com/v2/");
    private static readonly Uri DailyMotionPublicApi = new("https://api.dailymotion.com/");
    private static readonly Uri DailyMotionWebsite = new("https://www.dailymotion.com/");
    private static readonly Uri DailyMotionOAuth = new("https://oauth2.dailymotion.com/v2/token");
    private static readonly Regex DailyMotionVideoPath = new(
        @"\A/(?:embed/video/|video/|swf/(?:video/)?)?(?<id>[a-zA-Z0-9]{1,40})(?:_[^/]+)?/?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex DailyMotionIdentifier = new(@"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,79}\z", RegexOptions.CultureInvariant);
    private static readonly Regex DailyMotionVideoId = new(@"\A[a-zA-Z0-9]{1,40}\z", RegexOptions.CultureInvariant);
    private static readonly Regex DailyMotionCollection = new(
        @"\A/(?:(?:embed/)?playlist/(?<id>[^/]+)(?:/[0-9]+)?|(?:user/)?(?<profile>[^/]+)/videos|user/(?<profile>[^/]+))/?\z",
        RegexOptions.CultureInvariant);

    private static string DailymotionId(Uri address)
    {
        if (IsPostVideoAddress(address, "dai.ly") ||
            IsPostVideoAddress(address, DailyMotion) &&
            (address.AbsolutePath.StartsWith("/video/", StringComparison.Ordinal) ||
             address.AbsolutePath.StartsWith("/embed/video/", StringComparison.Ordinal) ||
             address.AbsolutePath.StartsWith("/swf/", StringComparison.Ordinal)))
            return DailyMotionVideoPath.Match(address.AbsolutePath).Groups["id"].Value;
        if (IsPostVideoAddress(address, DailyMotion) && address.Host == "geo.dailymotion.com" &&
            address.AbsolutePath.StartsWith("/player", StringComparison.Ordinal))
        {
            string id = HttpUtility.ParseQueryString(address.Query)["video"] ?? "";
            if (DailyMotionVideoId.IsMatch(id)) return id;
        }
        return "";
    }

    private async Task<string> GetDailyMotionToken(SavedAccount account, string scope, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: DailyMotion }) throw new IOException("Select a Dailymotion Studio API account.");
        string secret = account.Secret()?.Trim() ?? "";
        if (secret.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            string access = secret.Substring(7).Trim();
            if (ValidPortalToken(access)) return access;
            throw new IOException("Enter a valid Dailymotion access token.");
        }
        int colon = secret.IndexOf(':');
        string client = colon > 0 ? secret.Substring(0, colon).Trim() : "";
        string key = colon > 0 ? secret.Substring(colon + 1).Trim() : "";
        if (client.Length == 0 || key.Length == 0)
            throw new IOException("Enter the Dailymotion Studio credentials as client ID:client secret, or enter a bearer token.");
        using var request = new HttpRequestMessage(HttpMethod.Post, DailyMotionOAuth);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["scope"] = scope, ["client_id"] = client, ["client_secret"] = key
        });
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException("Dailymotion Studio did not accept the API credentials or scope.");
        string accessToken = Get(Parse(await ReadText(response.Content, token)), "access_token");
        return ValidPortalToken(accessToken) ? accessToken : throw new IOException("Dailymotion did not issue an access token.");
    }

    private async Task<Dictionary<string, object>> ReadDailyMotion(string path, string bearer, CancellationToken token,
        bool downloads = false, bool allowUnavailable = false)
    {
        using var request = new HttpRequestMessage(downloads ? HttpMethod.Post : HttpMethod.Get, new Uri(DailyMotionApi, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Accept.ParseAdd("application/json");
        if (downloads) request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (allowUnavailable && response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound) return null;
        if ((int)response.StatusCode == 429) throw new IOException("Dailymotion is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) throw new IOException("Dailymotion did not authorize the selected API operation.");
        try { return Parse(await ReadText(response.Content, token)); }
        catch (ArgumentException) { throw new IOException("Dailymotion returned an invalid API response."); }
    }

    private async Task CheckDailyMotionAccount(SavedAccount account, CancellationToken token)
    {
        if (DailyMotionWebsiteCookie(account) != null)
        {
            account.EngineStatus = "Website session saved";
            return;
        }
        string bearer = await GetDailyMotionToken(account, "account.read", token);
        await ReadDailyMotion("me", bearer, token);
        account.EngineStatus = "Studio API account verified";
    }

    private static string DailyMotionWebsiteCookie(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: DailyMotion }) return null;
        string secret = ReadAbbyWintersCookieHeader(account.Secret());
        string cookie = ReadSiteCookieHeader(secret, DailyMotion, DailyMotionWebsite.Host);
        return ReadPortalCookie(cookie, "access_token") != null ? cookie : null;
    }

    private async Task<Package> DiscoverDailyMotion(Uri source, string destination, SavedAccount account, bool expandCollections,
        CancellationToken token)
    {
        if (!IsPostVideoAddress(source, DailyMotion) && !IsPostVideoAddress(source, "dai.ly")) return null;
        string id = DailymotionId(source);
        var collection = DailyMotionCollection.Match(source.AbsolutePath);
        if (id.Length == 0 && (!expandCollections || !collection.Success)) return null;
        string browserSession = DailyMotionWebsiteCookie(account);
        if (account == null || browserSession != null)
            return id.Length == 0 ? await DiscoverPublicDailyMotionCollection(source, collection, destination, account, browserSession, token) :
                await DiscoverPublicDailyMotion(source, id, destination, token, account, browserSession);
        string endpoint = null;
        string collectionId = collection.Groups["id"].Value.Split('_')[0];
        if (id.Length == 0)
        {
            if (collection.Groups["profile"].Success)
            {
                collectionId = collection.Groups["profile"].Value;
                endpoint = "profiles";
            }
            else endpoint = "playlists";
            if (!DailyMotionIdentifier.IsMatch(collectionId)) return null;
        }

        string bearer = await GetDailyMotionToken(account, endpoint == "playlists" ? "video.read playlist.read" : "video.read", token);
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (id.Length > 0)
        {
            var metadata = await ReadDailyMotion("videos/" + id + "?fields=title", bearer, token);
            string title = Get(metadata, "title") ?? id;
            package.Name = FileNames.Safe(title);
            await AddDailyMotionRenditions(package, id, title, bearer, account, token, allowUnavailable: false);
        }
        else
        {
            package.Name = FileNames.Safe(collectionId);
            var known = new HashSet<string>(StringComparer.Ordinal);
            for (int page = 1; page <= 100; page++)
            {
                string path = $"{endpoint}/{Uri.EscapeDataString(collectionId)}/videos?page={page}&page_size=100&fields=video_id,title,video_url";
                var listing = await ReadDailyMotion(path, bearer, token);
                foreach (var video in ArdObjects(listing, "data"))
                {
                    string item = Get(video, "video_id");
                    if (string.IsNullOrEmpty(item) && Uri.TryCreate(Get(video, "video_url"), UriKind.Absolute, out var link))
                        item = DailymotionId(link);
                    if (string.IsNullOrEmpty(item) || !DailyMotionVideoId.IsMatch(item) || !known.Add(item)) continue;
                    await AddDailyMotionRenditions(package, item, Get(video, "title") ?? item, bearer, account, token, allowUnavailable: true);
                }
                if (string.IsNullOrWhiteSpace(Get(listing, "next")) && string.IsNullOrWhiteSpace(Get(Map(listing, "pagination"), "next")))
                    break;
            }
        }
        return package.Files.Count > 0 ? package : throw new IOException("Dailymotion did not provide downloadable renditions for this selection.");
    }

    private async Task<Package> DiscoverPublicDailyMotionCollection(Uri source, Match collection, string destination,
        SavedAccount account, string cookie, CancellationToken token)
    {
        bool profile = collection.Groups["profile"].Success;
        string collectionId = profile ? collection.Groups["profile"].Value : collection.Groups["id"].Value.Split('_')[0];
        if (!DailyMotionIdentifier.IsMatch(collectionId)) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(collectionId), Account = account };
        string path = (profile ? "user/" : "playlist/") + Uri.EscapeDataString(collectionId) + "/videos";
        var indexed = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();
        const int limit = 50;
        for (int page = 1; page <= 100; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                new Uri(DailyMotionPublicApi, $"{path}?fields=id,title,url&limit={limit}&page={page}"));
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) break;
            var listing = ReadProviderJsonObject(await ReadText(response.Content, token));
            int before = indexed.Count;
            foreach (var video in ArdObjects(listing, "list"))
            {
                string id = Get(video, "id");
                if (id != null && DailyMotionVideoId.IsMatch(id) && indexed.Add(id)) ordered.Add(id);
            }
            if (indexed.Count == before || !ArdFlag(listing, "has_more")) break;
        }
        if (indexed.Count == 0 && IsPostVideoAddress(source, DailyMotion))
        {
            var canonical = new Uri(DailyMotionWebsite, source.PathAndQuery);
            var (page, html) = await ReadPublicVideoPost(canonical, DailyMotion, token);
            if (html != null)
            {
                package.Name = EGalleryTitle(page, html);
                foreach (var link in SPageLinks(page, html))
                {
                    string id = DailymotionId(link);
                    if (id.Length > 0 && indexed.Add(id)) ordered.Add(id);
                }
            }
        }
        foreach (string id in ordered)
        {
            token.ThrowIfCancellationRequested();
            var watch = DailyMotionWatch(id);
            if (await DiscoverPublicDailyMotion(watch, id, destination, token, account, cookie) is { } video)
                package.Files.AddRange(video.Files);
        }
        return package.Files.Count == 0 ? null : package;
    }
    private async Task AddDailyMotionRenditions(Package package, string id, string title, string bearer, SavedAccount account,
        CancellationToken token, bool allowUnavailable)
    {
        var data = await ReadDailyMotion("videos/" + id + "/downloads", bearer, token, downloads: true, allowUnavailable: allowUnavailable);
        var markers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in ArdObjects(data, "downloads"))
        {
            string kind = Get(item, "type");
            if (kind is not ("muxed" or "video" or "audio")) continue;
            string marker = DailyMotionMarker(item);
            if (!Uri.TryCreate(Get(item, "download_url"), UriKind.Absolute, out var address) ||
                !IsDailyMotionDelivery(address) || !markers.Add(marker)) continue;
            string extension = Path.GetExtension(address.AbsolutePath);
            if (extension is not (".mp4" or ".m4a" or ".mp3")) extension = kind == "audio" ? ".m4a" : ".mp4";
            string label = Get(item, "label") ?? Get(item, "quality") ?? kind;
            package.Files.Add(new DownloadFile
            {
                Url = new Uri("https://www.dailymotion.com/video/" + id), Name = FileNames.Safe(title + " - " + label + extension),
                Category = kind == "audio" ? FileCategory.Audio : FileCategory.Video,
                RequiresAccount = true, DailyMotionFile = new DailyMotionDownload(id, marker, account.Name)
            });
        }
    }

    private static string DailyMotionMarker(Dictionary<string, object> item)
    {
        var audio = item.TryGetValue("audio_format_ids", out object formats) && formats is System.Collections.IList rows
            ? string.Join(",", rows.Cast<object>().Select(value => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)))
            : "";
        return string.Join(":", Get(item, "type"), Get(item, "video_format_id"), audio, Get(item, "quality"));
    }

    private static bool IsDailyMotionDelivery(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (IsHost(address, "dmcdn.net") || IsHost(address, DailyMotion));

    private static Uri DailyMotionWatch(string id) => new("https://www.dailymotion.com/video/" + id);

    private static bool IsPublicDailyMotion(Uri address) =>
        address?.Fragment == DailyMotionPublicMarker && DailymotionId(address).Length > 0;

    private async Task<Package> DiscoverPublicDailyMotion(Uri source, string id, string destination, CancellationToken token,
        SavedAccount account = null, string cookie = null)
    {
        var watch = DailyMotionWatch(id);
        var (page, html) = await ReadDailyMotionWatch(watch, cookie, token);
        var address = FindPublicDailyMotionAddress(page, html, id);
        if (address == null) return null;
        var headers = cookie != null && IsTakefileOrigin(DailyMotionWebsite, address)
            ? new Dictionary<string, string> { ["Cookie"] = cookie } : null;
        var package = await DiscoverHttpAttachment(source, address, destination, token,
            IsDailyMotionDelivery, getOnUnsupportedHead: true, savedHeaders: headers, allowCredentials: headers != null);
        if (package == null) return null;
        var file = package.Files[0];
        file.Url = new Uri(watch.AbsoluteUri + DailyMotionPublicMarker);
        if (cookie != null)
        {
            package.Account = account;
            file.RequiresAccount = true;
            file.FileAccount = new DownloadAccount(DailyMotion, account.Name);
        }
        return package;
    }

    private async Task<(Uri Page, string Html)> ReadDailyMotionWatch(Uri watch, string cookie, CancellationToken token)
    {
        if (cookie == null) return await ReadPublicVideoPost(watch, DailyMotion, token);
        using var response = await GetFollowing(watch, token, (request, address) =>
        {
            if (!IsTakefileOrigin(DailyMotionWebsite, address)) throw new InvalidDataException("The watch page redirected outside Dailymotion.");
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        });
        return response.IsSuccessStatusCode ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
    }

    private static Uri FindPublicDailyMotionAddress(Uri page, string html, string id)
    {
        if (html == null || !string.Equals(DailymotionId(page), id, StringComparison.Ordinal)) return null;
        var addresses = DailyMotionDownloadLink.Matches(html).Cast<Match>()
            .Select(match => " " + match.Groups["attrs"].Value.TrimStart())
            .Where(attrs => DailyMotionDownloadAttribute.Matches(attrs).Cast<Match>().Any(match => match.Groups["download"].Success) ||
                ReadHtmlAttribute(attrs, "rel").Split(' ').Contains("download", StringComparer.OrdinalIgnoreCase))
            .Select(attrs => Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href")), out var address)
                ? address : null)
            .Where(address => IsDailyMotionDelivery(address) &&
                !Path.GetExtension(address.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetExtension(address.AbsolutePath).Equals(".mpd", StringComparison.OrdinalIgnoreCase))
            .Distinct().Take(2).ToArray();
        return addresses.Length == 1 ? addresses[0] : null;
    }

    private async Task<HttpResponseMessage> OpenPublicDailyMotion(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string id = DailymotionId(file.Url);
        var watch = DailyMotionWatch(id);
        string cookie = file.RequiresAccount ? DailyMotionWebsiteCookie(account) : null;
        if (file.RequiresAccount && (file.FileAccount?.Matches(account) != true || cookie == null))
            throw new IOException("Select the saved Dailymotion website session for this video.");
        var (page, html) = await ReadDailyMotionWatch(watch, cookie, token);
        var address = FindPublicDailyMotionAddress(page, html, id);
        if (address == null) throw new IOException("Dailymotion no longer publishes this download.");
        return await OpenDailyMotionFile(file, address, range, token, requireAttachment: true, cookie: cookie);
    }

    private async Task<DownloadFile> ResolveQueuedDailyMotion(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || saved.RequiresAccount && account == null ||
            saved.FileAccount?.Matches(account) == false || saved.DailyMotionFile is { } selection &&
            !string.Equals(selection.AccountName, account?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var properties = ReadQueuedProperties(saved);
        string id = new[] { DailymotionId(saved.Url), DailymotionId(source), DailymotionId(DirectHttpAddress(Get(properties, "mainlink"))) }
            .FirstOrDefault(value => value.Length > 0);
        string legacyId = saved.DailyMotionFile?.VideoId ?? Get(properties, "plain_videoid");
        if (legacyId != null && DailyMotionVideoId.IsMatch(legacyId))
        {
            if (id != null && id != legacyId) return null;
            id = legacyId;
        }
        if (id == null)
        {
            var ids = ReadQueuedStreamPages(saved, source, address => DailymotionId(address).Length > 0)
                .Select(DailymotionId).Distinct(StringComparer.Ordinal).Take(2).ToArray();
            if (ids.Length == 1) id = ids[0];
        }
        if (id == null) return null;
        var package = await DiscoverDailyMotion(DailyMotionWatch(id), destination, account, false, token);
        if (package == null) return null;
        var candidates = package.Files.Where(file => saved.DailyMotionFile is { } rendition
            ? file.DailyMotionFile == rendition
            : string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (candidates.Length != 1) return null;
        var candidate = candidates[0];
        if (candidate.DailyMotionFile != null && candidate.Size == null)
        {
            using var probe = await OpenDailyMotion(candidate, account, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token);
            if (probe.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return null;
            candidate.Size = probe.StatusCode switch
            {
                HttpStatusCode.PartialContent when probe.Content.Headers.ContentRange is
                    { Unit: "bytes", From: 0, To: 0 } range => range.Length,
                HttpStatusCode.OK => probe.Content.Headers.ContentLength,
                _ => null
            };
        }
        candidate.RelativeFolder = saved.RelativeFolder;
        BindFileToAccount(candidate, account);
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenDailyMotion(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var saved = file.DailyMotionFile;
        if (!string.Equals(account?.Name, saved.AccountName, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(saved.VideoId) || !DailyMotionVideoId.IsMatch(saved.VideoId))
            throw new IOException("Select the saved Dailymotion Studio account for this video.");
        string bearer = await GetDailyMotionToken(account, "video.read", token);
        var result = await ReadDailyMotion("videos/" + saved.VideoId + "/downloads", bearer, token, downloads: true);
        var item = ArdObjects(result, "downloads").FirstOrDefault(data => DailyMotionMarker(data) == saved.Marker);
        if (!Uri.TryCreate(Get(item, "download_url"), UriKind.Absolute, out var address) || !IsDailyMotionDelivery(address))
            throw new IOException("The saved Dailymotion rendition is unavailable.");
        return await OpenDailyMotionFile(file, address, range, token, requireAttachment: false);
    }

    private async Task<HttpResponseMessage> OpenDailyMotionFile(DownloadFile file, Uri address,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool requireAttachment, string cookie = null)
    {
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsDailyMotionDelivery(target)) throw new InvalidDataException("Dailymotion redirected outside its download service.");
            if (cookie != null && IsTakefileOrigin(DailyMotionWebsite, address) && IsTakefileOrigin(DailyMotionWebsite, target))
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            range(request, target);
        });
        var headers = response.Content?.Headers;
        long? length = headers?.ContentRange?.Length ??
            (response.StatusCode == HttpStatusCode.OK ? headers?.ContentLength : null);
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            length.HasValue && file.Size.HasValue && !file.HasEstimatedSize && length != file.Size ||
            requireAttachment && !string.Equals(headers?.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase)))
        {
            using (response) throw new IOException("Dailymotion returned a different file or an unavailable download.");
        }
        return response;
    }
}
