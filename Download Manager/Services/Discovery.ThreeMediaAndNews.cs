using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string ThunderNews = "thundernews.com";
    private static readonly Uri ThunderWeb = new("https://www.thundernews.com/");
    private static readonly Uri ThreeQOrigin = new("https://playout.3qsdn.com/");
    private static readonly Regex ThreeQRoute = Route(@"/(?:(?:config|embed)/)?(?<value>[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12})");
    private static readonly Regex ThreeCatRoute = Route(@"/(?:[^/]+/)+(?<kind>audio|video)/(?<value>[0-9]{1,16})");
    private static readonly Regex ThunderUser = new("""
        \bUser\s+id\s*:\s*<span[^>]*>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ThunderStatus = new("""
        \bAccount\s+status\s*:[\s\S]{0,180}?<span[^>]*>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<string> ReadThunderUsername(CookieContainer cookies, CancellationToken token)
    {
        var (_, html) = await ReadScopedMemberPage(ThunderWeb, new Uri(ThunderWeb, "members.php"), cookies, token, siteName: "ThunderNews");
        string name = FilePageValue(ThunderUser, html);
        if (!FilePageValue(ThunderStatus, html).Equals("Active", StringComparison.OrdinalIgnoreCase) || name.Length == 0)
            throw new IOException("ThunderNews did not confirm an active account or show its news username.");
        return name;
    }

    private async Task CheckThunderNews(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, ThunderWeb, ThunderNews);
        if (cookies.Count == 0)
        {
            await CheckNativeUsenetAccount(account, token);
            return;
        }
        account.NewsServiceUsername = await ReadThunderUsername(cookies, token);
        account.EngineStatus = "Signed in";
        if (!string.IsNullOrEmpty(SavedAccount.ReadProtectedValue(account.ProtectedNewsServicePassword)))
            await CheckNativeUsenetAccount(account, token);
    }

    private async Task<(string User, string Password)> GetThunderNewsCredentials(SavedAccount account, CancellationToken token)
    {
        var cookies = SCookies(account, ThunderWeb, ThunderNews);
        if (cookies.Count == 0) return (account.Name, account.Secret());
        string name = account.NewsServiceUsername ?? await ReadThunderUsername(cookies, token);
        string password = SavedAccount.ReadProtectedValue(account.ProtectedNewsServicePassword);
        if (string.IsNullOrEmpty(password) && RequestAllsyncPassword != null)
            password = await RequestAllsyncPassword("ThunderNews news server", token);
        if (string.IsNullOrEmpty(password)) throw new IOException("Enter the ThunderNews news server password.");
        return (name, password);
    }

    private static bool IsThreeQSource(Uri source) => IsPostVideoAddress(source, ThreeQOrigin.Host) && source.Host == ThreeQOrigin.Host && ThreeQRoute.IsMatch(source.AbsolutePath);
    private static bool IsThreeCatSource(Uri source) => IsPostVideoAddress(source, "3cat.cat") && ThreeCatRoute.IsMatch(source.AbsolutePath);

    private async Task<(string Title, List<TMediaOption> Items)> ReadThreeQ(Uri source, CancellationToken token)
    {
        string id = FilePageValue(ThreeQRoute, source.AbsolutePath);
        var endpoint = new Uri(ThreeQOrigin, "config/" + id + source.Query);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Referrer = JPublicAddress(source);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new IOException("3Q did not authorize access to this media.");
        if (!response.IsSuccessStatusCode) return default;
        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
        var streams = Map(data, "sources");
        if (data == null || string.Equals(Get(data, "streamContent"), "live", StringComparison.OrdinalIgnoreCase) ||
            Map(data, "drm") is { Count: > 0 } || IsArchiveFlagSet(Get(data, "drm"))) return default;
        string title = FileNames.Safe(Get(data, "title") ?? Get(Map(data, "metadata"), "title") ?? id);
        var options = new List<TMediaOption>();
        var seen = new HashSet<Uri>();
        foreach (var item in ArdObjects(streams, "progressive"))
        {
            var address = ReadMediaLink(ThreeQOrigin, Get(item, "src"));
            if (!IsPublishedFileDelivery(address) || IsArchiveFlagSet(Get(item, "drm")) || !seen.Add(address)) continue;
            string extension = FileNames.Extension(address.AbsolutePath).ToLowerInvariant();
            if (extension.Length == 0)
                extension = Get(item, "type") switch { "audio/mp3" or "audio/mpeg" => ".mp3", "audio/aac" => ".aac", "audio/ogg" => ".ogg", _ => ".mp4" };
            long height = Number(item, "height") ?? 0;
            string key = height > 0 ? "3q-" + height + "p" : "3q-" + extension.TrimStart('.');
            options.Add(new TMediaOption(key, address, extension, Number(item, "size")));
        }
        if (options.Count == 0)
        {
            var playlist = ReadMediaLink(ThreeQOrigin, Get(streams, "hls"));
            if (IsPublishedFileDelivery(playlist) && IsPlaylist(playlist))
                options.Add(new TMediaOption("3q-hls", playlist, ".mp4", null));
        }
        return (title, options);
    }

    private async Task<(string Title, List<TMediaOption> Items)> ReadThreeCat(Uri source, CancellationToken token)
    {
        var match = ThreeCatRoute.Match(source.AbsolutePath);
        string kind = match.Groups["kind"].Value.ToLowerInvariant();
        string id = match.Groups["value"].Value;
        var endpoint = new Uri($"https://dinamics.ccma.cat/pvideo/media.jsp?media={kind}&version=0s&idint={id}");
        var data = await ReadSProviderJson(endpoint, token) as Dictionary<string, object>;
        if (data == null || IsArchiveFlagSet(Get(data, "geoblocked")) || IsArchiveFlagSet(Get(data, "drm"))) return default;
        var info = Map(data, "informacio");
        string title = FileNames.Safe(string.Join(" - ", new[] { Get(info, "programa"), Get(info, "titol") ?? id }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct()));
        var options = new List<TMediaOption>();
        var seen = new HashSet<Uri>();
        var media = Map(data, "media");
        if (kind == "audio") Add("3cat-audio", Get(media, "url"), ".mp3");
        else
        {
            foreach (var row in ArdObjects(media, "url"))
            {
                string label = Get(row, "label");
                if (string.Equals(label, "dash", StringComparison.OrdinalIgnoreCase) || IsArchiveFlagSet(Get(row, "drm"))) continue;
                string key = "3cat-" + Regex.Replace(label ?? ("video-" + options.Count), @"[^a-zA-Z0-9_-]", "").ToLowerInvariant();
                Add(key, Get(row, "file"), ".mp4");
            }
        }
        foreach (var row in ArdObjects(data, "subtitols"))
        {
            string iso = Regex.Replace(Get(row, "iso") ?? "sub", @"[^a-zA-Z0-9-]", "").ToLowerInvariant();
            string ext = Get(row, "format")?.ToLowerInvariant() is { } format && format is "vtt" or "srt" or "ttml" ? "." + format : ".vtt";
            Add("3cat-sub-" + iso, Get(row, "url"), ext);
        }
        Add("3cat-poster", Get(Map(data, "imatges"), "url"), ".jpg");
        return (title, options);

        void Add(string key, string value, string extension)
        {
            var address = ReadMediaLink(endpoint, value);
            if (!IsPublishedFileDelivery(address) || !seen.Add(address)) return;
            string pathExtension = FileNames.Extension(address.AbsolutePath).ToLowerInvariant();
            if (pathExtension is ".png" or ".webp" or ".jpeg" or ".m4a" or ".aac") extension = pathExtension;
            options.Add(new TMediaOption(key, address, extension, null));
        }
    }

    private async Task<Package> DiscoverThreeBroadcaster(Uri source, string destination, CancellationToken token)
    {
        if (!IsThreeCatSource(source) && !IsThreeQSource(source)) return null;
        var (title, variants) = IsThreeCatSource(source) ? await ReadThreeCat(source, token) : await ReadThreeQ(source, token);
        if (variants == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = title };
        foreach (var item in variants.GroupBy(option => option.Key).Select(group => group.First()))
        {
            var stable = new UriBuilder(JPublicAddress(source)) { Fragment = "media-" + item.Key }.Uri;
            if (IsPlaylist(item.Address))
            {
                if (await DiscoverHlsPackage(stable, item.Address, title, destination, token, JPublicAddress(source)) is { } stream)
                    package.Files.AddRange(stream.Files);
            }
            else AddEGalleryFile(package, stable, title + " - " + item.Key + item.Extension, item.Size);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<Uri> RenewThreeMedia(Uri source, CancellationToken token)
    {
        string key = FilePageValue(TMediaFragment, source.Fragment);
        var (_, options) = IsThreeCatSource(source) ? await ReadThreeCat(source, token) : await ReadThreeQ(source, token);
        return options?.FirstOrDefault(item => item.Key == key)?.Address ??
            throw new IOException("The provider did not renew the selected media.");
    }

    private async Task<DownloadFile> ResolveQueuedThreeMedia(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null || saved.Hds != null) return null;
        Func<Uri, bool> isPage = saved.EngineHost == "threecatcat" ? IsThreeCatSource : IsThreeQSource;
        var page = isPage(saved.Url) ? saved.Url : isPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverThreeBroadcaster(page, destination, token);
        var matches = package?.Files.Where(file => (!TMediaFragment.IsMatch(page.Fragment) || file.Url.Fragment == page.Fragment) &&
            (saved.Hls?.Variant is { } variant ? file.Hls?.Variant == variant :
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Hls != null)
        {
            current.Checksum = ReadQueuedChecksum(saved);
            return current;
        }
        return await ProbeQueuedFile(saved, current, async (file, range, cancel) =>
            await OpenKFileDelivery(file, await RenewThreeMedia(file.Url, cancel), range, cancel, file.Url), token,
            !isPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}

