using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private sealed record UVideoRule(string[] Hosts, Regex Page, bool ExpandEmbeds = false, bool PlayerConfig = false);
    private static readonly Regex UVideoSlugId = Route(@"/video/[a-z0-9-]+-[0-9]+\.html");
    private static readonly Regex UVideoNumber = Route(@"/(?:[a-z]{2}/)?video/(?<value>[0-9]{1,20})(?:/[a-z0-9-]+)?");
    private static readonly Regex UVideoEmbed = Route(@"/embed/(?<value>[0-9]{1,20})");
    private static readonly UVideoRule[] UVideoRules =
    {
        new(new[] { "pornsteep.com", "vidxporn.com", "dansmovies.com" }, UVideoSlugId, ExpandEmbeds: true),
        new(new[] { "luxuretv.com" }, Route(@"/videos/[a-z0-9-]+-[0-9]+\.html")),
        new(new[] { "homemoviestube.com" }, Route(@"/videos/[0-9]+/[a-z0-9-]+\.html")),
        new(new[] { "pornziz.com", "xnhub.com" }, Route(@"/(?:video/[a-z0-9-]+-[0-9]+\.html|embed/[0-9]+)"), ExpandEmbeds: true),
        new(new[] { "winporn.com", "proporn.com", "vivatube.com", "tubeon.com", "viptube.com", "hd21.com", "iceporn.com", "nuvid.com", "yeptube.com" },
            Route(@"/(?:(?:[a-z]{2}/)?video/[0-9]+(?:/[a-z0-9-]+)?|embed/[0-9]+)"), PlayerConfig: true)
    };
    private static readonly Regex UVideoPlayerAddress = new("""
        \b(?:config_url|configUrl)\s*:\s*["'](?<value>[^"']+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UVideoPlayerId = new("""
        \bvid["']?\s*:\s*["']?(?<value>[0-9]{1,20})\b
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UVideoEmbedId = new("""
        \bembed["']?\s*:\s*["']?(?<value>[0-9]{1,20})\b
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UScriptFlashConfig = new("""
        ["'](?<value>(?:https?://[^/"']+)?/playerConfig\.php\?[^"'<>]+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UScriptFlashVideo = new("""
        \bflvMask\s*:\s*(?<value>https?[^;|]+?)(?=%7C|[;|]|\z)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static UVideoRule UVideoRuleFor(Uri source) => UVideoRules.FirstOrDefault(rule =>
        rule.Hosts.Any(host => IsPostVideoAddress(source, host)) && rule.Page.IsMatch(source.AbsolutePath));

    private static string UVideoProvider(Uri source) =>
        UVideoRuleFor(source)?.Hosts.First(host => IsPostVideoAddress(source, host));

    private async Task<DownloadFile> ResolveQueuedUVideo(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null || saved.Hds != null) return null;
        var page = UVideoRuleFor(saved.Url) != null ? saved.Url : source;
        if (UVideoRuleFor(page) == null) return null;
        var package = await DiscoverTThirdAsset(page, destination, token);
        if (package?.Files.Any(file => file.Hls != null) == true) return MatchQueuedHlsVariant(saved, package);
        if (package != null && saved.Hls == null)
            return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(),
                (file, range, cancel) => OpenTThirdAsset(file, null, range, cancel, allowBrowser: false), token,
                UVideoRuleFor(saved.Url) == null && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
        if (saved.EngineHost is not ("unknownpornscript1crawler" or "unknownpornscript8crawler") ||
            !IsPublishedFileDelivery(saved.Url)) return null;
        var (_, _, _, embeds) = await ReadUVideo(page, UVideoProvider(page), token);
        if (embeds?.Contains(saved.Url) != true) return null;
        var relayed = new Package { Source = page, Destination = destination };
        AddEGalleryFile(relayed, saved.Url);
        return await MatchQueuedSCollection(saved, page, [relayed], probeDirect: false, token);
    }

    private static IEnumerable<Uri> UVideoFrames(Uri page, string markup) =>
        SMediaTag.Matches(markup).Cast<Match>()
            .Where(tag => tag.Groups["kind"].Value.ToLowerInvariant() is "iframe" or "embed")
            .Select(tag => ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["value"].Value, "src")))
            .Where(IsPublishedFileDelivery).Distinct();

    private async Task<(Uri Page, string Html)> ReadUVideoEmbed(Uri player, Uri page, CancellationToken token)
    {
        string host = player.Host;
        using var response = await GetFollowing(player, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target) || target.Host != host)
                throw new System.IO.InvalidDataException("The player redirected outside its video service.");
            request.Headers.Referrer = page;
        });
        return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"
            ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
    }

    private async Task<(Uri Page, Uri Media, string Title, Uri[] Embeds)> ReadUVideo(Uri source, string provider, CancellationToken token)
    {
        var rule = UVideoRuleFor(source);
        if (rule == null) return default;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), provider, token);
        if (html == null || ShareChallenge.IsMatch(html)) return default;
        string title = EGalleryTitle(page, html);
        var media = SMediaCandidates(page, html, false, false).OrderByDescending(item => item.Height)
            .Select(item => item.Address).FirstOrDefault();
        var embeds = UVideoFrames(page, html).ToArray();
        if (media == null && rule.ExpandEmbeds)
        {
            foreach (var embed in embeds.Where(link => UVideoEmbed.IsMatch(link.AbsolutePath) &&
                (rule.Hosts.Any(host => IsPostVideoAddress(link, host)) || IsPostVideoAddress(link, "tubedelta.com"))).Take(6))
            {
                var (player, markup) = await ReadUVideoEmbed(embed, page, token);
                if (markup == null || ShareChallenge.IsMatch(markup)) continue;
                media = SMediaCandidates(player, markup, false, false).OrderByDescending(item => item.Height)
                    .Select(item => item.Address).FirstOrDefault();
                if (media != null) return (player, media, title, embeds);
            }
        }
        if (media == null && rule.PlayerConfig)
        {
            var config = ReadMediaLink(page, FilePageValue(UVideoPlayerAddress, html));
            string id = FilePageValue(UVideoPlayerId, html);
            if (id.Length == 0) id = FilePageValue(UVideoNumber, page.AbsolutePath);
            if (id.Length == 0) id = FilePageValue(UVideoEmbed, page.AbsolutePath);
            string embed = FilePageValue(UVideoEmbedId, html);
            media = SPageLinks(page, html).FirstOrDefault(link => IsTakefileOrigin(page, link) &&
                link.AbsolutePath.Equals("/video/download/save/" + id, StringComparison.Ordinal));
            if (media == null && id.Length > 0)
            {
                config ??= new Uri(page, "/player_config_json/");
                if (IsTakefileOrigin(page, config))
                {
                    var query = HttpUtility.ParseQueryString(config.Query);
                    query["vid"] = id;
                    if (query["embed"] == null && embed.Length > 0) query["embed"] = embed;
                    var address = new UriBuilder(config) { Query = query.ToString() }.Uri;
                    using var request = new HttpRequestMessage(HttpMethod.Get, address);
                    request.Headers.Referrer = page;
                    request.Headers.Accept.ParseAdd("application/json");
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                    using var response = await SendForHeaders(request, token);
                    if (response.IsSuccessStatusCode)
                    {
                        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
                        var files = Map(data, "files");
                        media = ReadMediaLink(page, Get(files, "hq") ?? Get(files, "lq"));
                        if (!string.IsNullOrWhiteSpace(Get(data, "title"))) title = FileNames.Safe(Get(data, "title"));
                    }
                }
            }
        }
        if (media == null && provider is "luxuretv.com" or "homemoviestube.com")
        {
            var player = ReadMediaLink(page, FilePageValue(UScriptFlashConfig, html));
            if (IsTakefileOrigin(page, player))
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, player);
                request.Headers.Referrer = page;
                using var response = await SendForHeaders(request, token);
                if (response.IsSuccessStatusCode)
                    media = ReadMediaLink(page, Uri.UnescapeDataString(FilePageValue(UScriptFlashVideo, await ReadText(response.Content, token))));
            }
        }
        return (page, IsPublishedFileDelivery(media) ? media : null, title, embeds);
    }

    private async Task<IReadOnlyList<Package>> DiscoverUVideoEmbeds(Uri source, string destination, CancellationToken token)
    {
        if (UVideoRuleFor(source) is not { ExpandEmbeds: true }) return null;
        var (page, media, _, embeds) = await ReadUVideo(source, UVideoProvider(source), token);
        if (page == null || media != null || embeds == null) return null;
        var targets = embeds.Where(link => UVideoRuleFor(link) == null && !IsHost(link, page.Host)).ToList();
        if (targets.Count == 0) return null;
        var packages = await DiscoverBundleTargets(targets, destination, token);
        return packages.Count > 0 ? packages : null;
    }
}
