using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Playvids = "playvids.com";
    private const string Playmate = "playmate.to";
    private static readonly Uri PlaymateOrigin = new("https://playmate.to/");
    private static readonly Regex PlaymatePath = Route(@"/watch/(?<value>[a-z0-9]+)");
    private static readonly Regex PlayvidsPath = Route(@"/(?:[a-z]{2}/)?(?!account/|terms/|search/)[a-z0-9_-]+/[a-z0-9_-]+");
    private static readonly Regex PlayvidsHeight = new(@"\A#playvids=(?<value>[0-9]{1,4})\z", RegexOptions.IgnoreCase);
    private static readonly Regex PlayvidsSource = new(
        """(?:\bdata-(?:hls-)?src(?<height>[0-9]{3,4})\s*=\s*["']|\b(?<height>[0-9]{3,4})p\s*=\s*["']|video_vars(?:\[video_urls\])?\[(?<height>[0-9]{3,4})p\]=\s*)(?<url>https?://[^"'<> \r\n]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsPlaymateVideo(Uri source) => IsPostVideoAddress(source, Playmate) && PlaymatePath.IsMatch(source.AbsolutePath);

    internal static bool IsPlayvidsVideo(Uri source) =>
        (IsPostVideoAddress(source, Playvids) || IsPostVideoAddress(source, "pornflip.com")) &&
        PlayvidsPath.IsMatch(source.AbsolutePath);

    private async Task<(Uri Page, string Name, Uri Playlist)> ReadPlaymate(Uri source, CancellationToken token)
    {
        string code = FilePageValue(PlaymatePath, source.AbsolutePath);
        var page = new Uri(PlaymateOrigin, "watch/" + code);
        var (_, json) = await ReadScopedMemberPage(PlaymateOrigin, new Uri(PlaymateOrigin, "api/video-meta?filecode=" + code),
            new CookieContainer(), token, siteName: "Playmate");
        var metadata = ReadProviderJsonObject(json);
        if (metadata == null || string.Equals(Get(metadata, "success"), "false", StringComparison.OrdinalIgnoreCase)) return default;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(PlaymateOrigin, "api/s"))
        {
            Content = new StringContent(new JavaScriptSerializer().Serialize(new { c = code, d = "web" }), Encoding.UTF8, "application/json")
        };
        request.Headers.Referrer = page;
        request.Headers.TryAddWithoutValidation("Origin", PlaymateOrigin.GetLeftPart(UriPartial.Authority));
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"Playmate returned HTTP {(int)response.StatusCode}.");
        var video = ReadProviderJsonObject(await ReadText(response.Content, token));
        var playlist = ReadMediaLink(page, Get(video, "sx"));
        return (page, FileNames.Safe(Get(metadata, "title") ?? code), IsPublishedFileDelivery(playlist) ? playlist : null);
    }

    private async Task<Package> DiscoverPlaymate(Uri source, string destination, CancellationToken token)
    {
        if (!IsPlaymateVideo(source)) return null;
        var (page, name, playlist) = await ReadPlaymate(source, token);
        return playlist == null ? null : await DiscoverHlsPackage(page, playlist, name, destination, token, page);
    }

    private static Uri PlayvidsOrigin(Uri source) => new(IsPostVideoAddress(source, "pornflip.com") ?
        "https://www.pornflip.com/" : "https://www.playvids.com/");

    private async Task<CookieContainer> PlayvidsSession(Uri origin, SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true } || account.Provider is not (Playvids or "pornflip.com")) return jar;
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, origin, secret, origin.Host.Substring(4));
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0) throw new IOException("Enter the Playvids username and password.");
            var (_, json) = await ReadScopedMemberPage(origin, new Uri(origin, "de/account/login"), jar, token,
                new() { ["login"] = account.Name, ["password"] = secret, ["remember_me"] = "on", ["back_url"] = "" }, "Playvids",
                request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
            var data = ReadProviderJsonObject(json);
            if (string.Equals(Get(data, "status"), "error", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Playvids did not accept the saved sign-in.");
            var next = ReadMediaLink(origin, Get(data, "redirect"));
            if (IsTakefileOrigin(origin, next)) await ReadScopedMemberPage(origin, next, jar, token, siteName: "Playvids");
        }
        var (_, profile) = await ReadScopedMemberPage(origin, origin, jar, token, siteName: "Playvids");
        if (jar.GetCookies(origin)["sunsid"] == null || profile.IndexOf("account/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("Playvids did not accept the saved account.");
        return jar;
    }

    private async Task CheckPlayvids(SavedAccount account, CancellationToken token)
    {
        await PlayvidsSession(PlayvidsOrigin(new Uri("https://" + account.Provider)), account, token);
        account.EngineStatus = "Signed in";
    }

    private async Task<(Uri Page, string Name, (Uri Link, int Height)[] Media)> ReadPlayvids(Uri source, SavedAccount account,
        CancellationToken token)
    {
        var origin = PlayvidsOrigin(source);
        var jar = await PlayvidsSession(origin, account, token);
        var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, source.PathAndQuery), jar, token, siteName: "Playvids");
        var media = PlayvidsSource.Matches(html).Cast<Match>().Select(match =>
            (Link: ReadMediaLink(page, match.Groups["url"].Value), Height: int.Parse(match.Groups["height"].Value)))
            .Concat(PeekPlayerSources.Matches(html).Cast<Match>().Select(tag =>
                (Link: ReadMediaLink(page, ReadHtmlAttribute(tag.Groups["attrs"].Value, "src")), Height: 0)))
            .Where(item => IsPublishedFileDelivery(item.Link) && FileNames.Extension(item.Link.AbsolutePath).ToLowerInvariant() is ".mp4" or ".m3u8")
            .GroupBy(item => item.Link).Select(group => group.First()).OrderByDescending(item => item.Height).ToArray();
        return (page, WebUtilityTitle(html, source.Segments.Last()), media);
    }

    private async Task<Package> DiscoverPlayvids(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPlayvidsVideo(source) || account != null && account.Provider is not (Playvids or "pornflip.com")) return null;
        var (page, title, media) = await ReadPlayvids(source, account, token);
        var package = new Package { Source = source, Name = title, Destination = destination, Account = account };
        foreach (var (link, height) in media)
        {
            var item = new UriBuilder(page) { Fragment = "playvids=" + height }.Uri;
            string label = height > 0 ? title + " - " + height + "p" : title;
            if (FileNames.Extension(link.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var stream = await DiscoverHlsPackage(item, link, label, destination, token, page);
                if (stream != null) package.Files.AddRange(stream.Files);
            }
            else AddEGalleryFile(package, item, label + ".mp4", null);
        }
        foreach (var file in package.Files) BindFileToAccount(file, account);
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<DownloadFile> ResolveQueuedPlaymate(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null) return null;
        var page = IsPlaymateVideo(saved.Url) ? saved.Url : IsPlaymateVideo(source) ? source : null;
        return page == null ? null : MatchQueuedHlsVariant(saved, await DiscoverPlaymate(page, destination, token));
    }

    private async Task<DownloadFile> ResolveQueuedPlayvids(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        var page = IsPlayvidsVideo(saved.Url) ? saved.Url : IsPlayvidsVideo(source) ? source : null;
        if (page == null || saved.FileAccount?.Matches(account) == false ||
            saved.RequiresAccount && account?.Provider is not (Playvids or "pornflip.com")) return null;
        var package = await DiscoverPlayvids(page, destination, account, token);
        var matches = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (!PlayvidsHeight.IsMatch(page.Fragment) || file.Url.Fragment == page.Fragment) &&
            (saved.Hls == null || file.Hls?.Variant == saved.Hls.Variant)).Take(2).ToArray();
        if (matches?.Length != 1 || saved.Dash != null) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Hls != null)
        {
            current.Checksum = ReadQueuedChecksum(saved);
            return current;
        }
        return await ProbeQueuedFile(saved, current, async (file, range, cancellation) =>
            await OpenKFileDelivery(file, await RenewPlayvids(file, account, false, cancellation), range, cancellation, file.Url),
            token, !IsPlayvidsVideo(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<Uri> RenewPlayvids(DownloadFile file, SavedAccount account, bool hls, CancellationToken token)
    {
        var address = file.Url;
        if (file.FileAccount?.Matches(account) == false ||
            file.RequiresAccount && account is not { Enabled: true, Provider: Playvids or "pornflip.com" })
            throw new IOException("Select the saved Playvids account for this video.");
        var (_, _, media) = await ReadPlayvids(address, account, token);
        int.TryParse(FilePageValue(PlayvidsHeight, address.Fragment), out int height);
        string extension = hls ? ".m3u8" : ".mp4";
        return media.FirstOrDefault(item => item.Height == height &&
            FileNames.Extension(item.Link.AbsolutePath).Equals(extension, StringComparison.OrdinalIgnoreCase)).Link ??
            throw new IOException("Playvids no longer publishes the selected video quality.");
    }
}
