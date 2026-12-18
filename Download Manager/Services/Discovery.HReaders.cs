using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Hentai2Read = "hentai2read.com";
    private const string HentaiRead = "hentairead.com";
    private static readonly Regex Hentai2ReadPage = new(@"\A/[a-z0-9]+[-_][a-z0-9_-]+(?:/(?<chapter>[0-9]+))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HentaiReadPage = new(@"\A/hentai/[a-z0-9_-]+(?:/[^/?]+)*/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex ReaderImages = new("""(?:\b(?:rff_imageList|wpm_mng_rdr_img_lst|chapter_preloaded_images)\s*=|["']images["']\s*:)\s*(?<value>\[[^\]]*\])""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private async Task<DownloadFile> ResolveQueuedHReader(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize ||
            !IsPublishedFileDelivery(saved.Url) || FileNames.Category(saved.Url.AbsolutePath) != FileCategory.Images) return null;
        IReadOnlyList<Package> packages = null;
        if (saved.EngineHost == "hitomila")
        {
            if (!IsHitomiImage(saved.Url) || !IsPostVideoAddress(source, Hitomi)) return null;
            var gallery = await DiscoverHitomi(source, destination, token);
            if (gallery != null) packages = new[] { gallery };
        }
        else if ((saved.EngineHost is Hentai2Read or "hentai2readcom") && IsPostVideoAddress(source, Hentai2Read) ||
            (saved.EngineHost is HentaiRead or "hentaireadcom") && IsPostVideoAddress(source, HentaiRead))
            packages = await DiscoverHReaders(source, destination, token);

        var matches = packages?.SelectMany(package => package.Files.Select(file => (package.Source, File: file)))
            .Where(item => item.File.Url == saved.Url && string.Equals(saved.Name, item.File.Name, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var match = matches[0];
        return await RestorePublicListedFile(saved, match.File, match.Source, address => address == saved.Url, token);
    }

    private async Task<IReadOnlyList<Package>> DiscoverHReaders(Uri source, string destination, CancellationToken token)
    {
        string site = IsPostVideoAddress(source, Hentai2Read) && Hentai2ReadPage.IsMatch(source.AbsolutePath) ? Hentai2Read :
            IsPostVideoAddress(source, HentaiRead) && HentaiReadPage.IsMatch(source.AbsolutePath) ? HentaiRead : null;
        if (site == null) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;
        string title = EGalleryTitle(page, html);
        var chapters = new HashSet<Uri>();
        if (ReaderImages.IsMatch(html)) chapters.Add(page);
        else
        {
            string prefix = page.AbsolutePath.TrimEnd('/') + "/";
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = anchor.Groups["attributes"].Value;
                var target = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                if (target == null || !IsHost(target, site) || target == page) continue;
                if (site == Hentai2Read && target.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    Hentai2ReadPage.Match(target.AbsolutePath).Groups["chapter"].Success ||
                    site == HentaiRead && HentaiReadPage.IsMatch(target.AbsolutePath) &&
                    ReadHtmlAttribute(attrs, "class").IndexOf("btn-read-now", StringComparison.OrdinalIgnoreCase) >= 0)
                    chapters.Add(target);
            }
        }

        var result = new List<Package>();
        foreach (var chapter in chapters.Take(200))
        {
            var (reader, markup) = chapter == page ? (page, html) : await ReadPublicVideoPost(chapter, site, token);
            if (markup == null) continue;
            var images = ReadReaderImages(reader, markup, site);
            if (images.Count == 0) continue;
            string label = chapters.Count > 1 ? title + " " + reader.AbsolutePath.TrimEnd('/').Split('/').Last() : title;
            var package = new Package { Source = reader, Destination = destination, Name = label };
            int digits = Math.Max(3, images.Count.ToString().Length);
            foreach (var image in images)
            {
                string name = (package.Files.Count + 1).ToString("D" + digits) + FileNames.Extension(image.AbsolutePath);
                AddEGalleryFile(package, image, name);
                package.Files.Last().ProtectedHttpHeaders = ProtectSavedHttpRequest(image,
                    new Dictionary<string, string> { ["Referer"] = reader.AbsoluteUri }, null);
            }
            result.Add(package);
        }
        return result.Count == 0 ? null : result;
    }

    private static IReadOnlyList<Uri> ReadReaderImages(Uri page, string markup, string site)
    {
        foreach (Match list in ReaderImages.Matches(markup))
        {
            string json = list.Groups["value"].Value;
            object[] data;
            try { data = new JavaScriptSerializer().Deserialize<object[]>(json); }
            catch (ArgumentException) { continue; }
            catch (InvalidOperationException) { continue; }
            if (data == null) continue;
            var images = new List<Uri>();
            var seen = new HashSet<Uri>();
            foreach (var entry in data)
            {
                string raw = entry is Dictionary<string, object> row ? Get(row, "src") : entry as string;
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (site == Hentai2Read && raw.StartsWith("/", StringComparison.Ordinal) && !raw.StartsWith("//", StringComparison.Ordinal))
                    raw = "https://static.hentaicdn.com/hentai" + raw;
                var image = ReadMediaLink(page, raw);
                if (image != null && FileNames.Category(image.AbsolutePath) == FileCategory.Images && seen.Add(image)) images.Add(image);
            }
            if (images.Count > 0) return images;
        }
        return Array.Empty<Uri>();
    }
}
