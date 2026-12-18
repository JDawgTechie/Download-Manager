using System.Globalization;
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
    private const string JavHd = "javhd.com";
    private const string JavyNow = "javynow.com";
    internal const string JdLog = "jdlog";
    private static readonly Regex JavHdPath = new(
        @"\A/[a-z]{2}/(?:id/[0-9]+(?:/[^/]+)?|studio/room/[^/]+/video/[\w-]+|video/[0-9]+(?:/[^/]+)?|tourjoin)/?\z",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JavHdApiId = new(@"player_api\?videoId=(?<id>[0-9]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JavHdPathId = new(@"/(?<kind>id|video)/(?<id>[0-9]+)(?:/|$)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JavHdImages = new(""":images\s*=\s*(?<quote>["'])(?<json>.*?)\k<quote>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex JVideoHeight = new(@"\A[0-9]+", RegexOptions.CultureInvariant);
    private static readonly Regex JavHdTodayPost = new(@"\A/[0-9]+/[\w-]+/?\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JavHdTodayMirror = new(@"/[\w-]+/\?link=[0-9]+", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JavHdTodayScript = new("""(?:playEmbed|window\.open)\s*\(\s*["'](?<url>https?://[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JavyNowWatch = new(@"\A/(?:video/(?<id>[a-z0-9]+)(?:/.*)?|player/(?<id>[0-9]+)/?)\z",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex JavyNowPacked = new(
        """\}\s*\(\s*'(?<body>(?:\\.|[^'\\])*)'\s*,\s*(?<base>[0-9]{1,2})\s*,\s*(?<count>[0-9]{1,5})\s*,\s*'(?<words>(?:\\.|[^'\\])*)'\s*\.split\(\s*'\|'\s*\)""",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex PackedAsciiWord = new(@"[0-9A-Za-z]+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex JdLogLink = new(@"\Ajdlog://(?<id>[0-9]+)\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Uri JdLogEndpoint = new("https://update3.jdownloader.org/jdserv/UploadInterface/logunsorted");

    internal static bool IsJdLogAddress(Uri address) => address?.Scheme == "jdlog" && JdLogLink.IsMatch(address.OriginalString);

    internal static void ValidateJdLog(Uri address, string path, long bytes)
    {
        if (bytes >= 125) return;
        string id = JdLogLink.Match(address.OriginalString).Groups["id"].Value;
        if (bytes == 0 || bytes >= 50 || File.ReadAllText(path).Trim() == "LogID: " + id)
            throw new InvalidDataException("The log service returned an empty or incomplete log.");
    }

    private static Package DiscoverJdLog(Uri address, string destination, SavedAccount account = null)
    {
        string name = JdLogLink.Match(address.OriginalString).Groups["id"].Value + ".log";
        var package = new Package { Source = address, Name = name, Destination = destination, Account = account };
        AddEGalleryFile(package, address, name);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumChunks: 1);
        if (account is { Enabled: true, Provider: JdLog })
        {
            package.Files[0].FileAccount = new DownloadAccount(JdLog, account.Name);
            package.Files[0].RequiresAccount = true;
        }
        return package;
    }

    private static AuthenticationHeaderValue JdLogAuthorization(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: JdLog } || string.IsNullOrWhiteSpace(account.Name) ||
            account.Name.Contains(':') || account.Name.Any(char.IsControl)) return null;
        string password = account.Secret();
        if (string.IsNullOrEmpty(password) || password.Any(char.IsControl)) return null;
        return new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(account.Name + ":" + password)));
    }

    private async Task<HttpResponseMessage> OpenJdLog(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account?.Provider != JdLog)
            throw new IOException("Select the saved account for this log.");
        string id = JdLogLink.Match(file.Url.OriginalString).Groups["id"].Value;
        var endpoint = new UriBuilder(JdLogEndpoint) { Query = id }.Uri;
        var response = await RequestLog(null);
        try
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized &&
                response.RequestMessage.RequestUri == endpoint &&
                response.Headers.WwwAuthenticate.Any(challenge => challenge.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)) &&
                JdLogAuthorization(account) is { } authorization)
            {
                response.Dispose();
                response = await RequestLog(authorization);
            }
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new IOException("The log service requires valid credentials for this log.");
            if (response.IsSuccessStatusCode && (response.Content.Headers.ContentLength == 0 || IsUnexpectedHtml(response, file)))
                throw new IOException("The log service did not return a log file.");
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }

        Task<HttpResponseMessage> RequestLog(AuthenticationHeaderValue authorization) =>
            GetFollowing(endpoint, token, (request, address) =>
            {
                if (address.Scheme != "https" || !IsPostVideoAddress(address, "jdownloader.org"))
                    throw new InvalidDataException("The log redirected outside the log service.");
                if (address == endpoint && authorization != null) request.Headers.Authorization = authorization;
            });
    }

    private static bool IsJavHdPage(Uri source) => IsPostVideoAddress(source, JavHd) && JavHdPath.IsMatch(source.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverJVideoPages(Uri source, string destination, bool expand, CancellationToken token,
        DownloadFile legacyStream = null)
    {
        if (IsJavHdPage(source))
        {
            var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), JavHd, token);
            if (html == null) return null;
            var trailer = await ReadJavHdTrailer(page, html, token);
            string title = string.IsNullOrWhiteSpace(trailer.Title) ? EGalleryTitle(page, html) : FileNames.Safe(trailer.Title);
            var package = new Package { Source = page, Name = title, Destination = destination };
            if (trailer.Media != null) AddEGalleryFile(package, page, title + ".mp4");
            if (expand)
            {
                string json = WebUtility.HtmlDecode(JavHdImages.Match(html).Groups["json"].Value).Trim();
                if (json.StartsWith("[", StringComparison.Ordinal))
                    foreach (var image in ArdObjects(Parse("{\"items\":" + json + "}"), "items")
                        .Select(item => ReadMediaLink(page, Get(item, "src"))).Where(address => address != null).Distinct())
                    {
                        string name = Uri.UnescapeDataString(image.Segments.Last().Trim('/'));
                        AddEGalleryFile(package, image, title + "_" + (name.Length > 0 ? name : "image.jpg"));
                    }
            }
            return package.Files.Count == 0 ? null : new[] { package };
        }
        if (IsJavyNowPage(source))
        {
            var (page, playlists, title) = await ReadJavyNowPlaylists(source, token);
            if (playlists == null || playlists.Length == 0) return null;
            if (legacyStream == null)
            {
                var package = await DiscoverHlsPackage(page, playlists[0], title, destination, token, page);
                return package == null ? null : new[] { package };
            }
            var rendition = await RestorePublishedHlsSelection(legacyStream, page, playlists, title, destination, token);
            if (rendition == null) return null;
            var restored = new Package { Source = page, Destination = destination, Name = title };
            restored.Files.Add(rendition);
            return new[] { restored };
        }
        if (!expand) return null;
        string site = JavHdTodaySite(source);
        if (site == null || !JavHdTodayPost.IsMatch(source.AbsolutePath)) return null;
        return await DiscoverJavHdMirrors(JPublicAddress(source), site, destination, token);
    }

    private async Task<(Uri Media, string Title)> ReadJavHdTrailer(Uri page, string html, CancellationToken token)
    {
        var path = JavHdPathId.Match(page.AbsolutePath);
        string pathId = path.Groups["id"].Value;
        string apiId = JavHdApiId.Match(html).Groups["id"].Value;
        if (apiId.Length == 0 && pathId.Length == 0)
        {
            string queryId = HttpUtility.ParseQueryString(page.Query)["id"];
            if (long.TryParse(queryId ?? page.Segments.Last().Trim('/'), NumberStyles.None, CultureInfo.InvariantCulture, out long number))
                apiId = number.ToString(CultureInfo.InvariantCulture);
        }
        if (apiId.Length == 0 && pathId.Length == 0) return default;
        string endpoint = apiId.Length > 0 || path.Groups["kind"].Value.Equals("video", StringComparison.OrdinalIgnoreCase)
            ? "/en/player_api?is_trailer=1&videoId=" + (apiId.Length > 0 ? apiId : pathId)
            : "/en/player/" + pathId + "?is_trailer=1";
        using var response = await GetFollowing(new Uri(page, endpoint), token, (request, address) =>
        {
            if (address.Scheme != "https" || !IsPostVideoAddress(address, JavHd))
                throw new InvalidDataException("The player redirected outside the video provider.");
            request.Headers.Referrer = page;
        });
        if (!response.IsSuccessStatusCode) return default;
        string body = await ReadText(response.Content, token);
        if (!body.TrimStart().StartsWith("{", StringComparison.Ordinal)) return default;
        var metadata = Parse(body);
        string returnedId = Get(metadata, "id");
        if (string.IsNullOrEmpty(returnedId) || returnedId != apiId && returnedId != pathId) return default;
        var tracks = ArdObjects(metadata, "sources").Select(item => (Media: ReadMediaLink(page, Get(item, "src")),
            Height: int.TryParse(JVideoHeight.Match(Get(item, "label") ?? "").Value, out int height) ? height : 0));
        var selected = tracks.Where(item => item.Media != null && item.Height > 0 &&
            !FileNames.Extension(item.Media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(item => item.Height).FirstOrDefault();
        return (selected.Media, Get(metadata, "title"));
    }

    private async Task<HttpResponseMessage> OpenJavHdTrailer(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(file.Url), JavHd, token);
        var trailer = html == null ? default : await ReadJavHdTrailer(page, html, token);
        if (trailer.Media == null) throw new IOException("The provider did not publish a trailer.");
        var response = await GetFollowing(trailer.Media, token, (request, address) =>
        {
            if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("The trailer redirected to an invalid address.");
            if (address.Host == trailer.Media.Host) request.Headers.Referrer = page;
            range(request, address);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The provider returned a page instead of the trailer.");
        }
        return response;
    }

    private async Task<(Uri Page, Uri Playlist, string Title)> ReadJavyNowPlaylist(Uri source, CancellationToken token,
        Uri preferredPlaylist = null)
    {
        var (page, playlists, title) = await ReadJavyNowPlaylists(source, token);
        if (preferredPlaylist == null) return (page, playlists?.FirstOrDefault(), title);
        var matches = playlists?.Where(link => link.GetLeftPart(UriPartial.Path) == preferredPlaylist.GetLeftPart(UriPartial.Path))
            .Distinct().ToArray();
        var playlist = matches?.FirstOrDefault(link => link == preferredPlaylist) ??
            (matches?.Length == 1 ? matches[0] : null);
        return (page, playlist, title);
    }

    private async Task<(Uri Page, Uri[] Playlists, string Title)> ReadJavyNowPlaylists(Uri source, CancellationToken token)
    {
        string id = JavyNowId(source);
        if (id.Length == 0) return default;
        var start = JPublicAddress(source);
        var (page, html) = await ReadPublicVideoPost(start, JavyNow, token);
        if (html == null && !start.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase))
            (page, html) = await ReadPublicVideoPost(new Uri(start, "/video/" + id + "/"), JavyNow, token);
        if (html == null || JavyNowId(page) != id) return default;
        var blocks = JavyNowPacked.Matches(html).Cast<Match>().Select(DecodeJavyNowMarkup).Prepend(html);
        var playlists = blocks.SelectMany(markup => HPublishedVideo(page, markup)
            .Where(link => FileNames.Extension(link.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            .Concat(HMediaTag.Matches(markup).Cast<Match>().Select(match => match.Groups["attrs"].Value)
                .Where(attrs => ReadHtmlAttribute(attrs, "type").IndexOf("mpegurl", StringComparison.OrdinalIgnoreCase) >= 0)
                .Select(attrs => ReadMediaLink(page, ReadHtmlAttribute(attrs, "src"))).Where(IsPublishedFileDelivery)))
            .Distinct().ToArray();
        string title = Regex.Replace(EGalleryTitle(page, html), @"\s+JavyNow\z", "", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        return (page, playlists, title);
    }

    private static bool IsJavyNowPage(Uri address) => JavyNowId(address).Length > 0;

    private static string JavyNowId(Uri address)
    {
        if (!IsPostVideoAddress(address, JavyNow)) return "";
        var path = JavyNowWatch.Match(address.AbsolutePath);
        if (path.Success) return path.Groups["id"].Value;
        string query = HttpUtility.ParseQueryString(address.Query)["id"];
        return address.AbsolutePath.Equals("/video.php", StringComparison.OrdinalIgnoreCase) &&
            JFolderId.IsMatch(query ?? "") ? query : "";
    }

    private static string DecodeJavyNowMarkup(Match match)
    {
        if (!int.TryParse(match.Groups["base"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int radix) ||
            !int.TryParse(match.Groups["count"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
            radix is < 2 or > 62 || count <= 0) return "";
        string[] words;
        string body;
        try
        {
            words = Regex.Unescape(match.Groups["words"].Value).Split('|');
            body = Regex.Unescape(match.Groups["body"].Value);
        }
        catch (ArgumentException) { return ""; }
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
        return PackedAsciiWord.Replace(body, token =>
        {
            int index = 0;
            foreach (char letter in token.Value)
            {
                int digit = digits.IndexOf(letter);
                if (digit < 0 || digit >= radix || index >= count || index > (int.MaxValue - digit) / radix) return token.Value;
                index = index * radix + digit;
            }
            return index < count && index < words.Length && words[index].Length > 0 ? words[index] : token.Value;
        });
    }

    private static string JavHdTodaySite(Uri source) => IsPostVideoAddress(source, "javhd.today") ? "javhd.today" :
        IsPostVideoAddress(source, "javhdz.today") ? "javhdz.today" : null;

    private async Task<IReadOnlyList<Package>> DiscoverJavHdMirrors(Uri start, string site, string destination, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;
        var targets = new HashSet<Uri>();
        await AddPlayerLinks(page, html);
        foreach (var route in JavHdTodayMirror.Matches(html).Cast<Match>().Select(match => match.Value).Distinct().Take(100))
        {
            var (mirror, markup) = await ReadPublicVideoPost(new Uri(page, route), site, token);
            if (markup != null) await AddPlayerLinks(mirror, markup);
        }
        return await DiscoverBundleTargets(targets, destination, token);

        async Task AddPlayerLinks(Uri origin, string markup)
        {
            AddPublishedLinks(origin, markup);
            foreach (Match frame in HMediaTag.Matches(markup))
            {
                if (!frame.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase)) continue;
                string attrs = frame.Groups["attrs"].Value;
                var embed = ReadMediaLink(origin, ReadHtmlAttribute(attrs, "src"));
                if (embed == null) continue;
                if (ReadHtmlAttribute(attrs, "id") == "main-player" && embed.Host.StartsWith("player.", StringComparison.OrdinalIgnoreCase))
                {
                    var (player, body) = await ReadPublicVideoPost(embed, embed.Host, token);
                    if (body != null) AddPublishedLinks(player, body);
                }
                else if (JavHdTodaySite(embed) == null) targets.Add(embed);
            }
        }

        void AddPublishedLinks(Uri origin, string markup)
        {
            foreach (Match link in JavHdTodayScript.Matches(markup))
            {
                var address = ReadMediaLink(origin, link.Groups["url"].Value);
                if (address != null && JavHdTodaySite(address) == null) targets.Add(address);
            }
        }
    }
}
