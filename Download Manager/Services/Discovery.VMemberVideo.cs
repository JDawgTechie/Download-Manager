using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Fc2Video = "video.fc2.com";
    private const string LaxdVideo = "video.laxd.com";
    private const string VideoBox = "videobox.com";
    private static readonly Uri VideoBoxWeb = new("https://www.videobox.com/");
    private static readonly Regex Fc2Content = Route(@"/(?<lang>[a-z]{2}/)?(?<adult>a/)?content/(?<id>[a-zA-Z0-9_]{1,96})");
    private static readonly Regex Fc2Flash = Route(@"/(?<lang>[a-z]{2}/)?(?<adult>a/)?flv2\.swf");
    private static readonly Regex Fc2Id = new(@"\A[a-zA-Z0-9_]{1,96}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Fc2Profile = Route(@"/(?:a/)?account/[0-9]+");
    private static readonly Regex Fc2Token = new("""["']ae["']\s*,\s*["'](?<value>[a-fA-F0-9]{32})["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VideoMemberSignOut = new("""\bhref\s*=\s*["'][^"']*/logout(?:\.php|/)?(?:\?[^"']*)?["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex VideoBoxFlash = Route(@"/(?:[^/]+/)*flashPage/(?<value>[0-9]+)");
    private static readonly Regex VideoBoxId = new(@"\A[0-9]{1,20}\z", RegexOptions.CultureInvariant);
    private static readonly Regex VideoBoxQuality = new(@"\A[0-9]{2,4}p\z", RegexOptions.CultureInvariant);
    private static readonly Regex VideoBoxJsonp = new(
        @"\A\s*metai\.(?:buildMovieDetails|buildDownloadLinks)\s*\((?<value>\{[\s\S]*\})\s*\)\s*;?\s*\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string Fc2VideoProvider(Uri address) =>
        IsPostVideoAddress(address, Fc2Video) || IsPostVideoAddress(address, "xiaojiadianvideo.asia") ||
        IsPostVideoAddress(address, "jinniumovie.be") ? Fc2Video :
        IsPostVideoAddress(address, LaxdVideo) ? LaxdVideo : null;

    private static Uri Fc2Canonical(Uri source)
    {
        string provider = Fc2VideoProvider(source);
        if (provider == null) return null;
        var match = Fc2Content.Match(source.AbsolutePath);
        string id = match.Groups["id"].Value;
        if (!match.Success)
        {
            match = Fc2Flash.Match(source.AbsolutePath);
            if (!match.Success || provider == LaxdVideo) return null;
            id = HttpUtility.ParseQueryString(source.Query)["i"];
        }
        if (!Fc2Id.IsMatch(id ?? "") || provider == LaxdVideo && !match.Groups["adult"].Success) return null;
        return new Uri("https://" + provider + "/" + match.Groups["lang"].Value + match.Groups["adult"].Value + "content/" + id);
    }

    private static string VideoBoxMovie(Uri source)
    {
        if (!IsPostVideoAddress(source, VideoBox)) return null;
        string id = source.AbsolutePath.TrimEnd('/') == "/movie-details"
            ? HttpUtility.ParseQueryString(source.Query)["contentId"] : FilePageValue(VideoBoxFlash, source.AbsolutePath);
        return VideoBoxId.IsMatch(id ?? "") ? id : null;
    }

    private static bool IsVVideoMemberProvider(string provider) => provider is Fc2Video or LaxdVideo or VideoBox;

    internal static bool IsVVideoForAccount(Uri source, string provider) => provider == VideoBox ? VideoBoxMovie(source) != null :
        (provider is Fc2Video or LaxdVideo) && Fc2VideoProvider(source) == provider &&
        (Fc2Canonical(source) != null || Fc2Profile.IsMatch(source.AbsolutePath));

    private async Task<CookieContainer> OpenVVideoSession(SavedAccount account, CancellationToken token)
    {
        string site = account.Provider;
        var origin = site == VideoBox ? VideoBoxWeb : new Uri("https://" + site + "/");
        var jar = SCookies(account, origin, site);
        if (jar.Count == 0)
        {
            if (site != VideoBox)
                throw new IOException($"Sign in to {site} in your browser and enter the resulting session cookies.");
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "login"), jar, token, siteName: site);
            var (action, form) = ReadRegionalForm(origin, page, html, (_, fields) =>
                HasPublishedFormField(fields, "username") && HasPublishedFormField(fields, "password"));
            if (action == null) throw new IOException("Sign in to VideoBox in your browser and enter the resulting session cookies.");
            form["username"] = account.Name;
            form["password"] = account.Secret();
            await ReadScopedMemberPage(origin, action, jar, token, form, site);
        }
        string profile = site == VideoBox ? "member/home" : site == LaxdVideo ? "en/" : "";
        var (_, signedIn) = await ReadScopedMemberPage(origin, new Uri(origin, profile), jar, token, siteName: site);
        if (!VideoMemberSignOut.IsMatch(signedIn) || ShareChallenge.IsMatch(signedIn))
            throw new IOException($"{site} did not confirm the saved session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<(Uri Page, Uri Asset, string Title)> ReadFc2Video(Uri source, SavedAccount account, CancellationToken token,
        CookieContainer existingSession = null)
    {
        var page = Fc2Canonical(source);
        if (page == null || account != null && (!account.Enabled || account.Provider != page.Host)) return default;
        string provider = page.Host;
        var origin = new Uri(page.GetLeftPart(UriPartial.Authority) + "/");
        var jar = existingSession ?? (account == null ? new CookieContainer() : await OpenVVideoSession(account, token));
        var (publication, markup) = await ReadScopedMemberPage(origin, page, jar, token, siteName: provider);
        if (ShareChallenge.IsMatch(markup) || Fc2Canonical(publication) == null) return default;
        string name = EGalleryTitle(publication, markup);
        string access = FilePageValue(Fc2Token, markup);
        if (access.Length == 0)
        {
            var direct = SMediaCandidates(publication, markup, false, false).OrderByDescending(item => item.Height)
                .Select(item => item.Address).FirstOrDefault();
            return (publication, direct, name);
        }

        string id = Fc2Content.Match(publication.AbsolutePath).Groups["id"].Value;
        void PrepareRequest(HttpRequestMessage request)
        {
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Referrer = publication;
            request.Headers.TryAddWithoutValidation(provider == Fc2Video ? "X-FC2-Video-Access-Token" : "X-LAXD-Video-Access-Token", access);
        }

        var (_, details) = await ReadScopedMemberPage(origin, new Uri(origin, $"api/v3/videoplayer/{id}?{access}=1&tk=&fs=0"),
            jar, token, siteName: provider, headers: PrepareRequest);
        var data = ReadProviderJsonObject(details);
        string title = Get(data, "title");
        if (!string.IsNullOrWhiteSpace(title)) name = FileNames.Safe(WebUtility.HtmlDecode(title));
        var (_, sources) = await ReadScopedMemberPage(origin, new Uri(origin, $"api/v3/videoplaylist/{id}?sh=1&fs=0"),
            jar, token, siteName: provider, headers: PrepareRequest);
        var list = Map(ReadProviderJsonObject(sources), "playlist");
        var asset = new[] { "hq", "nq", "lq", "master" }.Select(key => ReadMediaLink(publication, Get(list, key)))
            .FirstOrDefault(IsPublishedFileDelivery);
        return (publication, asset, name);
    }

    private async Task<Package> DiscoverFc2Video(Uri source, string destination, SavedAccount account, CancellationToken token,
        CookieContainer session = null)
    {
        var (page, asset, title) = await ReadFc2Video(source, account, token, session);
        if (asset == null) return null;
        Package package;
        if (IsPlaylist(asset))
            package = await DiscoverHlsPackage(page, asset, title, destination, token, page);
        else
        {
            package = new Package { Source = page, Name = title, Destination = destination };
            AddEGalleryFile(package, page, title.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? title : title + ".mp4");
        }
        if (package == null) return null;
        package.Account = account;
        foreach (var file in package.Files) BindFileToAccount(file, account);
        return package;
    }

    private async Task<IReadOnlyList<Package>> DiscoverFc2Profile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string provider = Fc2VideoProvider(source);
        if (provider == null || !Fc2Profile.IsMatch(source.AbsolutePath) ||
            account != null && (!account.Enabled || account.Provider != provider)) return null;
        var origin = new Uri("https://" + provider + "/");
        string path = source.AbsolutePath.TrimEnd('/') + "/content";
        var page = new Uri(origin, path);
        var session = account == null ? new CookieContainer() : await OpenVVideoSession(account, token);
        var found = new HashSet<Uri>();
        var pages = new HashSet<Uri>();
        var packages = new List<Package>();
        while (page != null && pages.Count < 100 && pages.Add(page))
        {
            var (listing, html) = await ReadScopedMemberPage(origin, page, session, token, siteName: provider);
            if (ShareChallenge.IsMatch(html)) break;
            var links = SPageLinks(listing, html).ToList();
            foreach (var target in links.Select(Fc2Canonical).Where(item => item != null && item.Host == provider))
            {
                if (!found.Add(target)) continue;
                try
                {
                    var package = await DiscoverFc2Video(target, destination, account, token, session);
                    if (package != null) packages.Add(package);
                }
                catch (IOException) when (!token.IsCancellationRequested) { }
            }
            page = links.FirstOrDefault(next => IsTakefileOrigin(origin, next) && next.AbsolutePath == path &&
                HttpUtility.ParseQueryString(next.Query)["page"] != null && !pages.Contains(next));
        }
        return packages.Count > 0 ? packages : null;
    }

    private sealed record VideoBoxOption(string Id, string Quality, Uri Asset, long? Size, string Title);

    private async Task<Dictionary<string, object>> ReadVideoBoxJson(string route, string callback, SavedAccount account,
        CookieContainer session, CancellationToken token)
    {
        string key = session.GetCookies(VideoBoxWeb)["JSESSIONID"]?.Value;
        if (string.IsNullOrWhiteSpace(key)) throw new IOException("VideoBox did not provide an active session key.");
        var query = HttpUtility.ParseQueryString("");
        query["x-user-name"] = account.Name;
        query["x-session-key"] = key;
        query["callback"] = callback;
        using var request = new HttpRequestMessage(HttpMethod.Get, new UriBuilder(new Uri(VideoBoxWeb, route)) { Query = query.ToString() }.Uri);
        string cookie = session.GetCookieHeader(request.RequestUri);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        string body = await ReadText(response.Content, token);
        var match = VideoBoxJsonp.Match(body);
        return ReadProviderJsonObject(match.Success ? match.Groups["value"].Value : body);
    }

    private async Task<List<VideoBoxOption>> ReadVideoBoxOptions(Uri source, SavedAccount account, CancellationToken token)
    {
        string movie = VideoBoxMovie(source);
        if (movie == null || account is not { Enabled: true, Provider: VideoBox }) return new List<VideoBoxOption>();
        var jar = await OpenVVideoSession(account, token);
        var details = ArdObjects(await ReadVideoBoxJson($"content/details/generate/{movie}/content-column.json",
            "metai.buildMovieDetails", account, jar, token), "details").FirstOrDefault();
        if (details == null || !ArdFlag(details, "canDownload")) return new List<VideoBoxOption>();
        string title = Get(details, "name") ?? movie;
        var results = new List<VideoBoxOption>();
        var sections = ArdObjects(details, "scenes").Select(row => (Id: Get(row, "id"), Title: Get(row, "name")))
            .Where(row => VideoBoxId.IsMatch(row.Id ?? "") && row.Id != movie).Prepend((Id: movie, Title: title));
        foreach (var (id, label) in sections.GroupBy(row => row.Id, StringComparer.Ordinal).Select(group => group.First()))
        {
            var options = await ReadVideoBoxJson($"content/download/options/{id}.json", "metai.buildDownloadLinks", account, jar, token);
            foreach (var row in ArdObjects(options, "content"))
            {
                string quality = Get(row, "res");
                var asset = ReadMediaLink(VideoBoxWeb, Get(row, "url"));
                if (asset != null && VideoBoxQuality.IsMatch(quality ?? "") && !IsPlaylist(asset))
                    results.Add(new VideoBoxOption(id, quality, asset, Number(row, "size") ?? ReadPublishedSize(Get(row, "size")), label ?? title));
            }
        }
        return results;
    }

    private async Task<Package> DiscoverVideoBox(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var options = await ReadVideoBoxOptions(source, account, token);
        if (options.Count == 0) return null;
        var package = new Package { Source = new UriBuilder(source) { Fragment = "" }.Uri, Destination = destination, Account = account, Name = options[0].Title };
        foreach (var item in options.GroupBy(row => (row.Id, row.Quality)).Select(group => group.First()))
        {
            var address = new UriBuilder(package.Source) { Fragment = item.Id + "-" + item.Quality }.Uri;
            AddEGalleryFile(package, address, item.Title + "_" + item.Quality + ".mp4", item.Size);
            BindFileToAccount(package.Files.Last(), account);
        }
        return package;
    }

    private async Task<HttpResponseMessage> OpenVVideoMember(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false)
            throw new IOException("Select the saved account for this video.");
        if (VideoBoxMovie(file.Url) != null)
        {
            var options = await ReadVideoBoxOptions(file.Url, account, token);
            var matching = options.FirstOrDefault(item => file.Url.Fragment == $"#{item.Id}-{item.Quality}" &&
                (!file.Size.HasValue || file.Size == item.Size));
            if (matching == null) throw new IOException("VideoBox no longer offers the saved download.");
            return await OpenKFileDelivery(file, matching.Asset, range, token, VideoBoxWeb);
        }
        if (file.RequiresAccount && (account is not { Enabled: true } || account.Provider != Fc2VideoProvider(file.Url)))
            throw new IOException("Select the saved account for this video.");
        var (page, asset, _) = await ReadFc2Video(file.Url, file.RequiresAccount ? account : null, token);
        if (asset == null || IsPlaylist(asset)) throw new IOException("The video service did not renew the progressive file.");
        return await OpenKFileDelivery(file, asset, range, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedVVideoMember(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account is not { Enabled: true } ||
            file.Dash != null || file.Hds != null) return null;
        try
        {
            var old = ReadQueuedProperties(file);
            bool IsPage(Uri address) => VideoBoxMovie(address) != null || Fc2Canonical(address) != null;
            var original = DirectHttpAddress(Get(old, "originalurl"));
            var page = IsPage(file.Url) ? file.Url : IsPage(original) ? original : source;
            bool box = VideoBoxMovie(page) != null;
            var package = box ? await DiscoverVideoBox(page, destination, account, token) :
                await DiscoverFc2Video(page, destination, account, token);
            if (!box && (file.Hls != null || file.Size is not > 0 && package?.Files.Any(candidate => candidate.Hls != null) == true))
                return MatchQueuedHlsVariant(file, package);
            var matches = package?.Files.Where(candidate => !candidate.HasSegmentedMedia &&
                (box && !string.IsNullOrWhiteSpace(Get(old, "sceneid")) && !string.IsNullOrWhiteSpace(Get(old, "quality"))
                    ? candidate.Url.Fragment == "#" + Get(old, "sceneid") + "-" + Get(old, "quality")
                    : string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
            if (matches?.Length != 1) return null;
            var candidate = matches[0];
            candidate.Name = file.Name;
            candidate.RelativeFolder = file.RelativeFolder;
            if (box || page == file.Url && candidate.Size.HasValue)
                return RestoreIdentifiedQueuedFile(file, candidate, QueuedChecksum(file, old));
            if (file.Size is not > 0 && page == file.Url)
                return RestoreIdentifiedQueuedFile(file, candidate, QueuedChecksum(file, old));
            return await ProbeQueuedFile(file, candidate,
                (item, range, cancel) => OpenVVideoMember(item, account, range, cancel), token,
                !IsPage(file.Url) && IsPublishedFileDelivery(file.Url) ? file.Url : null);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
        {
            return null;
        }
    }
}
