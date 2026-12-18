using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Udemy = "udemy.com";
    private static readonly Uri UdemyOrigin = new("https://www.udemy.com/");
    private static readonly Regex UdemyCoursePage = Route(@"/course/(?<slug>[a-z0-9-]+)(?:/learn(?:/lecture/(?<lecture>[0-9]{1,20}))?)?");
    private static readonly Regex UdemyNumber = new(@"\A[0-9]{1,20}\z");
    private static readonly Regex UdemyCourseId = new("""
        \bdata-course-id\s*=\s*["'](?<value>[0-9]{1,20})["']|(?:&quot;|")course_id(?:&quot;|")\s*:\s*(?<value>[0-9]{1,20})
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UdemySharePath = Route(@"/share/[a-z0-9_-]+");
    private static readonly Regex UdemyLegacyAsset = Route(@"/lecture_id/(?<value>[0-9]{1,20})");
    private const string UdemyLectureFields = "fields%5Blecture%5D=title,asset,download_url,supplementary_assets&fields%5Basset%5D=id,asset_type,title,filename,download_urls,is_downloadable,course_is_drmed";

    private static bool IsUdemyCourse(Uri source) => IsPostVideoAddress(source, Udemy) &&
        source.Host is Udemy or "www.udemy.com" && UdemyCoursePage.IsMatch(source.AbsolutePath);

    private static void SetUdemyAuthorization(HttpRequestMessage request, CookieContainer jar)
    {
        var address = request.RequestUri;
        if (!IsTakefileOrigin(UdemyOrigin, address)) return;
        string cookie = jar.GetCookieHeader(address);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        string access = jar.GetCookies(address)["access_token"]?.Value;
        if (!string.IsNullOrWhiteSpace(access) && !access.Any(char.IsWhiteSpace))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            request.Headers.TryAddWithoutValidation("X-Udemy-Authorization", "Bearer " + access);
        }
    }

    private async Task<Dictionary<string, object>> ReadUdemyApi(Uri address, CookieContainer jar, CancellationToken token)
    {
        if (!IsTakefileOrigin(UdemyOrigin, address)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        SetUdemyAuthorization(request, jar);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        return ReadProviderJsonObject(await ReadText(response.Content, token));
    }

    private async Task CheckUdemy(SavedAccount account, CancellationToken token)
    {
        var jar = SCookies(account, UdemyOrigin, Udemy);
        if (jar.Count == 0) throw new IOException("Enter your authorized Udemy browser session.");
        var data = await ReadUdemyApi(new Uri(UdemyOrigin, "api-2.0/contexts/me/?header=True&footer=True"), jar, token);
        var user = Map(data, "user");
        var header = Map(data, "header");
        if (string.IsNullOrWhiteSpace(Get(data, "email") ?? Get(user, "email") ?? Get(Map(header, "user"), "email")) &&
            !(Number(user, "id") is > 0 || Number(Map(header, "user"), "id") is > 0))
            throw new IOException("Udemy did not confirm the saved browser session.");
        account.EngineStatus = "Signed in";
        account.EngineUnlimitedTraffic = true;
    }

    private static bool SameUdemyId(Dictionary<string, object> asset, string id) => Get(asset, "id") == id;

    private static bool IsUdemyDownload(Uri target) =>
        IsPublishedFileDelivery(target) && !IsPlaylist(target);

    private static (Uri Address, string Name) PickUdemyDownload(Dictionary<string, object> asset, string lectureDownload, Uri page)
    {
        string kind = Get(asset, "asset_type") ?? "";
        if (string.Equals(Get(asset, "is_downloadable"), "false", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Get(asset, "course_is_drmed"), "true", StringComparison.OrdinalIgnoreCase) && kind.Equals("Video", StringComparison.OrdinalIgnoreCase))
            return default;
        var urls = Map(asset, "download_urls");
        var assetLinks = ArdObjects(urls, kind);
        if (assetLinks.Length == 0 && urls != null)
            assetLinks = urls.Keys.Where(key => key.Equals(kind, StringComparison.OrdinalIgnoreCase))
                .SelectMany(key => ArdObjects(urls, key)).ToArray();
        var address = assetLinks.OrderByDescending(link =>
                int.TryParse((Get(link, "label") ?? "").TrimEnd('p', 'P'), out int height) ? height : 0)
            .Select(link => ReadMediaLink(page, Get(link, "file") ?? Get(link, "url"))).FirstOrDefault(IsUdemyDownload);
        address ??= ReadMediaLink(page, lectureDownload ?? Get(asset, "download_url"));
        if (!IsUdemyDownload(address)) return default;

        string name = Get(asset, "filename") ?? Get(asset, "title");
        if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(address.Segments.Last().Trim('/'));
        if (FileNames.Extension(name).Length == 0)
        {
            string extension = FileNames.Extension(address.AbsolutePath);
            if (extension.Length == 0 && kind.Equals("Video", StringComparison.OrdinalIgnoreCase)) extension = ".mp4";
            name += extension;
        }
        return (address, FileNames.Safe(name));
    }

    private async Task<Dictionary<string, object>> ReadUdemyLecture(string course, string lecture, CookieContainer jar, CancellationToken token)
    {
        return await ReadUdemyApi(new Uri(UdemyOrigin,
            $"api-2.0/users/me/subscribed-courses/{course}/lectures/{lecture}?{UdemyLectureFields}"), jar, token);
    }

    private async Task<(Uri Address, string Name)> ReadUdemyResource(
        Uri page, string course, string lecture, string assetId, bool supplementary, CookieContainer jar, CancellationToken token)
    {
        if (supplementary)
        {
            var data = await ReadUdemyApi(new Uri(UdemyOrigin,
                $"api-2.0/users/me/subscribed-courses/{course}/lectures/{lecture}/supplementary-assets/{assetId}?fields%5Basset%5D=id,title,filename,asset_type,download_urls"),
                jar, token);
            var asset = Map(data, "asset") ?? data;
            return SameUdemyId(asset, assetId) ? PickUdemyDownload(asset, null, page) : default;
        }

        var lectureData = await ReadUdemyLecture(course, lecture, jar, token);
        var primary = Map(lectureData, "asset");
        return SameUdemyId(primary, assetId) ? PickUdemyDownload(primary, Get(lectureData, "download_url"), page) : default;
    }

    private static Uri UdemyAssetIdentity(string slug, string course, string lecture, string asset, bool supplementary)
    {
        return new UriBuilder(new Uri(UdemyOrigin, $"course/{slug}/learn/lecture/{lecture}"))
            { Fragment = $"course={course}&asset={asset}&material={(supplementary ? "1" : "0")}" }.Uri;
    }

    private async Task<Package> DiscoverUdemy(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Udemy } || !IsPostVideoAddress(source, Udemy)) return null;
        var jar = SCookies(account, UdemyOrigin, Udemy);
        if (jar.Count == 0) return null;
        if (source.Host is Udemy or "www.udemy.com" && UdemySharePath.IsMatch(source.AbsolutePath))
            (source, _) = await ReadScopedMemberPage(UdemyOrigin, new Uri(UdemyOrigin, source.PathAndQuery), jar, token, siteName: Udemy);
        if (!IsUdemyCourse(source)) return null;
        var route = UdemyCoursePage.Match(source.AbsolutePath);
        string slug = route.Groups["slug"].Value;
        string selected = route.Groups["lecture"].Value;
        if (!expand && selected.Length == 0) return null;
        var page = new Uri(UdemyOrigin, $"course/{slug}/");
        var (published, html) = await ReadScopedMemberPage(UdemyOrigin, page, jar, token, siteName: Udemy);
        if (!IsUdemyCourse(published) || ShareChallenge.IsMatch(html)) return null;
        string course = FilePageValue(UdemyCourseId, html);
        if (!UdemyNumber.IsMatch(course)) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(published, html), Account = account };
        if (selected.Length > 0)
        {
            await AddUdemyLecture(package, slug, course, selected, "", jar, token);
            return package.Files.Count > 0 ? package : null;
        }

        string cursorPath = $"api-2.0/courses/{course}/subscriber-curriculum-items";
        var next = new Uri(UdemyOrigin, cursorPath + "?page_size=100&" + UdemyLectureFields);
        var visited = new HashSet<Uri>();
        var lectures = new HashSet<string>();
        string chapter = "";
        while (next != null && visited.Add(next))
        {
            var curriculum = await ReadUdemyApi(next, jar, token);
            foreach (var item in ArdObjects(curriculum, "results"))
            {
                string itemId = Get(item, "id") ?? "";
                if (Get(item, "_class") == "chapter")
                    chapter = FileNames.Safe(Get(item, "title") ?? "");
                if (Get(item, "_class") == "lecture" && UdemyNumber.IsMatch(itemId) && lectures.Add(itemId))
                    await AddUdemyLecture(package, slug, course, itemId, chapter, jar, token);
            }
            string continuation = Get(curriculum, "next");
            next = !string.IsNullOrWhiteSpace(continuation) && Uri.TryCreate(UdemyOrigin, continuation, out var following) &&
                IsTakefileOrigin(UdemyOrigin, following) && following.AbsolutePath.TrimEnd('/') == "/" + cursorPath ? following : null;
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task AddUdemyLecture(Package package, string slug, string course, string lecture, string chapter,
        CookieContainer jar, CancellationToken token)
    {
        var data = await ReadUdemyLecture(course, lecture, jar, token);
        var page = new Uri(UdemyOrigin, $"course/{slug}/learn/lecture/{lecture}");
        var primary = Map(data, "asset");
        string primaryId = Get(primary, "id") ?? "";
        if (UdemyNumber.IsMatch(primaryId))
        {
            var download = PickUdemyDownload(primary, Get(data, "download_url"), page);
            if (download.Address != null) AddUdemyFile(package, slug, course, lecture, primaryId, false, download.Name, chapter);
        }
        var seen = new HashSet<string>();
        foreach (var material in ArdObjects(data, "supplementary_assets"))
        {
            string id = Get(material, "id") ?? "";
            if (!UdemyNumber.IsMatch(id) || !seen.Add(id)) continue;
            var download = PickUdemyDownload(material, null, page);
            if (download.Address == null) download = await ReadUdemyResource(page, course, lecture, id, true, jar, token);
            if (download.Address != null) AddUdemyFile(package, slug, course, lecture, id, true, download.Name, chapter);
        }
    }

    private static void AddUdemyFile(Package package, string slug, string course, string lecture, string asset, bool supplementary,
        string name, string chapter)
    {
        AddEGalleryFile(package, UdemyAssetIdentity(slug, course, lecture, asset, supplementary), name);
        var file = package.Files[package.Files.Count - 1];
        file.RequiresAccount = true;
        file.RelativeFolder = supplementary ? Path.Combine(chapter, "Resources") : chapter;
    }

    private async Task<HttpResponseMessage> OpenUdemy(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var jar = SCookies(account, UdemyOrigin, Udemy);
        if (jar.Count == 0) throw new IOException("Select your authorized Udemy browser session for this course.");
        var identity = HttpUtility.ParseQueryString(file.Url.Fragment.TrimStart('#'));
        string course = identity["course"] ?? "", asset = identity["asset"] ?? "";
        string lecture = UdemyCoursePage.Match(file.Url.AbsolutePath).Groups["lecture"].Value;
        if (!UdemyNumber.IsMatch(course) || !UdemyNumber.IsMatch(asset) || !UdemyNumber.IsMatch(lecture))
            throw new IOException("The saved Udemy resource could not be identified.");
        var page = JPublicAddress(file.Url);
        bool supplementary = identity["material"] == "1";
        var (delivery, _) = await ReadUdemyResource(page, course, lecture, asset, supplementary, jar, token);
        if (delivery == null && supplementary)
        {
            var data = await ReadUdemyLecture(course, lecture, jar, token);
            var item = ArdObjects(data, "supplementary_assets").FirstOrDefault(row => SameUdemyId(row, asset));
            (delivery, _) = PickUdemyDownload(item, null, page);
        }
        if (delivery == null) throw new IOException("Udemy did not provide an authorized download for this resource.");

        var response = await GetFollowing(delivery, token, (request, target) =>
        {
            if (!IsUdemyDownload(target)) throw new InvalidDataException("The Udemy download redirected to an unsupported address.");
            request.Headers.Referrer = page;
            SetUdemyAuthorization(request, jar);
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            response.Dispose();
            throw new IOException("Udemy returned a page instead of the course resource.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedUdemy(DownloadFile file, Uri source, SavedAccount account, CancellationToken token)
    {
        if (!IsUdemyCourse(source) || account is not { Enabled: true, Provider: Udemy }) return null;
        var data = ReadQueuedProperties(file);
        var route = UdemyCoursePage.Match(source.AbsolutePath);
        string slug = route.Groups["slug"].Value;
        string course = Get(data, "course_id") ?? "";
        string lecture = Get(data, "lecture_id") ?? "";
        string asset = IsPostVideoAddress(file.Url, Udemy) ? FilePageValue(UdemyLegacyAsset, file.Url.AbsolutePath) : "";
        if (asset.Length == 0 && file.Url is { } legacy && IsWeb(legacy) && legacy.IsDefaultPort &&
            legacy.UserInfo.Length == 0 && legacy.Host == "udemydecrypted.com")
            asset = FilePageValue(UdemyLegacyAsset, legacy.AbsolutePath);
        if (!UdemyNumber.IsMatch(course) || !UdemyNumber.IsMatch(lecture) || !UdemyNumber.IsMatch(asset)) return null;

        var jar = SCookies(account, UdemyOrigin, Udemy);
        if (jar.Count == 0) return null;
        try
        {
            var entry = await ReadUdemyLecture(course, lecture, jar, token);
            bool supplementary = !SameUdemyId(Map(entry, "asset"), asset);
            var address = UdemyAssetIdentity(slug, course, lecture, asset, supplementary);
            var (delivery, _) = await ReadUdemyResource(source, course, lecture, asset, supplementary, jar, token);
            if (delivery == null) return null;
            return new DownloadFile
            {
                Url = address, Name = file.Name, Category = file.Category, Size = file.Size, RequiresAccount = true,
                Checksum = QueuedChecksum(file, data)
            };
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }
}
