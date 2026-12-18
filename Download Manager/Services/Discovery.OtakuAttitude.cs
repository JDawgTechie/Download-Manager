using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string OtakuAttitude = "otaku-attitude.net";
    private static readonly Uri OtakuOrigin = new("https://otaku-attitude.net/");
    private static readonly Regex OtakuFile = new(@"\A/launch-download-1-(?<content>[0-9]+)-ddl-(?<file>[0-9]+)\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex OtakuShow = new(@"\A/(?!launch-download)[a-z0-9-]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex OtakuForumVideo = new(@"\A/video/view/[a-z0-9-]+(?:/[^/]+)*/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OtakuContent = new("""\bclass=["'][^"']*\bfiche_id\b[^"']*["'][^>]*>\s*(?<value>[0-9]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex OtakuEpisodeRow = new("""<tr\b(?<attrs>[^>]*)>(?<body>.*?)</tr>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex OtakuBonusName = new("""\bclass=["'][^"']*\bcell_bonus\b[^"']*["'][^>]*>\s*(?<value>[^<]+?\.(?:zip|rar|ass|srt))\s*<""",
        RegexOptions.IgnoreCase);
    private static readonly Regex OtakuSize = new(@">\s*(?<value>[0-9.,]+\s*(?:Ko|Mo|Go))\s*<", RegexOptions.IgnoreCase);

    private static bool IsOtakuFile(Uri address) => IsPostVideoAddress(address, OtakuAttitude) && OtakuFile.IsMatch(address.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedOtaku(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool IsListing(Uri url) => IsPostVideoAddress(url, OtakuAttitude) &&
            (OtakuShow.IsMatch(url.AbsolutePath) || url.Host == "forum.otaku-attitude.net" && OtakuForumVideo.IsMatch(url.AbsolutePath));
        bool direct = IsOtakuFile(saved.Url);
        var page = IsListing(source) ? source : direct ? saved.Url : IsOtakuFile(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverOtakuAttitude(page, destination, token);
        var matches = package?.Files.Where(file =>
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (!direct || JPublicAddress(file.Url) == JPublicAddress(saved.Url)) &&
            (IsOtakuFile(file.Url) || file.Url == saved.Url)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        if (IsOtakuFile(current.Url))
            return await ProbeQueuedFile(saved, current, OpenOtakuFile, token,
                !direct && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
        Uri referrer = current.SavedHttpHeaders?.TryGetValue("Referer", out string address) == true ? new Uri(address) : page;
        return await RestorePublicListedFile(saved, current, referrer, candidate => candidate == saved.Url, token);
    }

    private async Task<Package> DiscoverOtakuAttitude(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, OtakuAttitude)) return null;
        if (IsOtakuFile(source))
        {
            var id = OtakuFile.Match(source.AbsolutePath);
            string name = id.Groups["content"].Value + "_" + id.Groups["file"].Value + ".mp4";
            var standalone = new Package { Source = JPublicAddress(source), Destination = destination, Name = name };
            AddOtakuFile(standalone, standalone.Source, name);
            return standalone;
        }

        bool forum = source.Host == "forum.otaku-attitude.net" && OtakuForumVideo.IsMatch(source.AbsolutePath);
        if (!forum && !OtakuShow.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), OtakuAttitude, token);
        if (html == null) return null;
        var package = new Package { Source = page, Destination = destination, Name = EGalleryTitle(page, html) };
        if (forum)
        {
            var parts = new HashSet<Uri> { page };
            var assets = new HashSet<Uri>();
            foreach (var link in MirrorAnchors.Matches(html).Cast<Match>()
                .Select(anchor => ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attrs"].Value, "href"))))
            {
                if (link != null && link.Host == page.Host && link.AbsolutePath == page.AbsolutePath &&
                    !string.IsNullOrEmpty(HttpUtility.ParseQueryString(link.Query)["vid"])) parts.Add(link);
            }
            foreach (var part in parts)
            {
                token.ThrowIfCancellationRequested();
                string markup = html;
                if (part != page)
                {
                    var (_, other) = await ReadPublicVideoPost(part, OtakuAttitude, token);
                    markup = other;
                }
                if (markup == null) continue;
                var files = HPublishedVideo(part, markup).Concat(MirrorAnchors.Matches(markup).Cast<Match>()
                    .Select(anchor => ReadMediaLink(part, ReadHtmlAttribute(anchor.Groups["attrs"].Value, "href"))));
                foreach (var asset in files)
                {
                    if (asset == null || !FileNames.Extension(asset.AbsolutePath).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                        !assets.Add(asset)) continue;
                    AddEGalleryFile(package, asset);
                    package.Files.Last().SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = part.AbsoluteUri };
                }
            }
        }
        else
        {
            string content = FilePageValue(OtakuContent, html);
            if (content.Length == 0) return null;
            foreach (Match row in OtakuEpisodeRow.Matches(html))
            {
                string attributes = row.Groups["attrs"].Value;
                var classes = ReadHtmlAttribute(attributes, "class").Split(' ');
                string id = ReadHtmlAttribute(attributes, "id");
                if (!classes.Contains("download") || !id.All(char.IsDigit) || id.Length == 0) continue;
                string body = row.Groups["body"].Value;
                var url = new Uri(page, $"launch-download-1-{content}-ddl-{id}.html");
                string name = classes.Contains("bonus") ? FilePageValue(OtakuBonusName, body) : "";
                if (name.Length == 0) name = package.Name + "_" + id.PadLeft(2, '0') + ".mp4";
                var size = ParseDataHuSize(FilePageValue(OtakuSize, body).Replace("o", "B"));
                AddOtakuFile(package, url, name, size);
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static void AddOtakuFile(Package package, Uri address, string name, long? size = null)
    {
        AddEGalleryFile(package, address, name, size);
        package.Files.Last().HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
    }

    private Task<HttpResponseMessage> OpenOtakuFile(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token) => OpenKFileDelivery(file, JPublicAddress(file.Url), range, token, OtakuOrigin);
}
