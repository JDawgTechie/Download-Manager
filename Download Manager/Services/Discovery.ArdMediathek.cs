using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string ArdMediathek = "ardmediathek.de";
    private static readonly Uri ArdMediathekApi = new("https://api.ardmediathek.de/");
    private static readonly Uri ArdSessionEndpoint = new("https://sso.ardmediathek.de/sso/token");
    private static readonly Regex ArdShortPath = new(@"\A/[a-z0-9_-]{1,100}/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ArdItemId = new(@"\A[a-zA-Z0-9_=-]{12,250}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ArdCollectionPath = new(@"\A/(?:sendung|sammlung)/[^/]+/(?<id>[a-zA-Z0-9_=-]{12,250})/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ArdEmbeddedMedia = new(@"<(?:iframe|a|audio|source)\b(?<attrs>[^>]*)>",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ArdEmbeddedCrid = new(
        """\bdata-cridid\s*=\s*["'](?<id>crid://[^"'<>\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ArdCrid = new(
        @"\Acrid://[a-z0-9.-]{1,80}/[a-z0-9_./:-]{1,100}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));
    private static readonly Regex ArdLegacyPlayer = new(
        @"\A/(?:ard/)?player/(?<id>[a-zA-Z0-9_=-]{12,250})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex ArdAudioId = new(
        @"(?<id>[0-9]+)(?:\.?[a-z]+)?\.mp3\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static Uri ArdVideoPage(Uri address)
    {
        if (!IsPostVideoAddress(address, ArdMediathek)) return null;
        string id = address.Segments.Last().Trim('/');
        if (address.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase) && ArdItemId.IsMatch(id))
            return new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var player = ArdLegacyPlayer.Match(address.AbsolutePath);
        if (!player.Success || MegaPublicLink.Decode(player.Groups["id"].Value) is not { Length: > 0 } decoded) return null;
        return ArdCridPage(Encoding.UTF8.GetString(decoded));
    }

    private static Uri ArdCridPage(string id)
    {
        if (!ArdCrid.IsMatch(id)) return null;
        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(id)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return ArdItemId.IsMatch(encoded) ? new Uri("https://www.ardmediathek.de/ard/player/" + encoded) : null;
    }

    private static Dictionary<string, object>[] ArdObjects(Dictionary<string, object> data, string name) =>
        data != null && data.TryGetValue(name, out var value) && value is IList records
            ? records.OfType<Dictionary<string, object>>().ToArray() : Array.Empty<Dictionary<string, object>>();

    private static bool ArdFlag(Dictionary<string, object> data, string field) =>
        string.Equals(Get(data, field), "true", StringComparison.OrdinalIgnoreCase);

    private async Task CheckArdMediathekAccount(SavedAccount account, CancellationToken token)
    {
        var session = await ReadArdMediathekAccount(account, token);
        account.EngineStatus = session.AgeRating is 16 or 18 ? "Age-verified account" : "Signed in";
    }

    private async Task<(string Token, string UserId, long? AgeRating)> ReadArdMediathekAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: ArdMediathek })
            throw new IOException("Select an enabled ARD Mediathek account.");

        string cookie = ReadSiteCookieHeader(account.Secret(), ArdMediathek, ArdSessionEndpoint.Host);
        if (cookie == null || !Regex.IsMatch(cookie, @"(?:^|;\s*)ams=[^;]+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            throw new IOException("Enter an active ARD browser session from sso.ardmediathek.de.");
        using var request = new HttpRequestMessage(HttpMethod.Get, ArdSessionEndpoint);
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new IOException("ARD Mediathek did not accept the saved browser session.");

        Dictionary<string, object> claims = null;
        string idToken;
        try
        {
            idToken = Get(Parse(await ReadText(response.Content, token)), "idToken");
            var parts = idToken?.Split('.');
            if (parts?.Length == 3 && parts[1].Length <= 16384 && MegaPublicLink.Decode(parts[1]) is { Length: > 0 } payload)
                claims = Parse(Encoding.UTF8.GetString(payload));
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException)
        {
            throw new IOException("ARD Mediathek returned an invalid browser session.", error);
        }
        string userId = Get(claims, "user_id");
        if (string.IsNullOrWhiteSpace(userId) || userId.Length > 256 ||
            idToken is not { Length: > 0 and <= 24000 } || !HttpToken68.IsMatch(idToken))
            throw new IOException("ARD Mediathek did not confirm the saved account.");
        return (idToken, userId, Number(claims, "age_rating"));
    }

    private async Task<Package> DiscoverSwrEmbed(Uri source, string destination, CancellationToken token)
    {
        string domain = IsPostVideoAddress(source, "swr.de") ? "swr.de" :
            IsPostVideoAddress(source, "swrfernsehen.de") ? "swrfernsehen.de" : null;
        if (domain == null || !source.AbsolutePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, domain, token);
        if (html == null) return null;
        string title = FileNames.Safe(WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim());
        var package = new Package { Source = page, Destination = destination, Name = title };
        var seen = new HashSet<Uri>();
        var episodeIds = new HashSet<string>(StringComparer.Ordinal);
        var audioIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match tag in ArdEmbeddedMedia.Matches(html))
        {
            string attributes = tag.Groups["attrs"].Value;
            string reference = ReadHtmlAttribute(attributes, "src");
            if (reference.Length == 0) reference = ReadHtmlAttribute(attributes, "data-src");
            if (reference.Length == 0) reference = ReadHtmlAttribute(attributes, "href");
            if (!Uri.TryCreate(page, WebUtility.HtmlDecode(reference), out var media) ||
                media is not { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } || !seen.Add(media)) continue;
            if (ArdVideoPage(media) != null || IsArdShortLink(media))
            {
                if (await DiscoverArdMediathek(media, destination, token) is { } video &&
                    episodeIds.Add(video.Source.Segments.Last().Trim('/'))) package.Files.AddRange(video.Files);
            }
            else if ((IsHost(media, "swr.de") || IsHost(media, "ard-mcdn.de")) &&
                media.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
            {
                string name = FileNames.Safe(Uri.UnescapeDataString(media.Segments.Last()));
                package.Files.Add(new DownloadFile { Url = media, Name = name, Category = FileCategory.Audio });
                string audioId = ArdAudioId.Match(media.AbsolutePath).Groups["id"].Value;
                if (audioId.Length > 0) audioIds.Add(audioId);
            }
        }
        foreach (Match match in ArdEmbeddedCrid.Matches(html))
        {
            string id = WebUtility.HtmlDecode(match.Groups["id"].Value);
            int separator = id.LastIndexOf('/');
            if (separator < 0 || audioIds.Contains(id.Substring(separator + 1)) || ArdCridPage(id) is not { } player ||
                !episodeIds.Add(player.Segments.Last())) continue;
            if (await DiscoverArdMediathek(player, destination, token) is { } video) package.Files.AddRange(video.Files);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static bool IsArdShortLink(Uri source) =>
        IsPostVideoAddress(source, "ard.de") && ArdShortPath.IsMatch(source.AbsolutePath);

    private static string ArdCollectionId(Uri source) =>
        IsPostVideoAddress(source, ArdMediathek) ? ArdCollectionPath.Match(source.AbsolutePath).Groups["id"].Value : "";

    private async Task<Uri> ResolveArdPage(Uri source, CancellationToken token)
    {
        if (!IsArdShortLink(source)) return source;
        var shortLink = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var redirect = await GetFollowing(shortLink, token, (_, address) =>
        {
            if (address.Scheme != "https" || !(IsPostVideoAddress(address, "ard.de") ||
                IsPostVideoAddress(address, ArdMediathek)))
                throw new InvalidDataException("The ARD link redirected outside its media service.");
        });
        return redirect.IsSuccessStatusCode ? redirect.RequestMessage.RequestUri : source;
    }

    private async Task<IReadOnlyList<Package>> DiscoverArdPackages(Uri source, string destination, SavedAccount account,
        bool expand, CancellationToken token)
    {
        var address = await ResolveArdPage(source, token);
        if (IsArdShortLink(address)) return null;
        string collection = ArdCollectionId(address);
        if (!expand || collection.Length == 0)
            return await DiscoverArdMediathek(address, destination, token, account) is { } video ? new[] { video } : null;

        address = new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var response = await GetFollowing(address, token, (_, target) =>
        {
            if (target.Scheme != "https" || ArdCollectionId(target) != collection)
                throw new InvalidDataException("ARD Mediathek redirected outside the selected collection.");
        });
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return null;
        var page = response.RequestMessage.RequestUri;
        string html = await ReadText(response.Content, token);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var packages = new List<Package>();
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (!Uri.TryCreate(page, href, out var link) || ArdVideoPage(link) is not { } episode ||
                !ids.Add(episode.Segments.Last().Trim('/'))) continue;
            if (await DiscoverArdMediathek(episode, destination, token, account) is { } package)
                packages.Add(package);
        }
        return packages.Count == 0 ? null : packages;
    }

    private async Task<Package> DiscoverArdMediathek(Uri source, string destination, CancellationToken token, SavedAccount account = null)
    {
        var page = ArdVideoPage(await ResolveArdPage(source, token));
        if (page == null) return null;

        var playlists = new List<Uri>();
        var package = await ReadArdMediathekItems(page, destination, account, token, playlists);
        if (package == null) return null;
        bool webVttAvailable = package.Files.Any(file => file.Category == FileCategory.Subtitles && file.Name.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase));
        if (webVttAvailable) package.Files.RemoveAll(file => file.Category == FileCategory.Subtitles && file.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
        foreach (var file in package.Files)
        {
            if (file.Category == FileCategory.Subtitles && file.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            {
                file.ConvertArdSubtitle = true;
                file.Name = Path.ChangeExtension(file.Name, ".srt");
            }
            BindArdMediaFile(file, page, account);
        }

        foreach (var playlist in playlists)
        {
            try
            {
                var streams = await DiscoverHlsPackage(page, playlist, package.Name, destination, token, page);
                if (streams == null) continue;
                foreach (var file in streams.Files)
                {
                    BindArdMediaFile(file, page, account);
                    package.Files.Add(file);
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or InvalidDataException or HttpRequestException or TimeoutException)
            {
                continue;
            }
        }
        return package.Files.Any(file => file.Category == FileCategory.Video) ? package : null;
    }

    private async Task<Package> ReadArdMediathekItems(Uri page, string destination, SavedAccount account,
        CancellationToken token, List<Uri> playlists = null)
    {
        string id = page.Segments.Last().Trim('/');
        string path = "page-gateway/pages/ard/item/" + id + "?embedded=false&mcV6=true";
        var session = account == null ? default : await ReadArdMediathekAccount(account, token);
        if (account != null) path += "&userId=" + Uri.EscapeDataString(session.UserId);
        var endpoint = new Uri(ArdMediathekApi, path);
        using var response = await GetFollowing(endpoint, token, (request, address) =>
        {
            if (!IsPostVideoAddress(address, ArdMediathek) || address.Scheme != "https" || address.Host != ArdMediathekApi.Host ||
                (account != null && address != endpoint))
                throw new InvalidDataException("The ARD metadata redirected outside its API.");
            if (account != null) request.Headers.TryAddWithoutValidation("x-authorization", "Bearer " + session.Token);
        });
        if (!response.IsSuccessStatusCode) return null;
        var data = Parse(await ReadText(response.Content, token));
        var video = ArdObjects(data, "widgets").FirstOrDefault(widget => Map(widget, "mediaCollection") != null);
        if (video == null || ArdFlag(video, "blockedByFsk") || ArdFlag(video, "geoblocked") ||
            Get(video, "type") == "player_live") return null;
        var media = Map(Map(video, "mediaCollection"), "embedded");
        string title = FileNames.Safe(Get(video, "title") ?? Get(Map(video, "show"), "title") ?? "ARD Mediathek");
        var package = new Package { Source = page, Destination = destination, Name = title, Account = account };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var publishingStreams = ArdObjects(media, "streams").SelectMany(stream => ArdObjects(stream, "media"));
        foreach (var variant in publishingStreams)
        {
            if (ArdFlag(variant, "drm") || !TryArdDelivery(variant, out var address)) continue;
            if (playlists != null && IsPlaylist(address))
            {
                if (seen.Add(address.GetLeftPart(UriPartial.Path))) playlists.Add(address);
                continue;
            }
            string height = Get(variant, "maxVResolutionPx");
            string suffix = height == null ? "" : $" [{height}p]";
            if (Get(variant, "mimeType") == "video/mp4" && address.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
                seen.Add(account == null ? address.AbsoluteUri : address.GetLeftPart(UriPartial.Path)))
                package.Files.Add(new DownloadFile { Url = address, Name = FileNames.Safe(title + suffix) + ".mp4", Category = FileCategory.Video });
        }
        if (package.Files.Count == 0 && !(playlists?.Count > 0)) return null;
        foreach (var subtitle in ArdObjects(media, "subtitles").SelectMany(stream => ArdObjects(stream, "sources")))
        {
            string extension = Get(subtitle, "kind") switch { "webvtt" => ".vtt", "ebutt" or "ttml" => ".xml", _ => null };
            if (extension != null && TryArdDelivery(subtitle, out var address) &&
                seen.Add(account == null ? address.AbsoluteUri : address.GetLeftPart(UriPartial.Path)))
                package.Files.Add(new DownloadFile { Url = address, Name = title + extension, Category = FileCategory.Subtitles });
        }
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedArdMediathek(DownloadFile file, Uri source, SavedAccount account, CancellationToken token)
    {
        bool IsPage(Uri address) => ArdVideoPage(address) != null;
        var pages = ReadQueuedStreamPages(file, source, IsPage).Concat(ReadQueuedDescriptorPages(file, IsPage))
            .Select(ArdVideoPage).GroupBy(address => address.Segments.Last().Trim('/'), StringComparer.Ordinal).Take(2).ToArray();
        var page = pages.Length == 1 ? pages[0].First() : null;
        if (page == null || (file.RequiresAccount && account == null) ||
            (account != null && account is not { Enabled: true, Provider: ArdMediathek })) return null;

        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        bool convertSubtitle = ArdFlag(properties, "convert_xml_subtitle") ||
            string.Equals(Get(properties, "streamingType"), "subtitle", StringComparison.OrdinalIgnoreCase);
        var legacy = ArdLegacyDelivery(Get(descriptor, "URL") ?? Get(descriptor, "url"));
        var saved = ArdLegacyDelivery(file.Url?.OriginalString);
        if (legacy == null) return null;
        string asset = ArdMediaIdentity(legacy);
        if (saved != null && ArdMediaIdentity(saved) != asset) return null;
        if (IsPlaylist(legacy))
            return convertSubtitle ? null : await ResolveQueuedArdPlaylist(file, page, asset, account, token);

        var package = await ReadArdMediathekItems(page, null, account, token);
        var matches = package?.Files.Where(candidate => ArdMediaIdentity(candidate.Url) == asset).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var selected = matches[0];
        if (convertSubtitle && (selected.Category != FileCategory.Subtitles || !selected.Name.EndsWith(".xml", StringComparison.Ordinal)))
            return null;
        selected.ConvertArdSubtitle = convertSubtitle;
        if (!file.HasEstimatedSize && file.Size is long expected && expected >= 0)
        {
            using var response = await GetFollowing(selected.Url, token, (request, address) =>
            {
                if (!IsArdDelivery(address)) throw new InvalidDataException("The ARD file redirected outside its delivery servers.");
                request.Headers.Referrer = page;
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, HttpMethod.Head);
            if (!response.IsSuccessStatusCode || response.Content?.Headers.ContentLength != expected) return null;
            selected.Size = expected;
        }
        selected.Checksum = QueuedChecksum(file, properties);
        selected.Name = file.Name;
        selected.RelativeFolder = file.RelativeFolder;
        BindArdMediaFile(selected, page, account);
        return selected;
    }

    private async Task<DownloadFile> ResolveQueuedArdPlaylist(DownloadFile file, Uri page, string identity,
        SavedAccount account, CancellationToken token)
    {
        var playlists = new List<Uri>();
        await ReadArdMediathekItems(page, null, account, token, playlists);
        DownloadFile selected = null;
        foreach (var playlist in playlists)
        {
            var master = await ReadHlsManifest(playlist, token, page);
            var variants = ReadHlsVariants(master).ToArray();
            bool exactPlaylist = ArdMediaIdentity(playlist) == identity;
            var matches = variants.Where(variant => ArdMediaIdentity(variant.Playlist) == identity ||
                exactPlaylist && variants.Length == 1).Take(2).ToArray();
            if (matches.Length == 0) continue;
            if (matches.Length != 1 || selected != null) return null;
            var variant = matches[0];
            var sequence = await ReadHlsSequence(master, variant, token);
            if (sequence == null || sequence.TransportStream && !await ProbeTransportStream(sequence.Parts[0], token))
                continue;
            selected = new DownloadFile
            {
                Name = file.Name, Url = page, Category = FileCategory.Video, Checksum = ReadQueuedChecksum(file),
                Hls = new HlsFile(playlist, variant.Id) { Referrer = page }
            };
            BindArdMediaFile(selected, page, account);
        }
        return selected;
    }

    private static Uri ArdLegacyDelivery(string value)
    {
        const string legacyScheme = "ardmediathek.dedecrypted://";
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.StartsWith(legacyScheme, StringComparison.OrdinalIgnoreCase))
            value = "https://" + value.Substring(legacyScheme.Length);
        if (!Uri.TryCreate(value, UriKind.Absolute, out var address) || !IsArdDelivery(address)) return null;
        return FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp4" or ".m3u8" or ".vtt" or ".xml" or ".ttml" ? address : null;
    }

    private static void BindArdMediaFile(DownloadFile file, Uri page, SavedAccount account)
    {
        file.FFilePage = new PublishedFilePage(ArdMediathek, page, account?.Name, null);
        file.RequiresAccount = account != null;
        file.Url = new UriBuilder(page) { Fragment = ArdMediaIdentity(file.Hls?.Playlist ?? file.Url) }.Uri;
        if (file.Hls != null)
            file.Hls = file.Hls with { Playlist = new Uri(file.Hls.Playlist.GetLeftPart(UriPartial.Path)) };
    }

    private static Uri RequireArdMediaPage(PublishedFilePage saved, SavedAccount account)
    {
        if (ArdVideoPage(saved.Page) is not { } page)
            throw new IOException("The saved ARD Mediathek page is unavailable.");
        if (saved.AccountName != null && (account is not { Enabled: true, Provider: ArdMediathek } ||
            !string.Equals(account.Name, saved.AccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved ARD Mediathek account to continue this download.");
        return page;
    }

    private async Task<Uri> RenewArdPlaylist(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var saved = file.FFilePage;
        var page = RequireArdMediaPage(saved, account);
        var playlists = new List<Uri>();
        await ReadArdMediathekItems(page, null, saved.AccountName == null ? null : account, token, playlists);
        return playlists.SingleOrDefault(address => "#" + ArdMediaIdentity(address) == file.Url.Fragment) ??
            throw new IOException("ARD Mediathek did not renew the selected playlist.");
    }

    private async Task<HttpResponseMessage> OpenArdMediathekFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var saved = file.FFilePage;
        var page = RequireArdMediaPage(saved, account);
        var package = await ReadArdMediathekItems(page, null, saved.AccountName == null ? null : account, token);
        var matches = package?.Files.Where(candidate => "#" + ArdMediaIdentity(candidate.Url) == file.Url.Fragment)
            .Take(2).ToArray();
        if (matches?.Length != 1) throw new IOException("ARD Mediathek did not offer the saved media file.");
        return await OpenAdditionalUFile(file, page, matches[0].Url, IsArdDelivery, range, token);
    }

    private static string ArdMediaIdentity(Uri address)
    {
        using var sha = SHA256.Create();
        return "ard-file-" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(address.GetLeftPart(UriPartial.Path)))).Replace("-", "");
    }

    private static bool TryArdDelivery(Dictionary<string, object> entry, out Uri address) =>
        Uri.TryCreate(Get(entry, "url"), UriKind.Absolute, out address) && IsArdDelivery(address);

    private static bool IsArdDelivery(Uri address) =>
        address is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        (IsHost(address, "ard-mcdn.de") || IsHost(address, ArdMediathek) || address.Host is
            "cdn-storage.br.de" or "wdrmedien-a.akamaihd.net" or "mediandr-a.akamaihd.net");
}
