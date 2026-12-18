using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Clyp = "clyp.it";
    private static readonly Uri ClypApi = new("https://api.clyp.it/");
    private static readonly Regex ClypShare = new(@"\A/(?:embed/)?(?<id>[a-zA-Z0-9]{8,16})/?\z", RegexOptions.CultureInvariant);

    private static string ClypId(Uri source) => IsPostVideoAddress(source, Clyp) ? ClypShare.Match(source.AbsolutePath).Groups["id"].Value : "";

    private async Task<(Uri Address, string Name)> ReadClyp(string id, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ClypApi, id));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return default;
        var data = Parse(await ReadText(response.Content, token));
        string status = Get(data, "Status") ?? Get(data, "status");
        if (!string.Equals(status, "Public", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Clyp did not mark this audio as publicly downloadable.");
        string title = WebUtility.HtmlDecode(Get(data, "Title") ?? id);
        var address = new Uri(ClypApi, id + ".mp3");
        string name = FileNames.Safe(title);
        return (address, name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ? name : name + ".mp3");
    }

    private async Task<Package> DiscoverClyp(Uri source, string destination, CancellationToken token)
    {
        string id = ClypId(source);
        if (id.Length == 0) return null;
        var (address, name) = await ReadClyp(id, token);
        if (address == null) return null;
        var page = new Uri("https://clyp.it/" + id);
        var package = new Package { Source = page, Name = name, Destination = destination };
        package.Files.Add(new DownloadFile { Url = page, Name = name, Category = FileCategory.Audio });
        return package;
    }

    private async Task<HttpResponseMessage> OpenClyp(DownloadFile file, string id, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (address, _) = await ReadClyp(id, token);
        if (address == null) throw new IOException("Clyp did not return the saved audio.");
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsDebridPublicLink(target))
                throw new InvalidDataException("The audio redirected to an unsupported address.");
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Clyp returned a page instead of the audio.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedClyp(DownloadFile saved, Uri source, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize ||
            !FileNames.Extension(saved.Name).Equals(".mp3", StringComparison.OrdinalIgnoreCase)) return null;
        string id = ClypId(saved.Url);
        if (id.Length == 0 && IsTakefileOrigin(ClypApi, saved.Url) &&
            saved.Url.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
            id = ClypShare.Match(saved.Url.AbsolutePath.Substring(0, saved.Url.AbsolutePath.Length - 4)).Groups["id"].Value;
        string sourceId = ClypId(source);
        if (id.Length == 0 && IsPostVideoAddress(saved.Url, Clyp)) id = sourceId;
        if (id.Length == 0 || sourceId.Length > 0 && sourceId != id) return null;
        var replacement = new DownloadFile
        {
            Url = new Uri("https://clyp.it/" + id), Name = saved.Name, Size = saved.Size,
            Category = FileCategory.Audio, Checksum = ReadQueuedChecksum(saved)
        };
        using var response = await OpenClyp(replacement, id, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        var headers = response.Content.Headers;
        return response.StatusCode == HttpStatusCode.PartialContent && headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range &&
            range.Length == saved.Size && headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase))
            ? replacement : null;
    }
}
