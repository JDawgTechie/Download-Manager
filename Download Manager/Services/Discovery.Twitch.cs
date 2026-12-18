using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Twitch = "twitch.tv";
    private static readonly Uri TwitchWeb = new("https://www.twitch.tv/");
    private static readonly Uri TwitchClips = new("https://clips.twitch.tv/");
    private static readonly Uri TwitchApi = new("https://api.twitch.tv/");
    private static readonly Uri TwitchValidate = new("https://id.twitch.tv/oauth2/validate");
    private static readonly Regex TwitchClipPath = Route(@"/(?:[a-z0-9_]+/clip/)?(?<value>[a-z0-9_-]{1,128})");
    private static readonly Regex TwitchChannelClip = Route(@"/[a-z0-9_]+/clip/(?<value>[a-z0-9_-]{1,128})");
    private static readonly Regex TwitchVideoPath = Route(@"/(?:videos/|[a-z0-9_]+/(?:v|b|c|video)/)(?<value>[0-9]{1,20})");
    private static readonly Regex TwitchChannelVideos = Route(@"/(?<value>[a-z0-9_]{1,25})/videos");
    private static readonly Regex TwitchClipId = new(@"\A[a-z0-9_-]{1,128}\z", RegexOptions.IgnoreCase);
    private static readonly Regex TwitchNumericId = new(@"\A[0-9]{1,20}\z");
    private static readonly Regex TwitchOrientation = new(@"\A#(?<value>portrait|landscape)\z");
    private sealed record TwitchAccess(string Token, string Client, string User);

    private static string TwitchClipSlug(Uri source)
    {
        if (!IsPostVideoAddress(source, Twitch)) return "";
        if (source.Host != TwitchClips.Host) return FilePageValue(TwitchChannelClip, source.AbsolutePath);
        if (source.AbsolutePath.TrimEnd('/') != "/embed") return FilePageValue(TwitchClipPath, source.AbsolutePath);
        string clip = HttpUtility.ParseQueryString(source.Query)["clip"] ?? "";
        return TwitchClipId.IsMatch(clip) ? clip : "";
    }

    private static string TwitchVodId(Uri source)
    {
        if (!IsPostVideoAddress(source, Twitch) && !IsPostVideoAddress(source, "twitchtv.com")) return "";
        if (source.AbsolutePath.TrimEnd('/') != "/archive/archive_popout") return FilePageValue(TwitchVideoPath, source.AbsolutePath);
        string id = HttpUtility.ParseQueryString(source.Query)["id"] ?? "";
        return TwitchNumericId.IsMatch(id) ? id : "";
    }

    internal static bool IsTwitchSource(Uri source) => TwitchClipSlug(source).Length > 0 || TwitchVodId(source).Length > 0 ||
        (IsPostVideoAddress(source, Twitch) || IsPostVideoAddress(source, "twitchtv.com")) &&
        TwitchChannelVideos.IsMatch(source.AbsolutePath);

    private static bool IsTwitchMedia(Uri source) => IsPublishedFileDelivery(source) &&
        (IsHost(source, Twitch) || IsHost(source, "ttvnw.net") || IsHost(source, "twitchcdn.net") || IsHost(source, "jtvnw.net"));

    private async Task<TwitchAccess> ReadTwitchAccess(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Twitch }) return null;
        string value = account.Secret().Trim();
        foreach (string prefix in new[] { "oauth:", "OAuth ", "Bearer " })
        {
            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            value = value.Substring(prefix.Length).Trim();
            break;
        }
        if (!Regex.IsMatch(value, @"\A[a-zA-Z0-9_-]{12,512}\z"))
            throw new IOException("Enter an authorized Twitch user access token.");
        using var request = new HttpRequestMessage(HttpMethod.Get, TwitchValidate);
        request.Headers.Authorization = new AuthenticationHeaderValue("OAuth", value);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new IOException("Twitch did not accept the authorized access token.");
        var data = Parse(await ReadText(response.Content, token));
        string client = Get(data, "client_id");
        string user = Get(data, "user_id");
        if (string.IsNullOrWhiteSpace(client) || !TwitchNumericId.IsMatch(user ?? ""))
            throw new IOException("Twitch did not return a valid user identity.");
        return new TwitchAccess(value, client, user);
    }

    private async Task CheckTwitch(SavedAccount account, CancellationToken token)
    {
        if (await ReadTwitchAccess(account, token) == null) throw new IOException("Select an enabled Twitch account.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Dictionary<string, object>> ReadTwitchApi(string path, TwitchAccess access, CancellationToken token)
    {
        var address = new Uri(TwitchApi, path);
        if (!IsTakefileOrigin(TwitchApi, address)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.Token);
        request.Headers.TryAddWithoutValidation("Client-Id", access.Client);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<(Uri Media, string Title)> ReadPublicTwitchMedia(Uri address, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(address, Twitch, token);
        if (html == null || !IsTwitchSource(page) || ShareChallenge.IsMatch(html)) return default;
        var media = SMediaCandidates(page, html, false, false).OrderByDescending(option => option.Height)
            .Select(option => option.Address).FirstOrDefault(IsTwitchMedia);
        return (media, EGalleryTitle(page, html));
    }

    private async Task<(Dictionary<string, object> Clip, Dictionary<string, object> Downloads)> ReadAuthorizedTwitchClip(
        string slug, TwitchAccess access, CancellationToken token)
    {
        string clip = Uri.EscapeDataString(slug);
        var data = await ReadTwitchApi("helix/clips?id=" + clip, access, token);
        var info = ArdObjects(data, "data").FirstOrDefault(row => string.Equals(Get(row, "id"), slug, StringComparison.Ordinal));
        string broadcaster = Get(info, "broadcaster_id") ?? "";
        if (!TwitchNumericId.IsMatch(broadcaster)) return (info, null);
        var results = await ReadTwitchApi($"helix/clips/downloads?broadcaster_id={broadcaster}&editor_id={access.User}&clip_id={clip}", access, token);
        return (info, ArdObjects(results, "data").FirstOrDefault(row => string.Equals(Get(row, "clip_id"), slug, StringComparison.Ordinal)));
    }

    private async Task<IReadOnlyList<Package>> DiscoverTwitch(Uri source, string destination, SavedAccount account,
        bool expand, CancellationToken token)
    {
        if (!IsTwitchSource(source) || account != null && account.Provider != Twitch) return null;
        string slug = TwitchClipSlug(source);
        string vod = TwitchVodId(source);
        if (slug.Length > 0)
        {
            var page = new Uri(TwitchClips, slug);
            if (account != null)
            {
                var access = await ReadTwitchAccess(account, token);
                if (access == null) return null;
                var (clip, downloads) = await ReadAuthorizedTwitchClip(slug, access, token);
                var package = new Package { Source = page, Destination = destination, Account = account, Name = FileNames.Safe(Get(clip, "title") ?? slug) };
                var seen = new HashSet<Uri>();
                foreach (string orientation in new[] { "landscape", "portrait" })
                {
                    var delivery = ReadMediaLink(page, Get(downloads, orientation + "_download_url"));
                    if (!IsTwitchMedia(delivery) || !seen.Add(delivery)) continue;
                    string suffix = orientation == "portrait" ? " - portrait" : "";
                    AddEGalleryFile(package, new UriBuilder(page) { Fragment = orientation }.Uri, package.Name + suffix + ".mp4");
                    BindFileToAccount(package.Files.Last(), account);
                }
                if (package.Files.Count > 0) return new[] { package };
            }

            return await DiscoverPublicTwitchVideo(page, destination, token) is { } publicClip ? new[] { publicClip } : null;
        }
        if (vod.Length > 0)
            return await DiscoverPublicTwitchVideo(new Uri(TwitchWeb, "videos/" + vod), destination, token) is { } video ? new[] { video } : null;
        string channel = FilePageValue(TwitchChannelVideos, source.AbsolutePath);
        if (!expand || account == null || channel.Length == 0) return null;
        var authorization = await ReadTwitchAccess(account, token);
        if (authorization == null) return null;
        var users = await ReadTwitchApi("helix/users?login=" + Uri.EscapeDataString(channel), authorization, token);
        string user = Get(ArdObjects(users, "data").FirstOrDefault(), "id") ?? "";
        if (!TwitchNumericId.IsMatch(user)) return null;
        var packages = new List<Package>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string cursor = "";
        while (visited.Add(cursor))
        {
            var listing = await ReadTwitchApi("helix/videos?first=100&user_id=" + user +
                (cursor.Length == 0 ? "" : "&after=" + Uri.EscapeDataString(cursor)), authorization, token);
            foreach (var row in ArdObjects(listing, "data"))
            {
                string id = Get(row, "id") ?? "";
                if (TwitchNumericId.IsMatch(id) && await DiscoverPublicTwitchVideo(new Uri(TwitchWeb, "videos/" + id), destination, token) is { } media)
                    packages.Add(media);
            }
            cursor = Get(Map(listing, "pagination"), "cursor") ?? "";
            if (cursor.Length == 0) break;
        }
        return packages.Count > 0 ? packages : null;
    }

    private async Task<Package> DiscoverPublicTwitchVideo(Uri page, string destination, CancellationToken token)
    {
        var (media, title) = await ReadPublicTwitchMedia(page, token);
        if (media == null) return null;
        if (IsPlaylist(media)) return await DiscoverHlsPackage(page, media, title, destination, token, page);
        var package = new Package { Source = page, Destination = destination, Name = title };
        AddEGalleryFile(package, page, title + ".mp4");
        return package;
    }

    private async Task<HttpResponseMessage> OpenTwitchVideo(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var page = JPublicAddress(file.Url);
        string orientation = FilePageValue(TwitchOrientation, file.Url.Fragment);
        Uri delivery;
        if (orientation.Length > 0)
        {
            var access = await ReadTwitchAccess(account, token);
            if (access == null) throw new IOException("Select the Twitch account authorized to download this clip.");
            var (_, downloads) = await ReadAuthorizedTwitchClip(TwitchClipSlug(page), access, token);
            delivery = ReadMediaLink(page, Get(downloads, orientation + "_download_url"));
        }
        else (delivery, _) = await ReadPublicTwitchMedia(page, token);
        if (!IsTwitchMedia(delivery) || IsPlaylist(delivery)) throw new IOException("Twitch did not renew this video download.");
        return await OpenKFileDelivery(file, delivery, range, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedTwitch(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        var data = ReadQueuedProperties(file);
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        if (string.IsNullOrWhiteSpace(file.Name) || IsArchiveFlagSet(Get(data, "grabChatHistory") ?? Get(descriptor, "grabChatHistory")) ||
            file.FileAccount?.Matches(account) == false || file.RequiresAccount && account is not { Enabled: true, Provider: Twitch })
            return null;
        var direct = ReadMediaLink(TwitchWeb, Get(data, "plain_directlink") ?? Get(descriptor, "plain_directlink"));
        var playlist = ReadMediaLink(TwitchWeb, Get(data, "m3u") ?? Get(descriptor, "m3u"));
        bool IsPost(Uri address) => TwitchVodId(address).Length > 0 || TwitchClipSlug(address).Length > 0;
        var pages = ReadQueuedStreamPages(file, source, IsPost).Concat(ReadQueuedDescriptorPages(file, IsPost)).ToArray();
        var identities = pages.Select(page => TwitchVodId(page) is { Length: > 0 } vod ? "video/" + vod : "clip/" + TwitchClipSlug(page))
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (identities.Length == 1)
        {
            var packages = await DiscoverTwitch(pages[0], destination, file.RequiresAccount ? account : null, false, token);
            var current = packages?.SingleOrDefault();
            if (current != null && (file.Hls != null || IsPlaylist(playlist)))
            {
                var variant = MatchQueuedHlsVariant(file, current);
                if (variant != null) return variant;
            }
            else if (current != null && !file.HasSegmentedMedia && file.Size is > 0 && !file.HasEstimatedSize)
            {
                var matches = current.Files.Where(candidate => !candidate.HasSegmentedMedia &&
                    candidate.RequiresAccount == file.RequiresAccount &&
                    string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) &&
                    (pages[0].Fragment.Length == 0 || pages[0].Fragment == candidate.Url.Fragment)).Take(2).ToArray();
                if (matches.Length == 1)
                {
                    var recovered = await ProbeQueuedFile(file, matches[0],
                        (item, range, cancel) => OpenTwitchVideo(item, account, range, cancel), token,
                        IsTwitchMedia(direct) ? direct : null);
                    if (recovered != null) return recovered;
                }
            }
        }
        if (file.RequiresAccount) return null;
        if (identities.Length > 1) return null;
        if (!file.HasSegmentedMedia && !IsPlaylist(playlist) && IsTwitchMedia(direct) && !IsPlaylist(direct))
        {
            var replacement = new DownloadFile
            {
                Url = direct, Name = file.Name, Category = file.Category, Size = file.Size,
                HasEstimatedSize = file.HasEstimatedSize, Checksum = QueuedChecksum(file, data), RelativeFolder = file.RelativeFolder
            };
            return file.Size is not > 0 || file.HasEstimatedSize ? replacement :
                await ProbeQueuedFile(file, replacement, (candidate, range, cancel) =>
                    OpenKFileDelivery(candidate, candidate.Url, range, cancel, TwitchWeb), token, direct);
        }

        if (!IsTwitchMedia(playlist) || !IsPlaylist(playlist)) return null;
        try
        {
            var master = await ReadHlsManifest(playlist, token, TwitchWeb);
            var variants = ReadHlsVariants(master).ToList();
            long? bandwidth = Number(data, "hlsBandwidth") ?? Number(descriptor, "hlsBandwidth");
            var matches = variants.Where(variant => file.Hls is { } known ? variant.Id == known.Variant : variant.Bandwidth == bandwidth)
                .Take(2).ToArray();
            var selected = matches.Length == 1 ? matches[0] :
                file.Hls == null && bandwidth == null && variants.Count == 1 ? variants[0] : null;
            if (selected == null || await ReadHlsSequence(master, selected, token) == null) return null;
            return new DownloadFile
            {
                Url = playlist, Name = file.Name, Category = file.Category, Size = file.Size,
                Checksum = QueuedChecksum(file, data),
                RelativeFolder = file.RelativeFolder,
                Hls = new HlsFile(playlist, selected.Id) { Referrer = TwitchWeb }
            };
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }
}
