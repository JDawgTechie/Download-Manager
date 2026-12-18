using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Mixcloud = "mixcloud.com";
    private static readonly Uri MixcloudApp = new("https://app.mixcloud.com");
    private static readonly Uri MixcloudHome = new("https://www.mixcloud.com");
    private const string MixcloudTrackFields = "id slug name audioLength previewUrl owner { username displayName } picture { urlRoot } streamInfo { url hlsUrl dashUrl }";
    private const string MixcloudTrackQuery = "query Track($lookup: CloudcastLookup!) { track: cloudcastLookup(lookup: $lookup) { " + MixcloudTrackFields + " } }";
    private const string MixcloudUploadsQuery = "query Uploads($lookup: UserLookup!, $after: String) { user: userLookup(lookup: $lookup) { picture { urlRoot } uploads(first: 20, after: $after, orderBy: LATEST) { pageInfo { hasNextPage endCursor } edges { cursor node { " + MixcloudTrackFields + " } } } } }";
    private static readonly Regex MixcloudRoute = new(@"\A/(?<owner>[a-z0-9_-]+)(?:/(?<slug>[a-z0-9_-]+))?/?\z", RegexOptions.IgnoreCase);
    private static readonly byte[] MixcloudStreamKey = Encoding.ASCII.GetBytes("IFYOUWANTTHEARTISTSTOGETPAIDDONOTDOWNLOADFROMMIXCLOUD");

    private static Uri MixcloudPage(Uri source)
    {
        if (!IsPostVideoAddress(source, Mixcloud)) return null;
        if (source.AbsolutePath.Equals("/widget/iframe/", StringComparison.OrdinalIgnoreCase))
        {
            string feed = HttpUtility.ParseQueryString(source.Query)["feed"];
            if (string.IsNullOrEmpty(feed) || !Uri.TryCreate(MixcloudHome, feed, out source) || !IsPostVideoAddress(source, Mixcloud))
                return null;
        }
        if (!MixcloudRoute.IsMatch(source.AbsolutePath) || source.AbsolutePath.Trim('/').ToLowerInvariant() is
            "login" or "discover" or "categories" or "search" or "upload" or "help" or "about" or "live") return null;
        return new Uri(MixcloudHome, source.AbsolutePath.TrimEnd('/') + "/");
    }

    private async Task<Dictionary<string, object>> SendMixcloud(HttpRequestMessage request, CookieContainer cookies, CancellationToken token)
    {
        if (request.RequestUri.Host != MixcloudApp.Host || request.RequestUri.Scheme != "https")
            throw new InvalidDataException("Mixcloud requested an unexpected account service.");
        request.Headers.Referrer = MixcloudHome;
        request.Headers.TryAddWithoutValidation("Origin", MixcloudHome.GetLeftPart(UriPartial.Authority));
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("X-Mixcloud-Platform", "www");
        string header = cookies.GetCookieHeader(request.RequestUri);
        if (header.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", header);
        string csrf = cookies.GetCookies(request.RequestUri)["csrftoken"]?.Value;
        if (!string.IsNullOrEmpty(csrf)) request.Headers.TryAddWithoutValidation("X-CSRFToken", csrf);
        using var response = await SendForHeaders(request, token);
        if (response.Headers.TryGetValues("Set-Cookie", out var updates))
            foreach (string update in updates)
                try { cookies.SetCookies(request.RequestUri, update); }
                catch (CookieException) { }
        if (!response.IsSuccessStatusCode) return null;
        string body = await ReadText(response.Content, token);
        return body.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
    }

    private async Task<Dictionary<string, object>> MixcloudQuery(string query, object variables, CookieContainer cookies, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(MixcloudApp, "/graphql"));
        request.Content = new StringContent(new JavaScriptSerializer().Serialize(new { query, variables }), Encoding.UTF8, "application/json");
        request.Headers.Accept.ParseAdd("application/json");
        return Map(await SendMixcloud(request, cookies, token), "data");
    }

    private async Task<CookieContainer> OpenMixcloudAccount(SavedAccount account, CancellationToken token)
    {
        var cookies = new CookieContainer();
        if (account == null) return cookies;
        if (account.Provider != Mixcloud) throw new IOException("Select a Mixcloud account for this link.");
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret))
        {
            foreach (string pair in secret.Split(';')) cookies.SetCookies(MixcloudApp, pair.Trim());
        }
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0) throw new IOException("Enter your Mixcloud sign-in.");
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(MixcloudApp, "/authentication/email-login/"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["email"] = account.Name, ["password"] = secret });
            if (!ArdFlag(await SendMixcloud(request, cookies, token), "success"))
                throw new IOException("Mixcloud did not accept the sign-in.");
        }

        const string query = "query Session { viewer { me { id username } } }";
        var viewer = Map(Map(await MixcloudQuery(query, new { }, cookies, token), "viewer"), "me");
        if (string.IsNullOrEmpty(Get(viewer, "username"))) throw new IOException("Mixcloud did not accept the saved session.");
        return cookies;
    }

    private static Uri MixcloudMediaUri(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (Uri.TryCreate(value, UriKind.Absolute, out var plain) && IsPublishedFileDelivery(plain)) return plain;
        try
        {
            byte[] bytes = Convert.FromBase64String(value);
            for (int i = 0; i < bytes.Length; i++) bytes[i] ^= MixcloudStreamKey[i % MixcloudStreamKey.Length];
            return Uri.TryCreate(Encoding.UTF8.GetString(bytes), UriKind.Absolute, out var decoded) && IsPublishedFileDelivery(decoded) ? decoded : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private async Task<Dictionary<string, object>> ReadMixcloudTrack(Uri page, CookieContainer cookies, CancellationToken token)
    {
        var match = MixcloudRoute.Match(page.AbsolutePath);
        var lookup = new { username = match.Groups["owner"].Value, slug = match.Groups["slug"].Value };
        var data = await MixcloudQuery(MixcloudTrackQuery, new { lookup }, cookies, token);
        return Map(data, "track") ?? Map(data, "cloudcastLookup");
    }

    private async Task<IReadOnlyList<Package>> DiscoverMixcloud(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var page = MixcloudPage(source);
        if (page == null || account != null && account.Provider != Mixcloud) return null;
        var cookies = await OpenMixcloudAccount(account, token);
        var match = MixcloudRoute.Match(page.AbsolutePath);
        string username = match.Groups["owner"].Value;
        if (match.Groups["slug"].Length > 0)
        {
            var track = await BuildMixcloudTrack(page, await ReadMixcloudTrack(page, cookies, token), destination, account, token);
            return track == null ? null : new[] { track };
        }

        var package = new Package { Source = page, Name = username, Destination = destination, Account = account };
        var tracks = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var lookup = new { username };
        string after = null;
        Uri picture = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var data = await MixcloudQuery(MixcloudUploadsQuery, new { lookup, after }, cookies, token);
            var user = Map(data, "user");
            var uploads = Map(user, "uploads");
            picture ??= MixcloudMediaUri(Get(Map(user, "picture"), "urlRoot"));
            var edges = ArdObjects(uploads, "edges");
            foreach (var edge in edges)
            {
                var node = Map(edge, "node");
                string slug = Get(node, "slug");
                if (string.IsNullOrEmpty(slug) || !tracks.Add(slug)) continue;
                var trackSource = MixcloudPage(new Uri(page, Uri.EscapeDataString(slug) + "/"));
                if (trackSource == null) continue;
                var track = await BuildMixcloudTrack(trackSource, node, destination, account, token);
                if (track != null) package.Files.AddRange(track.Files);
            }

            var paging = Map(uploads, "pageInfo");
            after = Get(paging, "endCursor") ?? Get(edges.LastOrDefault(), "cursor");
            if (!ArdFlag(paging, "hasNextPage") || string.IsNullOrEmpty(after) || !cursors.Add(after)) break;
        }
        if (picture != null) AddEGalleryFile(package, picture, username + ".jpg");
        return package.Files.Count > 0 ? new[] { package } : null;
    }

    private static (Uri Media, Uri Hls, Uri Dash, bool Preview) MixcloudSources(Dictionary<string, object> track)
    {
        var stream = Map(track, "streamInfo");
        var media = MixcloudMediaUri(Get(stream, "url"));
        var hls = MixcloudMediaUri(Get(stream, "hlsUrl"));
        var dash = MixcloudMediaUri(Get(stream, "dashUrl"));
        bool preview = media == null && hls == null && dash == null;
        return (preview ? MixcloudMediaUri(Get(track, "previewUrl")) : media, hls, dash, preview);
    }

    private async Task<Package> BuildMixcloudTrack(Uri page, Dictionary<string, object> track, string destination, SavedAccount account, CancellationToken token)
    {
        var (media, hls, dash, preview) = MixcloudSources(track);
        string name = Get(track, "name");
        var owner = Map(track, "owner");
        string artist = Get(owner, "displayName") ?? Get(owner, "username");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(artist)) return null;
        string title = FileNames.Safe((preview ? "[preview] " : "") + artist + " - " + name);
        if (media != null)
        {
            var package = new Package { Source = page, Name = title, Destination = destination };
            string extension = FileNames.Extension(media.AbsolutePath).ToLowerInvariant();
            AddEGalleryFile(package, page, title + (extension == ".m4a" ? extension : ".mp3"));
            var file = package.Files[0];
            if (Number(track, "audioLength") is > 0 and <= 86400 && !preview)
            {
                file.Size = Number(track, "audioLength") * 8192;
                file.HasEstimatedSize = true;
            }
            BindMixcloudAccount(package, account);
            return package;
        }
        if (hls != null && await DiscoverHlsPackage(page, hls, title, destination, token, page) is { } playlist)
        {
            foreach (var file in playlist.Files)
            {
                file.Name = Path.ChangeExtension(file.Name, ".m4a");
                file.Category = FileCategory.Audio;
            }
            BindMixcloudAccount(playlist, account);
            return playlist;
        }
        var manifest = dash == null ? null : await DiscoverDashPackage(page, dash, title, destination, token);
        if (manifest != null) BindMixcloudAccount(manifest, account);
        return manifest;
    }

    private static bool IsMixcloudTrack(Uri source) => MixcloudPage(source) is { } page &&
        MixcloudRoute.Match(page.AbsolutePath).Groups["slug"].Success;

    private static void BindMixcloudAccount(Package package, SavedAccount account)
    {
        package.Account = account;
        if (account == null) return;
        foreach (var file in package.Files)
        {
            file.RequiresAccount = true;
            file.FileAccount = new DownloadAccount(account.Provider, account.Name);
        }
    }

    private async Task<DownloadFile> ResolveQueuedMixcloud(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != Mixcloud) return null;
        var page = IsMixcloudTrack(saved.Url) ? saved.Url : IsMixcloudTrack(source) ? source : null;
        if (page == null) return null;
        var package = (await DiscoverMixcloud(page, destination, account, token))?.SingleOrDefault();
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (package.Files.Any(file => file.Dash != null)) return MatchQueuedDashTracks(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(), (file, range, cancellation) =>
            OpenMixcloud(file, account, range, cancellation), token,
            !IsMixcloudTrack(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<(Uri Media, Uri Hls, Uri Dash, bool Preview)> RenewMixcloudSources(DownloadFile file, SavedAccount account,
        CancellationToken token)
    {
        if (account?.Provider != Mixcloud) account = null;
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account == null)
            throw new IOException("Select the saved Mixcloud account for this audio.");
        var cookies = await OpenMixcloudAccount(account, token);
        return MixcloudSources(await ReadMixcloudTrack(MixcloudPage(file.Url), cookies, token));
    }

    private async Task<HttpResponseMessage> OpenMixcloud(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var page = MixcloudPage(file.Url);
        var (media, _, _, preview) = await RenewMixcloudSources(file, account, token);
        if (media == null || preview != file.Name.StartsWith("[preview] ", StringComparison.Ordinal))
            throw new IOException("Mixcloud did not renew the requested audio.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
