using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Rappers = "rappers.in";
    private const string ReadAllComics = "readallcomics.com";
    private const string ReadComicsRu = "readcomicsonline.ru";
    private static readonly Regex RappersTrack = Route(@"/track/[a-z0-9]+");
    private static readonly Regex RappersAlbum = Route(@"/album/[a-z0-9]+");
    private static readonly Regex RappersTrackId = new(
        """\bplaySong\(\s*["'](?<value>[a-z0-9]+)["']\s*\)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RappersSongs = new(
        """\bsongsObject\s*=\s*(?<value>\[.*?\])\s*;""", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex RappersJson = new(
        """<script\b[^>]*\btype\s*=\s*["']application/ld\+json["'][^>]*>(?<value>.*?)</script>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex RappersFile = new(@"\A#track-(?<value>[0-9]+)\z", RegexOptions.CultureInvariant);
    private static readonly Regex ReadAllPath = Route(@"/(?:(?<index>category)/)?[a-z0-9_-]+");
    private static readonly Regex ReadRuPath = Route(@"/comic/(?<series>[a-z0-9_-]+)(?:/(?<chapter>[^/]+))?");
    private static readonly Regex ReadAllChapters = new(
        """<ul\b[^>]*\bclass\s*=\s*["'][^"']*\blist-story\b[^"']*["'][^>]*>(?<value>.*?)</ul>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex ReadRuImages = new(
        """<div\b[^>]*\bid\s*=\s*["']all["'][^>]*>(?<value>.*?)</div>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex ComicPageImage = new(
        @"(?:\bpage\s+[0-9]+|[0-9]{2,}\.(?:jpe?g|png|webp)$)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private sealed record RapTrack(Uri Address, string Title);

    private async Task<RapTrack[]> ReadRappersTrack(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Rappers, token);
        if (html == null) return Array.Empty<RapTrack>();
        var items = PSourceRows(FilePageValue(RappersSongs, html)).ToArray();
        if (items.Length == 0)
            items = RappersJson.Matches(html).Cast<Match>()
                .Select(match => ReadProviderJsonObject(match.Groups["value"].Value)).Where(item => item != null).ToArray();
        return items.Select(item => new RapTrack(ReadMediaLink(page, Get(item, "contentUrl") ?? Get(item, "url")),
                Get(item, "name") ?? EGalleryTitle(page, html)))
            .Where(item => IsPublishedFileDelivery(item.Address)).ToArray();
    }

    private async Task<Package> DiscoverRappers(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Rappers)) return null;
        var page = JPublicAddress(source);
        var tracks = new List<Uri>();
        string title = Uri.UnescapeDataString(page.Segments.Last().Trim('/'));
        if (RappersAlbum.IsMatch(page.AbsolutePath))
        {
            var (_, html) = await ReadPublicVideoPost(page, Rappers, token);
            if (html == null) return null;
            title = EGalleryTitle(page, html);
            tracks.AddRange(RappersTrackId.Matches(html).Cast<Match>().Select(match => new Uri(page, "/track/" + match.Groups["value"].Value)).Distinct());
        }
        else if (RappersTrack.IsMatch(page.AbsolutePath)) tracks.Add(page);
        var package = new Package { Source = page, Name = title, Destination = destination };
        int digits = tracks.Count.ToString(CultureInfo.InvariantCulture).Length;
        for (int position = 0; position < tracks.Count; position++)
        {
            var address = tracks[position];
            var media = await ReadRappersTrack(address, token);
            if (tracks.Count == 1 && media.Length > 0 && RappersTrack.IsMatch(source.AbsolutePath)) package.Name = media[0].Title;
            for (int variant = 0; variant < media.Length; variant++)
            {
                string name = media[variant].Title;
                if (!name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)) name += ".mp3";
                if (tracks.Count > 1) name = (position + 1).ToString("D" + digits, CultureInfo.InvariantCulture) + ". " + name;
                AddEGalleryFile(package, new UriBuilder(address) { Fragment = "track-" + variant.ToString(CultureInfo.InvariantCulture) }.Uri, name);
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenRappers(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var variants = await ReadRappersTrack(file.Url, token);
        if (!int.TryParse(FilePageValue(RappersFile, file.Url.Fragment), out int number) || number < 0 || number >= variants.Length)
            throw new IOException("Rappers.in did not renew the saved track.");
        return await OpenKFileDelivery(file, variants[number].Address, range, token, JPublicAddress(file.Url));
    }

    private async Task<DownloadFile> ResolveQueuedRappers(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Hls != null || saved.Dash != null) return null;
        bool IsTrack(Uri address) => IsPostVideoAddress(address, Rappers) && RappersTrack.IsMatch(address.AbsolutePath);
        var page = IsTrack(saved.Url) ? saved.Url : IsTrack(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverRappers(page, destination, token);
        var matches = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (!RappersFile.IsMatch(page.Fragment) || file.Url.Fragment == page.Fragment)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        return await ProbeQueuedFile(saved, matches[0], OpenRappers, token,
            !IsTrack(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedRComic(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        string host = saved.EngineHost == "readallcomics" ? ReadAllComics : ReadComicsRu;
        if (saved.RequiresAccount || saved.Hls != null || saved.Dash != null ||
            !IsPostVideoAddress(source, host) || !IsPublishedFileDelivery(saved.Url)) return null;
        var package = await DiscoverRComics(source, destination, token);
        var matches = package?.Files.Where(file => file.Url.AbsoluteUri == saved.Url.AbsoluteUri &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        return await ProbeQueuedFile(saved, matches[0], (file, range, cancel) =>
            OpenKFileDelivery(file, file.Url, range, cancel, source), token, saved.Url);
    }

    private async Task<Package> DiscoverRComics(Uri source, string destination, CancellationToken token)
    {
        bool all = IsPostVideoAddress(source, ReadAllComics);
        string host = all ? ReadAllComics : IsPostVideoAddress(source, ReadComicsRu) ? ReadComicsRu : null;
        if (host == null) return null;
        var match = (all ? ReadAllPath : ReadRuPath).Match(source.AbsolutePath);
        if (!match.Success) return null;
        bool collection = all ? match.Groups["index"].Success : !match.Groups["chapter"].Success;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), host, token);
        if (html == null) return null;
        var package = new Package { Source = page, Name = EGalleryTitle(page, html), Destination = destination };
        if (!collection)
        {
            AddPages(page, html, null);
            return package.Files.Count > 0 ? package : null;
        }
        string chapters = all ? FilePageValue(ReadAllChapters, html) : html;
        var seen = new HashSet<Uri>();
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(chapters))
        {
            var next = ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (!IsPostVideoAddress(next, host)) continue;
            var path = (all ? ReadAllPath : ReadRuPath).Match(next.AbsolutePath);
            if (!path.Success || (all ? path.Groups["index"].Success :
                !path.Groups["chapter"].Success || path.Groups["series"].Value != match.Groups["series"].Value) || !seen.Add(next)) continue;
            var (chapter, content) = await ReadPublicVideoPost(next, host, token);
            if (content != null) AddPages(chapter, content, FileNames.Safe(EGalleryTitle(chapter, content)));
        }
        return package.Files.Count > 0 ? package : null;

        void AddPages(Uri address, string markup, string folder)
        {
            string content = all ? markup : FilePageValue(ReadRuImages, markup);
            var images = new List<(Uri Address, bool Page)>();
            foreach (Match image in ImageAssetTag.Matches(content))
            {
                if (!image.Groups["tag"].Value.Equals("img", StringComparison.OrdinalIgnoreCase)) continue;
                string attrs = image.Groups["attrs"].Value;
                string raw = ReadHtmlAttribute(attrs, "data-src");
                if (raw.Length == 0) raw = ReadHtmlAttribute(attrs, "src");
                var target = ReadMediaLink(address, raw);
                if (IsPublishedFileDelivery(target) && FileNames.Category(target.AbsolutePath) == FileCategory.Images)
                    images.Add((target, ComicPageImage.IsMatch(target.AbsolutePath) || ComicPageImage.IsMatch(ReadHtmlAttribute(attrs, "alt"))));
            }
            var selected = (all && images.Any(image => image.Page) ? images.Where(image => image.Page) : images)
                .Select(image => image.Address).Distinct().ToArray();
            for (int index = 0; index < selected.Length; index++)
            {
                Uri target = selected[index];
                AddEGalleryFile(package, target, (index + 1).ToString("D4", CultureInfo.InvariantCulture) + FileNames.Extension(target.AbsolutePath));
                package.Files.Last().RelativeFolder = folder;
            }
        }
    }
}
