using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri SubsourceOrigin = new("https://subsource.net/");
    private static readonly Uri SubsourceApi = new("https://api.subsource.net/v1/");
    private static readonly Uri SugarOrigin = new("https://www.sugarsync.com/");
    private static readonly Regex StudfilesPath = Route(@"/preview/(?<value>[0-9]+)");
    private static readonly Regex SubsourcePath = Route(@"/subtitle/(?<slug>[a-z0-9_-]+)/(?<language>[a-z0-9_-]+)/(?<id>[0-9]+)");
    private static readonly Regex SubsourceCollection = Route(@"/subtitles/(?<value>[a-z0-9_-]+)");
    private static readonly Regex SugarFile = Route(@"/pf/(?<value>D[0-9_]+)");
    private static readonly Regex SunoSong = Route(@"/(?:song|embed)/(?<value>[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12})");
    private static readonly Regex SugarInput = new(@"<input\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SugarValue = new("""
        ["']?(?<key>jsonPublicFileName|token)["']?\s*[:=]\s*["'](?<value>[^"']+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex StudyTitle = new("""
        \bpageTitle\s*=\s*["'](?<value>[^"']+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private enum SPublishedFile { Study, Subtitle, SugarSync, Suno }

    private static SPublishedFile? SPublishedProvider(Uri source)
    {
        if ((IsPostVideoAddress(source, "studfiles.net") || IsPostVideoAddress(source, "studfile.net") ||
            IsPostVideoAddress(source, "studfiles.ru")) && StudfilesPath.IsMatch(source.AbsolutePath)) return SPublishedFile.Study;
        if (IsPostVideoAddress(source, "subsource.net") && SubsourcePath.IsMatch(source.AbsolutePath)) return SPublishedFile.Subtitle;
        if (IsPostVideoAddress(source, "sugarsync.com") && SugarFile.IsMatch(source.AbsolutePath)) return SPublishedFile.SugarSync;
        if ((IsPostVideoAddress(source, "suno.com") || IsPostVideoAddress(source, "suno.ai")) && SunoSong.IsMatch(source.AbsolutePath)) return SPublishedFile.Suno;
        return null;
    }

    private async Task<Dictionary<string, object>> ReadSubtitleJson(string path, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(SubsourceApi, path));
        request.Headers.Referrer = SubsourceOrigin;
        request.Headers.TryAddWithoutValidation("Origin", SubsourceOrigin.GetLeftPart(UriPartial.Authority));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429)
        {
            var seconds = response.Headers.RetryAfter?.Delta?.TotalSeconds;
            throw new IOException(seconds > 0 ? $"SubSource rate limit reached. Try again in {Math.Ceiling(seconds.Value)} seconds." :
                "SubSource rate limit reached. Try again later.");
        }
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw new IOException($"SubSource returned HTTP {(int)response.StatusCode}.");
        return ReadProviderJsonObject(await ReadText(response.Content, token));
    }

    private async Task<Package> DiscoverSubtitles(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "subsource.net") || !SubsourceCollection.IsMatch(source.AbsolutePath)) return null;
        string slug = FilePageValue(SubsourceCollection, source.AbsolutePath);
        var data = await ReadSubtitleJson("subtitles/" + slug, token);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(Get(Map(data, "movie"), "title") ?? slug) };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in AlfafileRows(data, "subtitles"))
        {
            string link = Get(row, "link");
            if (link == null) continue;
            var address = ReadMediaLink(SubsourceOrigin, link);
            if (address != null && IsTakefileOrigin(SubsourceOrigin, address) && !SubsourcePath.IsMatch(address.AbsolutePath))
                address = ReadMediaLink(SubsourceOrigin, "/subtitle/" + link.TrimStart('/'));
            var route = address == null ? Match.Empty : SubsourcePath.Match(address.AbsolutePath);
            if (!route.Success || !IsTakefileOrigin(SubsourceOrigin, address)) continue;
            string id = route.Groups["id"].Value;
            if (!seen.Add(id)) continue;
            string fileName = $"{slug}_{Get(row, "language") ?? route.Groups["language"].Value}_{id}.zip";
            AddEGalleryFile(package, address, fileName, Number(row, "size"));
            package.Files.Last().HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumChunks: 1);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<(Uri Address, string Name, long? Size, CookieContainer Cookies)> ReadPublishedSFile(Uri source,
        SPublishedFile provider, CancellationToken token)
    {
        if (provider == SPublishedFile.Subtitle)
        {
            var route = SubsourcePath.Match(source.AbsolutePath);
            var data = await ReadSubtitleJson(source.AbsolutePath.TrimStart('/'), token);
            var subtitle = Map(data, "subtitle");
            string value = Get(subtitle, "download_token");
            if (value == null || !Regex.IsMatch(value, @"\A[a-zA-Z0-9_.=-]{1,2048}\z")) return default;
            var address = new Uri(SubsourceApi, "subtitle/download/" + Uri.EscapeDataString(value));
            return (address, route.Groups["slug"].Value + "-" + route.Groups["id"].Value + ".zip", Number(subtitle, "size"), null);
        }
        if (provider == SPublishedFile.SugarSync) return await ReadSugarShare(source, token);

        string host = FolderDomain(source);
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), host, token);
        if (html == null) return default;
        string title = EGalleryTitle(page, html);
        if (provider == SPublishedFile.Suno)
        {
            string song = FilePageValue(SunoSong, source.AbsolutePath);
            var audio = SMediaCandidates(page, html, false, true).Select(asset => asset.Address)
                .FirstOrDefault(address => address.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase));
            audio ??= new Uri("https://cdn1.suno.ai/" + song + ".mp3");
            return (audio, title + ".mp3", null, null);
        }

        string study = FilePageValue(StudfilesPath, source.AbsolutePath);
        string pageTitle = FilePageValue(StudyTitle, html);
        if (pageTitle.Length > 0) title = HttpUtility.HtmlDecode(pageTitle).Trim();
        var endpoint = new Uri($"https://{page.Host}/api/files.json.php?method=checkDownloadStatus&file_id={study}");
        var dataStudy = await ReadSProviderJson(endpoint, token) as Dictionary<string, object>;
        var file = ReadMediaLink(page, Get(dataStudy, "download_url"));
        return (file, Path.HasExtension(title) ? title : title + ".pdf", Number(dataStudy, "size"), null);
    }

    private async Task<(Uri Address, string Name, long? Size, CookieContainer Cookies)> ReadSugarShare(Uri source, CancellationToken token)
    {
        var share = new Uri(SugarOrigin, source.AbsolutePath);
        var jar = new CookieContainer();
        using var landing = await GetFollowing(share, token, (request, target) =>
        {
            if (!IsTakefileOrigin(SugarOrigin, target))
                throw new IOException("SugarSync redirected away from the share page.");
        });
        if (!landing.IsSuccessStatusCode) return default;
        var disposition = landing.Content.Headers.ContentDisposition;
        string direct = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"');
        if (!string.IsNullOrEmpty(direct)) return (share, direct, landing.Content.Headers.ContentLength, jar);
        if (landing.Headers.TryGetValues("Set-Cookie", out var headers))
            foreach (string value in headers)
                try { jar.SetCookies(share, value); }
                catch (CookieException) { }
        string session = jar.GetCookies(share)["JSESSIONID"]?.Value;
        string html = await ReadText(landing.Content, token);
        string input = SugarInput.Matches(html).Cast<Match>().Select(tag => tag.Groups["attributes"].Value)
            .FirstOrDefault(attrs => string.Equals(ReadHtmlAttribute(attrs, "id"), "someValuesId", StringComparison.OrdinalIgnoreCase));
        string pageValue = input == null ? null : ReadHtmlAttribute(input, "value");
        if (string.IsNullOrWhiteSpace(session) || string.IsNullOrEmpty(pageValue)) return default;
        var form = new Dictionary<string, string>
        {
            ["callCount"] = "1", ["page"] = share.AbsolutePath, ["httpSessionId"] = session, ["scriptSessionId"] = "",
            ["c0-scriptName"] = "publicLinkPage", ["c0-methodName"] = "landingPagePublicLink", ["c0-id"] = "0",
            ["c0-param0"] = "boolean:false", ["c0-param1"] = "boolean:false", ["c0-param2"] = "string:" + share.AbsoluteUri,
            ["c0-param3"] = "string:" + pageValue, ["batchId"] = "0"
        };
        var (_, payload) = await ReadScopedMemberPage(SugarOrigin,
            new Uri(SugarOrigin, "dwr/call/plaincall/publicLinkPage.landingPagePublicLink.dwr"), jar, token, form, "SugarSync",
            request => request.Headers.Referrer = share);
        var fields = SugarValue.Matches(payload).Cast<Match>().ToLookup(item => item.Groups["key"].Value, item => item.Groups["value"].Value,
            StringComparer.OrdinalIgnoreCase);
        string ticket = fields["token"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(ticket)) return default;
        var query = HttpUtility.ParseQueryString("");
        query["token"] = ticket;
        query["customData"] = ticket;
        query["_"] = "0." + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return (new UriBuilder(share) { Query = query.ToString() }.Uri,
            fields["jsonPublicFileName"].FirstOrDefault() ?? FilePageValue(SugarFile, source.AbsolutePath), null, jar);
    }

    private async Task<Package> DiscoverPublishedSFile(Uri source, string destination, CancellationToken token)
    {
        var provider = SPublishedProvider(source);
        if (provider == null) return null;
        var (address, name, size, _) = await ReadPublishedSFile(source, provider.Value, token);
        if (!IsPublishedFileDelivery(address)) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        AddEGalleryFile(package, JPublicAddress(source), name, size is > 0 ? size : null);
        bool resume = provider == SPublishedFile.Suno;
        package.Files[0].HttpPolicy = new SavedHttpPolicy(resume, false, 0, MaximumChunks: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenPublishedSFile(DownloadFile file, SPublishedFile provider,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (address, _, _, jar) = await ReadPublishedSFile(file.Url, provider, token);
        if (!IsPublishedFileDelivery(address)) throw new IOException("The provider did not renew the saved file.");
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new IOException("The provider returned an invalid file address.");
            request.Headers.Referrer = JPublicAddress(file.Url);
            if (jar != null && IsTakefileOrigin(SugarOrigin, target) && jar.GetCookieHeader(target) is { Length: > 0 } cookie)
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            if (provider == SPublishedFile.Suno) range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The provider returned a page instead of the requested file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedSPublishedFile(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia) return null;
        var provider = saved.EngineHost switch
        {
            "studfilesnet" => SPublishedFile.Study,
            "subsourcenet" or "subsourcenetcrawler" => SPublishedFile.Subtitle,
            "sugarsynccom" => SPublishedFile.SugarSync,
            _ => SPublishedFile.Suno
        };
        var page = SPublishedProvider(saved.Url) == provider ? saved.Url : SPublishedProvider(source) == provider ? source : null;
        if (page == null) return null;
        var package = await DiscoverPublishedSFile(page, destination, token);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Size.HasValue && SPublishedProvider(saved.Url) == provider)
            return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        return await ProbeQueuedFile(saved, current,
            (file, range, cancel) => OpenPublishedSFile(file, provider, range, cancel), token,
            SPublishedProvider(saved.Url) != provider && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}

