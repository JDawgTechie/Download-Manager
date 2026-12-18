using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Pan123 = "123pan.com";
    private static readonly Uri Pan123Origin = new("https://www.123pan.com/");
    private static readonly Regex Pan123Share = new(@"\A/s/(?<id>[a-z0-9_-]{1,100})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex Pan123Initial = new("""window\.g_initialProps\s*=\s*(?<value>\{.*?\})\s*;\s*(?:</script>|[\r\n])""",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly SavedHttpPolicy Pan123Policy = new(true, true, 0, MaximumChunks: 2);

    internal Func<string, CancellationToken, Task<string>> RequestPan123Password { get; set; }

    private static string Pan123Key(Uri source) => IsPostVideoAddress(source, Pan123)
        ? Pan123Share.Match(source.AbsolutePath).Groups["id"].Value : "";

    private static Uri Pan123Page(string share, long? file = null) =>
        new(Pan123Origin, "s/" + share + (file.HasValue ? "#fileID=" + file.Value.ToString(CultureInfo.InvariantCulture) : ""));

    private async Task<Dictionary<string, object>> ReadPan123Listing(string share, long folder, int page, string password,
        CancellationToken token)
    {
        var query = HttpUtility.ParseQueryString("");
        query["limit"] = "100";
        query["next"] = "1";
        query["orderBy"] = "file_name";
        query["orderDirection"] = "asc";
        query["shareKey"] = share;
        if (!string.IsNullOrEmpty(password)) query["SharePwd"] = password;
        query["ParentFileId"] = folder.ToString(CultureInfo.InvariantCulture);
        query["Page"] = page.ToString(CultureInfo.InvariantCulture);
        query["event"] = "homeListFile";
        query["operateType"] = "4";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Pan123Origin, "a/api/share/get?" + query));
        request.Headers.Referrer = Pan123Page(share);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("123pan is limiting requests. Try again later.");
        return response.IsSuccessStatusCode ? ReadProviderJsonObject(await ReadText(response.Content, token)) : null;
    }

    private static DownloadFile NewPan123File(string share, long id, string name, long bytes, string etag,
        string storageFlag, string relative, string protectedDelivery)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(etag) || storageFlag == null) return null;
        name = FileNames.Safe(name);
        return new DownloadFile
        {
            Url = Pan123Page(share, id), Name = name, Category = FileNames.Category(name), Size = bytes,
            Checksum = etag.Length == 32 && etag.All(Uri.IsHexDigit) ? etag : null,
            RelativeFolder = relative, HttpPolicy = Pan123Policy,
            Pan123Entry = new Pan123Download(share, id, bytes, etag, storageFlag, protectedDelivery)
        };
    }

    private async Task<Package> DiscoverPan123(Uri source, string destination, CancellationToken token)
    {
        string share = Pan123Key(source);
        if (share.Length == 0) return null;
        var sharePage = Pan123Page(share);
        var fragment = HttpUtility.ParseQueryString(source.Fragment.TrimStart('#'));
        long root = long.TryParse(fragment["folderID"], out long folderId) && folderId > 0 ? folderId : 0;
        long? selected = long.TryParse(fragment["fileID"], out long fileId) && fileId > 0 ? fileId : null;
        string password = HttpUtility.ParseQueryString(source.Query)["password"];
        string title = share;
        Dictionary<string, object> first = null;
        if (root == 0)
        {
            var (_, html) = await ReadPublicVideoPost(sharePage, Pan123, token);
            if (html != null)
            {
                var initial = ReadProviderJsonObject(Pan123Initial.Match(html).Groups["value"].Value);
                var metadata = Map(Map(initial, "res"), "data");
                title = Get(metadata, "ShareName") ?? title;
                if (!ArdFlag(metadata, "HasPwd")) first = Map(initial, "reslist");
            }
        }

        var package = new Package { Source = sharePage, Destination = destination, Name = FileNames.Safe(title) };
        var pending = new Queue<(long Id, string Relative)>();
        pending.Enqueue((root, null));
        var visited = new HashSet<long> { root };
        var added = new HashSet<long>();
        while (pending.Count > 0)
        {
            var folder = pending.Dequeue();
            var pageItems = new HashSet<long>();
            for (int index = 1; ; index++)
            {
                token.ThrowIfCancellationRequested();
                var listing = folder.Id == root && index == 1 && first != null ? first :
                    await ReadPan123Listing(share, folder.Id, index, password, token);
                if (Number(listing, "code") == 5103 && RequestPan123Password != null)
                {
                    password = await RequestPan123Password(package.Name, token);
                    if (!string.IsNullOrEmpty(password))
                        listing = await ReadPan123Listing(share, folder.Id, index, password, token);
                }
                if (Number(listing, "code") == 5103) throw new IOException("123pan did not accept the share password.");
                var data = Map(listing, "data");
                var items = ArdObjects(data, "InfoList");
                int previousCount = pageItems.Count;
                foreach (var item in items)
                {
                    if (Number(item, "FileId") is not long id || id == 0 || !pageItems.Add(id)) continue;
                    string name = Get(item, "FileName");
                    if (Number(item, "Type") is > 0)
                    {
                        if (visited.Add(id)) pending.Enqueue((id, Path.Combine(folder.Relative ?? "", FileNames.Safe(name ?? id.ToString()))));
                        continue;
                    }
                    if (Number(item, "Type") != 0 || Number(item, "Size") is not long size ||
                        selected.HasValue && selected != id || !added.Add(id)) continue;
                    var delivery = Pan123Delivery(Get(item, "DownloadUrl"));
                    var file = NewPan123File(share, id, name, size, Get(item, "Etag"), Get(item, "S3KeyFlag"), folder.Relative,
                        delivery == null ? null : SavedAccount.ProtectValue(delivery.AbsoluteUri));
                    if (file != null) package.Files.Add(file);
                }
                if (selected.HasValue && package.Files.Count > 0) return package;
                if (pageItems.Count == previousCount || items.Length < 100) break;
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static Uri Pan123Delivery(string value)
    {
        var link = ReadMediaLink(Pan123Origin, value);
        if (link == null) return null;
        string encoded = HttpUtility.ParseQueryString(link.Query)["params"];
        if (string.IsNullOrEmpty(encoded)) return link;
        try
        {
            string decoded = Encoding.UTF8.GetString(DecodeBundleBase64(encoded.Replace(' ', '+')));
            return Uri.TryCreate(decoded, UriKind.Absolute, out var delivery) && IsPublishedFileDelivery(delivery) ? delivery : null;
        }
        catch (FormatException) { return null; }
    }

    private async Task<HttpResponseMessage> OpenPan123(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var entry = file.Pan123Entry;
        if (entry == null || entry.Share != Pan123Key(file.Url)) throw new IOException("This saved 123pan file has no valid share identity.");
        var page = Pan123Page(entry.Share);
        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Pan123Origin, "a/api/share/download/info?" + timestamp + "=" + timestamp))
        {
            Content = new StringContent(new JavaScriptSerializer().Serialize(new Dictionary<string, object>
            {
                ["Etag"] = entry.ETag, ["FileID"] = entry.Id, ["Size"] = entry.Bytes,
                ["S3keyFlag"] = entry.StorageFlag, ["ShareKey"] = entry.Share
            }), Encoding.UTF8, "application/json")
        };
        request.Headers.Referrer = page;
        request.Headers.TryAddWithoutValidation("Origin", Pan123Origin.GetLeftPart(UriPartial.Authority));
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("123pan is limiting requests. Try again later.");
        var data = response.IsSuccessStatusCode ? ReadProviderJsonObject(await ReadText(response.Content, token)) : null;
        if (Number(data, "code") == 429) throw new IOException("123pan is limiting requests. Try again later.");
        var delivery = Pan123Delivery(Get(Map(data, "data"), "DownloadURL")) ??
            Pan123Delivery(SavedAccount.ReadProtectedValue(entry.ProtectedDelivery));
        if (delivery == null && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(selected) && Pan123Key(selected).Length == 0) delivery = selected;
        }
        if (delivery == null) throw new IOException("123pan did not publish a downloadable link for this file.");
        return await OpenKFileDelivery(file, delivery, range, token, page);
    }

    private static DownloadFile ResolveQueuedPan123(DownloadFile file)
    {
        string share = Pan123Key(file.Url);
        if (share.Length == 0 || !long.TryParse(HttpUtility.ParseQueryString(file.Url.Fragment.TrimStart('#'))["fileID"], out long id) || id <= 0) return null;
        var properties = ReadQueuedProperties(file);
        long? size = Number(properties, "sizebytes");
        if (!size.HasValue || file.Size is long savedSize && savedSize != size.Value) return null;
        var delivery = Pan123Delivery(Get(properties, "directurl"));
        var candidate = NewPan123File(share, id, Get(properties, "webapifilename") ?? file.Name, size.Value,
            Get(properties, "etag"), Get(properties, "s3keyflag"), file.RelativeFolder,
            delivery == null ? null : SavedAccount.ProtectValue(delivery.AbsoluteUri));
        return RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file));
    }
}
