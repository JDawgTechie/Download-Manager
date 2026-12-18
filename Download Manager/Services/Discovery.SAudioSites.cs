using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string SoundCloud = "soundcloud.com";
    private const string SoundClick = "soundclick.com";
    private const string SoundGasm = "soundgasm.net";
    private const string SoundSnap = "soundsnap.com";
    private static readonly Uri SoundCloudApi = new("https://api.soundcloud.com/");
    private static readonly Uri SoundClickWeb = new("https://www.soundclick.com/");
    private static readonly Uri SoundSnapWeb = new("https://www.soundsnap.com/");
    private static readonly Regex SoundCloudTrack = Route(@"/tracks/(?<value>(?:soundcloud:tracks:)?[0-9]+)");
    private static readonly Regex SoundCloudPlaylist = Route(@"/playlists/(?<value>(?:soundcloud:playlists:)?[0-9]+)");
    private static readonly Regex SoundCloudId = new(@"\A(?:soundcloud:(?:tracks|playlists|users):)?[0-9]{1,24}\z");
    private static readonly Regex SoundCloudSecret = new(@"\A[a-zA-Z0-9_-]{1,120}\z");
    private static readonly Regex SoundCloudPage = Route(@"/(?!login|signup|terms|search|settings|upload|discover|stream|dashboard)(?:[a-z0-9_-]+)(?:/[a-z0-9_-]+){0,4}");
    private static readonly Regex SoundClickSongPath = Route(@"/(?:bands/page_songInfo|html5/v4/player|music/songInfo|utils_download/download_song)\.cfm");
    private static readonly Regex SoundClickSongIds = new("""(?:data-songid\s*=\s*["']|[?&](?:amp;)?songid=)(?<value>[0-9]{1,18})""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SoundClickTitle = new("""\bid=["']sclkArtist_songInfo_title["'][^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex SoundGasmTrack = Route(@"/u/(?<creator>[^/]+)/[^/]+");
    private static readonly Regex SoundGasmAsset = new("""(?<value>https?://media\.soundgasm\.net/sounds/[a-f0-9]+\.(?:ogg|m4a|mp3)(?:\?[^"'<> ]+)?)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SoundGasmTitle = new("""\bclass=["']title["'][^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex SoundSnapNode = Route(@"/node/(?<value>[0-9]+)");
    private static readonly Regex SoundSnapNodeIds = new("""(?:\bnode[-/]|["']nid["']\s*:\s*["']?)(?<value>[0-9]{1,18})""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsSoundCloudSource(Uri source) => IsPostVideoAddress(source, SoundCloud) &&
        (source.Host == SoundCloudApi.Host ? SoundCloudTrack.IsMatch(source.AbsolutePath) || SoundCloudPlaylist.IsMatch(source.AbsolutePath) :
            source.Host is "soundcloud.com" or "www.soundcloud.com" or "m.soundcloud.com" && SoundCloudPage.IsMatch(source.AbsolutePath));

    internal static bool IsSoundCloudShort(Uri source) => IsPostVideoAddress(source, "snd.sc") ||
        IsPostVideoAddress(source, "on.soundcloud.com") || IsPostVideoAddress(source, "soundcloud.app.goo.gl");

    private async Task<string> SoundCloudToken(SavedAccount account, CancellationToken token)
    {
        string value = account is { Enabled: true, Provider: SoundCloud } ? account.Secret()?.Trim() : null;
        if (value?.StartsWith("OAuth ", StringComparison.OrdinalIgnoreCase) == true && value.Contains("|"))
            return await CloudShareToken(account, token);
        if (value?.StartsWith("OAuth ", StringComparison.OrdinalIgnoreCase) == true) value = value.Substring(6).Trim();
        if (value?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true) value = value.Substring(7).Trim();
        if (value?.StartsWith("{", StringComparison.Ordinal) == true) value = Get(ReadProviderJsonObject(value), "access_token");
        if (!ValidPortalToken(value)) throw new IOException("Enter an authorized SoundCloud access token.");
        return value;
    }

    private async Task<HttpResponseMessage> SendSoundCloudApi(Uri address, SavedAccount account, CancellationToken token)
    {
        if (!IsTakefileOrigin(SoundCloudApi, address))
            throw new InvalidDataException("SoundCloud redirected outside the account API.");
        string accessToken = await SoundCloudToken(account, token);
        return await GetFollowing(address, token, (request, target) =>
        {
            if (!IsTakefileOrigin(SoundCloudApi, target))
                throw new InvalidDataException("SoundCloud redirected outside the account API.");
            request.Headers.Authorization = new AuthenticationHeaderValue("OAuth", accessToken);
            request.Headers.Accept.ParseAdd("application/json");
        });
    }

    private async Task<object> ReadSoundCloudApi(Uri address, SavedAccount account, CancellationToken token)
    {
        using var response = await SendSoundCloudApi(address, account, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw new IOException($"SoundCloud responded with HTTP {(int)response.StatusCode}.");
        return ParseSProviderBody(await ReadText(response.Content, token));
    }

    private async Task CheckSoundCloudAccount(SavedAccount account, CancellationToken token)
    {
        var profile = await ReadSoundCloudApi(new Uri(SoundCloudApi, "me"), account, token) as Dictionary<string, object>;
        if (string.IsNullOrWhiteSpace(Get(profile, "username"))) throw new IOException("SoundCloud did not confirm the authorized account.");
        account.EngineStatus = "Signed in";
    }

    private static string SoundCloudIdOf(Dictionary<string, object> data)
    {
        string id = Get(data, "urn") ?? Get(data, "id");
        return id != null && SoundCloudId.IsMatch(id) ? id : null;
    }

    private static string SoundCloudPrivateToken(Uri source)
    {
        string secret = HttpUtility.ParseQueryString(source.Query)["secret_token"];
        return secret != null && SoundCloudSecret.IsMatch(secret) ? "?secret_token=" + Uri.EscapeDataString(secret) : "";
    }

    private async Task<(Uri Delivery, string Name, long? Size)> GetSoundCloudOriginal(Uri track, Dictionary<string, object> metadata,
        SavedAccount account, CancellationToken token)
    {
        string id = FilePageValue(SoundCloudTrack, track.AbsolutePath);
        if (!IsArchiveFlagSet(Get(metadata, "downloadable")) ||
            Get(metadata, "has_downloads_left") is string remaining && remaining.Equals("false", StringComparison.OrdinalIgnoreCase))
            return default;
        string query = SoundCloudPrivateToken(track);
        var endpoint = new Uri(SoundCloudApi, "tracks/" + id + "/download" + query);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("OAuth", await SoundCloudToken(account, token));
        request.Headers.Accept.ParseAdd("application/json");
        using var reply = await SendForHeaders(request, token);
        Uri target = (int)reply.StatusCode is 301 or 302 or 303 or 307 or 308 && reply.Headers.Location is { } location
            ? ReadMediaLink(endpoint, location.OriginalString) : null;
        if (target == null && reply.IsSuccessStatusCode && reply.Content.Headers.ContentType?.MediaType == "application/json")
        {
            var result = ReadProviderJsonObject(await ReadText(reply.Content, token));
            target = ReadMediaLink(endpoint, Get(result, "redirectUri") ?? Get(result, "redirect_uri") ?? Get(result, "url"));
        }
        if (!IsPublishedFileDelivery(target) || target.Host == SoundCloudApi.Host) return default;
        string title = Get(metadata, "title") ?? id;
        string extension = Get(metadata, "original_format") ?? Path.GetExtension(target.AbsolutePath).TrimStart('.');
        if (!Regex.IsMatch(extension, @"\A[a-zA-Z0-9]{1,8}\z")) extension = "audio";
        return (target, FileNames.Safe(title + "." + extension), Number(metadata, "original_content_size"));
    }

    private async Task<IReadOnlyList<Package>> DiscoverSoundCloud(Uri source, string destination, SavedAccount account, bool expand,
        CancellationToken token)
    {
        if (!IsSoundCloudSource(source) || account != null && account.Provider != SoundCloud) return null;
        if (account == null)
        {
            if (RequestBrowserLink == null) return null;
            var (chosen, _) = await RequestBrowserLink(JPublicAddress(source), token);
            if (!IsPublishedFileDelivery(chosen) || IsSoundCloudSource(chosen) || IsSoundCloudShort(chosen)) return null;
            var attachment = await DiscoverHttpAttachment(source, chosen, destination, token, IsPublishedFileDelivery, getOnUnsupportedHead: true,
                allowInline: true);
            return attachment == null ? null : new[] { attachment };
        }

        string sourcePath = source.AbsolutePath.TrimEnd('/');
        string soundcloudQuery = SoundCloudPrivateToken(source);
        string userList = sourcePath.Split('/').Last();
        bool self = sourcePath.StartsWith("/you/", StringComparison.OrdinalIgnoreCase);
        bool userCollection = userList is "tracks" or "popular-tracks" or "likes" or "sets" or "albums" or "repost" or "reposts";
        Dictionary<string, object> data;
        string endpoint;
        if (source.Host == SoundCloudApi.Host) endpoint = sourcePath + soundcloudQuery;
        else if (self) endpoint = userList is "sets" or "albums" ? "me/playlists?linked_partitioning=true" : "me/likes/tracks?linked_partitioning=true";
        else
        {
            Uri lookup = JPublicAddress(source);
            if (userCollection)
            {
                string user = sourcePath.Split('/')[1];
                lookup = new Uri($"https://soundcloud.com/{user}");
            }
            endpoint = "resolve?url=" + Uri.EscapeDataString(lookup.AbsoluteUri);
        }
        var payload = await ReadSoundCloudApi(new Uri(SoundCloudApi, endpoint), account, token);
        data = payload as Dictionary<string, object>;
        var package = new Package { Source = source, Destination = destination, Name = Get(data, "title") ?? Get(data, "username") ?? "SoundCloud", Account = account };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var scanned = new HashSet<Uri>();

        async Task AddTrack(Dictionary<string, object> row)
        {
            var track = Map(row, "track") ?? row;
            string id = SoundCloudIdOf(track);
            if (id == null || !seen.Add(id)) return;
            string access = Map(row, "track") != null ? "" : soundcloudQuery;
            var address = new Uri(SoundCloudApi, "tracks/" + id + access);
            if (Get(track, "downloadable") == null)
                track = await ReadSoundCloudApi(address, account, token) as Dictionary<string, object>;
            var (delivery, name, size) = await GetSoundCloudOriginal(address, track, account, token);
            if (delivery == null) return;
            AddEGalleryFile(package, address, name, size);
            package.Files.Last().RequiresAccount = true;
        }

        async Task AddRows(object body)
        {
            var values = body is Dictionary<string, object> items && items.TryGetValue("collection", out var collection) ? collection : body;
            foreach (var row in SProviderRows(values))
            {
                var item = Map(row, "playlist") ?? row;
                if (Get(item, "kind") == "playlist")
                {
                    string id = SoundCloudIdOf(item);
                    if (id != null) await AddPlaylist(item, id);
                }
                else await AddTrack(row);
            }
        }

        async Task AddPlaylist(Dictionary<string, object> item, string id)
        {
            var tracks = AlfafileRows(item, "tracks").ToArray();
            if (tracks.Length > 0)
            {
                foreach (var row in tracks) await AddTrack(row);
                return;
            }
            await AddPages(new Uri(SoundCloudApi, $"playlists/{id}/tracks{soundcloudQuery}"));
        }

        async Task AddPages(Uri next)
        {
            while (next != null && IsTakefileOrigin(SoundCloudApi, next) && scanned.Add(next))
            {
                var result = await ReadSoundCloudApi(next, account, token);
                await AddRows(result);
                next = ReadMediaLink(SoundCloudApi, Get(result as Dictionary<string, object>, "next_href"));
            }
        }

        string kind = Get(data, "kind");
        string resourceId = SoundCloudIdOf(data);
        if (data != null && (kind == "track" || SoundCloudTrack.IsMatch(sourcePath))) await AddTrack(data);
        else if (expand && resourceId != null && (kind == "playlist" || SoundCloudPlaylist.IsMatch(sourcePath)))
            await AddPlaylist(data, resourceId);
        else if (expand && (self || payload is System.Collections.IList))
        {
            await AddRows(payload);
            await AddPages(ReadMediaLink(SoundCloudApi, Get(data, "next_href")));
        }
        else if (expand && kind == "user" && resourceId != null)
        {
            string route = userList switch
            {
                "likes" => "likes/tracks",
                "sets" or "albums" => "playlists",
                "repost" or "reposts" => "reposts",
                _ => "tracks"
            };
            await AddPages(new Uri(SoundCloudApi, $"users/{resourceId}/{route}?linked_partitioning=true&limit=50"));
        }
        return package.Files.Count == 0 ? null : new[] { package };
    }

    private async Task<HttpResponseMessage> OpenSoundCloud(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, SoundCloud);
        var info = await ReadSoundCloudApi(file.Url, account, token) as Dictionary<string, object>;
        string track = FilePageValue(SoundCloudTrack, file.Url.AbsolutePath);
        string returned = SoundCloudIdOf(info);
        if (returned != null && returned.Replace("soundcloud:tracks:", "") != track.Replace("soundcloud:tracks:", ""))
            throw new IOException("SoundCloud returned a different track.");
        var (delivery, _, bytes) = await GetSoundCloudOriginal(file.Url, info, account, token);
        if (delivery == null || (file.Size.HasValue && bytes.HasValue && file.Size != bytes))
            throw new IOException("SoundCloud did not renew the original audio download.");
        return await OpenKFileDelivery(file, delivery, range, token);
    }

    private async Task<DownloadFile> ResolveQueuedSoundCloud(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: SoundCloud } || saved.Size is not > 0 || saved.HasEstimatedSize ||
            saved.HasSegmentedMedia || saved.FileAccount?.Matches(account) == false) return null;
        var properties = ReadQueuedProperties(saved);
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        string id = Get(properties, "track_id") ?? Get(descriptor, "track_id");
        if (new[] { properties, descriptor }.Any(fields => Get(fields, "chosen_preset") != null ||
            Get(fields, "chosen_protocol") != null)) return null;
        string secret = Get(properties, "secret_token_v2") ?? Get(descriptor, "secret_token_v2");
        string query = secret != null && SoundCloudSecret.IsMatch(secret) ? "?secret_token=" + Uri.EscapeDataString(secret) : "";
        var known = ReadQueuedStreamPages(saved, source, IsSoundCloudSource);
        Uri address = id != null && SoundCloudId.IsMatch(id) ? new Uri(SoundCloudApi, "tracks/" + id + query) :
            known.Length == 1 ? known[0] : null;
        if (address == null) return null;
        try
        {
            var packages = await DiscoverSoundCloud(address, destination, account, false, token);
            var candidate = packages?.SingleOrDefault()?.Files.SingleOrDefault();
            if (candidate == null || candidate.Size != saved.Size || !saved.Name.Equals(candidate.Name, StringComparison.OrdinalIgnoreCase))
                return null;
            candidate.RelativeFolder = saved.RelativeFolder;
            candidate.Checksum = QueuedChecksum(saved, properties);
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }

    private static string SoundClickId(Uri source)
    {
        if (!IsPostVideoAddress(source, SoundClick) || !SoundClickSongPath.IsMatch(source.AbsolutePath)) return "";
        var query = HttpUtility.ParseQueryString(source.Query);
        string id = query["songID"] ?? query["ID"] ?? "";
        return SaveTvId.IsMatch(id) ? id : "";
    }

    private static Uri SoundClickSong(string id) => new(SoundClickWeb, $"music/songInfo.cfm?songID={id}&popup=true");

    private async Task<Package> DiscoverSoundClick(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, SoundClick)) return null;
        var id = SoundClickId(source);
        var result = new Package { Source = source, Destination = destination, Name = "SoundClick" };
        if (id.Length > 0)
        {
            var (page, html) = await ReadPublicVideoPost(SoundClickSong(id), SoundClick, token);
            if (html == null || ShareChallenge.IsMatch(html)) return null;
            string title = FilePageValue(SoundClickTitle, html);
            if (title.Length == 0) title = EGalleryTitle(page, html);
            AddEGalleryFile(result, SoundClickSong(id), title + ".mp3");
            result.Name = title;
        }
        else if (expand && SaveTvId.IsMatch(HttpUtility.ParseQueryString(source.Query)["bandID"] ?? ""))
        {
            var (page, html) = await ReadPublicVideoPost(new Uri(SoundClickWeb, source.PathAndQuery), SoundClick, token);
            if (html == null || ShareChallenge.IsMatch(html)) return null;
            result.Name = EGalleryTitle(page, html);
            foreach (string song in SoundClickSongIds.Matches(html).Cast<Match>().Select(match => match.Groups["value"].Value).Distinct())
                AddEGalleryFile(result, SoundClickSong(song), $"{result.Name} - {song}.mp3");
        }
        foreach (var file in result.Files) file.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        return result.Files.Count > 0 ? result : null;
    }

    private async Task<HttpResponseMessage> OpenSoundClick(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string id = SoundClickId(file.Url);
        var (page, html) = await ReadPublicVideoPost(SoundClickSong(id), SoundClick, token);
        if (html == null || ShareChallenge.IsMatch(html)) throw new IOException("SoundClick did not publish the requested track.");
        var delivery = SMediaCandidates(page, html, false, true).Where(item => FileNames.Category(item.Address.AbsolutePath) == FileCategory.Audio)
            .FirstOrDefault().Address;
        var declared = SPageLinks(page, html).FirstOrDefault(address => IsPostVideoAddress(address, SoundClick) &&
            address.AbsolutePath.Equals("/utils_download/download_songDeliver.cfm", StringComparison.OrdinalIgnoreCase));
        delivery = declared ?? delivery ?? new Uri(SoundClickWeb, $"utils_download/download_songDeliver.cfm?songID={id}&ppID=0&selectLevel=160");
        var referer = new Uri(SoundClickWeb, $"utils_download/download_song.cfm?ID={id}");
        return await OpenKFileDelivery(file, delivery, range, token, referer);
    }

    private static bool IsSoundGasm(Uri source) => IsPostVideoAddress(source, SoundGasm) && SoundGasmTrack.IsMatch(source.AbsolutePath);

    private async Task<(Uri Page, Uri Media, string Title)> ReadSoundGasm(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), SoundGasm, token);
        if (html == null) return default;
        var delivery = ReadMediaLink(page, FilePageValue(SoundGasmAsset, html));
        if (delivery == null || delivery.Host != "media.soundgasm.net") return default;
        string title = FilePageValue(SoundGasmTitle, html);
        if (title.Length == 0) title = EGalleryTitle(page, html);
        string author = Uri.UnescapeDataString(SoundGasmTrack.Match(source.AbsolutePath).Groups["creator"].Value);
        return (page, delivery, FileNames.Safe(title + " by " + author));
    }

    private async Task<Package> DiscoverSoundGasm(Uri source, string destination, CancellationToken token)
    {
        if (!IsSoundGasm(source)) return null;
        var (page, media, title) = await ReadSoundGasm(source, token);
        if (media == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = title };
        AddEGalleryFile(package, page, title + FileNames.Extension(media.AbsolutePath));
        package.Files.Last().HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 2, MaximumChunks: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenSoundGasm(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, delivery, _) = await ReadSoundGasm(file.Url, token);
        if (delivery == null || !FileNames.Extension(delivery.AbsolutePath).Equals(FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Soundgasm did not renew the selected audio file.");
        return await OpenKFileDelivery(file, delivery, range, token, page);
    }

    private static bool IsSoundSnapNode(Uri source) => IsPostVideoAddress(source, SoundSnap) && SoundSnapNode.IsMatch(source.AbsolutePath);

    private Task<HttpResponseMessage> OpenSoundSnapNode(Uri address, Action<HttpRequestMessage, Uri> range, CancellationToken token) =>
        GetFollowing(address, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("Soundsnap returned an invalid download address.");
            range?.Invoke(request, target);
        });

    private async Task<Package> DiscoverSoundSnap(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsSoundSnapNode(source)) return null;
        var start = new Uri(SoundSnapWeb, source.AbsolutePath);
        var package = new Package { Source = source, Destination = destination, Name = "Soundsnap" };
        var pending = new Queue<Uri>();
        var seen = new HashSet<Uri>();
        pending.Enqueue(start);
        while (pending.Count > 0)
        {
            var node = pending.Dequeue();
            if (!seen.Add(node)) continue;
            using var request = await OpenSoundSnapNode(node, null, token);
            if (!request.IsSuccessStatusCode) continue;
            string mediaType = request.Content.Headers.ContentType?.MediaType ?? "";
            if (HasAnonymousAttachment(request) || mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            {
                string name = request.Content.Headers.ContentDisposition?.FileNameStar ??
                    request.Content.Headers.ContentDisposition?.FileName?.Trim('"') ??
                    FilePageValue(SoundSnapNode, node.AbsolutePath) + ".mp3";
                AddEGalleryFile(package, node, name, request.Content.Headers.ContentLength);
                if (package.Files.Count == 1) package.Name = name;
                continue;
            }
            if (!expand || mediaType != "text/html" || !IsPostVideoAddress(request.RequestMessage.RequestUri, SoundSnap)) continue;
            string html = await ReadText(request.Content, token);
            if (ShareChallenge.IsMatch(html)) continue;
            foreach (string id in SoundSnapNodeIds.Matches(html).Cast<Match>().Select(match => match.Groups["value"].Value).Distinct())
                pending.Enqueue(new Uri(SoundSnapWeb, "node/" + id));
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenSoundSnap(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await OpenSoundSnapNode(file.Url, range, token);
        if (response.IsSuccessStatusCode && !HasAnonymousAttachment(response) &&
            response.Content.Headers.ContentType?.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true)
        {
            using (response) throw new IOException("Soundsnap did not authorize a downloadable audio file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedSAudio(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia) return null;
        bool click = saved.EngineHost is "soundclickcom" or "soundclickcomcrawler";
        bool gasm = saved.EngineHost == "soundgasmnet";
        bool IsItem(Uri page) => click ? SoundClickId(page).Length > 0 : gasm ? IsSoundGasm(page) : IsSoundSnapNode(page);
        var page = IsItem(saved.Url) ? saved.Url : IsItem(source) ? source : null;
        if (page == null) return null;
        var package = click ? await DiscoverSoundClick(page, destination, false, token) :
            gasm ? await DiscoverSoundGasm(page, destination, token) : await DiscoverSoundSnap(page, destination, false, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), click ? OpenSoundClick : gasm ? OpenSoundGasm : OpenSoundSnap,
            token, !IsItem(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}
