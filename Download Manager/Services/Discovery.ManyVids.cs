using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string ManyVids = "manyvids.com";
    private static readonly Uri ManyVidsOrigin = new("https://www.manyvids.com/");
    private static readonly Uri ManyVidsPlayer = new("https://video-player-bff.estore.kiwi.manyvids.com/");
    private static readonly Regex ManyVidsRoute = new(@"\A/(?<kind>profile|video)/(?<id>[0-9]+)(?:/(?<slug>[\w-]+))?/?\z",
        RegexOptions.IgnoreCase);
    private static readonly Regex ManyVidsVariant = new(@"\A#dm-manyvids-(?<variant>.+)\z");
    private sealed record ManyVidsFile(string Key, Uri Address, long? Size);

    private static string ManyVidsCookie(SavedAccount account, Uri origin) =>
        account is { Enabled: true, Provider: ManyVids } ? ReadSiteCookieHeader(account.Secret(), ManyVids, origin.Host) : null;

    private async Task CheckManyVidsAccount(SavedAccount account, CancellationToken token)
    {
        string cookie = ManyVidsCookie(account, ManyVidsOrigin);
        if (string.IsNullOrWhiteSpace(cookie)) throw new IOException("Save an authorized ManyVids browser session for this account.");
        var viewer = await ReadManyVidsJson(new Uri(ManyVidsOrigin, "bff/user/viewer"), ManyVidsOrigin, account, token);
        if (!string.Equals(Get(viewer, "type"), "MEMBER", StringComparison.OrdinalIgnoreCase))
            throw new IOException("ManyVids did not accept the saved browser session.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Dictionary<string, object>> ReadManyVidsJson(Uri address, Uri referrer, SavedAccount account, CancellationToken token,
        Dictionary<string, string> form = null)
    {
        if (!IsTakefileOrigin(ManyVidsOrigin, address) && !IsTakefileOrigin(ManyVidsPlayer, address))
            throw new InvalidDataException("Invalid ManyVids request address.");
        using var request = new HttpRequestMessage(form == null ? HttpMethod.Get : HttpMethod.Post, address);
        if (form != null) request.Content = new FormUrlEncodedContent(form);
        request.Headers.Referrer = referrer;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        string cookie = ManyVidsCookie(account, address);
        if (cookie != null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        string body = (await ReadText(response.Content, token)).TrimStart();
        return body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
    }

    private static Uri ManyVidsAddress(string id, string slug = null) => new(ManyVidsOrigin, "Video/" + id +
        (string.IsNullOrWhiteSpace(slug) ? "/" : "/" + Uri.EscapeDataString(slug) + "/"));

    private static string ManyVidsTitle(Dictionary<string, object> entry, string fallback)
    {
        string title = Get(entry, "title") ?? fallback;
        string creator = Get(Map(entry, "model") ?? Map(entry, "creator"), "displayName");
        return FileNames.Safe(WebUtility.HtmlDecode(string.IsNullOrWhiteSpace(creator) ? title : creator + "_" + title));
    }

    private async Task<(string Title, Uri[] Images, ManyVidsFile[] Files)> ReadManyVidsVideo(Uri page, string id,
        SavedAccount account, CancellationToken token)
    {
        var endpoint = new Uri(ManyVidsPlayer, "vercel/videos/" + id);
        var record = await ReadManyVidsJson(endpoint, page, account, token);
        if (record == null || Number(record, "statusCode") is long code && code != 200 ||
            Map(record, "data") is not { } data) return default;

        string title = ManyVidsTitle(data, id);
        var images = new[] { ReadMediaLink(page, Get(data, "thumbnail")), ReadMediaLink(page, Get(data, "screenshot")) }
            .Where(image => image != null).Distinct().ToArray();
        bool free = KFileTrue(Map(data, "price"), "free");
        var streamInfo = free || account != null
            ? Map(await ReadManyVidsJson(new Uri(ManyVidsPlayer, "vercel/videos/" + id + "/private"), page, account, token), "data") : null;
        var files = new List<ManyVidsFile>();
        if (account != null && KFileTrue(streamInfo, "isDownloadable"))
        {
            var form = new Dictionary<string, string> { ["id"] = id, ["etag"] = "KIWI_video_player" };
            var official = await ReadManyVidsJson(new Uri(ManyVidsOrigin, "download.php?id=" + id + "&etag=KIWI_video_player"), page, account, token, form);
            if (official != null && Get(official, "error") == null)
                foreach (var rendition in official)
                {
                    if (rendition.Value is not Dictionary<string, object> item) continue;
                    var address = ReadMediaLink(page, Get(item, "file_url"));
                    if (address == null) continue;
                    var file = new ManyVidsFile("official-" + rendition.Key, address, ParseDataHuSize(Get(item, "file_size")));
                    if (rendition.Key.Equals("original", StringComparison.OrdinalIgnoreCase))
                    {
                        files.Clear();
                        files.Add(file);
                        break;
                    }
                    files.Add(file);
                }
        }
        if (files.Count == 0)
        {
            var transcoded = ReadMediaLink(page, Get(streamInfo, "transcodedFilepath"));
            var original = ReadMediaLink(page, Get(streamInfo, "filepath"));
            if (free && transcoded != null) files.Add(new ManyVidsFile("stream", transcoded, null));
            else if (original != null) files.Add(new ManyVidsFile("stream", original, ParseDataHuSize(Get(data, "size"))));
            else if (transcoded != null) files.Add(new ManyVidsFile("stream", transcoded, null));
        }
        var preview = ReadMediaLink(page, Get(Map(streamInfo, "teaser"), "filepath") ?? Get(Map(data, "teaser"), "filepath") ??
            Get(data, "trailer") ?? Get(Map(data, "preview"), "url"));
        if (preview != null) files.Add(new ManyVidsFile("preview", preview, null));
        return (title, images, files.ToArray());
    }

    private async Task<Package> DiscoverManyVids(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, ManyVids) || account != null && account.Provider != ManyVids) return null;
        var route = ManyVidsRoute.Match(source.AbsolutePath);
        if (!route.Success) return null;
        string id = route.Groups["id"].Value;
        if (account != null) await CheckManyVidsAccount(account, token);
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (route.Groups["kind"].Value.Equals("video", StringComparison.OrdinalIgnoreCase))
        {
            var page = ManyVidsAddress(id, route.Groups["slug"].Value);
            var record = await ReadManyVidsVideo(page, id, account, token);
            if (record.Title == null) return null;
            package.Name = record.Title;
            AddManyVidsFiles(package, page, record, account);
        }
        else
        {
            if (!expand) return null;
            var page = new Uri(ManyVidsOrigin, "Profile/" + id + "/" + route.Groups["slug"].Value.Trim('/') + "/Store/Videos/");
            package.Name = FileNames.Safe(route.Groups["slug"].Value is { Length: > 0 } slug ? slug.Replace('-', ' ') : id);
            var pages = new HashSet<long>();
            var videos = new HashSet<string>(StringComparer.Ordinal);
            for (long index = 1; index > 0 && pages.Count < 1000 && pages.Add(index);)
            {
                var listing = await ReadManyVidsJson(new Uri(ManyVidsOrigin, "bff/store/videos/" + id + "/?page=" +
                    index.ToString(CultureInfo.InvariantCulture)), page, account, token);
                foreach (var entry in ArdObjects(listing, "data"))
                {
                    string videoId = Get(entry, "id");
                    if (!LNumericId.IsMatch(videoId ?? "") || !videos.Add(videoId)) continue;
                    var itemPage = ManyVidsAddress(videoId, Get(entry, "slug"));
                    if (account != null || KFileTrue(Map(entry, "price"), "free"))
                    {
                        var full = await ReadManyVidsVideo(itemPage, videoId, account, token);
                        if (full.Title != null && full.Files.Length > 0)
                        {
                            AddManyVidsFiles(package, itemPage, full, account);
                            continue;
                        }
                    }
                    string title = ManyVidsTitle(entry, videoId);
                    var image = ReadMediaLink(itemPage, Get(Map(entry, "thumbnail"), "url"));
                    var preview = ReadMediaLink(itemPage, Get(Map(entry, "preview"), "url"));
                    if (image != null) AddMangaImage(package, image, itemPage, title + "_Thumbnail" + ChapterImageExtension(image));
                    if (preview != null) AddMangaImage(package, preview, itemPage, title + "_Preview.mp4");
                }
                index = Number(Map(listing, "pagination"), "nextPage") ?? 0;
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static void AddManyVidsFiles(Package package, Uri page, (string Title, Uri[] Images, ManyVidsFile[] Files) record, SavedAccount account)
    {
        for (int index = 0; index < record.Images.Length; index++)
        {
            var image = record.Images[index];
            AddMangaImage(package, image, page, record.Title + (index == 0 ? "_Thumbnail" : "_Screenshot") + ChapterImageExtension(image));
        }
        foreach (var file in record.Files)
        {
            var saved = new UriBuilder(page) { Fragment = "dm-manyvids-" + Uri.EscapeDataString(file.Key) }.Uri;
            string suffix = file.Key switch { "preview" => "_Preview", "stream" => "", _ => "_" + file.Key.Substring("official-".Length) };
            AddEGalleryFile(package, saved, record.Title + suffix + ".mp4", file.Size);
            var current = package.Files.Last();
            current.RequiresAccount = account != null && file.Key != "preview";
            if (current.RequiresAccount) current.FileAccount = new DownloadAccount(account.Provider, account.Name);
        }
    }

    private async Task<DownloadFile> ResolveQueuedManyVids(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.RequiresAccount && account?.Provider != ManyVids || saved.FileAccount?.Matches(account) == false) return null;
        bool IsVideo(Uri address) => IsPostVideoAddress(address, ManyVids) &&
            ManyVidsRoute.Match(address.AbsolutePath).Groups["kind"].Value.Equals("video", StringComparison.OrdinalIgnoreCase);
        var page = IsVideo(saved.Url) ? saved.Url : IsVideo(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverManyVids(page, destination, account, false, token);
        var matches = package?.Files.Where(file => ManyVidsVariant.IsMatch(file.Url.Fragment) &&
            (!ManyVidsVariant.IsMatch(page.Fragment) || file.Url.Fragment == page.Fragment) &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var previousAsset = !IsVideo(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, matches[0],
            (file, range, cancellation) => OpenManyVidsFile(file, account, range, cancellation), token, previousAsset);
    }

    private async Task<HttpResponseMessage> OpenManyVidsFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (account?.Provider != ManyVids) account = null;
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account == null)
            throw new IOException("Select the ManyVids account for this download.");
        string key = Uri.UnescapeDataString(ManyVidsVariant.Match(file.Url.Fragment).Groups["variant"].Value);
        var page = JPublicAddress(file.Url);
        var record = await ReadManyVidsVideo(page, ManyVidsRoute.Match(page.AbsolutePath).Groups["id"].Value, account, token);
        var chosen = record.Files?.FirstOrDefault(item => item.Key == key);
        if (chosen == null) throw new IOException("ManyVids did not renew the selected file.");
        return await OpenKFileDelivery(file, chosen.Address, range, token, page);
    }
}
