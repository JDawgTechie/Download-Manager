using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri MangaDexApi = new("https://api.mangadex.org/");
    private static readonly Regex MangaDexRoute = new(@"\A/(?<kind>chapter|title)/(?<id>[a-f0-9-]+)(?:/[\w-]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MangaDexPage = new(@"\A#dm-mangadex-page-(?<page>[0-9]+)\z");
    private static readonly Regex MangaDexAsset = new(@"\A[a-z0-9_.-]{1,255}\z", RegexOptions.IgnoreCase);
    private const string MangaDexChapterInclude = "?includes%5B%5D=manga&includes%5B%5D=scanlation_group";

    private static bool IsMangaDex(Uri source) => (IsPostVideoAddress(source, "mangadex.org") || IsPostVideoAddress(source, "mangadex.cc")) &&
        MangaDexRoute.IsMatch(source.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedMangaDex(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool IsChapter(Uri url) => IsMangaDex(url) && MangaDexRoute.Match(url.AbsolutePath).Groups["kind"].Value.Equals(
            "chapter", StringComparison.OrdinalIgnoreCase);
        bool numbered = IsChapter(saved.Url) && MangaDexPage.IsMatch(saved.Url.Fragment);
        var chapter = numbered ? saved.Url : IsChapter(source) && IsPublishedFileDelivery(saved.Url) && !IsMangaDex(saved.Url)
            ? source : null;
        if (chapter == null) return null;
        var packages = await DiscoverMangaDex(chapter, destination, false, token);
        string index = numbered ? MangaDexPage.Match(saved.Url.Fragment).Groups["page"].Value : null;
        var candidates = packages?.SelectMany(package => package.Files)
            .Where(file => MangaDexPage.IsMatch(file.Url.Fragment) &&
                (index == null || MangaDexPage.Match(file.Url.Fragment).Groups["page"].Value == index) &&
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (candidates?.Length != 1) return null;
        return await ProbeQueuedFile(saved, candidates[0], OpenMangaDexImage, token, numbered ? null : saved.Url);
    }

    private async Task<IReadOnlyList<Package>> DiscoverMangaDex(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsMangaDex(source)) return null;
        var page = JPublicAddress(source);
        var route = MangaDexRoute.Match(page.AbsolutePath);
        string id = route.Groups["id"].Value;
        if (route.Groups["kind"].Value.Equals("chapter", StringComparison.OrdinalIgnoreCase))
        {
            if (!Guid.TryParseExact(id, "D", out _) && LNumericId.IsMatch(id))
            {
                using var response = await GetFollowing(page, token, (_, target) =>
                {
                    if (!IsPublishedFileDelivery(target) || !IsMangaDex(target))
                        throw new InvalidDataException("The old chapter link redirected outside MangaDex.");
                });
                if (!response.IsSuccessStatusCode) return null;
                page = response.RequestMessage.RequestUri;
                route = MangaDexRoute.Match(page.AbsolutePath);
                if (!route.Groups["kind"].Value.Equals("chapter", StringComparison.OrdinalIgnoreCase)) return null;
                id = route.Groups["id"].Value;
            }
            if (!Guid.TryParseExact(id, "D", out _)) return null;
            var chapter = Map(await ReadMProviderJson(new Uri(MangaDexApi, "chapter/" + id + MangaDexChapterInclude), page, token), "data");
            return await AddMangaDexChapter(page, chapter, id, null, destination, expand, token);
        }
        if (!expand || !Guid.TryParseExact(id, "D", out _)) return null;

        var series = Map(await ReadMProviderJson(new Uri(MangaDexApi, "manga/" + id), page, token), "data");
        if (series == null) return null;
        string title = MangaDexTitle(series) ?? id;
        string tab = HttpUtility.ParseQueryString(page.Query)["tab"];
        var result = new List<Package>();
        if (!string.Equals(tab, "chapters", StringComparison.OrdinalIgnoreCase))
        {
            var covers = new Package { Source = source, Name = FileNames.Safe(title + " Covers"), Destination = destination };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int offset = 0;
            for (int batch = 0; batch < 1000; batch++)
            {
                var payload = await ReadMProviderJson(new Uri(MangaDexApi, "cover?order%5Bvolume%5D=asc&manga%5B%5D=" + id +
                    "&limit=32&offset=" + offset.ToString(CultureInfo.InvariantCulture)), page, token);
                var data = ArdObjects(payload, "data");
                int previous = seen.Count;
                foreach (var item in data)
                {
                    var attributes = Map(item, "attributes");
                    string asset = Get(attributes, "fileName");
                    if (!MangaDexAsset.IsMatch(asset ?? "") || asset is "." or ".." || !seen.Add(asset)) continue;
                    string volume = Get(attributes, "volume") ?? seen.Count.ToString("00", CultureInfo.InvariantCulture);
                    var image = new Uri("https://uploads.mangadex.org/covers/" + id + "/" + Uri.EscapeDataString(asset));
                    AddEGalleryFile(covers, image, title + "-V" + volume + Path.GetExtension(asset));
                    covers.Files.Last().SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
                }
                offset += data.Length;
                if (previous == seen.Count || EndMangaDexBatch(payload, data.Length, offset)) break;
            }
            if (covers.Files.Count > 0) result.Add(covers);
        }
        if (!string.Equals(tab, "art", StringComparison.OrdinalIgnoreCase))
        {
            var seen = new HashSet<Guid>();
            int offset = 0;
            for (int batch = 0; batch < 1000; batch++)
            {
                var payload = await ReadMProviderJson(new Uri(MangaDexApi, "manga/" + id + "/feed?limit=32&order%5Bvolume%5D=desc&order%5Bchapter%5D=desc" +
                    "&contentRating%5B%5D=safe&contentRating%5B%5D=suggestive&contentRating%5B%5D=erotica&contentRating%5B%5D=pornographic&offset=" +
                    offset.ToString(CultureInfo.InvariantCulture)), page, token);
                var entries = ArdObjects(payload, "data");
                int previous = seen.Count;
                foreach (var chapter in entries)
                {
                    string chapterId = Get(chapter, "id");
                    if (Get(chapter, "type") != "chapter" || !Guid.TryParseExact(chapterId, "D", out var key) || !seen.Add(key)) continue;
                    var chapterPage = new Uri("https://mangadex.org/chapter/" + chapterId);
                    var items = await AddMangaDexChapter(chapterPage, chapter, chapterId, title, destination, expand, token);
                    if (items != null) result.AddRange(items);
                }
                offset += entries.Length;
                if (previous == seen.Count || EndMangaDexBatch(payload, entries.Length, offset)) break;
            }
        }
        return result;
    }

    private static bool EndMangaDexBatch(Dictionary<string, object> payload, int count, int offset) =>
        Number(payload, "total") is { } total ? offset >= total : count < 32;

    private static string MangaDexTitle(Dictionary<string, object> record)
    {
        var titles = Map(Map(record, "attributes"), "title");
        return Get(titles, "en") ?? titles?.Values.OfType<string>().FirstOrDefault(title => !string.IsNullOrWhiteSpace(title));
    }

    private async Task<IReadOnlyList<Package>> AddMangaDexChapter(Uri page, Dictionary<string, object> data, string id,
        string mangaTitle, string destination, bool expand, CancellationToken token)
    {
        var attributes = Map(data, "attributes");
        if (attributes == null) return null;
        var external = ReadMediaLink(page, Get(attributes, "externalUrl"));
        if (external != null)
            return expand && !IsMangaDex(external) ? await DiscoverBundleTargets(new[] { external }, destination, token) : null;
        mangaTitle ??= Get(attributes, "mangaTitle") ??
            MangaDexTitle(ArdObjects(data, "relationships").FirstOrDefault(value => Get(value, "type") == "manga"));
        string title = Get(attributes, "title");
        string volume = Get(attributes, "volume");
        string number = Get(attributes, "chapter");
        var parts = new[] { mangaTitle, string.IsNullOrWhiteSpace(volume) ? null : "Vol_" + volume,
            string.IsNullOrWhiteSpace(number) ? null : "Ch_" + number, title, Get(attributes, "translatedLanguage") };
        string name = string.Join("-", parts.Where(value => !string.IsNullOrWhiteSpace(value)));
        var chapter = new Package { Source = page, Name = FileNames.Safe(name.Length == 0 ? id : name), Destination = destination };
        var images = await ReadMangaDexImages(page, id, token);
        int width = Math.Max(2, images.Length.ToString(CultureInfo.InvariantCulture).Length);
        for (int index = 0; index < images.Length; index++)
        {
            var image = images[index];
            if (image == null) continue;
            string pageIndex = (index + 1).ToString(CultureInfo.InvariantCulture);
            var address = new UriBuilder(page) { Fragment = "dm-mangadex-page-" + pageIndex }.Uri;
            string extension = Path.GetExtension(image.AbsolutePath);
            AddEGalleryFile(chapter, address, (title ?? mangaTitle ?? id) + "-Page_" + (index + 1).ToString("D" + width, CultureInfo.InvariantCulture) +
                (extension.Length == 0 ? ".jpg" : extension));
        }
        return chapter.Files.Count == 0 ? null : new[] { chapter };
    }

    private async Task<Uri[]> ReadMangaDexImages(Uri page, string id, CancellationToken token)
    {
        var result = await ReadMProviderJson(new Uri(MangaDexApi, "at-home/server/" + id + "?forcePort443=true"), page, token);
        var chapter = Map(result, "chapter");
        string hash = Get(chapter, "hash");
        if (!MangaDexAsset.IsMatch(hash ?? "") || hash is "." or ".." ||
            !Uri.TryCreate(Get(result, "baseUrl"), UriKind.Absolute, out var server) || !IsPublishedFileDelivery(server) ||
            !chapter.TryGetValue("data", out var value) || value is not System.Collections.IEnumerable rows || value is string)
            return Array.Empty<Uri>();
        return rows.Cast<object>().Select(row => row is string name && MangaDexAsset.IsMatch(name) && name is not ("." or "..")
            ? new Uri(server, "/data/" + Uri.EscapeDataString(hash) + "/" + Uri.EscapeDataString(name)) : null).ToArray();
    }

    private async Task<HttpResponseMessage> OpenMangaDexImage(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string id = MangaDexRoute.Match(file.Url.AbsolutePath).Groups["id"].Value;
        var marker = MangaDexPage.Match(file.Url.Fragment);
        if (!Guid.TryParseExact(id, "D", out _) || !int.TryParse(marker.Groups["page"].Value, out int index) || index < 1)
            throw new InvalidDataException("The saved MangaDex page address is invalid.");
        var page = JPublicAddress(file.Url);
        var images = await ReadMangaDexImages(page, id, token);
        if (index > images.Length || images[index - 1] == null) throw new IOException("MangaDex did not renew the selected page.");
        return await OpenKFileDelivery(file, images[index - 1], range, token, page);
    }
}
