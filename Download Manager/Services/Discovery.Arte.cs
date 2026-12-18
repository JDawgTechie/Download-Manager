using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Arte = "arte.tv";
    private static readonly Uri ArteApi = new("https://api.arte.tv/api/");
    private static readonly Regex ArtePath = new(
        @"\A/(?:(?<language>de|fr|en|es|it|pl)/videos/|embeds/(?<language>de|fr|en|es|it|pl)/)(?<id>[0-9]+-[0-9]+-[A-Z]+|RC-[0-9]+)(?:/[^/]+)?/?\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex ArteSeasonId = new(@"(?:^|_)(RC-[0-9]+)\z", RegexOptions.CultureInvariant);
    private static readonly Regex ArteProgramId = new(@"\A[0-9]{1,10}-[0-9]{1,6}-[A-Z]+\z", RegexOptions.CultureInvariant);
    private static readonly string[] ArteLanguages = { "fr", "de", "en", "es", "it", "pl" };

    private static Match ArteSelection(Uri source) => IsPostVideoAddress(source, Arte) || IsPostVideoAddress(source, "arte.fr")
        ? ArtePath.Match(source.AbsolutePath) : null;

    private static bool IsArteVideo(Uri source) =>
        ArteSelection(source) is { Success: true } selection &&
        !selection.Groups["id"].Value.StartsWith("RC-", StringComparison.Ordinal);

    private async Task<Dictionary<string, object>> ReadArteApi(string path, CancellationToken token)
    {
        using var response = await GetFollowing(new Uri(ArteApi, path), token, (request, address) =>
        {
            if (!IsPostVideoAddress(address, Arte) || address.Scheme != "https" || address.Host != ArteApi.Host)
                throw new InvalidDataException("ARTE metadata redirected outside the player API.");
            request.Headers.Accept.ParseAdd("application/json");
        });
        return response.IsSuccessStatusCode ? Parse(await ReadText(response.Content, token)) : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverArte(Uri source, string destination, CancellationToken token)
    {
        var match = ArteSelection(source);
        if (match?.Success != true) return null;
        string language = match.Groups["language"].Value;
        string id = match.Groups["id"].Value;
        if (!id.StartsWith("RC-", StringComparison.Ordinal))
        {
            var video = await DiscoverArteVideo(source, id, language, destination, token);
            return video == null ? null : new[] { video };
        }

        var collection = await ReadArteApi($"emac/v3/{language}/web/collections/{id}/", token);
        if (collection == null) return null;
        var seasons = ArdObjects(collection, "zones")
            .Where(zone => Get(zone, "name") == "collection_subcollection")
            .Select(zone => ArteSeasonId.Match(Get(zone, "id") ?? "").Groups[1].Value)
            .Where(season => season.Length > 0).Distinct().DefaultIfEmpty(id);
        var packages = new List<Package>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string season in seasons)
        {
            var playlist = await ReadArteApi($"player/v2/playlist/{language}/{season}", token);
            foreach (var episode in ArdObjects(Map(Map(playlist, "data"), "attributes"), "items"))
            {
                if (!Uri.TryCreate(Get(Map(episode, "link"), "url"), UriKind.Absolute, out var page) ||
                    !IsPostVideoAddress(page, Arte)) continue;
                var episodeId = ArtePath.Match(page.AbsolutePath).Groups["id"].Value;
                if (episodeId.Length == 0 || episodeId.StartsWith("RC-", StringComparison.Ordinal) || !seen.Add(episodeId)) continue;
                if (await DiscoverArteVideo(page, episodeId, language, destination, token) is { } video)
                    packages.Add(video);
            }
        }
        return packages.Count == 0 ? null : packages;
    }

    private async Task<Package> DiscoverArteVideo(Uri source, string id, string language, string destination, CancellationToken token)
    {
        var data = await ReadArteApi($"player/v2/config/{language}/{id}", token);
        var player = Map(Map(data, "data"), "attributes");
        if (player == null || Map(player, "error") != null) return null;
        var metadata = Map(player, "metadata");
        string title = FileNames.Safe(Get(metadata, "title") ?? id);
        var package = new Package { Source = source, Destination = destination, Name = title };
        var seen = new HashSet<Uri>();
        foreach (var stream in ReadArteStreams(player))
        {
            if (!seen.Add(stream.Address)) continue;
            string name = stream.Code == null ? title : FileNames.Safe(title + " [" + stream.Code + "]");
            if (stream.Address.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                package.Files.Add(new DownloadFile
                {
                    Name = name + ".mp4", Url = stream.Address, Category = FileCategory.Video,
                    FFilePage = new PublishedFilePage(Arte, source, null, null)
                });
                continue;
            }
            try
            {
                var media = stream.Dash ? await DiscoverDashPackage(source, stream.Address, name, destination, token) :
                    await DiscoverHlsPackage(source, stream.Address, name, destination, token);
                if (media != null) package.Files.AddRange(media.Files);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is HttpRequestException or IOException or InvalidDataException or TimeoutException or System.Xml.XmlException)
            {
                continue;
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static IEnumerable<(Uri Address, string Code, bool Dash)> ReadArteStreams(Dictionary<string, object> player)
    {
        if (Map(player, "error") != null) yield break;
        foreach (var stream in ArdObjects(player, "streams"))
        {
            if (ArdFlag(stream, "drm") || !Uri.TryCreate(Get(stream, "url"), UriKind.Absolute, out var address) ||
                !IsDebridPublicLink(address) || address.Scheme != "https") continue;
            string extension = FileNames.Extension(address.AbsolutePath).ToLowerInvariant();
            if (extension is not (".m3u8" or ".mpd" or ".mp4")) continue;
            yield return (address, Get(ArdObjects(stream, "versions").FirstOrDefault(), "code"), extension == ".mpd");
        }
    }

    private async Task<Uri> RenewArteManifest(DownloadFile file, Uri original, CancellationToken token)
    {
        var selection = ArteSelection(file.FFilePage?.Provider == Arte ? file.FFilePage.Page : file.Url);
        string id = selection.Groups["id"].Value;
        string language = selection.Groups["language"].Value;
        var data = await ReadArteApi($"player/v2/config/{language}/{id}", token);
        string path = original.GetLeftPart(UriPartial.Path);
        var matches = ReadArteStreams(Map(Map(data, "data"), "attributes"))
            .Select(stream => stream.Address).Where(address => address.GetLeftPart(UriPartial.Path) == path)
            .Distinct().Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : throw new IOException("ARTE no longer offers the selected stream.");
    }

    private async Task<HttpResponseMessage> OpenArteProgressive(DownloadFile file,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (!IsArteVideo(file.FFilePage?.Page) || !IsDebridPublicLink(file.Url) ||
            !file.Url.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The saved ARTE file is invalid.");
        Task<HttpResponseMessage> Open(Uri address) => GetFollowing(address, token, (request, next) =>
        {
            if (next.Scheme != "https" || !IsDebridPublicLink(next))
                throw new InvalidDataException("ARTE redirected outside an HTTPS delivery server.");
            range?.Invoke(request, next);
        });

        var response = await Open(file.Url);
        if (response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound or
            System.Net.HttpStatusCode.Gone || response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            response.Dispose();
            var address = await RenewArteManifest(file, file.Url, token);
            response = await Open(address);
            if (response.IsSuccessStatusCode && !IsUnexpectedHtml(response, file))
            {
                RequireArteDelivery(response, file);
                file.Url = address;
                return response;
            }
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new InvalidDataException("ARTE returned a page instead of the selected file.");
        }
        return RequireArteDelivery(response, file);
    }

    private static HttpResponseMessage RequireArteDelivery(HttpResponseMessage response, DownloadFile file)
    {
        RequireSavedDeliverySize(response, file, "ARTE");
        if (!response.IsSuccessStatusCode || response.Headers.ETag is not { IsWeak: false } tag) return response;
        string checksum = QueuedHexDigest(tag.Tag.Trim('"').Split(':')[0], 32);
        if (checksum == null) return response;
        if (file.Checksum == null)
            file.Checksum = checksum;
        else if (file.Checksum.Length == 32 && !string.Equals(file.Checksum, checksum, StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new IOException("ARTE returned a file with a different checksum.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedArte(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = ReadQueuedProperties(file);
        var pages = ReadQueuedArtePages(file, source, descriptor, properties);
        if (pages.Length == 0) return null;
        string encodedHls = ReadArteHlsProperty(properties);
        var original = file.Hls?.Playlist ?? file.Dash?.Manifest ??
            DirectHttpAddress(Get(properties, "directURL") ?? Get(descriptor, "URL") ?? Get(descriptor, "url")) ?? file.Url;
        if (encodedHls == null && !IsArteMediaAddress(original)) return null;
        try
        {
            var savedHls = encodedHls == null ? null : ReadArteLegacyHls(encodedHls);
            if (encodedHls != null && savedHls == null) return null;
            if (savedHls == null && file.Hls == null && file.Dash == null &&
                FileNames.Extension(file.Name).Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
                original.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                return await RestoreArteProgressive(file, pages, original, token);

            string path = original?.GetLeftPart(UriPartial.Path);
            DownloadFile selected = null;
            foreach (var page in pages)
            {
                var selection = ArteSelection(page);
                var package = await DiscoverArteVideo(page, selection.Groups["id"].Value, selection.Groups["language"].Value, destination, token);
                var matches = package?.Files.Where(candidate => (savedHls != null
                    ? MatchesArteLegacyHls(savedHls, candidate.Hls) : MatchesArteLegacyPath(candidate, original, path)) &&
                    (file.Hls == null || candidate.Hls?.Variant == file.Hls.Variant) &&
                    (file.Dash == null || candidate.Dash is { } tracks && tracks.Video == file.Dash.Video &&
                        tracks.Audio == file.Dash.Audio)).ToArray();
                if (matches?.Length > 1)
                    matches = matches.Where(item => string.Equals(item.Name, file.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches?.Length != 1 || !FileNames.Extension(matches[0].Name).Equals(FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
                    continue;
                selected = matches[0];
                break;
            }
            if (selected == null) return null;
            if (selected.Hls == null && selected.Dash == null) return null;
            selected.Name = file.Name;
            selected.RelativeFolder = file.RelativeFolder;
            selected.Checksum = ReadQueuedChecksum(file);
            return selected;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private async Task<DownloadFile> RestoreArteProgressive(DownloadFile saved, Uri[] pages, Uri original, CancellationToken token)
    {
        foreach (var page in pages)
        {
            var file = new DownloadFile
            {
                Name = saved.Name,
                RelativeFolder = saved.RelativeFolder,
                Url = original,
                Category = FileCategory.Video,
                Size = saved.Size,
                HasEstimatedSize = saved.HasEstimatedSize,
                Checksum = ReadQueuedChecksum(saved),
                FFilePage = new PublishedFilePage(Arte, page, null, null)
            };
            HttpResponseMessage response;
            try { response = await OpenRepresentationProbe(file, null, token); }
            catch (Exception error) when (pages.Length > 1 && !token.IsCancellationRequested &&
                error is HttpRequestException or IOException or InvalidDataException or TimeoutException)
            {
                continue;
            }
            using var probe = response;
            var headers = probe.Content?.Headers;
            long? length = probe.StatusCode switch
            {
                System.Net.HttpStatusCode.PartialContent when headers?.ContentRange is
                    { Unit: "bytes", From: 0, To: 0, Length: > 0 } range && headers.ContentLength is null or 1 => range.Length,
                System.Net.HttpStatusCode.OK when headers?.ContentRange == null => headers?.ContentLength,
                _ => null
            };
            if (length is not > 0 || headers.ContentType?.MediaType != "video/mp4" ||
                probe.RequestMessage?.RequestUri?.Scheme != "https" ||
                headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                continue;
            file.HasEstimatedSize = false;
            file.Size = length;
            return file;
        }
        return null;
    }

    private static Uri[] ReadQueuedArtePages(DownloadFile file, Uri source, Dictionary<string, object> descriptor,
        Dictionary<string, object> properties)
    {
        var pages = ReadQueuedStreamPages(file, source, IsArteVideo)
            .Concat(ReadQueuedDescriptorPages(file, IsArteVideo)).GroupBy(address =>
            {
                var selection = ArteSelection(address);
                return (Id: selection.Groups["id"].Value, Language: selection.Groups["language"].Value);
            }).Take(2).ToArray();
        var savedIds = new[] { Get(properties, "video_id"), Get(descriptor, "video_id") }
            .Where(id => ArteProgramId.IsMatch(id ?? "")).Distinct(StringComparer.Ordinal).ToArray();
        if (pages.Length > 1 || savedIds.Length > 1 || pages.Length == 1 && savedIds.Length == 1 && pages[0].Key.Id != savedIds[0])
            return Array.Empty<Uri>();
        if (pages.Length == 1) return new[] { pages[0].First() };
        if (savedIds.Length == 0) return Array.Empty<Uri>();
        return ArteLanguages.Select(language => new Uri($"https://www.arte.tv/{language}/videos/{savedIds[0]}/")).ToArray();
    }

    private static bool IsArteMediaAddress(Uri address) => IsDebridPublicLink(address) && address.Scheme == "https";

    private static string ReadArteHlsProperty(Dictionary<string, object> properties) =>
        Get(properties, "hlsContainerStorable.gz") ?? Get(properties, "hlsContainerStorable");

    private sealed record ArteLegacyHls(Uri Master, Uri Video, Uri Audio, Uri Subtitle);

    private static ArteLegacyHls ReadArteLegacyHls(string encoded)
    {
        if (encoded is not { Length: > 0 and <= 65536 }) return null;
        try
        {
            using var input = new MemoryStream(Convert.FromBase64String(encoded), writable: false);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
            var buffer = new char[65537];
            int length = reader.ReadBlock(buffer, 0, buffer.Length);
            if (length == buffer.Length) return null;
            var record = Parse(new string(buffer, 0, length));
            if (!Uri.TryCreate(Get(record, "m3u8URL"), UriKind.Absolute, out var master) || !IsArteMediaAddress(master) ||
                !Uri.TryCreate(master, Get(record, "streamURL") ?? "", out var video) || !IsArteMediaAddress(video) || video == master)
                return null;
            if (record.TryGetValue("media", out var value) && value is not System.Collections.IList) return null;
            var tracks = value as System.Collections.IList;
            Uri audio = null;
            Uri subtitle = null;
            bool savedAudio = false;
            if (tracks != null)
            {
                if (tracks.Count > 2) return null;
                foreach (object item in tracks)
                {
                    if (item is not Dictionary<string, object> track) return null;
                    string type = Get(track, "type");
                    string location = Get(track, "absoluteURL") ?? Get(track, "uri");
                    if (type == "AUDIO" && !savedAudio && string.IsNullOrEmpty(location))
                    {
                        savedAudio = true;
                        continue;
                    }
                    if (!Uri.TryCreate(master, location ?? "", out var address) ||
                        !IsArteMediaAddress(address) || address == master) return null;
                    if (type == "AUDIO" && !savedAudio)
                    {
                        audio = address;
                        savedAudio = true;
                    }
                    else if (type == "SUBTITLES" && subtitle == null) subtitle = address;
                    else return null;
                }
            }
            return new ArteLegacyHls(master, video, audio, subtitle);
        }
        catch (Exception ex) when (ex is FormatException or IOException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool MatchesArteLegacyHls(ArteLegacyHls saved, HlsFile current)
    {
        if (current?.RenditionPlaylist == null || current.Variant == null || current.Playlist == null ||
            current.Playlist.GetLeftPart(UriPartial.Path) != saved.Master.GetLeftPart(UriPartial.Path) ||
            current.RenditionPlaylist.GetLeftPart(UriPartial.Path) != saved.Video.GetLeftPart(UriPartial.Path)) return false;
        var fields = current.Variant.Split('|');
        if (saved.Subtitle?.GetLeftPart(UriPartial.Path) != current.ArteSubtitle?.GetLeftPart(UriPartial.Path)) return false;
        if (saved.Subtitle != null)
            return fields.Length == 6 && fields[4] == (saved.Audio?.GetLeftPart(UriPartial.Path) ?? "");
        return saved.Audio == null ? fields.Length == 4 : fields.Length == 5 && fields[4] == saved.Audio.GetLeftPart(UriPartial.Path);
    }

    private static bool MatchesArteLegacyPath(DownloadFile current, Uri original, string path)
    {
        var manifest = current.Hls?.Playlist ?? current.Dash?.Manifest ?? current.Url;
        if (manifest == null) return false;
        if (manifest.GetLeftPart(UriPartial.Path) == path) return true;
        if (current.Hls?.Variant is not { } id || manifest.IdnHost != original.IdnHost) return false;
        var fields = id.Split(new[] { '|' }, 5);
        return fields.Length == 4 && fields[3] == original.AbsolutePath;
    }
}
