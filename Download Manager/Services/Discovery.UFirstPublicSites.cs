using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string UaFile = "uafile.com";
    private const string Uboachan = "uboachan.net";
    private const string CologneLibrary = "ub.uni-koeln.de";
    private static readonly Regex UaFilePath = Route(@"/[0-9]{1,20}");
    private static readonly Regex UaFileLink = new("""
        ["'](?<value>/download2\.php\?[^"'<>]+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UaFileName = new("""
        \b(?:Имя файла|File name)\s*:\s*</b>\s*<[^>]*>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UaFileSize = new("""
        \b(?:Размер|Size)\s*:\s*</b>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UboachanPage = Route(@"/[a-z0-9_]+/(?:res/[0-9]+\.html|[0-9]+\.html|index\.html)");
    private static readonly Regex UboachanOriginal = Route(@"/[a-z0-9_]+/(?:src/[0-9]+(?:-[0-9]+)?\.[a-z0-9]{1,8}|\.media/[^/]+(?:/[^/]+)*)");
    private static readonly Regex CologneItem = Route(@"/cdm/[a-z0-9]+/collection/(?<collection>[a-z0-9_-]+)/id/(?<id>[0-9]{1,20})");
    private static readonly Regex CologneRights = new("""
        \bid\s*=\s*["']metadata_object_rechte["'][^>]*>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex CologneTitle = new("""
        \bid\s*=\s*["']metadata_object_title["'][^>]*>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ColognePageId = new(@"\A[0-9]{1,20}\z");

    private static bool IsUaFile(Uri source) => IsPostVideoAddress(source, UaFile) && UaFilePath.IsMatch(source.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedUFileOrVideo(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia) return null;
        bool attachment = saved.EngineHost is UaFile or "uafilecom";
        Func<Uri, bool> isPage = attachment ? IsUaFile : IsUflashVideo;
        var page = isPage(saved.Url) ? saved.Url : isPage(source) ? source : null;
        if (page == null) return null;
        var package = attachment ? await DiscoverUaFile(page, destination, token) : await DiscoverUflash(page, destination, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), attachment ? OpenUaFile : OpenUflash, token,
            !isPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedUPublicCollection(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia || !IsPublishedFileDelivery(saved.Url)) return null;
        var package = saved.EngineHost is Uboachan or "uboachannet" ? await DiscoverUboachan(source, destination, token) :
            await DiscoverCologneLibrary(source, destination, token);
        return await MatchQueuedSCollection(saved, source, [package], probeDirect: true, token);
    }

    private async Task<(Uri Page, Uri Asset, string Name, long? Size)> ReadUaFile(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), UaFile, token);
        if (html == null || !IsUaFile(page) || ShareChallenge.IsMatch(html)) return default;
        var destination = PublicPostMediaLink(page, FilePageValue(UaFileLink, html), UaFile);
        if (destination == null || !IsTakefileOrigin(page, destination)) return default;
        string name = FilePageValue(UaFileName, html);
        if (name.Length == 0) name = EGalleryTitle(page, html);
        return (page, destination, name, ReadPublishedSize(FilePageValue(UaFileSize, html)));
    }

    private async Task<Package> DiscoverUaFile(Uri source, string destination, CancellationToken token)
    {
        if (!IsUaFile(source)) return null;
        var (page, asset, name, size) = await ReadUaFile(source, token);
        if (asset == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        AddEGalleryFile(package, page, name, size);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenUaFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, asset, _, size) = await ReadUaFile(file.Url, token);
        if (asset == null || size.HasValue && file.Size.HasValue && size != file.Size)
            throw new IOException("UaFile did not renew the matching file.");
        return await OpenKFileDelivery(file, asset, range, token, page);
    }

    private async Task<Package> DiscoverUboachan(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Uboachan) || !UboachanPage.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Uboachan, token);
        if (html == null || !UboachanPage.IsMatch(page.AbsolutePath) || ShareChallenge.IsMatch(html)) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        foreach (var link in SPageLinks(page, html).Where(link => IsPostVideoAddress(link, Uboachan) &&
            UboachanOriginal.IsMatch(link.AbsolutePath)).Select(JPublicAddress).Distinct())
            AddEGalleryFile(package, link);
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<Package> DiscoverCologneLibrary(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, CologneLibrary) || !CologneItem.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), CologneLibrary, token);
        if (html == null) return null;
        var item = CologneItem.Match(page.AbsolutePath);
        string rights = FilePageValue(CologneRights, html);
        if (!item.Success || (rights.IndexOf("freier Zugang", StringComparison.OrdinalIgnoreCase) < 0 &&
            !rights.Equals("Kein Urheberrechtsschutz", StringComparison.OrdinalIgnoreCase))) return null;

        string collection = item.Groups["collection"].Value;
        string root = item.Groups["id"].Value;
        string title = FilePageValue(CologneTitle, html);
        var package = new Package
        {
            Source = source, Destination = destination, Name = title.Length == 0 ? EGalleryTitle(page, html) : FileNames.Safe(title)
        };
        var pages = new List<(string Id, string Name)>();
        var ids = new HashSet<string>();
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = anchor.Groups["attributes"].Value;
            if (!ReadHtmlAttribute(attrs, "class").Split(' ').Contains("co-page-link", StringComparer.OrdinalIgnoreCase)) continue;
            string id = ReadHtmlAttribute(attrs, "item_id");
            string name = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "item_file"));
            if (!ColognePageId.IsMatch(id) || name.Length == 0 || name is "." or ".." ||
                name.Contains('/') || name.Contains('\\') || !ids.Add(id)) continue;
            pages.Add((id, name));
        }
        int padding = pages.Count.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
        foreach (var (id, name) in pages)
        {
            var address = new Uri(page, $"/utils/getdownloaditem/collection/{collection}/id/{root}/type/compoundobject/show/{id}/cpdtype/monograph/filename/{Uri.EscapeDataString(name)}");
            string extension = FileNames.Extension(name);
            if (extension.Length == 0) extension = ".jpg";
            AddEGalleryFile(package, address, "Page " + (package.Files.Count + 1).ToString("D" + padding) + extension);
        }
        return package.Files.Count > 0 ? package : null;
    }
}
