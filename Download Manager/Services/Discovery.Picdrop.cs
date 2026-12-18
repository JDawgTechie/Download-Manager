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
    private static readonly Uri PicdropOrigin = new("https://www.picdrop.com/");
    private static readonly Regex PicdropPath = Route(@"/(?<owner>[a-z0-9_-]+)/(?<album>[a-z0-9]+)");
    private static readonly Regex PicdropKey = new(@"\A[a-f0-9]{32}\z", RegexOptions.IgnoreCase);

    private static Match PicdropSelection(Uri address) =>
        IsPostVideoAddress(address, "picdrop.com") ? PicdropPath.Match(address.AbsolutePath) : null;

    private static string PicdropFileKey(Uri address)
    {
        if (PicdropSelection(address)?.Success != true) return null;
        string key = HttpUtility.ParseQueryString(address.Query)["file"];
        return PicdropKey.IsMatch(key ?? "") ? key : null;
    }

    private async Task<DownloadFile> ResolveQueuedPicdrop(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var page = PicdropFileKey(saved.Url) != null ? saved.Url : PicdropFileKey(source) != null ? source : null;
        if (page == null) return null;

        var package = await DiscoverPicdrop(page, destination, token);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        if (saved.Size is > 0 && !saved.HasEstimatedSize)
        {
            using var response = await OpenPicdropFile(current, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token);
            if (response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return null;
            current.Size = response.StatusCode switch
            {
                HttpStatusCode.PartialContent when response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
                HttpStatusCode.OK => response.Content.Headers.ContentLength,
                _ => null
            };
        }
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<Dictionary<string, object>> ReadPicdropApi(HttpMethod method, string uri, Uri referrer, string key,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, new Uri(PicdropOrigin, uri));
        request.Headers.Referrer = referrer;
        request.Headers.Accept.ParseAdd("application/json");
        if (key != null)
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(new { file = new { key, type = "attachment" } }),
                Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException("Picdrop no longer has this item.");
        if (!response.IsSuccessStatusCode) throw new IOException($"Picdrop returned HTTP {(int)response.StatusCode}.");
        return ReadProviderJsonObject(await ReadText(response.Content, token)) ?? new Dictionary<string, object>();
    }

    private async Task<Uri> PicdropDelivery(Uri source, Match selection, string key, CancellationToken token)
    {
        string album = selection.Groups["owner"].Value + ":" + selection.Groups["album"].Value;
        var result = await ReadPicdropApi(HttpMethod.Put, "api/download/" + album, source, key, token);
        var delivery = ReadMediaLink(source, Get(result, "downloadUrl"));
        if (!string.Equals(Get(result, "status"), "ready", StringComparison.OrdinalIgnoreCase) || !IsPublishedFileDelivery(delivery))
            throw new IOException("Picdrop did not issue a file download link.");
        return delivery;
    }

    private async Task<Package> DiscoverPicdrop(Uri source, string destination, CancellationToken token)
    {
        var selection = PicdropSelection(source);
        if (selection?.Success != true) return null;
        string owner = selection.Groups["owner"].Value;
        string album = selection.Groups["album"].Value;
        var address = new Uri(PicdropOrigin, owner + "/" + album);
        var package = new Package { Source = source, Name = owner + " - " + album, Destination = destination };
        string key = PicdropFileKey(source);
        if (key != null)
        {
            var page = new Uri(address.AbsoluteUri + "?file=" + key);
            var delivery = await PicdropDelivery(page, selection, key, token);
            string value = HttpUtility.ParseQueryString(delivery.Query)["response-content-disposition"];
            string name = ContentDispositionHeaderValue.TryParse(value, out var header) ? header.FileNameStar ?? header.FileName : null;
            if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(delivery.Segments.Last().Trim('/'));
            AddEGalleryFile(package, page, name.Trim('"'));
        }
        else
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string last = null;
            for (int page = 0; page < 100; page++)
            {
                string endpoint = "api/content/" + owner + ":" + album + "/files?limit=500";
                if (!string.IsNullOrEmpty(last)) endpoint += "&lastSortKey=" + Uri.EscapeDataString(last);
                var result = await ReadPicdropApi(HttpMethod.Get, endpoint, address, null, token);
                int previous = package.Files.Count;
                foreach (var item in AlfafileRows(result, "files"))
                {
                    string itemKey = Get(item, "key");
                    if (!PicdropKey.IsMatch(itemKey ?? "") || !keys.Add(itemKey)) continue;
                    AddEGalleryFile(package, new Uri(address.AbsoluteUri + "?file=" + itemKey),
                        Get(item, "name") ?? itemKey + ".jpg", Number(item, "size"));
                }
                string next = Get(result, "lastSortKey");
                if (string.Equals(Get(result, "hasMore"), "false", StringComparison.OrdinalIgnoreCase) ||
                    package.Files.Count == previous || string.IsNullOrEmpty(next) || next == last) break;
                last = next;
            }
        }
        foreach (var file in package.Files)
            file.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<HttpResponseMessage> OpenPicdropFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var uri = await PicdropDelivery(file.Url, PicdropSelection(file.Url), PicdropFileKey(file.Url), token);
        return await OpenKFileDelivery(file, uri, range, token, file.Url);
    }
}
