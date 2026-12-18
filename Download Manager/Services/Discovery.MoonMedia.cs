using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string MoguWp = "moguwp.com";
    private const string MojeVideo = "mojevideo.sk";
    private const string Mooncloud = "mooncloud.site";
    private static readonly Uri MooncloudApi = new("https://api.mooncloud.site/");
    private static readonly Regex MoguWpPath = new(@"\A/file/(?<id>[a-z0-9-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MoguWpTitle = new(
        """\bid=["']filename["'][^>]*>(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MoguWpSize = new(
        """文件大小</span>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MoguWpMedia = new(
        """\bcomm_link\s*:\s*["'](?<value>https?://[^"'<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MojeVideoPath = new(@"\A/video/[a-z0-9]+/[\w-]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex MojeVideoId = new(@"\brvid\s*=\s*['""]?(?<value>[0-9]+)", RegexOptions.IgnoreCase);
    private static readonly Regex MojeVideoHash = new("""\bvHash\s*=\s*\[\s*["'](?<value>[A-Za-z0-9_-]+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex MojeVideoExpiry = new("""\bvEx\s*=\s*["'](?<value>[0-9]+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex MooncloudId = new(@"\A[a-z0-9]{1,128}\z", RegexOptions.IgnoreCase);
    private static readonly Regex MooncloudChecksum = new(@"/(?<hash>[a-f0-9]{32})(?![a-f0-9])", RegexOptions.IgnoreCase);

    private static bool IsMoguWp(Uri address) => IsPostVideoAddress(address, MoguWp) && MoguWpPath.IsMatch(address.AbsolutePath);
    private static bool IsMojeVideo(Uri address) => IsPostVideoAddress(address, MojeVideo) && MojeVideoPath.IsMatch(address.AbsolutePath);

    private async Task<(Uri Page, Uri Media, string Name, long? Size)> ReadMoguWp(Uri address, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(address), MoguWp, token);
        if (html == null || html.IndexOf("<title>PHPDisk 403</title>", StringComparison.OrdinalIgnoreCase) >= 0) return default;
        string name = FilePageValue(MoguWpTitle, html);
        if (name.Length == 0) name = MoguWpPath.Match(address.AbsolutePath).Groups["id"].Value;
        string size = FilePageValue(MoguWpSize, html);
        if (Regex.IsMatch(size, @"[KMG]$", RegexOptions.IgnoreCase)) size += "B";
        return (page, ReadMediaLink(page, FilePageValue(MoguWpMedia, html)), name, ParseDataHuSize(size));
    }

    private async Task<(Uri Page, Uri Media, string Name)> ReadMojeVideo(Uri address, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(address), MojeVideo, token);
        if (html == null || !IsMojeVideo(page)) return default;
        var media = HPublishedVideo(page, html).FirstOrDefault();
        if (media == null)
        {
            string id = FilePageValue(MojeVideoId, html);
            string hash = FilePageValue(MojeVideoHash, html);
            string expiry = FilePageValue(MojeVideoExpiry, html);
            if (id.Length == 0 || hash.Length == 0 || expiry.Length == 0) return default;
            media = new Uri("https://cache01.mojevideo.sk/securevideos69/" + id + ".mp4?md5=" + hash + "&expires=" + expiry);
        }
        return (page, media, EGalleryTitle(page, html));
    }

    private async Task<DownloadFile> ResolveQueuedMoguOrMoje(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        Func<Uri, bool> isPage = saved.EngineHost == "moguwpcom" ? IsMoguWp : IsMojeVideo;
        var page = isPage(saved.Url) ? saved.Url : isPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverMoguOrMoje(page, destination, token, allowBrowser: false);
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        var previousAsset = !isPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenMoguOrMoje(file, range, cancellation, allowBrowser: false), token, previousAsset);
    }

    private async Task<Package> DiscoverMoguOrMoje(Uri source, string destination, CancellationToken token, bool allowBrowser = true)
    {
        if (IsMoguWp(source))
        {
            var (page, media, name, size) = await ReadMoguWp(source, token);
            if (page == null || media == null && (!allowBrowser || RequestBrowserLink == null)) return null;
            var package = new Package { Source = source, Destination = destination, Name = name };
            AddEGalleryFile(package, page, name, size);
            package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
            return package;
        }
        if (!IsMojeVideo(source)) return null;
        var (video, stream, title) = await ReadMojeVideo(source, token);
        if (stream == null) return null;
        if (FileNames.Extension(stream.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            return await DiscoverHlsPackage(video, stream, title, destination, token, video);
        var result = new Package { Source = source, Destination = destination, Name = title };
        AddEGalleryFile(result, video, title + ".mp4");
        return result;
    }

    private async Task<HttpResponseMessage> OpenMoguOrMoje(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        Uri page;
        Uri media;
        if (IsMoguWp(file.Url))
        {
            (page, media, _, _) = await ReadMoguWp(file.Url, token);
            if (media == null && page != null && allowBrowser && RequestBrowserLink != null)
            {
                var browser = await RequestBrowserLink(page, token);
                if (IsPublishedFileDelivery(browser.Address) && !IsMoguWp(browser.Address)) media = browser.Address;
            }
        }
        else (page, media, _) = await ReadMojeVideo(file.Url, token);
        if (media == null) throw new IOException("The site did not renew the requested file.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private static string MooncloudFolder(Uri address)
    {
        if (!IsPostVideoAddress(address, Mooncloud) || address.AbsolutePath.TrimEnd('/') != "/download") return null;
        var query = HttpUtility.ParseQueryString(address.Query);
        string id = query["id"];
        return MooncloudId.IsMatch(id ?? "") && !string.IsNullOrWhiteSpace(query["site"]) ? id : null;
    }

    private async Task<string> ReadMooncloud(string path, string access, CancellationToken token, object credentials = null)
    {
        using var request = new HttpRequestMessage(credentials == null ? HttpMethod.Get : HttpMethod.Post, new Uri(MooncloudApi, path));
        request.Headers.Accept.ParseAdd("application/json");
        if (access != null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", access);
        if (credentials != null)
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(credentials), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        return response.IsSuccessStatusCode ? await ReadText(response.Content, token) : "";
    }

    private async Task<string> OpenMooncloud(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Mooncloud }) throw new IOException("Select a saved Mooncloud account.");
        string secret = account.Secret() ?? "";
        string access = secret.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? secret.Substring(7).Trim() : null;
        if (access == null)
        {
            if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0) throw new IOException("Enter the Mooncloud sign-in.");
            string login = await ReadMooncloud("login", null, token, new { email = account.Name, password = secret });
            if (login.TrimStart().StartsWith("{", StringComparison.Ordinal)) access = Get(Parse(login), "accessToken");
        }
        if (string.IsNullOrEmpty(access) || access.Length > 8192 || access.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
            throw new IOException("Mooncloud did not accept the saved sign-in.");
        string profile = await ReadMooncloud("me", access, token);
        string email = profile.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Get(Parse(profile), "email") : null;
        if (string.IsNullOrEmpty(email) || !email.Equals(account.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The Mooncloud session belongs to a different account or has expired.");
        return access;
    }

    private async Task<Uri[]> ReadMooncloudAssets(Uri source, string id, SavedAccount account, CancellationToken token)
    {
        string access = await OpenMooncloud(account, token);
        var query = HttpUtility.ParseQueryString(source.Query);
        query["userId"] = id;
        string body = (await ReadMooncloud("download/links?" + query, access, token)).TrimStart();
        if (!body.StartsWith("[", StringComparison.Ordinal)) throw new IOException("Mooncloud did not return the assets for this link.");
        return new JavaScriptSerializer().Deserialize<string[]>(body)
            .Select(item => Uri.TryCreate(item, UriKind.Absolute, out var address) ? address : null)
            .Where(IsPublishedFileDelivery).Distinct().ToArray();
    }

    private static string MooncloudAssetKey(Uri address)
    {
        string hash = MooncloudChecksum.Match(address.AbsolutePath).Groups["hash"].Value;
        return hash.Length == 32 ? hash.ToLowerInvariant() : address.GetLeftPart(UriPartial.Path);
    }

    private async Task<Package> DiscoverMooncloud(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string id = MooncloudFolder(source);
        if (id == null) return null;
        var assets = await ReadMooncloudAssets(source, id, account, token);
        var package = new Package { Source = source, Name = id, Destination = destination, Account = account };
        foreach (var group in assets.GroupBy(MooncloudAssetKey, StringComparer.Ordinal))
        {
            if (group.Count() != 1) continue;
            var asset = group.Single();
            string name = Uri.UnescapeDataString(asset.Segments.Last().Trim('/'));
            if (name.Length == 0) continue;
            AddEGalleryFile(package, source, name);
            var file = package.Files.Last();
            file.MooncloudKey = MooncloudAssetKey(asset);
            file.RequiresAccount = true;
            file.FileAccount = new DownloadAccount(account.Provider, account.Name);
            file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
            string hash = MooncloudChecksum.Match(asset.AbsolutePath).Groups["hash"].Value;
            if (hash.Length == 32) file.Checksum = hash;
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<DownloadFile> ResolveQueuedMooncloud(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Mooncloud } || saved.FileAccount?.Matches(account) == false) return null;
        var page = MooncloudFolder(saved.Url) != null ? saved.Url : MooncloudFolder(source) != null ? source : null;
        if (page == null) return null;
        string key = saved.MooncloudKey ?? (IsPublishedFileDelivery(saved.Url) && MooncloudFolder(saved.Url) == null
            ? MooncloudAssetKey(saved.Url) : null);
        if (key == null) return null;
        var package = await DiscoverMooncloud(page, destination, account, token);
        var candidate = package?.Files.SingleOrDefault(file => file.MooncloudKey == key);
        return await ProbeQueuedFile(saved, candidate,
            (file, range, cancellation) => OpenMooncloudFile(file, account, range, cancellation), token);
    }

    private async Task<HttpResponseMessage> OpenMooncloudFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false)
            throw new IOException("Select the saved Mooncloud account for this file.");
        var assets = await ReadMooncloudAssets(file.Url, MooncloudFolder(file.Url), account, token);
        var matches = assets.Where(candidate => MooncloudAssetKey(candidate) == file.MooncloudKey).Take(2).ToArray();
        if (matches.Length != 1) throw new IOException("Mooncloud did not renew the selected file.");
        return await OpenKFileDelivery(file, matches[0], range, token, file.Url);
    }
}
