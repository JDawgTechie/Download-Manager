using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Dfxtra = "dfxtra.com";
    private const string ComicMuseum = "digitalcomicmuseum.com";
    private const string DirectUpload = "directupload.eu";
    private const string Dirtyship = "dirtyship.com";
    internal const string Dj1234 = "dj1234.com";
    private static readonly Uri DfxtraOrigin = new("https://members.dfxtra.com/");
    private static readonly Uri ComicOrigin = new("https://digitalcomicmuseum.com/");
    private static readonly Uri DjOrigin = new("https://www.dj1234.com/");
    private static readonly Regex DfxtraVideoPath = new(
        @"\A/(?:[a-z]{2}/)?(?:video|movie)/(?:[a-z0-9_%\-]+/){1,2}(?<id>[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex DfxtraDownloadPath = new(
        @"\A/movieaction/download/(?<id>[0-9]+)/(?<quality>[0-9]+)p/mp4/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex ComicId = new(@"\A[0-9]{1,15}\z", RegexOptions.CultureInvariant);
    private static readonly Regex DirectUploadPath = new(
        @"\A/file/d/[0-9]+/[a-z0-9_-]+\.htm\z", RegexOptions.IgnoreCase);
    private static readonly Regex DirtyshipPath = new(@"\A/[a-z0-9-]+/\z", RegexOptions.IgnoreCase);
    private static readonly Regex DjTrackPath = new(
        @"\A/(?:song/player/|music/info-)(?<id>[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex PublishedMp4 = new(
        """["'](?<url>https://[^"'\\<>\s]+\.mp4(?:\?[^"'\s<>]*)?)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PublishedAudio = new(
        """<audio\b(?<attributes>[^>]*)>|<source\b(?<attributes>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MemberLogout = new(
        """\bhref\s*=\s*["'][^"']*(?:[/?;]logout\b|[?&;]action=logout\b)[^"']*["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsDjTrack(Uri address) =>
        (IsPostVideoAddress(address, Dj1234) || IsPostVideoAddress(address, "mvpdj.com") || IsPostVideoAddress(address, "mvpdj.cn")) &&
        DjTrackPath.IsMatch(address.AbsolutePath);

    private static string ComicSelection(Uri address)
    {
        if (!IsPostVideoAddress(address, ComicMuseum) || address.AbsolutePath is not ("/" or "/index.php")) return null;
        var query = HttpUtility.ParseQueryString(address.Query);
        string detail = query["dlid"];
        string download = query["did"];
        if (detail != null && download != null && detail != download) return null;
        string id = download ?? detail;
        return id != null && ComicId.IsMatch(id) ? id : null;
    }

    private static string PublishedDownloadProvider(Uri source)
    {
        if (IsDjTrack(source)) return Dj1234;
        if (ComicSelection(source) != null) return ComicMuseum;
        if (IsPostVideoAddress(source, Dfxtra) &&
            (DfxtraVideoPath.IsMatch(source.AbsolutePath) || DfxtraDownloadPath.IsMatch(source.AbsolutePath))) return Dfxtra;
        if ((IsPostVideoAddress(source, DirectUpload) || IsPostVideoAddress(source, "directupload.net")) &&
            DirectUploadPath.IsMatch(source.AbsolutePath)) return DirectUpload;
        if (IsPostVideoAddress(source, Dirtyship) && DirtyshipPath.IsMatch(source.AbsolutePath) &&
            source.AbsolutePath is not ("/actors/" or "/contact/" or "/terms-of-service/" or "/privacy-policy/")) return Dirtyship;
        return null;
    }

    private static Uri PublishedDownloadPage(Uri source, string provider) => provider switch
    {
        ComicMuseum => new Uri(ComicOrigin, "index.php?dlid=" + ComicSelection(source)),
        Dj1234 => new Uri(DjOrigin, "music/info-" + DjTrackPath.Match(source.AbsolutePath).Groups["id"].Value),
        Dfxtra when source.Host.StartsWith("members.", StringComparison.OrdinalIgnoreCase) || DfxtraDownloadPath.IsMatch(source.AbsolutePath)
            => new Uri(DfxtraOrigin, source.PathAndQuery),
        _ => new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri
    };

    private async Task<CookieContainer> OpenPublishedDownloadSession(SavedAccount account, CancellationToken token)
    {
        string provider = account.Provider;
        var origin = provider == Dfxtra ? DfxtraOrigin : provider == ComicMuseum ? ComicOrigin : DjOrigin;
        var jar = new CookieContainer();
        string secret = account.Secret()?.TrimStart();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException($"Enter a password or session cookies for {provider}.");
        if (IsAbbyWintersCookie(secret) || secret.StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, origin, secret, provider);
        else
        {
            if (provider == Dfxtra) throw new IOException("Sign in to Dfxtra in your browser and enter the session cookies.");
            string loginPath = provider == ComicMuseum ? "forum/index.php?action=login" : "user/login";
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, loginPath), jar, token, siteName: provider);
            if (ShareChallenge.IsMatch(html)) throw new IOException($"Sign in to {provider} in your browser and enter the session cookies.");
            string actionPath = provider == ComicMuseum ? "/forum/index.php" : "/user/login/save";
            var (action, fields) = TakefileLoginForm(origin, page, html, account.Name, secret, exactLoginPath: actionPath);
            if (action == null) throw new IOException($"{provider} did not publish a supported sign-in form.");
            var (_, reply) = await ReadScopedMemberPage(origin, action, jar, token, fields, provider);
            if (provider == Dj1234 && !reply.TrimStart().StartsWith("<", StringComparison.Ordinal) && Get(Parse(reply), "code") != "200")
                throw new IOException("DJ1234 did not accept the saved credentials.");
        }
        var profile = new Uri(origin, provider == Dfxtra ? "en" : provider == ComicMuseum ? "forum/index.php" : "user/useraccount");
        var (_, sessionPage) = await ReadScopedMemberPage(origin, profile, jar, token, siteName: provider);
        bool active = provider == Dj1234 ? IsDjSession(sessionPage) : MemberLogout.IsMatch(sessionPage) ||
            provider == Dfxtra && Regex.IsMatch(sessionPage, @"""siteSection""\s*:\s*""members""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (!active)
            throw new IOException($"{provider} did not accept the saved session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private static bool IsDjSession(string page)
    {
        if (MemberLogout.IsMatch(page)) return true;
        string content = page.Trim();
        if (!content.StartsWith("{", StringComparison.Ordinal)) return false;
        try
        {
            var result = Parse(content);
            return Number(result, "userid") > 0 || Number(result, "user_id") > 0 || Get(result, "code") == "200" &&
                (Map(result, "data") != null || !string.IsNullOrEmpty(Get(result, "username")));
        }
        catch (ArgumentException) { return false; }
    }

    private static bool IsPublishedAssetDelivery(Uri address, string provider) =>
        address is { Scheme: "https" } && IsDebridPublicLink(address) && provider switch
        {
            ComicMuseum => IsHost(address, ComicMuseum),
            DirectUpload => IsHost(address, DirectUpload) || IsHost(address, "directupload.net"),
            Dfxtra => IsHost(address, Dfxtra) || IsHost(address, "gammacdn.com"),
            _ => true
        };

    private async Task<(Uri Address, string Title, long? Size)> ResolvePublishedDownload(Uri page, string provider,
        CookieContainer session, bool authenticated, CancellationToken token)
    {
        if (provider == Dfxtra && DfxtraDownloadPath.IsMatch(page.AbsolutePath))
            return authenticated ? (page, DfxtraDownloadPath.Match(page.AbsolutePath).Groups["id"].Value + ".mp4", null) : default;
        if (provider == DirectUpload)
        {
            using var response = await GetFollowing(page, token, (_, target) =>
            {
                if (!IsPublishedAssetDelivery(target, provider)) throw new InvalidDataException("Directupload redirected to an unsupported site.");
            });
            if (!response.IsSuccessStatusCode) return default;
            var effective = response.RequestMessage.RequestUri;
            if (!DirectUploadPath.IsMatch(effective.AbsolutePath)) return default;
            var address = new UriBuilder(effective) { Path = "/down/" + effective.AbsolutePath.Substring(6), Query = "", Fragment = "" }.Uri;
            string title = Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(page.AbsolutePath));
            return (address, title, null);
        }

        Uri effectivePage;
        string html;
        if (authenticated)
            (effectivePage, html) = await ReadScopedMemberPage(new Uri(page.GetLeftPart(UriPartial.Authority)), page, session, token, siteName: provider);
        else
            (effectivePage, html) = await ReadPublicVideoPost(page, provider, token);
        if (html == null) return default;
        string displayName = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        if (displayName.Length == 0) displayName = Uri.UnescapeDataString(page.Segments.Last().Trim('/'));
        var links = new List<(Uri Address, string Label, int Priority)>();
        foreach (Match row in AlphaEpisodeAnchors.Matches(html))
        {
            string attributes = row.Groups["attributes"].Value;
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
            if (!Uri.TryCreate(effectivePage, href, out var link) || !IsPublishedAssetDelivery(link, provider)) continue;
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(row.Groups["label"].Value, "")).Trim();
            if (provider == ComicMuseum)
            {
                var query = HttpUtility.ParseQueryString(link.Query);
                if (link.AbsolutePath == "/index.php" && query["dlid"] == ComicSelection(page) && label.Length > 0)
                    displayName = label;
                string comicId = ComicSelection(page);
                string linkId = ComicSelection(link);
                bool hasId = query["did"] != null || query["dlid"] != null;
                bool action = string.Equals(query["ACT"], "dl", StringComparison.OrdinalIgnoreCase);
                if (authenticated && link.AbsolutePath == "/index.php" && link != page &&
                    (linkId == comicId && (action || query["did"] != null) || !hasId && action))
                    links.Add((link, label, linkId == comicId ? 2 : 1));
            }
            if (provider == Dfxtra && authenticated)
            {
                var download = DfxtraDownloadPath.Match(link.AbsolutePath);
                if (download.Success && download.Groups["id"].Value == DfxtraVideoPath.Match(page.AbsolutePath).Groups["id"].Value &&
                    int.TryParse(download.Groups["quality"].Value, out int quality))
                    links.Add((link, label, quality));
            }
            if (provider == Dj1234 && authenticated && link.Host == DjOrigin.Host &&
                link.AbsolutePath == "/song/purchase/" + DjTrackPath.Match(page.AbsolutePath).Groups["id"].Value + "/2")
                links.Add((link, label, 1));
        }
        var preferred = links.OrderByDescending(item => item.Priority).FirstOrDefault();
        if (provider == ComicMuseum && preferred.Address != null &&
            links.Where(item => item.Priority == preferred.Priority).Select(item => item.Address).Distinct().Skip(1).Any())
            return (null, displayName, null);
        if (preferred.Address != null) return (preferred.Address, displayName, null);
        if (provider == ComicMuseum) return (null, displayName, null);
        var mediaTags = provider == Dj1234 ? PublishedAudio : PostMediaTags;
        foreach (Match entry in mediaTags.Matches(html))
        {
            string value = WebUtility.HtmlDecode(ReadHtmlAttribute(entry.Groups["attributes"].Value, "src"));
            if (Uri.TryCreate(effectivePage, value, out var media) && IsPublishedAssetDelivery(media, provider) &&
                (provider == Dj1234 ? FileNames.Extension(media.AbsolutePath).ToLowerInvariant() is ".mp3" or ".m4a" or ".wav" :
                    media.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)))
                return (media, displayName, null);
        }
        if (provider is Dfxtra or Dirtyship)
        {
            string value = PublishedMp4.Match(WebUtility.HtmlDecode(html)).Groups["url"].Value;
            if (Uri.TryCreate(value, UriKind.Absolute, out var media) && IsPublishedAssetDelivery(media, provider))
                return (media, displayName, null);
        }
        return default;
    }

    private Task<HttpResponseMessage> SendPublishedAsset(Uri address, Uri page, string provider,
        CookieContainer session, HttpMethod method, Action<HttpRequestMessage, Uri> range, CancellationToken token) =>
        GetFollowing(address, token, (request, target) =>
        {
            if (!IsPublishedAssetDelivery(target, provider)) throw new InvalidDataException($"{provider} redirected to an unsupported download address.");
            request.Headers.Referrer = new Uri(page.GetLeftPart(UriPartial.Authority));
            if (session != null && target.Host == page.Host)
            {
                string cookie = session.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range?.Invoke(request, target);
        }, method);

    private static bool IsPublishedAsset(HttpResponseMessage response, string provider)
    {
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml") return false;
        if (HasAnonymousAttachment(response)) return true;
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
        return provider switch
        {
            DirectUpload => contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase),
            Dfxtra or Dirtyship => contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase),
            Dj1234 => contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase),
            ComicMuseum => contentType is "application/octet-stream" or "application/zip" or "application/x-rar-compressed" or "application/vnd.comicbook+zip",
            _ => false
        };
    }

    private async Task<Package> DiscoverPublishedDownload(Uri source, string destination, SavedAccount account,
        CancellationToken token, Uri savedDelivery = null)
    {
        string provider = PublishedDownloadProvider(source);
        if (provider == null || account != null && (!account.Enabled || account.Provider != provider)) return null;
        var page = PublishedDownloadPage(source, provider);
        if (provider == Dfxtra && account != null) page = new Uri(DfxtraOrigin, source.PathAndQuery);
        var session = account == null ? null : await OpenPublishedDownloadSession(account, token);
        var (address, title, size) = await ResolvePublishedDownload(page, provider, session, account != null, token);
        if (savedDelivery != null && (address == null ||
            address.GetLeftPart(UriPartial.Path) != savedDelivery.GetLeftPart(UriPartial.Path))) return null;
        if (address == null && (provider != ComicMuseum || title == null || account != null)) return null;
        string name = title;
        if (address != null)
        {
            using var info = await SendPublishedAsset(address, page, provider, session, HttpMethod.Head, null, token);
            using var firstByte = info.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ||
                IsPublishedAsset(info, provider) && info.Content.Headers.ContentLength == null
                ? await SendPublishedAsset(address, page, provider, session, HttpMethod.Get, (request, _) =>
                {
                    request.Headers.Range = new RangeHeaderValue(0, 0);
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                }, token) : null;
            var metadata = firstByte ?? info;
            if (IsPublishedAsset(metadata, provider))
            {
                size = metadata.StatusCode == HttpStatusCode.PartialContent
                    ? metadata.Content.Headers.ContentRange?.Length : metadata.Content.Headers.ContentLength;
                name = metadata.Content.Headers.ContentDisposition?.FileNameStar ??
                    metadata.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? name;
                if (!Path.HasExtension(name))
                {
                    string extension = FileNames.Extension(metadata.RequestMessage.RequestUri.AbsolutePath);
                    if (extension is not (".htm" or ".html" or ".php" or "")) name += extension;
                    else if (metadata.Content.Headers.ContentType?.MediaType is { } media)
                        name += media switch { "image/jpeg" => ".jpg", "image/png" => ".png", "image/gif" => ".gif", "image/webp" => ".webp",
                            "video/mp4" => ".mp4", "audio/mpeg" => ".mp3", "application/zip" => ".zip", _ => "" };
                }
            }
            else if (metadata.StatusCode is not (HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)) return null;
        }
        if (provider is Dfxtra or Dirtyship && !Path.HasExtension(name)) name += ".mp4";
        if (provider == Dj1234 && !Path.HasExtension(name)) name += ".mp3";
        name = FileNames.Safe(name);
        var package = new Package { Source = page, Destination = destination, Name = name, Account = account };
        package.Files.Add(new DownloadFile
        {
            Url = page, Name = name, Size = size, Category = FileNames.Category(name),
            RequiresAccount = provider == ComicMuseum || account != null,
            FileAccount = account == null ? null : new DownloadAccount(account.Provider, account.Name),
            HttpPolicy = provider switch
            {
                ComicMuseum => new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0),
                DirectUpload => new SavedHttpPolicy(false, false, 0),
                _ => null
            }
        });
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedPublishedDownload(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || saved.RequiresAccount && account == null ||
            saved.FileAccount is { } bound && (account?.Provider != bound.Provider ||
                !string.Equals(account?.Name, bound.Name, StringComparison.OrdinalIgnoreCase))) return null;
        string provider = saved.EngineHost switch
        {
            "directuploadnet" or "directupload.net" => DirectUpload,
            "dirtyshipcom" => Dirtyship,
            "mvpdj.com" or "mvpdj.cn" => Dj1234,
            _ => saved.EngineHost
        };
        if (provider == ComicMuseum && account == null) return null;
        bool savedPage = PublishedDownloadProvider(saved.Url) == provider;
        var page = savedPage ? saved.Url : PublishedDownloadProvider(source) == provider &&
            IsPublishedAssetDelivery(saved.Url, provider) ? source : null;
        if (provider == ComicMuseum)
        {
            var properties = ReadQueuedProperties(saved);
            var ids = ReadQueuedStreamPages(saved, source, address => ComicSelection(address) != null)
                .Append(DirectHttpAddress(Get(properties, "premium_directlink")))
                .Select(ComicSelection).Where(id => id != null).Distinct(StringComparer.Ordinal).Take(2).ToArray();
            if (ids.Length != 1) return null;
            page = new Uri(ComicOrigin, "index.php?dlid=" + ids[0]);
        }
        if (page == null) return null;
        var package = await DiscoverPublishedDownload(page, destination, account, token,
            savedPage || provider == ComicMuseum ? null : saved.Url);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(saved.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)) return null;
        candidate.RelativeFolder = saved.RelativeFolder ?? candidate.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenPublishedDownload(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string provider = PublishedDownloadProvider(file.Url);
        if (file.RequiresAccount && (account?.Enabled != true || account.Provider != provider ||
            file.FileAccount is { } bound && !string.Equals(account.Name, bound.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException($"Select the {provider} account used to add this file.");
        var session = file.RequiresAccount ? await OpenPublishedDownloadSession(account, token) : null;
        var (address, _, _) = await ResolvePublishedDownload(file.Url, provider, session, session != null, token);
        if (address == null) throw new IOException($"{provider} did not provide the saved file.");
        var response = await SendPublishedAsset(address, file.Url, provider, session, HttpMethod.Get, range, token);
        if (response.IsSuccessStatusCode && !IsPublishedAsset(response, provider))
        {
            using (response) throw new IOException($"{provider} returned a page instead of the file.");
        }
        return RequireSavedDeliverySize(response, file, provider);
    }
}
