using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Giphy = "giphy.com";
    private static readonly Regex GiphyPage = new(@"\A/(?:gifs/(?:[a-z0-9-]+-)?(?<id>[a-z0-9]+)|media/(?<id>[a-z0-9]+)(?:/giphy\.gif)?)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GoogleGroupFiles = new(@"\A/group/[^/]+/files/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GroupFileRows = new("""<td\b[^>]*\bclass\s*=\s*["']namecol["'][^>]*>.*?<a\b(?<attrs>[^>]*)>(?<name>.*?)</a>.*?<td\b[^>]*\bclass\s*=\s*["']sizecol["'][^>]*>(?<size>.*?)</td>""", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private async Task<DownloadFile> ResolveQueuedGiphy(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool IsGif(Uri address) => IsPostVideoAddress(address, Giphy) && GiphyPage.IsMatch(address.AbsolutePath);
        if (saved.RequiresAccount) return null;
        var page = IsGif(source) ? source : IsGif(saved.Url) ? saved.Url : null;
        if (page == null || IsGif(saved.Url) && GiphyPage.Match(saved.Url.AbsolutePath).Groups["id"].Value !=
            GiphyPage.Match(page.AbsolutePath).Groups["id"].Value) return null;
        var current = (await DiscoverGiphy(page, destination, token))?.Files.SingleOrDefault();
        if (current == null || IsPostVideoAddress(saved.Url, Giphy) && !saved.Url.AbsolutePath.StartsWith("/gifs/", StringComparison.Ordinal) &&
            current.Url.AbsolutePath != saved.Url.AbsolutePath) return null;
        return await RestorePublicListedFile(saved, current, page,
            address => IsPostVideoAddress(address, Giphy) && address.AbsolutePath == current.Url.AbsolutePath, token);
    }

    private async Task<Package> DiscoverGiphy(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Giphy)) return null;
        var match = GiphyPage.Match(source.AbsolutePath);
        if (!match.Success) return null;
        string id = match.Groups["id"].Value;
        var canonical = new Uri("https://giphy.com/gifs/" + id);
        var metadata = new Uri("https://giphy.com/services/oembed?url=" + Uri.EscapeDataString(canonical.AbsoluteUri));
        var data = await GetJson(metadata, token);
        var address = ReadMediaLink(canonical, Get(data, "url"));
        if (address == null || !IsHost(address, Giphy)) return null;
        string name = Get(data, "title")?.Replace(" - Find & Share on GIPHY", "").Trim() ?? id;
        string extension = FileNames.Extension(address.AbsolutePath);
        if (extension.Length == 0) extension = ".gif";
        if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name += extension;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        AddEGalleryFile(package, address, name);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedGroupFile(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || !IsPostVideoAddress(source, "groups.google.com") ||
            !GoogleGroupFiles.IsMatch(source.AbsolutePath) || !IsDebridPublicLink(saved.Url)) return null;
        var current = (await DiscoverGoogleGroupFiles(source, destination, token))?.Files.SingleOrDefault(file => file.Url == saved.Url);
        return await RestorePublicListedFile(saved, current, source, address => address == saved.Url, token);
    }

    private async Task<Package> DiscoverGoogleGroupFiles(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "groups.google.com") || !GoogleGroupFiles.IsMatch(source.AbsolutePath)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, "groups.google.com", token);
        if (html == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        var seen = new HashSet<Uri>();
        foreach (Match row in GroupFileRows.Matches(html))
        {
            var address = ReadMediaLink(page, ReadHtmlAttribute(row.Groups["attrs"].Value, "href"));
            if (address == null || !seen.Add(address)) continue;
            string name = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(row.Groups["name"].Value, "")).Trim();
            string size = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(row.Groups["size"].Value, "")).Trim();
            AddEGalleryFile(package, address, name.Length == 0 ? null : name, ParseDataHuSize(size));
        }
        return package.Files.Count == 0 ? null : package;
    }
}
