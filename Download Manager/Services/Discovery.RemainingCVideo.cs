using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Cracked = "cracked.com";
    private const string Cript = "cript.to";
    private static readonly Regex CrackedPage = new(@"\A/video_(?<id>[0-9]+)_[a-zA-Z0-9-]+\.html\z", RegexOptions.CultureInvariant);
    private static readonly Regex CriptFolder = new(@"\A/folder/[a-zA-Z0-9]+/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CriptPopup = new(
        """\bpopup\s*\(\s*["'](?<target>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsCrackedVideo(Uri source) => IsPostVideoAddress(source, Cracked) && CrackedPage.IsMatch(source.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverCracked(Uri source, string destination, CancellationToken token,
        bool includeExternal = true)
    {
        if (!IsCrackedVideo(source)) return null;
        var (page, html) = await ReadPublicVideoPost(new UriBuilder(source) { Scheme = "https", Port = -1 }.Uri, Cracked, token);
        if (html == null || !IsCrackedVideo(page) || CrackedPage.Match(page.AbsolutePath).Groups["id"].Value !=
            CrackedPage.Match(source.AbsolutePath).Groups["id"].Value) return null;
        var package = new Package { Source = page, Destination = destination, Name = EGalleryTitle(page, html) };
        var known = new HashSet<Uri>();
        await AddPublicPostMedia(package, page, html, Cracked, known, token);
        if (package.Files.Count > 0) return new[] { package };
        var embeds = new HashSet<Uri>();
        foreach (Match tag in PostMediaTags.Matches(html))
        {
            string attrs = tag.Groups["attributes"].Value;
            if (!Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "src")), out var address) ||
                address.Scheme != "https" || !IsDebridPublicLink(address)) continue;
            switch (tag.Groups["tag"].Value.ToLowerInvariant())
            {
                case "source":
                case "video":
                    if (address.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                        await AddPostVideoResource(package, address, known, token);
                    break;
                case "iframe":
                    if (includeExternal && (IsHost(address, "youtube.com") || IsHost(address, "youtube-nocookie.com")) &&
                        address.AbsolutePath.StartsWith("/embed/", StringComparison.Ordinal)) embeds.Add(address);
                    break;
            }
        }
        if (package.Files.Count > 0) return new[] { package };
        return includeExternal ? await DiscoverBundleTargets(embeds, destination, token) : null;
    }

    private async Task<DownloadFile> ResolveQueuedCracked(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var pages = ReadQueuedStreamPages(saved, source, IsCrackedVideo)
            .Concat(ReadQueuedDescriptorPages(saved, IsCrackedVideo))
            .GroupBy(address => CrackedPage.Match(address.AbsolutePath).Groups["id"].Value, StringComparer.Ordinal)
            .Take(2).ToArray();
        if (pages.Length != 1) return null;
        var page = pages[0].First();
        var packages = await DiscoverCracked(page, destination, token, includeExternal: false);
        var package = packages?.SingleOrDefault();
        if (package == null) return null;
        if (saved.Hls == null && TryRestoreRetainedHls(saved, package, out var retained)) return retained;
        var original = DirectHttpAddress(saved.Url?.OriginalString);
        if (saved.Hls != null || original is { Scheme: "https" } && original.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var streams = package.Files.Where(item => IsMatchingPublishedHls(item.Hls, saved.Hls, original)).Take(2).ToArray();
            if (streams.Length != 1) return null;
            streams[0].Name = saved.Name;
            streams[0].RelativeFolder = saved.RelativeFolder;
            streams[0].Checksum = ReadQueuedChecksum(saved);
            return streams[0];
        }
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var published = new HashSet<string>(package.Files.Where(file => file.Url.Scheme == "https" && IsDebridPublicLink(file.Url))
            .Select(file => file.Url.Host), StringComparer.OrdinalIgnoreCase);
        return await MatchQueuedPublishedMedia(saved, package,
            address => IsPostVideoAddress(address, Cracked) || IsDebridPublicLink(address) && published.Contains(address.Host), token);
    }

    private async Task<IReadOnlyList<Package>> DiscoverCript(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Cript) || !CriptFolder.IsMatch(source.AbsolutePath)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1 }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, Cript, token);
        if (html == null) return null;
        var targets = new HashSet<Uri>();
        bool challenge = ShareChallenge.IsMatch(html) || html.IndexOf("linksafe_csrf_token", StringComparison.OrdinalIgnoreCase) >= 0;
        if (!challenge)
        {
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = link.Groups["attributes"].Value;
                string declared = ReadHtmlAttribute(attrs, "data-download-url");
                if (declared.Length == 0) continue;
                var delivery = ReadMediaLink(page, declared);
                if (IsDebridPublicLink(delivery) && delivery.Scheme == "https" && !IsHost(delivery, Cript))
                    targets.Add(delivery);
            }
            foreach (Match form in TakefileForms.Matches(html))
            {
                string action = WebUtility.HtmlDecode(ReadHtmlAttribute(form.Groups["attributes"].Value, "action"));
                if (!Uri.TryCreate(action, UriKind.Absolute, out var target) || !IsWeb(target) ||
                    !target.IsLoopback || target.UserInfo.Length != 0 ||
                    !target.AbsolutePath.TrimEnd('/').Equals("/flash/addcrypted2", StringComparison.OrdinalIgnoreCase)) continue;
                var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
                {
                    string attributes = input.Groups["attributes"].Value;
                    string name = ReadHtmlAttribute(attributes, "name");
                    if (name is "crypted" or "jk" or "k")
                        fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "value"));
                }
                fields.TryGetValue("crypted", out string encrypted);
                fields.TryGetValue("k", out string key);
                fields.TryGetValue("jk", out string function);
                targets.UnionWith(DecodeCnlLinks(encrypted, key, function).Where(link => !IsHost(link, Cript)));
            }
            var visited = new HashSet<Uri>();
            foreach (Match item in CriptPopup.Matches(html))
            {
                string value = WebUtility.HtmlDecode(item.Groups["target"].Value);
                if (!Uri.TryCreate(page, value, out var relay) || relay.Scheme != "https" ||
                    !IsPostVideoAddress(relay, Cript) || relay == page || !visited.Add(relay)) continue;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, relay);
                    request.Headers.Referrer = page;
                    using var response = await SendForHeaders(request, token);
                    if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                        response.Headers.Location is not { } location || !Uri.TryCreate(relay, location, out var target)) continue;
                    if (IsDebridPublicLink(target) && !IsHost(target, Cript)) targets.Add(target);
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is IOException or HttpRequestException or TimeoutException) { }
            }
        }
        var packages = await DiscoverBundleTargets(targets, destination, token);
        if (packages.Count > 0 || RequestBrowserLink == null) return packages;
        var (selected, _) = await RequestBrowserLink(page, token);
        return IsDebridPublicLink(selected) && !IsHost(selected, Cript)
            ? await DiscoverBundleTargets(new[] { selected }, destination, token) : packages;
    }

    private async Task<IReadOnlyList<Package>> DiscoverKvsEmbeds(Uri source, string destination, CancellationToken token)
    {
        string provider = KvsProvider(source);
        if (provider is not (CrazyPorn or DonkParty) || !source.AbsolutePath.StartsWith("/videos/", StringComparison.Ordinal)) return null;
        var (page, html) = await ReadPublicVideoPost(new UriBuilder(source) { Scheme = "https", Port = -1 }.Uri, provider, token);
        if (html == null) return null;
        var embeds = PostMediaTags.Matches(html).Cast<Match>()
            .Where(tag => tag.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase))
            .Select(tag => WebUtility.HtmlDecode(ReadHtmlAttribute(tag.Groups["attributes"].Value, "src")))
            .Where(value => value.Length > 0)
            .Select(value => Uri.TryCreate(page, value, out var frame) ? frame : null)
            .Where(frame => IsDebridPublicLink(frame) && !IsHost(frame, provider));
        return await DiscoverBundleTargets(embeds, destination, token);
    }
}
