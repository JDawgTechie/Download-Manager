using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string PeekVids = "peekvids.com";
    private static readonly Uri PeekOrigin = new("https://www.peekvids.com/");
    private static readonly Uri PeekLogin = new("https://accounts.playvids.com/");
    private static readonly Regex PeekId = new(@"\A[a-z0-9_-]{1,80}\z", RegexOptions.IgnoreCase);
    private static readonly Regex PeekSources = new(
        """\bdata-(?:hls-)?src(?<height>[0-9]{3,4})\s*=\s*["'](?<url>[^"'<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PeekPlayerSources = new(@"<(?:video|source)\b(?<attrs>[^>]+)>",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PeePath = new(@"\A/[ev]/(?<value>[a-z0-9]{1,80})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex PeeMessage = new(@"\bMSG_ID\s*=\s*(?<value>[0-9]{1,20})\b");
    private static readonly Regex PeeToken = new("""\bSTOK\s*=\s*["'](?<value>[^"'<>]{1,2048})["']""");
    private static readonly Regex PeeDelivery = new("""\bSTRIM_BASE\s*=\s*["'](?<value>https://[^"'<>]+)["']""");

    internal static bool IsPeekVideo(Uri address)
    {
        if (!IsPostVideoAddress(address, PeekVids)) return false;
        string id = address.AbsolutePath == "/watch" ? HttpUtility.ParseQueryString(address.Query)["v"] :
            address.AbsolutePath.StartsWith("/v/", StringComparison.OrdinalIgnoreCase) ?
                address.AbsolutePath.Substring(3).Split('/')[0] : null;
        return PeekId.IsMatch(id ?? "");
    }

    private static bool IsPeeVideo(Uri address) =>
        (IsPostVideoAddress(address, "peestream.com") || IsPostVideoAddress(address, "peeplayer.com")) &&
        PeePath.IsMatch(address.AbsolutePath);

    private async Task<CookieContainer> PeekSession(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true, Provider: PeekVids }) return jar;
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, PeekOrigin, secret, PeekVids);
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0)
                throw new IOException("Enter the PeekVids username and password.");
            var (_, json) = await ReadScopedMemberPage(PeekLogin, new Uri(PeekLogin, "de/login/peekvids"), jar, token,
                new() { ["login"] = account.Name, ["password"] = secret, ["remember_me"] = "on", ["back_url"] = "" },
                "PeekVids");
            var data = ReadProviderJsonObject(json);
            var redirect = ReadMediaLink(PeekLogin, Get(data, "redirect"));
            if (Get(data, "status") != "ok" || !IsTakefileOrigin(PeekOrigin, redirect))
                throw new IOException("PeekVids did not accept the saved sign-in.");
            await ReadScopedMemberPage(PeekOrigin, redirect, jar, token, siteName: "PeekVids");
        }
        var (_, profile) = await ReadScopedMemberPage(PeekOrigin, PeekOrigin, jar, token, siteName: "PeekVids");
        if (profile.IndexOf("/account/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("PeekVids did not accept the saved browser session.");
        return jar;
    }

    private async Task CheckPeekVids(SavedAccount account, CancellationToken token)
    {
        await PeekSession(account, token);
        account.EngineStatus = "Signed in";
    }

    private async Task<(Uri Page, string Title, Uri Media)> ReadPeekVideo(Uri address, CookieContainer jar, bool? playlist,
        CancellationToken token, bool allowBrowser = true)
    {
        var (page, html) = await ReadScopedMemberPage(PeekOrigin, new Uri(PeekOrigin, address.PathAndQuery), jar,
            token, siteName: "PeekVids");
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        if (title.Length == 0) title = "PeekVids";
        var links = PeekSources.Matches(html).Cast<Match>()
            .Select(match => (Link: ReadMediaLink(page, match.Groups["url"].Value), Height: int.Parse(match.Groups["height"].Value)))
            .Concat(PeekPlayerSources.Matches(html).Cast<Match>()
                .Select(match => (Link: ReadMediaLink(page, ReadHtmlAttribute(match.Groups["attrs"].Value, "src")), Height: 0)));
        var selected = links.Where(item => IsPublishedFileDelivery(item.Link))
            .Select(item => (item.Link, item.Height, Extension: FileNames.Extension(item.Link.AbsolutePath).ToLowerInvariant()))
            .Where(item => item.Extension is ".mp4" or ".m3u8" &&
                (playlist == null || playlist == (item.Extension == ".m3u8")))
            .OrderByDescending(item => item.Height).ThenBy(item => item.Extension == ".m3u8").FirstOrDefault();
        Uri media = selected.Link;
        if (media == null && allowBrowser && RequestBrowserLink != null)
        {
            var (candidate, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(candidate))
            {
                string extension = FileNames.Extension(candidate.AbsolutePath).ToLowerInvariant();
                if (extension is ".mp4" or ".m3u8" && (playlist == null || playlist == (extension == ".m3u8")))
                    media = candidate;
            }
        }
        return (page, FileNames.Safe(title), media);
    }

    private async Task<(Uri Page, string Title, Uri Media)> ReadPeeVideo(Uri address, CancellationToken token)
    {
        string id = FilePageValue(PeePath, address.AbsolutePath);
        string domain = IsPostVideoAddress(address, "peeplayer.com") ? "peeplayer.com" : "peestream.com";
        var (page, html) = await ReadPublicVideoPost(new UriBuilder("https", address.Host) { Path = "/e/" + id }.Uri, domain, token);
        if (html == null) return default;
        string tokenValue = FilePageValue(PeeToken, html);
        string video = FilePageValue(PeeMessage, html);
        if (video.Length == 0 || tokenValue.Length == 0) return default;
        var origin = ReadMediaLink(page, FilePageValue(PeeDelivery, html)) ?? new Uri(page.GetLeftPart(UriPartial.Authority));
        if (!IsPublishedFileDelivery(origin)) return default;
        var playlist = new Uri(origin.AbsoluteUri.TrimEnd('/') + "/m/" + video + "/master.m3u8?t=" + Uri.EscapeDataString(tokenValue));
        string title = FilePageValue(PasteTitle, html);
        if (title.Length == 0) title = "PeeStream - " + id;
        return (page, FileNames.Safe(title), playlist);
    }

    private async Task<Package> DiscoverPeekOrPeeVideo(Uri source, string destination, SavedAccount account, CancellationToken token,
        bool allowBrowser = true)
    {
        bool peek = IsPeekVideo(source);
        if (peek ? account != null && account.Provider != PeekVids : account != null || !IsPeeVideo(source)) return null;
        var (page, title, media) = peek ? await ReadPeekVideo(source, await PeekSession(account, token), null, token, allowBrowser) :
            await ReadPeeVideo(source, token);
        if (media == null) return null;
        if (FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var stream = await DiscoverHlsPackage(source, media, title, destination, token, page);
            if (stream == null) return null;
            stream.Account = account;
            foreach (var item in stream.Files) BindFileToAccount(item, account);
            return stream;
        }
        var package = new Package { Source = page, Account = account, Destination = destination, Name = title };
        AddEGalleryFile(package, page, title + ".mp4", null);
        BindFileToAccount(package.Files[0], account);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedPeekOrPee(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        bool peek = saved.EngineHost == PeekVids;
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && (!peek || account?.Provider != PeekVids))
            return null;
        Func<Uri, bool> isPage = peek ? IsPeekVideo : IsPeeVideo;
        var page = isPage(saved.Url) ? saved.Url : isPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverPeekOrPeeVideo(page, destination, account, token, allowBrowser: false);
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (!peek || saved.Hls != null || saved.Dash != null) return null;
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenPeekVideo(file, account, range, cancellation, allowBrowser: false), token,
            !isPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<Uri> RenewPeekPlaylist(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, PeekVids);
        var (_, _, media) = await ReadPeekVideo(file.Url, await PeekSession(account, token), true, token);
        return media ?? throw new IOException("PeekVids did not renew the video playlist.");
    }

    private async Task<HttpResponseMessage> OpenPeekVideo(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowBrowser = true)
    {
        account = SelectBoundProviderAccount(file, account, PeekVids);
        var (page, _, media) = await ReadPeekVideo(file.Url, await PeekSession(account, token), false, token, allowBrowser);
        if (media == null) throw new IOException("PeekVids no longer publishes this video.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
