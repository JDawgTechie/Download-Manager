using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] PComicGalleries = { "bestporncomix.com", "porncomix.online", "porncomix.info" };
    private static readonly string[] PComicReaders = { "gedecomix.com", "porncomixinfo.com", "porncomixinfo.net", "binalbro.com" };
    private static readonly Regex PComicGallery = Route(@"/gallery/[a-z0-9-]+");
    private static readonly Regex PPicsGallery = Route(@"/galleries/[a-z0-9-]+-[0-9]+");
    private static readonly Regex PComicChapter = Route(@"/(?:chapter|porncomic)/[a-z0-9_-]+(?:/[a-z0-9_-]+){0,6}");
    private static readonly Regex PComicMixed = Route(@"/(?:allporn/comics/[\w-]+/[\w-]+|manga/c/[\w-]+(?:/[\w-]+)?|[\w-]+/[\w-]+(?:/page/[0-9]+)?)");
    private static readonly Regex PComicImageId = new(@"\Aimage-[0-9]+\z", RegexOptions.IgnoreCase);
    private static readonly Regex PComicImageList = new("""\bchapter_preloaded_images\s*=\s*(?<value>\[[^;]*?\])\s*;""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static string PComicSite(Uri address)
    {
        if (address == null) return null;
        if (PPicsGallery.IsMatch(address.AbsolutePath))
        {
            if (IsPostVideoAddress(address, "pornpics.com")) return "pornpics.com";
            if (IsPostVideoAddress(address, "pornpics.de")) return "pornpics.de";
        }
        string gallery = PComicGalleries.FirstOrDefault(host => IsPostVideoAddress(address, host));
        if (gallery != null && PComicGallery.IsMatch(address.AbsolutePath)) return gallery;
        string reader = PComicReaders.FirstOrDefault(host => IsPostVideoAddress(address, host));
        if (reader != null && PComicChapter.IsMatch(address.AbsolutePath)) return reader;
        return IsPostVideoAddress(address, "ilikecomix.com") && PComicMixed.IsMatch(address.AbsolutePath) ? "ilikecomix.com" : null;
    }

    private async Task<DownloadFile> ResolveQueuedPComics(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize ||
            !IsPublishedFileDelivery(saved.Url) || PComicSite(source) == null) return null;
        var gallery = await DiscoverPComics(source, destination, token);
        var matches = gallery?.Files.Where(file => file.Url.Host == saved.Url.Host &&
            file.Url.AbsolutePath == saved.Url.AbsolutePath && file.Url.Query == saved.Url.Query).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var selected = matches[0];
        var package = await DiscoverHttpAttachment(source, selected.Url, destination, token,
            address => address.Host == selected.Url.Host && address.AbsolutePath == selected.Url.AbsolutePath,
            getOnUnsupportedHead: true, allowInline: true);
        var current = package?.Files.SingleOrDefault();
        if (current == null) return null;
        current.Name = saved.Name;
        current.RelativeFolder = saved.RelativeFolder ?? selected.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<Package> DiscoverPComics(Uri source, string destination, CancellationToken token)
    {
        string site = PComicSite(source);
        if (site == null) return null;
        var pending = new Queue<(Uri Address, string Folder)>();
        var visited = new HashSet<Uri>();
        var seen = new HashSet<Uri>();
        var start = JPublicAddress(source);
        var package = new Package { Source = source, Destination = destination, Name = "Gallery" };
        pending.Enqueue((start, null));
        while (pending.Count > 0 && visited.Count < 200)
        {
            var (address, folder) = pending.Dequeue();
            if (!visited.Add(address)) continue;
            var (page, html) = await ReadPublicVideoPost(address, site, token);
            if (html == null) continue;
            string title = EGalleryTitle(page, html);
            if (address == start) package.Name = title;
            int previous = package.Files.Count;
            string preload = PComicImageList.Match(html).Groups["value"].Value;
            if (preload.Length > 0)
            {
                object entries = null;
                try { entries = new JavaScriptSerializer().DeserializeObject(WebUtility.HtmlDecode(preload)); }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                foreach (var entry in IJsonObjects(entries)) Add(Get(entry, "src"), page, folder);
            }
            foreach (Match tag in ImageAssetTag.Matches(html))
            {
                string attrs = tag.Groups["attrs"].Value;
                Add(ReadHtmlAttribute(attrs, "data-pswp-src"), page, folder);
                if (PComicImageId.IsMatch(ReadHtmlAttribute(attrs, "id")))
                {
                    string value = ReadHtmlAttribute(attrs, "data-src");
                    Add(string.IsNullOrWhiteSpace(value) ? ReadHtmlAttribute(attrs, "src") : value, page, folder);
                }
            }
            bool chapterIndex = package.Files.Count == previous && address == start;
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = link.Groups["attributes"].Value;
                if ((site is "pornpics.com" or "pornpics.de") &&
                    ReadHtmlAttribute(attrs, "class").Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
                        .Contains("rel-link", StringComparer.OrdinalIgnoreCase))
                    Add(ReadHtmlAttribute(attrs, "href"), page, folder);
                var next = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                if (next == null || PComicSite(next) != site || visited.Contains(next)) continue;
                string label = AlphaMarkupTags.Replace(link.Groups["label"].Value, "").Trim();
                bool pagination = ReadHtmlAttribute(attrs, "rel").Equals("next", StringComparison.OrdinalIgnoreCase) ||
                    Regex.IsMatch(next.AbsolutePath, @"/page/[0-9]+/?$", RegexOptions.IgnoreCase) &&
                    next.AbsolutePath.StartsWith(page.AbsolutePath.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);
                bool chapter = chapterIndex && (next.AbsolutePath.StartsWith("/chapter/", StringComparison.OrdinalIgnoreCase) ||
                    next.AbsolutePath.StartsWith(page.AbsolutePath.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase));
                if (!pagination && !chapter || pending.Count >= 200) continue;
                pending.Enqueue((next, chapter && !pagination && label.Length > 0 ? FileNames.Safe(label) : folder));
            }
        }
        return package.Files.Count > 0 ? package : null;

        void Add(string value, Uri page, string folder)
        {
            var image = ReadMediaLink(page, value);
            if (!IsPublishedFileDelivery(image) || FileNames.Category(image.AbsolutePath) != FileCategory.Images ||
                !seen.Add(image)) return;
            string name = Uri.UnescapeDataString(image.Segments.Last());
            if (site is not ("pornpics.com" or "pornpics.de")) name = package.Files.Count.ToString("0000") + "_" + name;
            AddEGalleryFile(package, image, FileNames.Safe(name));
            package.Files.Last().RelativeFolder = folder;
        }
    }
}
