using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex KalturaFramePath = new(@"\A/html5/html5lib/v[0-9.]+/mwEmbedFrame\.php/p/(?<partner>[0-9]+)/uiconf_id/[0-9]+/entry_id/(?<entry>[a-z0-9_]+)(?:/|$)", RegexOptions.IgnoreCase);
    private static readonly Regex KalturaEmbedPath = new(@"\A/p/(?<partner>[0-9]+)/sp/(?<site>[0-9]+)/embedIframeJs/uiconf_id/[0-9]+/partner_id/[0-9]+(?:/entry_id/(?<entry>[a-z0-9_]+))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex KalturaAssignment = new(@"\bkalturaIframePackageData\s*=\s*(?<start>\{)", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex KalturaSiteId = new(@"/sp/(?<value>[0-9]{1,16})/", RegexOptions.IgnoreCase);
    private static readonly Regex KalturaAssetId = new(@"\A[a-z0-9_]{1,48}\z", RegexOptions.IgnoreCase);

    private async Task<DownloadFile> ResolveQueuedKaltura(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool IsEmbed(Uri address) => IsDebridPublicLink(address) &&
            (KalturaFramePath.IsMatch(address.AbsolutePath) || KalturaEmbedPath.IsMatch(address.AbsolutePath));
        if (saved.RequiresAccount) return null;
        var page = IsEmbed(saved.Url) ? saved.Url : IsEmbed(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverKaltura(page, destination, token);
        if (package == null) return null;
        if (IsDebridPublicLink(saved.Url) && !IsEmbed(saved.Url) &&
            saved.Url.AbsolutePath.IndexOf("/flavorId/", StringComparison.OrdinalIgnoreCase) >= 0)
            package.Files.RemoveAll(file => file.Url.AbsolutePath != saved.Url.AbsolutePath);
        return await MatchQueuedPublishedMedia(saved, package, IsDebridPublicLink, token, requireName: true);
    }

    private async Task<Package> DiscoverKaltura(Uri source, string destination, CancellationToken token)
    {
        if (!IsDebridPublicLink(source)) return null;
        var route = KalturaFramePath.Match(source.AbsolutePath);
        if (!route.Success) route = KalturaEmbedPath.Match(source.AbsolutePath);
        if (!route.Success) return null;
        string partner = route.Groups["partner"].Value;
        string site = route.Groups["site"].Value;
        string entry = route.Groups["entry"].Value;
        if (entry.Length == 0) entry = HttpUtility.ParseQueryString(source.Query)["entry_id"];
        if (!KalturaAssetId.IsMatch(entry ?? "") || partner.Length > 16) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, start.Host, token);
        if (html == null) return null;
        var data = ReadScriptObject(html, KalturaAssignment);
        var result = Map(data, "entryResult");
        var meta = Map(result, "meta");
        string title = Get(meta, "name") ?? EGalleryTitle(page, html);
        if (site.Length == 0) site = KalturaSiteId.Match(Get(meta, "dataUrl") ?? "").Groups["value"].Value;
        if (site.Length == 0) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title) };
        var seen = new HashSet<string>();
        foreach (var flavor in ArdObjects(Map(result, "contextData"), "flavorAssets"))
        {
            string flavorId = Get(flavor, "id");
            string extension = Get(flavor, "fileExt")?.ToLowerInvariant();
            long height = Number(flavor, "height") ?? 0;
            long bitrate = Number(flavor, "bitrate") ?? 0;
            long kilobytes = Number(flavor, "size") ?? 0;
            if (!KalturaAssetId.IsMatch(flavorId ?? "") || extension is not ("mp4" or "webm" or "mov" or "flv") ||
                height <= 0 || bitrate <= 0 || Number(flavor, "status") is long status && status != 2 || !seen.Add(flavorId)) continue;
            string routeToMedia = $"/p/{partner}/sp/{site}/playManifest/entryId/{entry}/flavorId/{flavorId}/format/url/protocol/https/a.{extension}";
            var delivery = new Uri(page, routeToMedia);
            string name = FormattableString.Invariant($"{title} - {height}p - {bitrate} kbps - {flavorId}.{extension}");
            AddEGalleryFile(package, delivery, name, kilobytes > 0 && kilobytes <= long.MaxValue / 1024 ? kilobytes * 1024 : (long?)null);
            package.Files.Last().ProtectedHttpHeaders = ProtectSavedHttpRequest(delivery,
                new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, null);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static Dictionary<string, object> ReadScriptObject(string html, Regex assignment)
    {
        var opening = assignment.Match(html);
        if (!opening.Success) return null;
        int start = opening.Groups["start"].Index;
        int depth = 0;
        bool quoted = false;
        for (int index = start; index < html.Length; index++)
        {
            char value = html[index];
            if (quoted)
            {
                if (value == '\\') index++;
                else if (value == '"') quoted = false;
                continue;
            }
            if (value == '"') quoted = true;
            else if (value == '{') depth++;
            else if (value == '}' && --depth == 0)
            {
                try { return Parse(html.Substring(start, index - start + 1)); }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return null; }
            }
        }
        return null;
    }
}
