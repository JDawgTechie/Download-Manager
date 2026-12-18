using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Obligao = "obligao.com";
    private const string Odysee = "odysee.com";
    private const string Offcloud = "offcloud.com";
    private static readonly Uri OdyseeOrigin = new("https://odysee.com/");
    private static readonly Uri OdyseeApi = new("https://api.na-backend.odysee.com/api/v1/proxy");
    private static readonly Uri OffcloudInfo = new("https://offcloud.com/api/account/info");
    private static readonly Regex OdyseePlayer = new(@"\A/\$/(?:embed|download)/(?<slug>[a-z0-9_.-]+)/(?<id>[a-z0-9-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OdyseeClaim = new(@"\A/(?:@[a-z0-9_.-]+:[a-z0-9-]+/)?[a-z0-9_.-]+:[a-z0-9-]+/?\z", RegexOptions.IgnoreCase);

    private static string OdyseeClaimUrl(Uri address)
    {
        if (!IsPostVideoAddress(address, Odysee) && !IsPostVideoAddress(address, "lbry.tv")) return null;
        string path = Uri.UnescapeDataString(address.AbsolutePath);
        if (OdyseePlayer.Match(path) is { Success: true } player)
            return "lbry://" + player.Groups["slug"].Value + "#" + player.Groups["id"].Value;
        return OdyseeClaim.IsMatch(path) ? "lbry://" + path.Trim('/').Replace(':', '#') : null;
    }

    private async Task<Dictionary<string, object>> CallOdysee(string method, Dictionary<string, object> parameters, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(OdyseeApi, "?m=" + method))
        {
            Content = new StringContent(new JavaScriptSerializer().Serialize(new Dictionary<string, object>
            {
                ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters
            }), Encoding.UTF8, "application/json-rpc")
        };
        request.Headers.Referrer = OdyseeOrigin;
        request.Headers.TryAddWithoutValidation("Origin", OdyseeOrigin.GetLeftPart(UriPartial.Authority));
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("Odysee is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) return null;
        string body = (await ReadText(response.Content, token)).TrimStart();
        return body.StartsWith("{", StringComparison.Ordinal) ? Map(Parse(body), "result") : null;
    }

    private async Task<(Uri Media, string Title, string Extension, long? Size)> ReadOdysee(Uri source, CancellationToken token)
    {
        string uri = OdyseeClaimUrl(source);
        if (uri == null) return default;
        var resolution = await CallOdysee("resolve", new()
        {
            ["urls"] = new[] { uri }, ["include_purchase_receipt"] = true, ["include_is_my_output"] = true
        }, token);
        var claim = Map(resolution, uri);
        var value = Map(claim, "value");
        var details = Map(value, "source");
        if (details == null || string.IsNullOrEmpty(Get(claim, "claim_id"))) return default;
        var parameters = new Dictionary<string, object> { ["environment"] = "live", ["uri"] = uri };
        var supplied = HttpUtility.ParseQueryString(source.Query);
        foreach (string key in new[] { "signature", "signature_ts" })
            if (!string.IsNullOrWhiteSpace(supplied[key])) parameters[key] = supplied[key];

        var ticket = await CallOdysee("get", parameters, token);
        var media = ReadMediaLink(OdyseeOrigin, Get(ticket, "streaming_url"));
        if (media == null) return default;
        string name = Get(value, "title") ?? Get(claim, "name") ?? "Odysee download";
        string slug = Get(claim, "name");
        if (!string.IsNullOrWhiteSpace(slug) && !slug.Equals(name, StringComparison.OrdinalIgnoreCase)) name = slug + " - " + name;
        if (Number(claim, "timestamp") is long time && time <= 253402300799)
            name = DateTimeOffset.FromUnixTimeSeconds(time).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "_" + name;
        string extension = FileNames.Extension(Get(details, "name") ?? "");
        if (extension.Length == 0) extension = FileNames.Extension(media.AbsolutePath);
        if (extension.Length == 0)
            extension = Get(value, "stream_type") switch { "video" => ".mp4", "audio" => ".mp3", "document" => ".txt", "image" => ".jpg", _ => "" };
        return (media, FileNames.Safe(name), extension, Number(details, "size"));
    }

    private async Task<Package> DiscoverOdysee(Uri source, string destination, CancellationToken token)
    {
        if (OdyseeClaimUrl(source) == null) return null;
        var (media, title, extension, size) = await ReadOdysee(source, token);
        if (media == null) return null;
        if (FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            return await DiscoverHlsPackage(source, media, title, destination, token, OdyseeOrigin);
        var package = new Package { Source = source, Destination = destination, Name = title };
        string name = extension.Length > 0 && !title.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? title + extension : title;
        AddEGalleryFile(package, source, name, size);
        package.Files[0].HasEstimatedSize = size.HasValue;
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, true, 0);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedOdysee(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var page = OdyseeClaimUrl(saved.Url) != null ? saved.Url : OdyseeClaimUrl(source) != null ? source : null;
        if (page == null) return null;
        var package = await DiscoverOdysee(page, destination, token);
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(), OpenOdysee, token,
            OdyseeClaimUrl(saved.Url) == null && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenOdysee(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (media, _, _, _) = await ReadOdysee(file.Url, token);
        if (media == null) throw new IOException("Odysee did not publish the selected file.");
        return await OpenKFileDelivery(file, media, range, token, OdyseeOrigin);
    }

    private async Task CheckOffcloudAccount(SavedAccount account, CancellationToken token)
    {
        string key = account.Secret()?.Trim();
        if (string.IsNullOrEmpty(key) || key.Any(char.IsWhiteSpace)) throw new IOException("Enter your Offcloud API key.");
        using var request = new HttpRequestMessage(HttpMethod.Get, OffcloudInfo);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("Offcloud is limiting requests. Try again later.");
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new IOException("Offcloud did not accept the saved API key.");
        if (!response.IsSuccessStatusCode) throw new IOException($"Offcloud returned HTTP {(int)response.StatusCode}.");
        string body = (await ReadText(response.Content, token)).TrimStart();
        var data = body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
        if (string.IsNullOrEmpty(Get(data, "user_id")) || !string.IsNullOrEmpty(Get(data, "error")))
            throw new IOException("Offcloud did not return account details.");
        bool premium = ArdFlag(data, "is_premium");
        if (premium && !ArdFlag(data, "can_download"))
            throw new IOException("Offcloud reports that downloads are disabled for this account.");
        string expires = Get(data, "expiration_date");
        account.EngineStatus = !premium ? "Free account" :
            DateTime.TryParseExact(expires, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? $"Premium through {date:yyyy-MM-dd}" : "Premium account";
    }
}
