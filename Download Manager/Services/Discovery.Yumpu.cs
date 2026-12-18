using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Yumpu = "yumpu.com";
    private static readonly Regex YumpuIssue = Route(@"/(?:[a-z]{2}/document/(?:read|view)/(?<id>[0-9]+)/[a-z0-9-]+|[\w-]+/[a-z]{2}/issue/(?<id>[0-9]+)-[\w-]+(?:/read)?)");
    private static readonly Regex YumpuPageNumber = new(@"\A#page-(?<value>[1-9][0-9]{0,4})\z");
    private static readonly Regex YumpuPageImage = new("""<img\b(?<attrs>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsYumpuIssue(Uri address) => IsPostVideoAddress(address, Yumpu) && YumpuIssue.IsMatch(address.AbsolutePath);
    private static bool IsYumpuAsset(Uri address) => IsPostVideoAddress(address, Yumpu) &&
        address.Scheme == "https" && !IsYumpuIssue(address);

    private async Task<(Uri Page, string Title, SortedDictionary<int, Uri> Images, Uri Pdf)> ReadYumpuIssue(Uri source, CancellationToken token)
    {
        var (page, markup) = await ReadPublicVideoPost(JPublicAddress(source), Yumpu, token);
        if (markup == null || !IsYumpuIssue(page) ||
            YumpuIssue.Match(page.AbsolutePath).Groups["id"].Value != YumpuIssue.Match(source.AbsolutePath).Groups["id"].Value)
            return default;
        var docs = new SortedDictionary<int, Uri>();
        foreach (Match tag in YumpuPageImage.Matches(markup))
        {
            string attrs = tag.Groups["attrs"].Value;
            string pageNumber = ReadHtmlAttribute(attrs, "data-page-number");
            if (pageNumber.Length == 0) pageNumber = ReadHtmlAttribute(attrs, "data-page");
            if (!int.TryParse(pageNumber, NumberStyles.None, CultureInfo.InvariantCulture,
                out int number) || number <= 0 || number > 99999 || docs.ContainsKey(number)) continue;
            var asset = ReadMediaLink(page, ReadHtmlAttribute(attrs, "data-src")) ?? ReadMediaLink(page, ReadHtmlAttribute(attrs, "src"));
            if (IsYumpuAsset(asset) && FileNames.Extension(asset.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp")
                docs.Add(number, asset);
        }
        var pdf = SPageLinks(page, markup).FirstOrDefault(link => IsYumpuAsset(link) &&
            FileNames.Extension(link.AbsolutePath).Equals(".pdf", StringComparison.OrdinalIgnoreCase));
        return (page, EGalleryTitle(page, markup), docs, pdf);
    }

    private async Task<Package> DiscoverYumpuIssue(Uri source, string destination, CancellationToken token)
    {
        if (!IsYumpuIssue(source)) return null;
        var (page, title, images, pdf) = await ReadYumpuIssue(source, token);
        if (page == null || images.Count == 0 && pdf == null) return null;
        var package = new Package { Source = source, Name = title, Destination = destination };
        if (pdf != null) AddEGalleryFile(package, new UriBuilder(page) { Fragment = "document-pdf" }.Uri, title + ".pdf");
        int width = images.Count == 0 ? 1 : images.Keys.Last().ToString(CultureInfo.InvariantCulture).Length;
        foreach (var item in images)
        {
            var stable = new UriBuilder(page) { Fragment = "page-" + item.Key.ToString(CultureInfo.InvariantCulture) }.Uri;
            string name = item.Key.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0') + " - " + title +
                FileNames.Extension(item.Value.AbsolutePath);
            AddEGalleryFile(package, stable, name);
        }
        return package;
    }

    private async Task<HttpResponseMessage> OpenYumpuFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, _, images, pdf) = await ReadYumpuIssue(file.Url, token);
        Uri asset = null;
        if (file.Url.Fragment == "#document-pdf") asset = pdf;
        else if (images != null && int.TryParse(FilePageValue(YumpuPageNumber, file.Url.Fragment), out int number))
            images.TryGetValue(number, out asset);
        if (asset == null || !FileNames.Extension(asset.AbsolutePath).Equals(FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Yumpu did not publish the selected page or document.");
        return await OpenAdditionalUFile(file, page, asset, IsYumpuAsset, range, token);
    }

    private async Task<DownloadFile> ResolveQueuedYumpu(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || file.HasSegmentedMedia) return null;
        var issues = ReadQueuedStreamPages(file, source, IsYumpuIssue)
            .Concat(ReadQueuedDescriptorPages(file, IsYumpuIssue))
            .GroupBy(address => YumpuIssue.Match(address.AbsolutePath).Groups["id"].Value, StringComparer.Ordinal).Take(2).ToArray();
        if (issues.Length != 1) return null;
        var issue = issues[0].First();
        var selectors = issues[0].Select(address => address.Fragment)
            .Where(fragment => fragment == "#document-pdf" || YumpuPageNumber.IsMatch(fragment))
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (selectors.Length > 1) return null;
        var (page, _, images, pdf) = await ReadYumpuIssue(issue, token);
        if (page == null) return null;
        var assets = images.Select(item => ("page-" + item.Key.ToString(CultureInfo.InvariantCulture), item.Value)).ToList();
        if (pdf != null) assets.Add(("document-pdf", pdf));
        var matches = assets.Where(item => (selectors.Length == 0 || selectors[0] == "#" + item.Item1) &&
            (IsYumpuAsset(file.Url) ? file.Url.AbsoluteUri == item.Item2.AbsoluteUri : selectors.Length == 1)).Take(2).ToArray();
        if (matches.Length != 1 || !string.Equals(FileNames.Extension(matches[0].Item2.AbsolutePath),
            FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase)) return null;
        var package = new Package { Source = page, Destination = destination };
        AddEGalleryFile(package, new UriBuilder(page) { Fragment = matches[0].Item1 }.Uri, file.Name);
        var candidate = package.Files[0];
        candidate.RelativeFolder = file.RelativeFolder;
        candidate.Checksum = ReadQueuedChecksum(file);
        if (file.Size is not > 0 || file.HasEstimatedSize) return candidate;
        return await ProbeQueuedFile(file, candidate, OpenYumpuFile, token, IsYumpuAsset(file.Url) ? file.Url : null);
    }
}
