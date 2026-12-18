using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Pluralsight = "pluralsight.com";
    private static readonly Uri PluralsightOrigin = new("https://app.pluralsight.com/");
    private static readonly Regex PluralCourse = Route(@"/(?:library/)?courses/(?<value>[a-z0-9_-]+)(?:/table-of-contents)?");
    private static readonly Regex PluralCourseId = Route(@"/video-courses/(?<value>[a-f0-9-]+)");
    private static readonly Regex PluralClip = Route(@"/clips?/(?<value>[a-f0-9-]+)");
    private static readonly Regex PluralCaption = Route(@"/transcript/api/v1/caption/webvtt/(?<id>[a-f0-9-]+)/(?<version>[a-z0-9_.-]+)/[a-z-]+");
    private static readonly Regex PluralIdentifier = new(@"\A[a-f0-9-]{1,60}\z", RegexOptions.IgnoreCase);
    private static readonly Regex PluralVersion = new(@"\A[a-z0-9_.-]{1,120}\z", RegexOptions.IgnoreCase);
    private readonly SavedHttpSpacing pluralPlayback = new();

    internal static bool IsPluralsightSource(Uri address) => IsPostVideoAddress(address, Pluralsight) &&
        (PluralCourse.IsMatch(address.AbsolutePath) || PluralCourseId.IsMatch(address.AbsolutePath) ||
         PluralClip.IsMatch(address.AbsolutePath) || PluralCaption.IsMatch(address.AbsolutePath) ||
         address.AbsolutePath == "/course-player" && address.Query.Length > 1);

    private static CookieContainer PluralSession(SavedAccount account)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true, Provider: Pluralsight }) return jar;
        string secret = account.Secret() ?? "";
        if (!IsAbbyWintersCookie(secret) && !secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            throw new IOException("Save the browser session from a signed-in Pluralsight account.");
        ImportTakefileSession(jar, PluralsightOrigin, secret, Pluralsight);
        return jar;
    }

    private async Task<Dictionary<string, object>> PluralJson(string route, CookieContainer jar, CancellationToken token)
    {
        var (_, json) = await ReadScopedMemberPage(PluralsightOrigin, new Uri(PluralsightOrigin, route), jar, token,
            siteName: "Pluralsight", headers: request => request.Headers.Accept.ParseAdd("application/json"));
        return ReadProviderJsonObject(json) ?? throw new IOException("Pluralsight did not return the requested course data.");
    }

    private async Task CheckPluralsight(SavedAccount account, CancellationToken token)
    {
        var profile = await PluralJson("subscription-lifecycle/api/bootstrap", PluralSession(account), token);
        var subscription = Map(Map(Map(profile, "data"), "applicationData"), "subscriptionAccount") ?? profile;
        if (!subscription.ContainsKey("subscriptions")) throw new IOException("Pluralsight did not accept the saved browser session.");
        var active = AlfafileRows(subscription, "subscriptions").Any(row =>
            DateTimeOffset.TryParse(Get(row, "termEndDate"), out var date) && date > DateTimeOffset.UtcNow);
        account.EngineStatus = active ? "Active subscription" : "Signed in";
    }

    private static Uri PluralPlayer(string clip, string version)
    {
        var query = HttpUtility.ParseQueryString("");
        query["clipId"] = clip;
        if (PluralVersion.IsMatch(version ?? "")) query["versionId"] = version;
        return new Uri(PluralsightOrigin, "course-player?" + query);
    }

    private async Task<Package> DiscoverPluralsight(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPluralsightSource(source) || account != null && account.Provider != Pluralsight) return null;
        var jar = PluralSession(account);
        var query = HttpUtility.ParseQueryString(source.Query);
        string clip = query["clipId"] ?? FilePageValue(PluralClip, source.AbsolutePath);
        string course = query["courseId"] ?? FilePageValue(PluralCourseId, source.AbsolutePath);
        var caption = PluralCaption.Match(source.AbsolutePath);
        var package = new Package { Source = source, Destination = destination, Account = account, Name = "Pluralsight" };
        if (caption.Success)
        {
            AddEGalleryFile(package, new Uri(PluralsightOrigin, source.PathAndQuery), caption.Groups["id"].Value + ".vtt");
            BindFileToAccount(package.Files[0], account);
            package.Files[0].HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false);
            return package;
        }
        if (clip.Length == 0 && course.Length == 0)
        {
            string slug = FilePageValue(PluralCourse, source.AbsolutePath);
            if (slug.Length == 0) return null;
            course = Get(await PluralJson("learner/content/courses/" + Uri.EscapeDataString(slug), jar, token), "courseId") ?? "";
        }
        string selector = PluralIdentifier.IsMatch(clip) ? "clip/" + clip :
            PluralIdentifier.IsMatch(course) ? "course/" + course : null;
        if (selector == null) return null;
        var data = await PluralJson("course-player/api/v1/table-of-contents/" + selector, jar, token);
        package.Name = FileNames.Safe(Get(data, "title") ?? package.Name);
        int moduleIndex = 0;
        foreach (var module in AlfafileRows(data, "modules"))
        {
            int itemIndex = 0;
            string folder = (++moduleIndex).ToString("00") + " " + FileNames.Safe(Get(module, "title") ?? "Module");
            foreach (var item in AlfafileRows(module, "contentItems"))
            {
                string name = (++itemIndex).ToString("00") + " " + FileNames.Safe(Get(item, "title") ?? "Item");
                string id = Get(item, "id");
                string version = Get(item, "version");
                if (clip.Length > 0 && !string.Equals(id, clip, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(Get(item, "type"), "link", StringComparison.OrdinalIgnoreCase))
                {
                    var link = ReadMediaLink(PluralsightOrigin, Get(item, "url"));
                    if (!IsPublishedFileDelivery(link)) continue;
                    AddItem(link, name + FileNames.Extension(link.AbsolutePath), folder, false);
                }
                else if (string.Equals(Get(item, "type"), "clip", StringComparison.OrdinalIgnoreCase) && PluralIdentifier.IsMatch(id ?? ""))
                {
                    AddItem(PluralPlayer(id, version), name + ".mp4", folder, true);
                    string hasCaptions = Get(item, "hasCaptions") ?? Get(data, "courseHasCaptions");
                    if (PluralVersion.IsMatch(version ?? "") && string.Equals(hasCaptions, "true", StringComparison.OrdinalIgnoreCase))
                        AddItem(new Uri(PluralsightOrigin, "transcript/api/v1/caption/webvtt/" + id + "/" + version + "/en/"),
                            name + ".vtt", folder, account != null);
                }
            }
        }
        return package.Files.Count == 0 ? null : package;

        void AddItem(Uri address, string name, string folder, bool requiresAccount)
        {
            AddEGalleryFile(package, address, name);
            var file = package.Files.Last();
            file.RequiresAccount = requiresAccount;
            if (requiresAccount) BindFileToAccount(file, account);
            file.RelativeFolder = clip.Length == 0 ? folder : null;
            bool resume = !PluralCaption.IsMatch(address.AbsolutePath);
            file.HttpPolicy = new SavedHttpPolicy(resume, false, 0, MaximumActiveFiles: 1, MaximumChunks: 1, ProbeRanges: resume);
        }
    }

    private async Task<DownloadFile> ResolveQueuedPluralsight(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != Pluralsight ||
            saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = IsPluralsightSource(saved.Url) ? saved.Url : IsPluralsightSource(source) ? source : null;
        if (page == null) return null;

        if (PluralCaption.IsMatch(page.AbsolutePath))
        {
            if (!IsPluralsightSource(saved.Url) || saved.Url.PathAndQuery != page.PathAndQuery) return null;
            var captions = await DiscoverPluralsight(page, destination, account, token);
            var current = captions?.Files.SingleOrDefault();
            if (current == null) return null;
            using var response = await OpenPluralsight(current, account, (_, _) => { }, token);
            current.Name = saved.Name;
            current.RelativeFolder = saved.RelativeFolder;
            current.Size = response.Content.Headers.ContentLength;
            return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        }

        var query = HttpUtility.ParseQueryString(page.Query);
        string id = query["clipId"] ?? FilePageValue(PluralClip, page.AbsolutePath);
        string version = query["versionId"];
        if (account is not { Enabled: true, Provider: Pluralsight } || !PluralIdentifier.IsMatch(id)) return null;
        var package = await DiscoverPluralsight(page, destination, account, token);
        var matches = package?.Files.Where(file => file.Url.AbsolutePath == "/course-player" &&
            HttpUtility.ParseQueryString(file.Url.Query)["clipId"] == id &&
            (string.IsNullOrEmpty(version) || HttpUtility.ParseQueryString(file.Url.Query)["versionId"] == version) &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches?.Length != 1 ? null : await ProbeQueuedFile(saved, matches[0],
            (file, range, cancellation) => OpenPluralsight(file, account, range, cancellation), token);
    }

    private async Task<HttpResponseMessage> OpenPluralsight(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, Pluralsight);
        var jar = PluralSession(account);
        var page = file.Url;
        if (PluralCaption.IsMatch(page.AbsolutePath))
        {
            if (file.RequiresAccount && account is not { Enabled: true, Provider: Pluralsight })
                throw new IOException("Select the saved Pluralsight account for these captions.");
            var (address, caption) = await ReadScopedMemberPage(PluralsightOrigin, page, jar, token, siteName: "Pluralsight");
            if (!PluralCaption.IsMatch(address.AbsolutePath) || !caption.TrimStart('\uFEFF', ' ', '\r', '\n').StartsWith("WEBVTT", StringComparison.Ordinal))
                throw new IOException("Pluralsight did not publish the selected captions.");
            return PixivText(caption, "text/vtt");
        }
        if (account is not { Enabled: true, Provider: Pluralsight })
            throw new IOException("Select the saved Pluralsight account for this lesson.");
        var query = HttpUtility.ParseQueryString(page.Query);
        string clipId = query["clipId"] ?? "";
        string version = query["versionId"] ?? "";
        if (!PluralIdentifier.IsMatch(clipId) || version.Length > 0 && !PluralVersion.IsMatch(version))
            throw new IOException("The saved Pluralsight lesson is invalid.");
        var endpoint = new Uri(PluralsightOrigin, "video/clips/v3/viewclip");
        pluralPlayback.IncreaseInterval(8000);
        foreach (string quality in new[] { "1280x720", "1024x768" })
        {
            var payload = new JavaScriptSerializer().Serialize(new { boundedContext = "course", clipId, mediaType = "mp4",
                quality, online = true, versionId = version });
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.Referrer = page;
            request.Headers.TryAddWithoutValidation("Origin", PluralsightOrigin.GetLeftPart(UriPartial.Authority));
            request.Headers.TryAddWithoutValidation("x-team", "video-services");
            string cookie = jar.GetCookieHeader(endpoint);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var response = await pluralPlayback.Send(() => SendForHeaders(request, token), token);
            if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.Unauthorized)
                throw new IOException("The saved Pluralsight account does not have access to this clip.");
            if ((int)response.StatusCode == 429) throw new IOException("Pluralsight is limiting requests. Try again later.");
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
                throw new IOException($"Pluralsight returned HTTP {(int)response.StatusCode}.");
            var result = ReadProviderJsonObject(await ReadText(response.Content, token));
            if (result == null) continue;
            var media = AlfafileRows(result, "urls").OrderBy(row => Number(row, "rank") ?? long.MaxValue)
                .Select(row => ReadMediaLink(page, Get(row, "url"))).FirstOrDefault(IsPublishedFileDelivery);
            if (media != null) return await OpenKFileDelivery(file, media, range, token, page);
        }
        throw new IOException("Pluralsight did not offer a downloadable MP4 for this lesson.");
    }
}
