using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string OpenDrive = "opendrive.com";
    private const string OpenSubtitles = "opensubtitles.org";
    private static readonly Uri OpenDriveSite = new("https://www.opendrive.com/");
    private static readonly Uri OpenDriveWeb = new("https://web.opendrive.com/");
    private static readonly Uri OpenDriveShare = new("https://od.lk/");
    private static readonly Uri SubtitleOrigin = new("https://www.opensubtitles.org/");
    private static readonly Uri SubtitleFiles = new("https://dl.opensubtitles.org/");
    private static readonly Regex OpenDriveId = new(@"\A[a-z0-9_-]{1,160}\z", RegexOptions.IgnoreCase);
    private static readonly Regex OpenDriveFilePath = new(@"\A/(?:d|f)/(?<id>[a-z0-9_-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OpenDriveFolderPath = new(@"\A/(?:fl|s)/(?<id>[a-z0-9_-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OpenDriveCsrf = new("""\bdata-csrftoken\s*=\s*["'](?<value>[^"'<>]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex OpenDriveUser = new("""user-controls-menu|\b(?:href|action)\s*=\s*["'][^"']*/logout\b""", RegexOptions.IgnoreCase);
    private static readonly Regex SubtitlePath = new(@"\A/[a-z]{2}/subtitles/(?<id>[0-9]+)(?:/(?<slug>[\w-]+))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex SubtitleTitle = new("""/download/sub/[0-9]+["'][^>]*>\s*<span[^>]*itemprop=["']name["'][^>]*>(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex SubtitleLength = new(@"\b(?<value>[0-9]+)\s*Bytes\b", RegexOptions.IgnoreCase);

    private static string OpenDriveShareId(Uri source, bool folder)
    {
        string id;
        if (IsPostVideoAddress(source, "od.lk"))
            id = (folder ? OpenDriveFolderPath : OpenDriveFilePath).Match(source.AbsolutePath).Groups["id"].Value;
        else if (IsPostVideoAddress(source, OpenDrive) && source.AbsolutePath.TrimEnd('/') == (folder ? "/folders" : "/files"))
            id = source.Query.TrimStart('?');
        else return null;
        return OpenDriveId.IsMatch(id) ? id : null;
    }

    internal static bool IsOpenDriveShare(Uri source) => OpenDriveShareId(source, false) != null || OpenDriveShareId(source, true) != null;

    private async Task<(CookieContainer Cookies, string Profile)> OpenDriveSession(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true, Provider: OpenDrive }) return (jar, null);
        string password = account.Secret() ?? "";
        if (IsAbbyWintersCookie(password) || password.TrimStart().StartsWith("[", StringComparison.Ordinal))
        {
            ImportTakefileSession(jar, OpenDriveSite, password, OpenDrive);
            ImportTakefileSession(jar, OpenDriveWeb, password, OpenDrive);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || password.Length == 0) throw new IOException("Enter the OpenDrive username and password.");
            var (page, html) = await ReadScopedMemberPage(OpenDriveSite, new Uri(OpenDriveSite, "login"), jar, token, siteName: "OpenDrive");
            var (action, form) = ReadRegionalForm(OpenDriveSite, page, html, (_, content) =>
                HasPublishedFormField(content, "login_username") && HasPublishedFormField(content, "login_password"));
            if (action == null) throw new IOException("OpenDrive did not publish a supported sign-in form.");
            form["login_username"] = account.Name;
            form["login_password"] = password;
            form["remember_me"] = "on";
            await ReadScopedMemberPage(OpenDriveSite, action, jar, token, form, "OpenDrive");
        }
        var (_, profile) = await ReadScopedMemberPage(OpenDriveSite, new Uri(OpenDriveSite, "settings"), jar, token, siteName: "OpenDrive");
        if (!OpenDriveUser.IsMatch(profile ?? "")) throw new IOException("OpenDrive did not accept the saved sign-in.");
        return (jar, profile);
    }

    private async Task CheckOpenDriveAccount(SavedAccount account, CancellationToken token)
    {
        var (_, profile) = await OpenDriveSession(account, token);
        account.EngineStatus = Regex.IsMatch(profile, @"Personal account\s*</b>\s*<br\s*/?>\s*Basic", RegexOptions.IgnoreCase)
            ? "Basic account" : "Signed in";
    }

    private async Task<Dictionary<string, object>> ReadOpenDriveFile(string id, CookieContainer jar, CancellationToken token)
    {
        var address = new Uri(OpenDriveWeb, "api/file/info.json/" + id);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        string cookie = jar.GetCookieHeader(address);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("OpenDrive is limiting requests. Try again later.");
        return response.IsSuccessStatusCode ? ReadProviderJsonObject(await ReadText(response.Content, token)) : null;
    }

    private static void AddOpenDriveFile(Package package, string id, Dictionary<string, object> item, string relative)
    {
        string name = Get(item, "Name") ?? id;
        var address = new Uri(OpenDriveShare, "f/" + id);
        AddEGalleryFile(package, address, name, Number(item, "Size"));
        var file = package.Files.Last();
        BindFileToAccount(file, package.Account);
        file.RelativeFolder = relative;
        file.Checksum = ReadHexDigest(item, "FileHash", 32);
        file.HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
    }

    private async Task<Package> DiscoverOpenDrive(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (account != null && account.Provider != OpenDrive) return null;
        string fileId = OpenDriveShareId(source, false);
        string folderId = OpenDriveShareId(source, true);
        if (fileId == null && folderId == null) return null;
        var (jar, _) = await OpenDriveSession(account, token);
        var package = new Package { Source = source, Destination = destination, Account = account, Name = fileId ?? folderId };
        if (fileId != null)
        {
            var file = await ReadOpenDriveFile(fileId, jar, token);
            if (file == null) return null;
            AddOpenDriveFile(package, fileId, file, null);
            package.Name = package.Files[0].Name;
            return package;
        }

        var folders = new Queue<(string Id, string Relative)>();
        folders.Enqueue((folderId, null));
        var seenFolders = new HashSet<string>(StringComparer.Ordinal) { folderId };
        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        while (folders.Count > 0)
        {
            var folder = folders.Dequeue();
            var folderPage = new Uri(OpenDriveShare, "fl/" + folder.Id);
            var (_, html) = await ReadScopedMemberPage(OpenDriveShare, folderPage, jar, token, siteName: "OpenDrive");
            string csrf = FilePageValue(OpenDriveCsrf, html);
            if (csrf.Length == 0) throw new IOException("OpenDrive did not publish the shared folder token.");
            string stamp = "0";
            var pageItems = new HashSet<string>(StringComparer.Ordinal);
            for (int offset = 0; ; )
            {
                token.ThrowIfCancellationRequested();
                var fields = new Dictionary<string, string>
                {
                    ["action"] = "files.load-folder-content", ["folder_id"] = folder.Id, ["with_breadcrumbs"] = "1",
                    ["last_request_time"] = stamp, ["public"] = "1", ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                    ["order_by"] = "name", ["order_type"] = "asc", ["search_query"] = ""
                };
                var (_, response) = await ReadScopedMemberPage(OpenDriveShare, new Uri(OpenDriveShare, "ajax"), jar, token, fields, "OpenDrive",
                    request =>
                    {
                        request.Headers.Referrer = folderPage;
                        request.Headers.Accept.ParseAdd("application/json");
                        request.Headers.TryAddWithoutValidation("Origin", OpenDriveShare.GetLeftPart(UriPartial.Authority));
                        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                        request.Headers.TryAddWithoutValidation("X-Ajax-CSRF-Token", csrf);
                    });
                var data = ReadProviderJsonObject(response);
                if (data == null || Map(data, "error") != null) throw new IOException("OpenDrive could not list the shared folder.");
                if (offset == 0 && folder.Id == folderId) package.Name = FileNames.Safe(Get(data, "Name") ?? folderId);
                int previous = pageItems.Count;
                foreach (var item in ArdObjects(data, "Files"))
                {
                    string id = OpenDriveShareId(ReadMediaLink(OpenDriveShare, Get(item, "Link")), false);
                    if (id != null && pageItems.Add("f/" + id) && seenFiles.Add(folder.Id + "/" + id))
                        AddOpenDriveFile(package, id, item, folder.Relative);
                }
                foreach (var item in ArdObjects(data, "Folders"))
                {
                    string id = OpenDriveShareId(ReadMediaLink(OpenDriveShare, Get(item, "Link")), true);
                    if (id != null && pageItems.Add("fl/" + id) && seenFolders.Add(id))
                        folders.Enqueue((id, Path.Combine(folder.Relative ?? "", FileNames.Safe(Get(item, "Name") ?? id))));
                }
                int count = pageItems.Count - previous;
                if (count < 100) break;
                offset += count;
                stamp = Get(data, "LastRequestTime") ?? stamp;
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedOpenDrive(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != OpenDrive ||
            saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = IsOpenDriveShare(saved.Url) ? saved.Url : IsOpenDriveShare(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverOpenDrive(page, destination, account, token);
        var matches = package?.Files.Where(file => file.Size == saved.Size &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (saved.RelativeFolder == null || file.RelativeFolder == null ||
                string.Equals(file.RelativeFolder, saved.RelativeFolder, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        matches[0].RelativeFolder = saved.RelativeFolder ?? matches[0].RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenOpenDrive(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var (jar, _) = await OpenDriveSession(SelectBoundProviderAccount(file, account, OpenDrive), token);
        string id = OpenDriveShareId(file.Url, false);
        var metadata = await ReadOpenDriveFile(id, jar, token);
        string link = Get(metadata, "DownloadLink");
        var delivery = string.Equals(link, "n/a", StringComparison.OrdinalIgnoreCase) ? null : ReadMediaLink(OpenDriveShare, link);
        if (delivery == null || !IsPostVideoAddress(delivery, OpenDrive) && !IsPostVideoAddress(delivery, "od.lk"))
            throw new IOException("OpenDrive did not publish a download for this file.");
        var response = await GetFollowing(delivery, token, (request, address) =>
        {
            if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("OpenDrive redirected to an unsupported download address.");
            if (IsPostVideoAddress(address, OpenDrive))
            {
                string cookie = jar.GetCookieHeader(address);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range(request, address);
        });
        if (!response.IsSuccessStatusCode || !IsUnexpectedHtml(response, file)) return response;
        response.Dispose();
        throw new IOException("OpenDrive returned a page instead of the requested file.");
    }

    private static Match SubtitleSelection(Uri source) => IsPostVideoAddress(source, OpenSubtitles)
        ? SubtitlePath.Match(source.AbsolutePath) : null;

    private async Task<Package> DiscoverOpenSubtitles(Uri source, string destination, CancellationToken token)
    {
        if (SubtitleSelection(source) is not { Success: true } selection) return null;
        string id = selection.Groups["id"].Value;
        var page = new Uri(SubtitleOrigin, source.AbsolutePath);
        var (_, html) = await ReadPublicVideoPost(page, OpenSubtitles, token);
        string name = FilePageValue(SubtitleTitle, html ?? "");
        if (name.Length == 0) name = selection.Groups["slug"].Value.Replace('-', ' ');
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(name.Length == 0 ? id : name) };
        long? bytes = long.TryParse(FilePageValue(SubtitleLength, html ?? ""), out long length) ? length : null;
        AddEGalleryFile(package, page, id + (name.Length > 0 ? "_" + name : "") + ".zip", bytes);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedOpenSubtitles(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = SubtitleSelection(saved.Url)?.Success == true ? saved.Url :
            SubtitleSelection(source)?.Success == true ? source : null;
        if (page == null) return null;
        var package = await DiscoverOpenSubtitles(page, destination, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenSubtitleFile(file, range, cancellation, allowBrowser: false), token);
    }

    private async Task<HttpResponseMessage> OpenSubtitleFile(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        string id = SubtitleSelection(file.Url).Groups["id"].Value;
        var delivery = new Uri(SubtitleFiles, "en/download/sub/" + id);
        var response = await GetFollowing(delivery, token, (request, address) =>
        {
            if (address.Scheme != "https" || !IsPostVideoAddress(address, OpenSubtitles))
                throw new InvalidDataException("OpenSubtitles redirected outside its download service.");
            request.Headers.Referrer = SubtitleOrigin;
            range(request, address);
        });
        if (response.IsSuccessStatusCode && !IsUnexpectedHtml(response, file)) return response;
        response.Dispose();
        if (allowBrowser && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(file.Url, token);
            if (IsPublishedFileDelivery(selected) && IsPostVideoAddress(selected, OpenSubtitles) && SubtitleSelection(selected)?.Success != true)
                return await OpenKFileDelivery(file, selected, range, token, SubtitleOrigin);
        }
        throw new IOException("Complete the download verification on OpenSubtitles and select the file link.");
    }
}
