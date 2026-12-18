using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Hitomi = "hitomi.la";
    private const string HitomiCdn = "gold-usergeneratedcontent.net";
    private static readonly Uri HitomiIndex = new("https://ltn.gold-usergeneratedcontent.net/");
    private static readonly Regex HitomiPage = new(@"\A/(?:(?:galleries|reader)/|[^/]+/[^/]+-)(?<value>[0-9]{1,18})\.html\z",
        RegexOptions.IgnoreCase);
    private static readonly Regex HitomiCatalogTag = new("""\bsrc\s*=\s*["'](?<value>[^"']+/galleries/[0-9]+\.js)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HitomiCatalogPrefix = new(@"\A\s*(?:var\s+)?galleryinfo\s*=\s*", RegexOptions.IgnoreCase);
    private static readonly Regex HitomiHash = new(@"\A[a-f0-9]{64}\z", RegexOptions.IgnoreCase);
    private static readonly Regex HitomiBase = new("""\bb\s*:\s*["'](?<value>[0-9]{1,24})/["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HitomiDefaultBucket = new(@"\bvar\s+o\s*=\s*(?<value>[01])\b", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex HitomiBucketGroup = new(@"(?<cases>(?:\bcase\s+[0-9]+\s*:\s*)+)\s*o\s*=\s*(?<value>[01])\s*;",
        RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex HitomiBucketNumber = new(@"\bcase\s+(?<value>[0-9]+)\s*:", RegexOptions.None, TimeSpan.FromSeconds(1));

    private async Task<Package> DiscoverHitomi(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Hitomi)) return null;
        string gallery = FilePageValue(HitomiPage, source.AbsolutePath);
        if (gallery.Length == 0) return null;
        var start = new Uri("https://hitomi.la/galleries/" + gallery + ".html");
        var (page, html) = await ReadPublicVideoPost(start, Hitomi, token);
        if (html == null) return null;
        var metadata = ReadMediaLink(page, FilePageValue(HitomiCatalogTag, html));
        if (metadata?.Host != HitomiIndex.Host) metadata = new Uri(HitomiIndex, "galleries/" + gallery + ".js");
        string script = await ReadHitomiDocument(metadata, page, token);
        if (script == null) return null;
        string json = HitomiCatalogPrefix.Replace(script, "", 1).Trim().TrimEnd(';');
        object root = new JavaScriptSerializer().DeserializeObject(json);
        var data = root as Dictionary<string, object>;
        var items = data == null ? (root as System.Collections.IEnumerable)?.Cast<object>().OfType<Dictionary<string, object>>() :
            ArdObjects(data, "files");
        if (items == null) return null;
        var images = items.Take(6000).ToArray();
        if (images.Length == 0) return null;
        string title = Get(data, "title") ?? EGalleryTitle(page, html);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title) };
        string basePath = null;
        int[] buckets = null;
        if (images.Any(item => !IsHitomiImage(ReadMediaLink(page, Get(item, "url"))) && HitomiHash.IsMatch(Get(item, "hash") ?? "")))
        {
            string route = await ReadHitomiDocument(new Uri(HitomiIndex, "gg.js"), page, token);
            if (route != null)
            {
                basePath = FilePageValue(HitomiBase, route);
                if (int.TryParse(FilePageValue(HitomiDefaultBucket, route), out int standard))
                {
                    buckets = Enumerable.Repeat(standard, 4096).ToArray();
                    foreach (Match group in HitomiBucketGroup.Matches(route))
                    {
                        int bucket = group.Groups["value"].Value == "0" ? 0 : 1;
                        foreach (Match entry in HitomiBucketNumber.Matches(group.Groups["cases"].Value))
                            if (int.TryParse(entry.Groups["value"].Value, out int key) && key >= 0 && key < buckets.Length)
                                buckets[key] = bucket;
                    }
                }
            }
        }
        int digits = Math.Max(2, images.Length.ToString().Length);
        for (int index = 0; index < images.Length; index++)
        {
            var item = images[index];
            var address = ReadMediaLink(page, Get(item, "url"));
            if (!IsHitomiImage(address))
            {
                string hash = Get(item, "hash");
                if (buckets == null || string.IsNullOrWhiteSpace(basePath) || !HitomiHash.IsMatch(hash ?? "")) continue;
                int key = int.Parse(hash.Substring(hash.Length - 1) + hash.Substring(hash.Length - 3, 2),
                    NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                string extension = Number(item, "hasavif") == 1 ? ".avif" : Number(item, "haswebp") == 1 ? ".webp" :
                    FileNames.Extension(Get(item, "name") ?? "");
                if (extension is not (".avif" or ".webp" or ".jpg" or ".jpeg" or ".png" or ".gif")) continue;
                string prefix = extension is ".avif" or ".webp" ? "" : "images/";
                string server = (extension == ".avif" ? "a" : extension == ".webp" ? "w" : "b") + (buckets[key] + 1);
                address = new Uri("https://" + server + "." + HitomiCdn + "/" + prefix + basePath + "/" + key + "/" + hash + extension);
            }
            AddEGalleryFile(package, address, (index + 1).ToString("D" + digits) + FileNames.Extension(address.AbsolutePath));
            var file = package.Files.Last();
            file.ProtectedHttpHeaders = ProtectSavedHttpRequest(address,
                new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, null);
            file.HttpPolicy = new SavedHttpPolicy(true, false, 500, MaximumChunks: 1);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static bool IsHitomiImage(Uri uri) => IsPublishedFileDelivery(uri) &&
        (IsHost(uri, Hitomi) || IsHost(uri, HitomiCdn)) &&
        FileNames.Extension(uri.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".avif";

    private async Task<string> ReadHitomiDocument(Uri source, Uri referer, CancellationToken token)
    {
        using var response = await GetFollowing(source, token, (request, address) =>
        {
            if (!IsPublishedFileDelivery(address) || address.Host != HitomiIndex.Host)
                throw new InvalidDataException("The gallery redirected outside its catalog.");
            request.Headers.Referrer = referer;
        });
        return response.IsSuccessStatusCode ? await ReadText(response.Content, token) : null;
    }
}
