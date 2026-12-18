using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Vimeo = "vimeo.com";
    private const string VimeoPro = "vimeopro.com";
    private const string Vidyard = "vidyard.com";
    private static readonly Uri VimeoApi = new("https://api.vimeo.com/");
    private static readonly Uri VimeoWeb = new("https://vimeo.com/");
    private static readonly Regex VimeoVideo = Route(@"/(?:video/|channels/[^/]+/|groups/[^/]+/videos/|(?:showcase|album)/[0-9]+/video/)?(?<id>[0-9]{1,15})(?:/(?<hash>[a-fA-F0-9]{8,24}))?");
    private static readonly Regex VimeoPlay = Route(@"/play/[0-9]+");
    private static readonly Regex VimeoPlayId = new(@"\A(?<id>[0-9]{1,15})(?:_(?<quality>[0-9]{2,4})_(?<hash>[a-fA-F0-9]{8,24}))?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex VimeoHash = new(@"\A[a-fA-F0-9]{8,24}\z", RegexOptions.CultureInvariant);
    private static readonly Regex VimeoPortfolio = Route(@"/[^/]+/[^/]+(?:/video/[0-9]+)?");
    private static readonly Regex AuthorizedDownloadAttribute = new(@"\sdownload(?:\s|=|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VimeoSignedIn = new("""\bhref\s*=\s*["'][^"']*/(?:log_out|logout)(?:[?/][^"']*)?["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VidyardPage = Route(@"/(?:watch|share)/[a-zA-Z0-9_-]+");

    private sealed record PublishedVideoDownload(string Key, Uri Asset, string Label, long? Size);

    private static Uri VimeoCanonical(Uri source)
    {
        if (!IsPostVideoAddress(source, Vimeo)) return null;
        var parts = VimeoVideo.Match(source.AbsolutePath);
        var query = HttpUtility.ParseQueryString(source.Query);
        string hash = query["h"] ?? parts.Groups["hash"].Value;
        if (source.Host == "player.vimeo.com" && VimeoPlay.IsMatch(source.AbsolutePath))
        {
            parts = VimeoPlayId.Match(query["s"] ?? "");
            hash = parts.Groups["hash"].Value;
        }
        if (!parts.Success || hash.Length > 0 && !VimeoHash.IsMatch(hash)) return null;
        return new Uri(VimeoWeb, parts.Groups["id"].Value + (hash.Length > 0 ? "/" + hash : ""));
    }

    private static bool IsVimeoPro(Uri source) => IsPostVideoAddress(source, VimeoPro) && VimeoPortfolio.IsMatch(source.AbsolutePath);

    internal static bool IsVimeoForAccount(Uri source, string provider) => provider == Vimeo &&
        (VimeoCanonical(source) != null || IsVimeoPro(source));

    private static bool IsVidyardSource(Uri source) => IsPostVideoAddress(source, Vidyard) && VidyardPage.IsMatch(source.AbsolutePath);

    private static string VimeoAccessToken(SavedAccount account)
    {
        string secret = account?.Secret()?.Trim();
        if (secret?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) != true) return null;
        string credential = secret.Substring(7).Trim();
        return ValidPortalToken(credential) ? credential : null;
    }

    private async Task<Dictionary<string, object>> ReadVimeoApi(string route, string credential, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(VimeoApi, route));
        request.Headers.Accept.ParseAdd("application/vnd.vimeo.*+json;version=3.4");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        return ReadProviderJsonObject(await ReadText(response.Content, token));
    }

    private async Task CheckVimeoAccount(SavedAccount account, CancellationToken token)
    {
        string credential = VimeoAccessToken(account);
        if (credential != null)
        {
            var identity = await ReadVimeoApi("me?fields=uri,name", credential, token);
            if (string.IsNullOrWhiteSpace(Get(identity, "uri"))) throw new IOException("Vimeo did not accept the API token.");
        }
        else
        {
            var session = SCookies(account, VimeoWeb, Vimeo);
            if (session.Count == 0) throw new IOException("Enter a Vimeo access token prefixed with Bearer, or browser session cookies.");
            var (_, profile) = await ReadScopedMemberPage(VimeoWeb, new Uri(VimeoWeb, "settings"), session, token, siteName: Vimeo);
            if (!VimeoSignedIn.IsMatch(profile)) throw new IOException("Vimeo did not confirm the browser session.");
        }
        account.EngineStatus = "Signed in";
    }

    private static IEnumerable<(Uri Address, string Label)> PublishedVideoDownloadLinks(Uri page, string html)
    {
        foreach (Match item in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = item.Groups["attributes"].Value;
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(item.Groups["label"].Value, "")).Trim();
            if (!AuthorizedDownloadAttribute.IsMatch(attrs) &&
                !ReadHtmlAttribute(attrs, "rel").Equals("download", StringComparison.OrdinalIgnoreCase) &&
                !ReadHtmlAttribute(attrs, "data-action").Equals("download", StringComparison.OrdinalIgnoreCase)) continue;
            var asset = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
            if (asset != null && !IsPlaylist(asset)) yield return (asset, label);
        }
    }

    private async Task<(Uri Page, string Title, PublishedVideoDownload[] Options)> ReadVimeoDownloads(Uri source, SavedAccount account,
        CancellationToken token)
    {
        var page = VimeoCanonical(source);
        if (page == null || account != null && account is not { Enabled: true, Provider: Vimeo }) return default;
        var video = VimeoVideo.Match(page.AbsolutePath);
        string id = video.Groups["id"].Value;
        if (VimeoAccessToken(account) is { } credential)
        {
            string hash = video.Groups["hash"].Value;
            string route = "videos/" + id + (hash.Length > 0 ? ":" + hash : "") + "?fields=name,download";
            var info = await ReadVimeoApi(route, credential, token);
            if (info == null) return default;
            var options = ArdObjects(info, "download").Select(item =>
            {
                string quality = Get(item, "quality");
                long? height = Number(item, "height");
                string label = height.HasValue ? height.Value + "p" : Get(item, "public_name") ?? quality;
                string format = Get(item, "type");
                var asset = ReadMediaLink(page, Get(item, "link"));
                return new PublishedVideoDownload($"{quality}-{height}-{format}", asset, label, Number(item, "size"));
            }).Where(item => item.Asset != null && !IsPlaylist(item.Asset) && !string.IsNullOrWhiteSpace(item.Label))
                .GroupBy(item => item.Key, StringComparer.Ordinal).Where(group => group.Count() == 1)
                .Select(group => group.Single()).ToArray();
            return (page, FileNames.Safe(Get(info, "name") ?? id), options);
        }

        var session = account == null ? new CookieContainer() : SCookies(account, VimeoWeb, Vimeo);
        if (account != null && session.Count == 0) throw new IOException("Enter Vimeo browser session cookies or an API token.");
        var (publication, html) = await ReadScopedMemberPage(VimeoWeb, page, session, token, siteName: Vimeo);
        if (ShareChallenge.IsMatch(html)) return default;
        var links = PublishedVideoDownloadLinks(publication, html).Where(item => IsHost(item.Address, Vimeo) ||
            IsHost(item.Address, "vimeocdn.com")).Select(item =>
        {
            string label = FilePageValue(UpskirtResolution, item.Label);
            return new PublishedVideoDownload(label.Length == 0 ? "download" : label + "p",
                item.Address, label.Length == 0 ? "" : label + "p", null);
        }).GroupBy(item => item.Key, StringComparer.Ordinal).Where(group => group.Select(item => item.Asset).Distinct().Count() == 1)
            .Select(group => group.First()).ToArray();
        return (publication, EGalleryTitle(publication, html), links);
    }

    private async Task<Package> DiscoverVimeoVideo(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var (page, title, options) = await ReadVimeoDownloads(source, account, token);
        if (options is not { Length: > 0 }) return null;
        var package = new Package { Source = page, Name = title, Destination = destination, Account = account };
        foreach (var item in options)
        {
            var selection = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = Uri.EscapeDataString(item.Key) }.Uri;
            string suffix = string.IsNullOrWhiteSpace(item.Label) ? "" : " " + item.Label;
            AddEGalleryFile(package, selection, title + suffix + ".mp4", item.Size);
            BindFileToAccount(package.Files.Last(), account);
        }
        return package;
    }

    private async Task<IReadOnlyList<Package>> DiscoverVimeoPortfolio(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsVimeoPro(source) || account != null && account.Provider != Vimeo) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), VimeoPro, token);
        if (html == null || ShareChallenge.IsMatch(html)) return null;
        var targets = UVideoFrames(page, html).Concat(SPageLinks(page, html)).Where(item => VimeoCanonical(item) != null)
            .Distinct().Take(100).ToArray();
        var packages = new List<Package>();
        foreach (var target in targets)
        {
            var package = await DiscoverVimeoVideo(target, destination, account, token);
            if (package != null) packages.Add(package);
        }
        return packages.Count == 0 ? null : packages;
    }

    private async Task<HttpResponseMessage> OpenVimeoVideo(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account is not { Enabled: true, Provider: Vimeo })
            throw new IOException("Select the saved Vimeo account for this file.");
        var (page, _, options) = await ReadVimeoDownloads(file.Url, file.RequiresAccount ? account : null, token);
        string selected = Uri.UnescapeDataString(file.Url.Fragment.TrimStart('#'));
        var option = options?.SingleOrDefault(item => item.Key == selected &&
            (!file.Size.HasValue || !item.Size.HasValue || file.Size == item.Size));
        if (option == null) throw new IOException("Vimeo no longer offers the selected download.");
        return await OpenKFileDelivery(file, option.Asset, range, token, page);
    }

    private async Task<(Uri Page, Uri Asset, string Title)> ReadVidyardDownload(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Vidyard, token);
        if (html == null || ShareChallenge.IsMatch(html)) return default;
        var asset = PublishedVideoDownloadLinks(page, html).OrderByDescending(item =>
            SMediaHeight(item.Label + " " + item.Address.AbsolutePath)).Select(item => item.Address).FirstOrDefault();
        return (page, asset, EGalleryTitle(page, html));
    }
}
