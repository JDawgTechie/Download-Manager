using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri RedGifsOrigin = new("https://www.redgifs.com/");
    private static readonly Uri RedGifsApi = new("https://api.redgifs.com/v2/");
    private static readonly Regex RedGifsItem = Route(@"/(?:(?:watch|ifr)/)?(?<value>[a-z0-9]{3,100})");
    private static readonly Regex RedGifsList = Route(@"/(?<kind>users|niches)/(?<value>[a-z0-9_.-]{1,100})");
    private static readonly Regex RedGifsId = new(@"\A[a-z0-9]{3,100}\z", RegexOptions.IgnoreCase);
    private readonly SemaphoreSlim redGifsTokenLock = new(1);
    private string redGifsToken;
    private DateTimeOffset redGifsExpires;

    private static bool IsRedGifs(Uri source) =>
        IsPostVideoAddress(source, "redgifs.com") || IsPostVideoAddress(source, "gifdeliverynetwork.com");
    private static string RedGifsClip(Uri source) => IsRedGifs(source) ? FilePageValue(RedGifsItem, source.AbsolutePath) : "";

    private async Task<Dictionary<string, object>> ReadRedGifsApi(string path, string access, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(RedGifsApi, path));
        request.Headers.Referrer = RedGifsOrigin;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("Origin", RedGifsOrigin.GetLeftPart(UriPartial.Authority));
        if (access != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new UnauthorizedAccessException("RedGIFs session expired.");
        if (!response.IsSuccessStatusCode) return null;
        return ReadProviderJsonObject(await ReadText(response.Content, token));
    }

    private async Task<string> RedGifsAccess(string rejected, CancellationToken token)
    {
        await redGifsTokenLock.WaitAsync(token);
        try
        {
            if (redGifsToken != null && redGifsToken != rejected && DateTimeOffset.UtcNow < redGifsExpires) return redGifsToken;
            var data = await ReadRedGifsApi("auth/temporary", null, token);
            string access = Get(data, "token");
            if (!ValidPortalToken(access)) throw new IOException("RedGIFs did not supply a public player session.");
            redGifsToken = access;
            redGifsExpires = DateTimeOffset.UtcNow.AddMinutes(10);
            return access;
        }
        finally { redGifsTokenLock.Release(); }
    }

    private async Task<Dictionary<string, object>> ReadRedGifs(string path, CancellationToken token)
    {
        string access = await RedGifsAccess(null, token);
        try { return await ReadRedGifsApi(path, access, token); }
        catch (UnauthorizedAccessException) when (!token.IsCancellationRequested)
        {
            return await ReadRedGifsApi(path, await RedGifsAccess(access, token), token);
        }
    }

    private static Uri RedGifsMedia(Dictionary<string, object> item)
    {
        var urls = Map(item, "urls");
        foreach (string quality in new[] { "hd", "sd", "gif", "image" })
        {
            var address = ReadMediaLink(RedGifsOrigin, Get(urls, quality));
            if (IsPublishedFileDelivery(address)) return address;
        }
        return null;
    }

    private async Task<Package> DiscoverRedGifs(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsRedGifs(source)) return null;
        var list = RedGifsList.Match(source.AbsolutePath);
        string id = RedGifsClip(source);
        if (!list.Success && (id.Length == 0 || id is "login" or "signup" or "search" or "about" or "terms" or "privacy")) return null;
        var package = new Package { Source = JPublicAddress(source), Destination = destination, Name = id };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (list.Success)
        {
            if (!expand) return null;
            string name = list.Groups["value"].Value;
            package.Name = name;
            string resource = list.Groups["kind"].Value == "users" ? "users/" + name + "/search" : "niches/" + name + "/gifs";
            string order = HttpUtility.ParseQueryString(source.Query)["order"] ?? "new";
            for (int number = 1; number <= 100; number++)
            {
                var body = await ReadRedGifs(resource + "?order=" + Uri.EscapeDataString(order) +
                    "&count=40&page=" + number.ToString(CultureInfo.InvariantCulture), token);
                if (body == null) break;
                int count = package.Files.Count;
                foreach (var item in AlfafileRows(body, "gifs")) Add(item);
                if (package.Files.Count == count || number >= Number(body, "pages")) break;
            }
        }
        else
        {
            var body = await ReadRedGifs("gifs/" + id, token);
            var item = Map(body, "gif");
            string gallery = Get(item, "gallery");
            if (expand && !string.IsNullOrWhiteSpace(gallery) && RedGifsId.IsMatch(gallery) &&
                await ReadRedGifs("gallery/" + gallery, token) is { } details)
                foreach (var image in AlfafileRows(details, "gifs")) Add(image);
            if (package.Files.Count == 0) Add(item);
        }
        return package.Files.Count > 0 ? package : null;

        void Add(Dictionary<string, object> item)
        {
            string key = Get(item, "id");
            var address = RedGifsMedia(item);
            if (key == null || !RedGifsId.IsMatch(key) || address == null || !seen.Add(key)) return;
            string extension = FileNames.Extension(address.AbsolutePath);
            string name = Get(item, "userName");
            name = string.IsNullOrWhiteSpace(name) ? key : name + " - " + key;
            AddEGalleryFile(package, new Uri(RedGifsOrigin, "watch/" + key), name + (extension.Length == 0 ? ".mp4" : extension));
        }
    }

    private async Task<DownloadFile> ResolveQueuedRedGifs(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Hls != null || saved.Dash != null) return null;
        var page = RedGifsClip(saved.Url).Length > 0 ? saved.Url : RedGifsClip(source).Length > 0 ? source : null;
        if (page == null) return null;
        var package = await DiscoverRedGifs(page, destination, false, token);
        var file = package?.Files.SingleOrDefault();
        if (file == null || !string.Equals(RedGifsClip(file.Url), RedGifsClip(page), StringComparison.OrdinalIgnoreCase)) return null;
        return await ProbeQueuedFile(saved, file,
            (item, range, cancel) => OpenRedGifs(item, RedGifsClip(item.Url), range, cancel), token,
            !IsRedGifs(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenRedGifs(DownloadFile file, string id, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var body = await ReadRedGifs("gifs/" + id, token);
        var media = RedGifsMedia(Map(body, "gif"));
        if (media == null) throw new IOException("RedGIFs did not renew the selected media.");
        return await OpenKFileDelivery(file, media, range, token, RedGifsOrigin);
    }
}
