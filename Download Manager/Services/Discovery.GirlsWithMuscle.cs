using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex MuscleImagePath = new(@"\A/(?<value>[0-9]{1,18})/?\z");
    private const string GirlsWithMuscle = "girlswithmuscle.com";

    private async Task<DownloadFile> ResolveQueuedMuscleImage(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        bool IsImagePage(Uri address) => IsPostVideoAddress(address, GirlsWithMuscle) &&
            MuscleImagePath.IsMatch(address.AbsolutePath);
        var page = IsImagePage(saved.Url) ? saved.Url : IsImagePage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverGirlsWithMuscle(page, destination, token);
        return await MatchQueuedPublishedMedia(saved, package,
            address => IsPostVideoAddress(address, GirlsWithMuscle), token, requireName: true);
    }

    private async Task<Package> DiscoverGirlsWithMuscle(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, GirlsWithMuscle)) return null;
        string id = FilePageValue(MuscleImagePath, source.AbsolutePath);
        if (id.Length == 0) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, GirlsWithMuscle, token);
        if (html == null) return null;
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
            if (!label.StartsWith("Link to full-size", StringComparison.OrdinalIgnoreCase)) continue;
            var address = ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
            if (address == null) continue;
            string title = EGalleryTitle(page, html);
            string ext = FileNames.Extension(address.AbsolutePath);
            if (ext.Length == 0) ext = ".jpg";
            var package = new Package { Source = source, Destination = destination, Name = title };
            AddEGalleryFile(package, address, id + " " + title + ext);
            return package;
        }
        return null;
    }
}
