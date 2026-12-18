using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string ArtStation = "artstation.com";
    private static readonly Uri ArtStationOrigin = new("https://www.artstation.com/");
    private static readonly Regex ArtStationProjectPath = new(
        @"\A/(?:artwork|projects)/(?<id>[A-Za-z0-9]{1,32})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex ArtStationProfilePath = new(
        @"\A/(?<user>[a-z0-9][a-z0-9_-]{1,63})(?<likes>/likes)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ArtStationProjectId = new(@"\A[A-Za-z0-9]{1,32}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ArtStationSignOut = new(
        """(?:["']/users/sign_out|["']sign_out["'])""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ArtStationPlayerTag = new(
        @"<(?<tag>iframe|source|a)\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ArtStationPublishedAsset = new(
        """["](?:attachment_url|pano_image_url|panorama_image_url)["]\s*:\s*["](?<url>(?:\\.|[^"\\])+)["]""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsArtStationAccount(SavedAccount account) => account is { Enabled: true, Provider: ArtStation };

    private static string ArtStationCookie(SavedAccount account) => IsArtStationAccount(account)
        ? ReadSiteCookieHeader(account.Secret(), ArtStation, ArtStationOrigin.Host) : null;

    private static bool IsArtStationAsset(Uri source) => IsPostVideoAddress(source, ArtStation) &&
        source.Host is not (ArtStation or "www.artstation.com") && source.AbsolutePath.StartsWith("/p/assets/", StringComparison.Ordinal);

    private Task<HttpResponseMessage> SendArtStation(Uri source, CancellationToken token, string cookie = null,
        HttpMethod method = null, bool asset = false, bool probeRange = false) => GetFollowing(source, token, (request, address) =>
    {
        if (!IsPostVideoAddress(address, ArtStation) || address.Scheme != "https" ||
            (asset ? !IsArtStationAsset(address) : address.Host != ArtStationOrigin.Host))
            throw new InvalidDataException("ArtStation redirected outside the expected service.");
        if (cookie != null && !asset) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (probeRange)
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }
    }, method);

    private async Task CheckArtStationAccount(SavedAccount account, string cookie, CancellationToken token)
    {
        using var response = await SendArtStation(ArtStationOrigin, token, cookie);
        if (!response.IsSuccessStatusCode || !ArtStationSignOut.IsMatch(await ReadText(response.Content, token)))
            throw new IOException("ArtStation did not accept the saved browser session.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Dictionary<string, object>> ReadArtStationJson(string path, string cookie, CancellationToken token)
    {
        using var response = await SendArtStation(new Uri(ArtStationOrigin, path), token, cookie);
        return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType != "text/html"
            ? Parse(await ReadText(response.Content, token)) : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverArtStation(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, ArtStation) || account != null && !IsArtStationAccount(account)) return null;
        string cookie = ArtStationCookie(account);
        if (account != null && cookie == null) return null;
        if (IsArtStationAsset(source))
        {
            var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            using var head = await SendArtStation(address, token, method: HttpMethod.Head, asset: true);
            using var probe = head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ||
                head.IsSuccessStatusCode && head.Content.Headers.ContentLength == null
                ? await SendArtStation(address, token, asset: true, probeRange: true) : null;
            var response = probe ?? head;
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml")
                return null;
            long? size = response.Content.Headers.ContentLength;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                if (response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0, Length: > 0 } range)
                    return null;
                size = range.Length;
            }
            var file = new Package { Source = source, Destination = destination };
            AddDirect(file, address, FileNames.Safe(Uri.UnescapeDataString(address.Segments.Last())), size);
            return new[] { file };
        }

        var project = ArtStationProjectPath.Match(source.AbsolutePath);
        if (project.Success)
        {
            var gallery = await OpenArtStationProject(project.Groups["id"].Value, destination, cookie, token);
            return gallery == null ? null : new[] { gallery };
        }
        var profile = ArtStationProfilePath.Match(source.AbsolutePath);
        string user = profile.Groups["user"].Value;
        if (source.Host is not (ArtStation or "www.artstation.com") && source.AbsolutePath == "/")
            user = source.Host.Substring(0, source.Host.Length - ArtStation.Length - 1);
        if (!ArtStationProfilePath.IsMatch("/" + user) || user.ToLowerInvariant() is
            ("about" or "jobs" or "contests" or "blogs" or "users" or "marketplace" or "search" or "learning")) return null;

        string section = profile.Groups["likes"].Success ? "likes" : "projects";
        var galleries = new List<Package>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        long read = 0;
        for (int page = 1; ; page++)
        {
            var result = await ReadArtStationJson($"users/{user}/{section}.json?randomize=false&page={page}", cookie, token);
            var projects = ArdObjects(result, "data");
            if (projects.Length == 0) break;
            int previous = ids.Count;
            foreach (var row in projects)
            {
                string id = Get(row, "hash_id");
                if (id != null && ArtStationProjectId.IsMatch(id) && ids.Add(id) &&
                    await OpenArtStationProject(id, destination, cookie, token) is { } gallery) galleries.Add(gallery);
            }
            read += projects.Length;
            if (ids.Count == previous || Number(result, "total_count") is { } total && read >= total) break;
        }
        return galleries.Count == 0 ? null : galleries;
    }

    private async Task<Package> OpenArtStationProject(string id, string destination, string cookie, CancellationToken token)
    {
        var project = await ReadArtStationJson($"projects/{id}.json", cookie, token);
        var source = new Uri(ArtStationOrigin, "artwork/" + id);
        var package = new Package
        {
            Source = source, Destination = destination, Name = FileNames.Safe(WebUtility.HtmlDecode(Get(project, "title") ?? id))
        };
        var seen = new HashSet<Uri>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddAsset(Uri address, bool includeModels)
        {
            if (address?.Scheme != "https" || !IsArtStationAsset(address) || !seen.Add(address)) return;
            string filename = FileNames.Safe(Uri.UnescapeDataString(address.Segments.Last()));
            var category = FileNames.Category(filename);
            string extension = FileNames.Extension(filename);
            bool model = includeModels && extension.ToLowerInvariant() is ".mview" or ".glb" or ".gltf" or ".fbx" or ".obj" or ".zip";
            if (!model && category is not (FileCategory.Images or FileCategory.Video)) return;
            if (!names.Add(filename))
            {
                string stem = filename.Substring(0, filename.Length - extension.Length);
                for (int index = 2; !names.Add(filename = $"{stem} ({index}){extension}"); index++) { }
            }
            package.Files.Add(new DownloadFile { Name = filename, Url = address, Category = category });
        }
        foreach (var asset in ArdObjects(project, "assets"))
        {
            bool attachmentsAllowed = !string.Equals(Get(asset, "downloadable"), "false", StringComparison.OrdinalIgnoreCase);
            foreach (string field in new[] { "image_url", "video_url", "attachment_url", "panorama_image_url", "pano_image_url" })
                if ((field != "attachment_url" || attachmentsAllowed) &&
                    Uri.TryCreate(Get(asset, field), UriKind.Absolute, out var address)) AddAsset(address, field == "attachment_url");
            if (attachmentsAllowed)
                foreach (var attachment in ArdObjects(asset, "attachments"))
                    if (!string.Equals(Get(attachment, "downloadable"), "false", StringComparison.OrdinalIgnoreCase) &&
                        Uri.TryCreate(Get(attachment, "download_url") ?? Get(attachment, "attachment_url"),
                            UriKind.Absolute, out var download))
                        AddAsset(download, includeModels: true);
            if (Get(asset, "player_embedded") is { Length: > 0 and <= 65536 } embed)
                foreach (var media in await ReadArtStationPlayerAssets(source, embed, Number(asset, "id"), cookie, token))
                    AddAsset(media, attachmentsAllowed);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<IReadOnlyList<Uri>> ReadArtStationPlayerAssets(Uri source, string embed, long? assetId,
        string cookie, CancellationToken token)
    {
        var published = new HashSet<Uri>();
        void AddPublished(Uri page, string html)
        {
            foreach (Match tag in ArtStationPlayerTag.Matches(html))
            {
                string attributes = tag.Groups["attrs"].Value;
                string kind = tag.Groups["tag"].Value.ToLowerInvariant();
                string link = kind == "source" ? ReadHtmlAttribute(attributes, "src") :
                    kind == "a" && Regex.IsMatch(attributes, @"\sdownload(?=\s|=|\z)", RegexOptions.IgnoreCase)
                        ? ReadHtmlAttribute(attributes, "href") : null;
                if (!string.IsNullOrEmpty(link) && Uri.TryCreate(page, WebUtility.HtmlDecode(link), out var media) &&
                    media.Scheme == "https" && IsArtStationAsset(media)) published.Add(media);
            }
            foreach (Match value in ArtStationPublishedAsset.Matches(html))
            {
                string link;
                try { link = new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<string>(
                    "\"" + value.Groups["url"].Value + "\""); }
                catch (ArgumentException) { continue; }
                catch (InvalidOperationException) { continue; }
                if (Uri.TryCreate(page, link, out var media) && media.Scheme == "https" && IsArtStationAsset(media))
                    published.Add(media);
            }
        }
        AddPublished(source, embed);
        string id = assetId?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var seen = new HashSet<Uri>();
        foreach (Match tag in ArtStationPlayerTag.Matches(embed))
        {
            if (!tag.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(source, WebUtility.HtmlDecode(ReadHtmlAttribute(tag.Groups["attrs"].Value, "src")), out var player) ||
                player.Scheme != "https" || !seen.Add(player) || seen.Count > 4) continue;
            bool assetPlayer = IsArtStationAsset(player) && player.AbsolutePath.EndsWith("/embed.html", StringComparison.OrdinalIgnoreCase);
            bool sitePlayer = id != null && IsTakefileOrigin(ArtStationOrigin, player) &&
                player.AbsolutePath.StartsWith("/embed/", StringComparison.Ordinal) &&
                player.Segments.Last().Trim('/') == id;
            if (!assetPlayer && !sitePlayer) continue;
            try
            {
                using var response = await SendArtStation(player, token, assetPlayer ? null : cookie, asset: assetPlayer);
                if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html")
                    AddPublished(response.RequestMessage.RequestUri, await ReadText(response.Content, token));
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
            {
            }
        }
        return published.ToArray();
    }

    private async Task<DownloadFile> ResolveQueuedArtStation(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (!IsArtStationAsset(file.Url) || file.Size is not > 0 || file.HasEstimatedSize ||
            file.RequiresAccount && ArtStationCookie(account) == null)
            return null;
        var address = file.Url;
        try
        {
            if (IsPostVideoAddress(source, ArtStation) && ArtStationProjectPath.Match(source.AbsolutePath) is { Success: true } project)
            {
                var gallery = await OpenArtStationProject(project.Groups["id"].Value, destination, ArtStationCookie(account), token);
                var matches = gallery?.Files.Where(item => item.Url.AbsolutePath == address.AbsolutePath)
                    .Select(item => item.Url).Distinct().Take(2).ToArray();
                if (matches?.Length != 1) return null;
                address = matches[0];
            }
            var packages = await DiscoverArtStation(address, destination, null, token);
            var candidate = packages?.SingleOrDefault()?.Files.SingleOrDefault();
            if (!MatchesQueuedMetadata(file, candidate, null) ||
                !FileNames.Extension(candidate.Name).Equals(FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
                return null;
            candidate.Name = file.Name;
            candidate.Checksum = ReadQueuedChecksum(file);
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
