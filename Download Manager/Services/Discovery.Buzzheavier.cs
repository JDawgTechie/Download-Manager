using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] BuzzHosts = { "buzzheavier.com", "bzzhr.co", "bzzhr.to", "fuckingfast.net" };
    private static readonly Regex BuzzSharePath = new(@"\A/[a-zA-Z0-9]{12}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex BuzzMeta = new(@"<meta\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex BuzzTable = new(@"<table\b[^>]*>(?<rows>.*?)</table>", RegexOptions.Singleline | RegexOptions.IgnoreCase,
        TimeSpan.FromSeconds(1));
    private static readonly Regex BuzzSize = new(@"\bSize\s*-\s*(?<size>[^<|]+)\|", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex BuzzHash = new(@"SHA-1:?\s*</strong>\s*<code>\s*(?<sha>[a-fA-F0-9]{40})\b",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex BuzzAction = new(
        """\bhx-get\s*=\s*["'](?<path>[^"']+/download(?:\?[^"']*)?)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string BuzzProvider(Uri source) => BuzzHosts.FirstOrDefault(host => IsPostVideoAddress(source, host));
    private static bool IsBuzzShare(Uri source) => BuzzProvider(source) != null && BuzzSharePath.IsMatch(source.AbsolutePath);
    private static bool IsBuzzDelivery(Uri target) => target is { Scheme: "https" } && BuzzProvider(target) != null;

    private static string BuzzTitle(string html)
    {
        foreach (Match tag in BuzzMeta.Matches(html))
        {
            string attributes = tag.Groups["attributes"].Value;
            if (ReadHtmlAttribute(attributes, "name").Equals("title", StringComparison.OrdinalIgnoreCase))
                return WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "content")).Trim();
        }
        return WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
    }

    private async Task<(Uri Page, string Html)> ReadBuzzPage(Uri source, CancellationToken token)
    {
        using var response = await GetFollowing(source, token, (_, target) =>
        {
            if (!IsBuzzDelivery(target)) throw new InvalidDataException("The page redirected outside Buzzheavier.");
        });
        var page = response.RequestMessage.RequestUri;
        return response.IsSuccessStatusCode && IsBuzzShare(page) && response.Content.Headers.ContentType?.MediaType == "text/html"
            ? (page, await ReadText(response.Content, token)) : default;
    }

    private async Task<Package> DiscoverBuzzheavier(Uri source, string destination, CancellationToken token)
    {
        if (!IsBuzzShare(source)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadBuzzPage(address, token);
        if (html == null) return null;
        string title = BuzzTitle(html);
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(title.Length > 0 ? title : page.AbsolutePath.Trim('/')) };
        var seen = new HashSet<string>(StringComparer.Ordinal) { page.AbsolutePath.TrimEnd('/') };
        var folders = new Queue<(Uri Page, string Html, string RelativeFolder)>();
        folders.Enqueue((page, html, null));
        bool rootFolder = false;
        while (folders.Count > 0)
        {
            var folder = folders.Dequeue();
            var children = BuzzFolderItems(folder.Page, folder.Html).ToArray();
            if (folder.Page == page) rootFolder = children.Length > 0;
            foreach (var child in children)
            {
                if (!seen.Add(child.Page.AbsolutePath.TrimEnd('/'))) continue;
                var (itemPage, itemHtml) = await ReadBuzzPage(child.Page, token);
                if (itemHtml == null || itemPage.AbsolutePath.TrimEnd('/') != child.Page.AbsolutePath.TrimEnd('/')) continue;
                if (BuzzFolderItems(itemPage, itemHtml).Any())
                {
                    folders.Enqueue((itemPage, itemHtml, Path.Combine(folder.RelativeFolder ?? "", FileNames.Safe(child.Name))));
                    continue;
                }
                AddBuzzFile(package, itemPage, itemHtml, folder.RelativeFolder);
            }
        }
        if (!rootFolder) AddBuzzFile(package, page, html, null);
        return package.Files.Count == 0 ? null : package;
    }

    private static IEnumerable<(Uri Page, string Name)> BuzzFolderItems(Uri page, string html)
    {
        foreach (Match table in BuzzTable.Matches(html))
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(table.Groups["rows"].Value))
        {
            string value = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            string name = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim();
            if (name.Length == 0 || !Uri.TryCreate(page, value, out var child) || !IsBuzzDelivery(child) || !IsBuzzShare(child)) continue;
            child = new UriBuilder(child) { Fragment = "", Query = "", Path = child.AbsolutePath.TrimEnd('/') }.Uri;
            if (child.AbsolutePath.TrimEnd('/') != page.AbsolutePath.TrimEnd('/')) yield return (child, name);
        }
    }

    private static void AddBuzzFile(Package package, Uri page, string html, string folder)
    {
        string title = BuzzTitle(html);
        if (title.Length == 0 || html.IndexOf("File Not Found Or Deleted", StringComparison.OrdinalIgnoreCase) >= 0) return;
        long? size = ReadPublishedSize(BuzzSize.Match(html).Groups["size"].Value);
        string name = FileNames.Safe(title);
        package.Files.Add(new DownloadFile
        {
            Url = page, Name = name, Category = FileNames.Category(name), Size = size, RelativeFolder = folder,
            HasEstimatedSize = size.HasValue, Checksum = QueuedHexDigest(BuzzHash.Match(html).Groups["sha"].Value, 40)
        });
    }

    private async Task<HttpResponseMessage> OpenBuzzheavier(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var (page, html) = await ReadBuzzPage(file.Url, token);
        if (html == null) throw new IOException("Buzzheavier did not return the saved file page.");
        string title = BuzzTitle(html);
        if (title.Length == 0 || !string.Equals(FileNames.Safe(title), file.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Buzzheavier returned a different file.");
        var action = BuzzAction.Match(html);
        string path = action.Success ? WebUtility.HtmlDecode(action.Groups["path"].Value) : page.AbsolutePath.TrimEnd('/') + "/download";
        if (!Uri.TryCreate(page, path, out var address) || !IsBuzzDelivery(address))
            throw new InvalidDataException("Buzzheavier provided an unsupported download address.");
        void Configure(HttpRequestMessage request, Uri target)
        {
            if (!IsBuzzDelivery(target)) throw new InvalidDataException("The file redirected outside Buzzheavier.");
            request.Headers.Referrer = page;
            range(request, target);
        }
        var response = await GetFollowing(address, token, (request, target) =>
        {
            Configure(request, target);
            if (action.Success && target == address) request.Headers.TryAddWithoutValidation("HX-Request", "true");
        });
        if (response.Headers.TryGetValues("HX-Redirect", out var values))
        {
            using (response)
            {
                if (!Uri.TryCreate(response.RequestMessage.RequestUri, values.FirstOrDefault(), out address) || !IsBuzzDelivery(address))
                    throw new InvalidDataException("Buzzheavier provided an unsupported redirect.");
            }
            response = await GetFollowing(address, token, Configure);
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Buzzheavier returned a page instead of the file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedBuzzheavier(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        var original = IsBuzzShare(saved.Url) ? saved.Url :
            BuzzProvider(saved.Url) != null && IsBuzzShare(source) ? source : null;
        if (original == null || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var package = await DiscoverBuzzheavier(original, destination, token);
        var candidate = package?.Files.SingleOrDefault(item => item.Url == package.Source);
        if (candidate == null || !string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        using var response = await OpenBuzzheavier(candidate, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.PartialContent ||
            headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } contentRange || contentRange.Length != saved.Size ||
            headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))) return null;
        candidate.Size = contentRange.Length;
        candidate.HasEstimatedSize = false;
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }
}
