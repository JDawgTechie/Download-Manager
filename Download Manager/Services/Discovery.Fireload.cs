using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex FireloadFolder = new(@"\A/folder/(?<id>[a-z0-9]{32,160})(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FireloadNode = new("""nodeId['"]\s*\)\s*\.val\(\s*['"](?<id>[0-9]+)['"]\s*\)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FireloadItemTag = new(@"<\w+\b(?<attrs>[^>]*\bdtfullurl[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<Package> DiscoverFireloadFolder(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Fireload) || !FireloadFolder.IsMatch(source.AbsolutePath)) return null;
        var root = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var package = new Package { Source = source, Destination = destination };
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<Uri>();
        var pending = new Queue<(Uri Url, string Path)>();
        pending.Enqueue((root, null));
        var cookies = new CookieContainer();
        while (pending.Count > 0 && folders.Count < 100)
        {
            var folder = pending.Dequeue();
            string hash = FireloadFolder.Match(folder.Url.AbsolutePath).Groups["id"].Value;
            if (hash.Length == 0 || !folders.Add(hash)) continue;
            var (page, html) = await ReadScopedMemberPage(root, folder.Url, cookies, token, siteName: Fireload);
            string folderName = EGalleryTitle(page, html);
            if (folder.Url == root) package.Name = folderName;
            string node = FireloadNode.Match(html).Groups["id"].Value;
            var fields = new Dictionary<string, string>
            {
                ["url_hash"] = hash, ["nodeId"] = node, ["filterText"] = "", ["filterOrderBy"] = "order_by_filename_asc", ["perPage"] = "100"
            };
            AddRows(html);
            if (node.Length == 0) continue;
            for (int number = 0; number < 100; number++)
            {
                fields["pageStart"] = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var (_, markup) = await ReadScopedMemberPage(root, new Uri(page, "/ajax/_view_folder_v2_file_listing.ajax.php"), cookies,
                    token, fields, Fireload, request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
                int count = files.Count + pending.Count;
                AddRows(markup.Replace("\\\"", "\"").Replace(@"\/", "/"));
                if (files.Count + pending.Count == count) break;
            }

            void AddRows(string markup)
            {
                foreach (Match row in FireloadItemTag.Matches(markup))
                {
                    string attrs = row.Groups["attrs"].Value;
                    var address = PublicPostMediaLink(page, ReadHtmlAttribute(attrs, "dtfullurl"), Fireload);
                    if (address == null || AnonymousShareProvider(address) != Fireload || !files.Add(address)) continue;
                    string name = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "dtfilename"));
                    if (string.IsNullOrEmpty(name)) name = Uri.UnescapeDataString(address.Segments.Last().Trim('/'));
                    long? size = long.TryParse(ReadHtmlAttribute(attrs, "dtsizeraw"), out long bytes) ? bytes : null;
                    AddEGalleryFile(package, address, name, size);
                    var file = package.Files[package.Files.Count - 1];
                    file.RelativeFolder = folder.Path;
                    file.AnonymousShare = true;
                    file.HttpPolicy = SharePolicy(Fireload, null);
                }
                foreach (Match link in AlphaEpisodeAnchors.Matches(markup))
                {
                    string attrs = link.Groups["attributes"].Value;
                    var child = PublicPostMediaLink(page, ReadHtmlAttribute(attrs, "href"), Fireload);
                    if (child == null || !IsTakefileOrigin(root, child) || !FireloadFolder.IsMatch(child.AbsolutePath) ||
                        folders.Contains(FireloadFolder.Match(child.AbsolutePath).Groups["id"].Value) ||
                        pending.Any(entry => entry.Url == child)) continue;
                    string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
                    string name = FileNames.Safe(label.Length == 0 ? child.Segments.Last().Trim('/') : label);
                    pending.Enqueue((child, folder.Path == null ? name : Path.Combine(folder.Path, name)));
                }
            }
        }
        return package.Files.Count == 0 ? null : package;
    }
}
