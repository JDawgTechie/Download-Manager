using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string AdultTime = "adulttime.com";
    private const string Blowpass = "blowpass.com";
    private static readonly Regex AdultTimePagePath = new(
        @"\A/(?:(?:[a-z]{2}/)?(?:movie|video)/(?:[a-z0-9_%.-]{1,180}/){1,2}|[a-z]{2}/[a-z0-9_%.-]{1,180}/film/)(?<id>[0-9]{1,18})/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AdultTimeDownloadPath = new(
        @"\A/movieaction/download/(?<id>[0-9]{1,18})/(?<quality>[0-9]{2,4})p/mp4/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AdultTimeContext = new(
        @"\bwindow\.context\s*=\s*(?<context>\{.*?\})\s*;", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex AdultTimeTitle = new(@"<title>\s*(?<title>[^<]+)</title>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AdultTimeLinks = new(@"<a\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AdultTimePlayer = new(
        @"(?:\bwindow\.defaultStateScene\s*=\s*(?<json>\{.*?\})\s*;|\bnew\s+Cms_Player\(\s*(?<json>\{.*?\})\s*\)\s*;)",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex AdultTimeQuality = new(@"\A(?<height>[0-9]{2,4})p\z", RegexOptions.CultureInvariant);
    private const string AdultTimeStreamFragment = "#member-stream=";
    private const string AdultTimeFileFragment = "#member-file=";

    internal static string AdultTimeProvider(Uri address) => address is { IsAbsoluteUri: true } ? address.Host switch
    {
        AdultTime or "www.adulttime.com" or "members.adulttime.com" => AdultTime,
        Blowpass or "www.blowpass.com" or "members.blowpass.com" => Blowpass,
        _ => null
    } : null;

    private static Uri AdultTimeMembers(string provider) => new("https://members." + provider + "/");

    private static bool IsAdultTimeMemberAddress(Uri address, string provider) =>
        address != null && provider != null && IsWeb(address) && address.IsDefaultPort &&
        address.UserInfo.Length == 0 && address.Host == AdultTimeMembers(provider).Host;

    private static bool IsAdultTimeDelivery(Uri address, string provider) =>
        address is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        provider != null && (IsHost(address, provider) || IsHost(address, "gammacdn.com"));

    private static Uri AdultTimeAddress(Uri address)
    {
        if (address == null || !IsWeb(address) || !address.IsDefaultPort || address.UserInfo.Length != 0 ||
            AdultTimeProvider(address) == null)
            return null;
        if (!AdultTimePagePath.IsMatch(address.AbsolutePath) && !AdultTimeDownloadPath.IsMatch(address.AbsolutePath))
            return null;
        return new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
    }

    private static string AdultTimeCookie(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: AdultTime or Blowpass }) return null;
        string credential = account.Secret()?.Trim();
        if (credential?.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) == true)
            credential = credential.Substring("Cookie:".Length).TrimStart();
        return ReadSiteCookieHeader(credential, account.Provider, AdultTimeMembers(account.Provider).Host);
    }

    private static string ReadSiteCookieHeader(string raw, string parentDomain, string originHost)
    {
        if (IsAbbyWintersCookie(raw)) return raw;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 65536 || !raw.TrimStart().StartsWith("[", StringComparison.Ordinal))
            return null;
        object serialized;
        try { serialized = new JavaScriptSerializer().DeserializeObject(raw); }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        if (serialized is not IList entries) return null;
        var cookies = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cookie in entries.OfType<Dictionary<string, object>>())
        {
            string domain = Get(cookie, "domain")?.TrimStart('.');
            string path = Get(cookie, "path");
            if (!string.Equals(domain, originHost, StringComparison.OrdinalIgnoreCase) &&
                (!string.Equals(domain, parentDomain, StringComparison.OrdinalIgnoreCase) || SavedHttpFlag(cookie, "hostOnly"))) continue;
            if (path is not (null or "" or "/")) continue;
            string name = Get(cookie, "name");
            string value = Get(cookie, "value");
            string pair = name + "=" + value;
            if (string.IsNullOrEmpty(name) || value == null || !IsAbbyWintersCookie(pair) || !names.Add(name)) continue;
            cookies.Add(pair);
        }
        string header = string.Join("; ", cookies);
        return IsAbbyWintersCookie(header) ? header : null;
    }

    private Task<HttpResponseMessage> ReadAdultTimeResponse(Uri address, string cookie, CancellationToken token,
        HttpMethod method, Action<HttpRequestMessage, Uri> setRange = null) =>
        GetFollowing(address, token, (request, uri) =>
        {
            string provider = AdultTimeProvider(address);
            if (!IsAdultTimeDelivery(uri, provider)) throw new IOException("The member site redirected outside its delivery service.");
            if (cookie != null && IsAdultTimeMemberAddress(uri, provider)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            setRange?.Invoke(request, uri);
        }, method);

    private static Dictionary<string, object> AdultTimeMember(string html)
    {
        string json = AdultTimeContext.Match(html).Groups["context"].Value;
        if (json.Length == 0) return null;
        try
        {
            var user = Map(Parse(json), "user");
            return Get(user, "email") != null || Get(user, "username") != null ? user : null;
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private async Task CheckAdultTimeAccount(SavedAccount account, string cookie, CancellationToken token)
    {
        using var response = await ReadAdultTimeResponse(AdultTimeMembers(account.Provider), cookie, token, HttpMethod.Get);
        var user = response.IsSuccessStatusCode ? AdultTimeMember(await ReadText(response.Content, token)) : null;
        if (user == null) throw new IOException($"{account.Provider} did not accept the saved browser session.");
        account.EngineStatus = SavedHttpFlag(user, "isExpired") ? "Expired membership" : "Member session";
    }

    private static Uri AdultTimeOfficialLink(Uri page, string value, string id)
    {
        if (id.Length == 0 || string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(page, WebUtility.HtmlDecode(value), out var address) ||
            !IsAdultTimeMemberAddress(address, AdultTimeProvider(page)) || address.Scheme != "https" ||
            AdultTimeDownloadPath.Match(address.AbsolutePath).Groups["id"].Value != id)
            return null;
        string codec = HttpUtility.ParseQueryString(address.Query)["codec"];
        return codec is ("h264" or "h265" or "hevc" or "av1") ? address : null;
    }

    private async Task<(string Quality, Uri Address)[]> ReadAdultTimeStreams(Uri page, string html, string cookie,
        CancellationToken token)
    {
        if (AdultTimeMember(html) == null) return Array.Empty<(string, Uri)>();
        string provider = AdultTimeProvider(page);
        string id = AdultTimePagePath.Match(page.AbsolutePath).Groups["id"].Value;
        var published = new HashSet<(string Quality, Uri Address)>();
        void Add(string quality, string value)
        {
            if (quality == null || !AdultTimeQuality.IsMatch(quality) || string.IsNullOrWhiteSpace(value) ||
                !Uri.TryCreate(page, WebUtility.HtmlDecode(value), out var address) || !IsAdultTimeDelivery(address, provider) ||
                FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is not (".mp4" or ".m3u8")) return;
            published.Add((quality, address));
        }
        void AddRows(object rows)
        {
            foreach (var row in PortalEntries(rows))
                if (!SavedHttpFlag(row, "drm") && !SavedHttpFlag(row, "drm_protected"))
                    Add(Get(row, "format") ?? Get(row, "label"), Get(row, "url") ?? Get(row, "src"));
        }
        foreach (Match player in AdultTimePlayer.Matches(html))
        {
            Dictionary<string, object> state;
            try { state = Parse(player.Groups["json"].Value); }
            catch (ArgumentException) { continue; }
            catch (InvalidOperationException) { continue; }
            if (state == null) continue;
            if (SavedHttpFlag(state, "drm") || SavedHttpFlag(state, "drm_protected")) return Array.Empty<(string, Uri)>();
            if (state.TryGetValue("streamingSources", out var sources)) AddRows(sources);
            var scene = Map(state, id);
            if (SavedHttpFlag(scene, "drm") || SavedHttpFlag(scene, "drm_protected")) return Array.Empty<(string, Uri)>();
            if (scene?.TryGetValue("videos", out var videos) != true) continue;
            if (videos is Dictionary<string, object> byQuality)
                foreach (var item in byQuality) Add(item.Key, item.Value as string);
            else AddRows(videos);
        }
        if (published.Count == 0 && id.Length > 0)
        {
            var endpoint = new Uri(AdultTimeMembers(provider), "media/streamingUrls/" + id);
            using var response = await ReadAdultTimeResponse(endpoint, cookie, token, HttpMethod.Get, (request, target) =>
            {
                if (!IsAdultTimeMemberAddress(target, provider)) throw new InvalidDataException("The member stream lookup left its site.");
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            });
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                string json = await ReadText(response.Content, token);
                try { AddRows(new JavaScriptSerializer().DeserializeObject(json)); }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
        }
        return published.OrderByDescending(item => int.Parse(AdultTimeQuality.Match(item.Quality).Groups["height"].Value,
            System.Globalization.CultureInfo.InvariantCulture)).ToArray();
    }

    private static bool IsAdultTimePlaylistJob(DownloadFile file) => file?.AdultTimeAccount != null &&
        file.Url?.Fragment.StartsWith(AdultTimeStreamFragment, StringComparison.Ordinal) == true;

    private async Task<Uri> RenewAdultTimeStream(DownloadFile file, SavedAccount account, bool playlist, CancellationToken token)
    {
        var page = AdultTimeAddress(file.Url);
        string provider = AdultTimeProvider(page);
        if (provider == null || account?.Provider != provider ||
            !string.Equals(file.AdultTimeAccount, account.Name, StringComparison.OrdinalIgnoreCase) ||
            AdultTimeCookie(account) is not { } cookie || !IsAdultTimeMemberAddress(page, provider))
            throw new InvalidDataException("Select the saved member account for this download.");
        string prefix = playlist ? AdultTimeStreamFragment : AdultTimeFileFragment;
        string fragment = file.Url.Fragment;
        if (!fragment.StartsWith(prefix, StringComparison.Ordinal) || !AdultTimeQuality.IsMatch(fragment.Substring(prefix.Length)))
            throw new InvalidDataException("The saved member stream selection is invalid.");
        using var response = await ReadAdultTimeResponse(page, cookie, token, HttpMethod.Get);
        response.EnsureSuccessStatusCode();
        var offers = await ReadAdultTimeStreams(page, await ReadText(response.Content, token), cookie, token);
        var matches = offers.Where(item => item.Quality == fragment.Substring(prefix.Length) &&
            IsPlaylist(item.Address) == playlist).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Address :
            throw new InvalidDataException("The member site no longer publishes this rendition.");
    }

    private async Task<Package> DiscoverAdultTime(Uri source, string destination, SavedAccount account, CancellationToken token,
        DownloadFile legacy = null)
    {
        var page = AdultTimeAddress(source);
        if (page == null) return null;
        string provider = AdultTimeProvider(page);
        string cookie = account?.Provider == provider ? AdultTimeCookie(account) : null;
        var download = AdultTimeDownloadPath.Match(page.AbsolutePath);
        if (download.Success)
        {
            page = new UriBuilder(page) { Host = AdultTimeMembers(provider).Host }.Uri;
            if (cookie == null || AdultTimeOfficialLink(page, page.AbsoluteUri, download.Groups["id"].Value) == null) return null;
            var file = await ReadAdultTimeDownload(page, account, cookie, token);
            if (file == null) return null;
            var package = new Package { Source = page, Destination = destination, Name = file.Name, Account = account };
            package.Files.Add(file);
            return package;
        }
        if (cookie != null) page = new UriBuilder(page) { Host = AdultTimeMembers(provider).Host }.Uri;

        using var response = await ReadAdultTimeResponse(page, cookie, token, HttpMethod.Get);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return null;
        string html = await ReadText(response.Content, token);
        string title = WebUtility.HtmlDecode(AdultTimeTitle.Match(html).Groups["title"].Value).Trim();
        if (title.Length == 0) title = provider == AdultTime ? "Adult Time" : "Blowpass";
        var result = new Package { Source = page, Destination = destination, Name = title, Account = account };
        if (cookie != null && AdultTimeMember(html) != null)
        {
            string id = AdultTimePagePath.Match(page.AbsolutePath).Groups["id"].Value;
            var retained = legacy != null && legacy.Hls == null ? ReadRetainedLegacyHls(legacy) : [];
            if (retained.Length > 1) return null;
            var legacyPlaylist = legacy?.Hls?.Playlist ?? retained.SingleOrDefault().Playlist ?? HlsInput(legacy?.Url).Playlist;
            bool savedHls = legacy?.Hls != null || legacyPlaylist != null && IsPlaylist(legacyPlaylist);
            var links = (!savedHls ? AdultTimeLinks.Matches(html).Cast<Match>() : Enumerable.Empty<Match>())
                .Select(link => AdultTimeOfficialLink(page, ReadHtmlAttribute(link.Groups["attributes"].Value, "href"), id))
                .Where(address => address != null).Distinct()
                .OrderByDescending(address => int.Parse(AdultTimeDownloadPath.Match(address.AbsolutePath).Groups["quality"].Value));
            foreach (var direct in links)
            {
                if (await ReadAdultTimeDownload(direct, account, cookie, token) is not { } file) continue;
                if (legacy != null && (!string.Equals(legacy.Name, file.Name, StringComparison.OrdinalIgnoreCase) ||
                    !MatchesQueuedMetadata(legacy, file, null))) continue;
                result.Files.Add(file);
                if (legacy == null) return result;
                if (result.Files.Count > 1) return null;
            }
            if (result.Files.Count == 1) return result;
            string savedQuality = legacy == null ? null : Get(ReadQueuedProperties(legacy), "quality") ??
                Get(ReadProviderJsonObject(legacy.EngineLink), "quality");
            if (savedQuality == null && IsAdultTimePlaylistJob(legacy))
                savedQuality = legacy.Url.Fragment.Substring(AdultTimeStreamFragment.Length);
            bool knownPlaylist = savedHls && IsAdultTimeDelivery(legacyPlaylist, provider);
            if (legacy == null || savedQuality != null && AdultTimeQuality.IsMatch(savedQuality) || knownPlaylist)
            {
                var offers = await ReadAdultTimeStreams(page, html, cookie, token);
                var usable = offers.Where(item => savedQuality == null || item.Quality == savedQuality)
                    .GroupBy(item => (item.Quality, Playlist: IsPlaylist(item.Address)))
                    .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
                foreach (var offer in usable)
                {
                    bool playlist = IsPlaylist(offer.Address);
                    if (savedHls && !playlist) continue;
                    string kind = playlist ? AdultTimeStreamFragment : AdultTimeFileFragment;
                    var selection = new UriBuilder(page) { Fragment = kind.Substring(1) + offer.Quality }.Uri;
                    string name = FileNames.Safe(title + " - " + offer.Quality);
                    if (playlist)
                    {
                        var referrer = new UriBuilder(page) { Query = "", Fragment = "" }.Uri;
                        var stream = await DiscoverHlsPackage(selection, offer.Address, name, destination, token, referrer);
                        if (stream == null) continue;
                        stream.Account = account;
                        foreach (var item in stream.Files)
                        {
                            item.AdultTimeAccount = account.Name;
                            item.RequiresAccount = true;
                        }
                        if (legacy == null) return stream;
                        if (legacy.Hls?.Variant != null && MatchQueuedHlsVariant(legacy, stream) is { } match)
                            result.Files.Add(match);
                        else if (legacy.Hls == null && knownPlaylist)
                        {
                            var matches = stream.Files.Where(item => item.Hls is { } track &&
                                (retained.SingleOrDefault().Referrer == null || retained[0].Referrer == track.Referrer) &&
                                (track.Variant.Length == 0 ? track.Playlist : track.RenditionPlaylist)?.GetLeftPart(UriPartial.Path) ==
                                    legacyPlaylist.GetLeftPart(UriPartial.Path))
                                .Take(2).ToArray();
                            if (matches.Length == 1)
                            {
                                matches[0].Name = legacy.Name;
                                result.Files.Add(matches[0]);
                            }
                        }
                    }
                    else
                    {
                        var file = new DownloadFile
                        {
                            Name = name + ".mp4", Url = selection, Category = FileCategory.Video,
                            AdultTimeAccount = account.Name, RequiresAccount = true,
                            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0)
                        };
                        if (legacy != null)
                        {
                            if (!string.Equals(file.Name, legacy.Name, StringComparison.OrdinalIgnoreCase)) continue;
                            using var probe = await OpenRepresentationProbe(file, account, token);
                            file.Size = probe.StatusCode switch
                            {
                                HttpStatusCode.PartialContent when probe.Content.Headers.ContentRange is
                                    { Unit: "bytes", From: 0, To: 0 } range => range.Length,
                                HttpStatusCode.OK => probe.Content.Headers.ContentLength,
                                _ => null
                            };
                            if (!MatchesQueuedMetadata(legacy, file, null)) continue;
                        }
                        result.Files.Add(file);
                    }
                    if (legacy == null && result.Files.Count == 1) return result;
                    if (result.Files.Count > 1) return null;
                }
                if (result.Files.Count == 1) return result;
            }
        }
        if (legacy != null || IsAdultTimeMemberAddress(page, provider)) return null;
        var known = new HashSet<Uri>();
        AddPublishedMedia(result, html, page, known);
        result.Files.RemoveAll(file => !IsAdultTimeDelivery(file.Url, provider) || file.Category != FileCategory.Video);
        return result.Files.Count > 0 ? result : null;
    }

    private async Task<DownloadFile> ReadAdultTimeDownload(Uri address, SavedAccount account, string cookie, CancellationToken token)
    {
        using var head = await ReadAdultTimeResponse(address, cookie, token, HttpMethod.Head);
        using var probe = head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented
            ? await ReadAdultTimeResponse(address, cookie, token, HttpMethod.Get, (request, _) =>
            {
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            })
            : null;
        var response = probe ?? head;
        var content = response.Content.Headers;
        if (!response.IsSuccessStatusCode || content.ContentType?.MediaType is ("text/html" or "application/json"))
            return null;
        string name = content.ContentDisposition?.FileNameStar ?? content.ContentDisposition?.FileName?.Trim('"');
        if (string.IsNullOrWhiteSpace(name) && content.ContentType?.MediaType?.StartsWith("video/", StringComparison.Ordinal) != true)
            return null;
        var selection = AdultTimeDownloadPath.Match(address.AbsolutePath);
        var range = content.ContentRange;
        long? size = response.StatusCode == HttpStatusCode.PartialContent
            ? range is { Unit: "bytes", From: 0, To: 0 } ? range.Length : null
            : content.ContentLength;
        return new DownloadFile
        {
            Name = string.IsNullOrWhiteSpace(name) ? (account.Provider == AdultTime ? "Adult Time" : "Blowpass") + " " +
                selection.Groups["id"].Value + " " + selection.Groups["quality"].Value + "p.mp4" : name,
            Url = address, Size = size, Category = FileCategory.Video, AdultTimeAccount = account.Name, RequiresAccount = true,
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
        };
    }

    private async Task<HttpResponseMessage> OpenAdultTimeFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        if (account?.Provider != AdultTimeProvider(file.Url) ||
            !string.Equals(account?.Name, file.AdultTimeAccount, StringComparison.OrdinalIgnoreCase) ||
            AdultTimeCookie(account) is not { } cookie || AdultTimeAddress(file.Url) is not { } address)
            throw new IOException("The saved member download is unavailable.");
        var response = file.Url.Fragment.StartsWith(AdultTimeFileFragment, StringComparison.Ordinal)
            ? await GetFollowing(await RenewAdultTimeStream(file, account, playlist: false, token), token, (request, target) =>
            {
                if (!IsAdultTimeDelivery(target, account.Provider)) throw new InvalidDataException("The stream left its delivery service.");
                if (IsAdultTimeMemberAddress(target, account.Provider)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
                request.Headers.Referrer = new UriBuilder(address) { Query = "", Fragment = "" }.Uri;
                setRange(request, target);
            })
            : AdultTimeOfficialLink(address, address.AbsoluteUri, AdultTimeDownloadPath.Match(address.AbsolutePath).Groups["id"].Value) != null
                ? await ReadAdultTimeResponse(address, cookie, token, HttpMethod.Get, setRange)
                : throw new InvalidDataException("The saved member download link is invalid.");
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/json"))
        {
            using (response) throw new IOException("The member site returned a page instead of the selected file.");
        }
        return RequireSavedDeliverySize(response, file, account.Provider);
    }

    private async Task<DownloadFile> ResolveQueuedAdultTime(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        try
        {
            if (file.FileAccount?.Matches(account) == false ||
                file.AdultTimeAccount is { } saved && !string.Equals(saved, account?.Name, StringComparison.OrdinalIgnoreCase))
                return null;
            bool IsPage(Uri address) => AdultTimeAddress(address) != null;
            var originals = ReadQueuedStreamPages(file, source, IsPage)
                .Concat(ReadQueuedDescriptorPages(file, IsPage)).Select(AdultTimeAddress)
                .GroupBy(address => (AdultTimeProvider(address), AdultTimeDownloadPath.IsMatch(address.AbsolutePath)
                    ? AdultTimeDownloadPath.Match(address.AbsolutePath).Groups["id"].Value
                    : AdultTimePagePath.Match(address.AbsolutePath).Groups["id"].Value)).Take(2).ToArray();
            if (originals.Length != 1) return null;
            var page = originals[0].First();
            var package = await DiscoverAdultTime(page, destination, account, token, file);
            var candidate = package?.Files.SingleOrDefault(item => item.AdultTimeAccount != null);
            if (candidate?.Hls != null)
            {
                candidate.RelativeFolder = file.RelativeFolder;
                candidate.Checksum = ReadQueuedChecksum(file);
                BindFileToAccount(candidate, account);
                return candidate;
            }
            if (candidate != null)
            {
                candidate.RelativeFolder = file.RelativeFolder;
                BindFileToAccount(candidate, account);
            }
            return RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file));
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or
            InvalidDataException or TimeoutException or ArgumentException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
