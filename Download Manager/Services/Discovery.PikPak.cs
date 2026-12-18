using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] PikPakSites = { "mypikpak.com", "mypikpak.net", "pickpackapp.com" };
    private static readonly Uri PikPakOrigin = new("https://mypikpak.com/");
    private static readonly Uri PikPakApi = new("https://api-drive.mypikpak.com/drive/v1/share");
    private static readonly Regex PikPakRoute = new(@"\A/s/(?<id>[a-z0-9_-]{1,160})(?:/[^/?#]+)*/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex PikPakItemId = new(@"\A[a-z0-9_-]{1,160}\z", RegexOptions.IgnoreCase);

    private static Match PikPakShare(Uri source) => PikPakSites.Any(site => IsPostVideoAddress(source, site))
        ? PikPakRoute.Match(source.AbsolutePath) : null;

    private static Uri PikPakPage(string share, string file = null) =>
        new(PikPakOrigin, "s/" + share + (file == null ? "" : "?fileid=" + Uri.EscapeDataString(file)));

    private async Task<Dictionary<string, object>> ReadPikPak(
        string share, CancellationToken token, string parent = null, string page = null,
        string file = null, string password = null, string access = null)
    {
        var query = HttpUtility.ParseQueryString("");
        query["share_id"] = share;
        if (file == null)
        {
            query["limit"] = "100";
            query["thumbnail_size"] = "SIZE_LARGE";
            query["order"] = "6";
            query["folders_first"] = "true";
        }
        if (page != null) query["page_token"] = page;
        if (parent != null) query["parent_id"] = parent;
        if (file != null) query["file_id"] = file;
        if (password != null) query["pass_code"] = password;
        if (access != null) query["pass_code_token"] = access;
        string path = PikPakApi.AbsolutePath + (file != null ? "/file_info" : parent != null ? "/detail" : "");
        var endpoint = new Uri(PikPakApi, path + "?" + query);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = PikPakPage(share);
        request.Headers.TryAddWithoutValidation("Origin", PikPakOrigin.GetLeftPart(UriPartial.Authority));
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return null;
        if (response.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException("PikPak could not find the share.");
        if ((int)response.StatusCode == 429) throw new IOException("PikPak is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) throw new IOException("PikPak did not accept the share request.");
        string body = (await ReadText(response.Content, token)).TrimStart();
        return body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
    }

    private async Task<(Dictionary<string, object> Info, string Password)> OpenPikPakShare(string share, string password,
        CancellationToken token, bool allowPrompt = true)
    {
        var info = await ReadPikPak(share, token, password: password);
        string status = Get(info, "share_status");
        if (status is ("PASS_CODE_EMPTY" or "PASS_CODE_ERROR") && allowPrompt && RequestAllsyncPassword != null)
        {
            password = await RequestAllsyncPassword("PikPak", token);
            if (string.IsNullOrEmpty(password)) throw new IOException("Enter the password for this PikPak share.");
            info = await ReadPikPak(share, token, password: password);
            status = Get(info, "share_status");
        }
        if (status is "PASS_CODE_EMPTY" or "PASS_CODE_ERROR") throw new IOException("PikPak did not accept the share password.");
        if (!string.IsNullOrEmpty(status) && status != "OK") throw new FileNotFoundException("PikPak could not open this share.");
        return (info, password);
    }

    private async Task<DownloadFile> ResolveQueuedPikPak(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = PikPakShare(saved.Url)?.Success == true ? saved.Url : PikPakShare(source)?.Success == true ? source : null;
        if (page == null) return null;
        var package = await DiscoverPikPak(page, destination, token, SavedAccount.ReadProtectedValue(saved.ProtectedPikPakPassword),
            allowPrompt: false);
        var matches = package?.Files.Where(file => file.Size == saved.Size &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (saved.RelativeFolder == null || file.Url == page || file.RelativeFolder == saved.RelativeFolder)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        matches[0].RelativeFolder = saved.RelativeFolder ?? matches[0].RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved));
    }

    private async Task<Package> DiscoverPikPak(Uri source, string destination, CancellationToken token, string storedPassword = null,
        bool allowPrompt = true)
    {
        if (PikPakShare(source) is not { Success: true } selection) return null;
        string share = selection.Groups["id"].Value;
        string wanted = HttpUtility.ParseQueryString(source.Query)["fileid"];
        if (wanted != null && !PikPakItemId.IsMatch(wanted)) return null;
        var (root, password) = await OpenPikPakShare(share, storedPassword, token, allowPrompt);
        if (root == null) return null;
        string title = FileNames.Safe(Get(root, "title") ?? share);
        string access = Get(root, "pass_code_token");
        string savedPassword = password == null ? null : SavedAccount.ProtectValue(password);
        var package = new Package { Source = source, Name = title, Destination = destination };
        if (wanted != null)
        {
            var data = await ReadPikPak(share, token, file: wanted, access: access);
            var item = Map(data, "file_info");
            if (item != null && Get(item, "id") == wanted) AddPikPakFile(package, share, item, null, savedPassword);
            return package.Files.Count > 0 ? package : null;
        }

        var folders = new Queue<(string Id, string Path)>();
        folders.Enqueue((null, null));
        var known = new HashSet<string>(StringComparer.Ordinal);
        while (folders.Count > 0)
        {
            var (folder, path) = folders.Dequeue();
            string next = null;
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                token.ThrowIfCancellationRequested();
                var listing = folder == null && next == null ? root :
                    await ReadPikPak(share, token, parent: folder, page: next, password: folder == null ? password : null,
                        access: folder == null ? null : access);
                if (listing == null) throw new IOException("PikPak did not return the rest of the share.");
                foreach (var item in ArdObjects(listing, "files"))
                {
                    string id = Get(item, "id");
                    if (!PikPakItemId.IsMatch(id ?? "") || !known.Add(id)) continue;
                    if (Get(item, "kind") == "drive#folder")
                    {
                        string name = FileNames.Safe(Get(item, "name") ?? id);
                        folders.Enqueue((id, path == null ? name : Path.Combine(path, name)));
                    }
                    else AddPikPakFile(package, share, item, path, savedPassword);
                }
                next = Get(listing, "next_page_token");
            }
            while (!string.IsNullOrEmpty(next) && cursors.Add(next));
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddPikPakFile(Package package, string share, Dictionary<string, object> item, string path, string password)
    {
        string id = Get(item, "id");
        string name = Get(item, "name") ?? id;
        AddEGalleryFile(package, PikPakPage(share, id), name, Number(item, "size"));
        var file = package.Files.Last();
        file.RelativeFolder = path;
        file.ProtectedPikPakPassword = password;
        file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
    }

    private async Task<HttpResponseMessage> OpenPikPak(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string share = PikPakShare(file.Url).Groups["id"].Value;
        string id = HttpUtility.ParseQueryString(file.Url.Query)["fileid"];
        if (!PikPakItemId.IsMatch(id ?? "")) throw new IOException("The PikPak file identifier is missing.");
        var (root, _) = await OpenPikPakShare(share, SavedAccount.ReadProtectedValue(file.ProtectedPikPakPassword), token);
        var item = root == null ? null : Map(await ReadPikPak(share, token, file: id, access: Get(root, "pass_code_token")), "file_info");
        if (item != null && (Get(item, "id") != id || file.Size.HasValue && Number(item, "size") is { } size && size != file.Size))
            throw new IOException("PikPak returned a different file for this share.");
        var page = PikPakPage(share, id);
        var media = ReadMediaLink(page, Get(item, "web_content_link")) ?? ArdObjects(item, "medias")
            .Where(value => ArdFlag(value, "is_origin")).Select(value => ReadMediaLink(page, Get(Map(value, "link"), "url")))
            .FirstOrDefault(address => address != null);
        if (media == null && RequestBrowserLink != null)
        {
            var handled = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(handled.Address) && PikPakShare(handled.Address)?.Success != true) media = handled.Address;
        }
        if (media == null) throw new IOException("PikPak did not publish a link to the original file.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
