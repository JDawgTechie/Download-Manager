using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string HiDrive = "hidrive.com";
    private const string Hightail = "hightail.com";
    private static readonly Uri HiDriveApi = new("https://my.hidrive.com/api/");
    private static readonly Uri HightailApi = new("https://api.spaces.hightail.com/api/v1/");
    private static readonly Uri HightailDownloads = new("https://download.spaces.hightail.com/api/v1/download/");
    private static readonly Regex HiDriveSingle = new(@"\A/(?:lnk/|wget/?)(?<value>[a-z0-9]{1,120})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HiDriveFolder = new(@"\A/share/(?<value>[^/]{1,200})(?<path>/.*)?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HiDrivePid = new(@"\A[a-z0-9_.-]{1,180}\z", RegexOptions.IgnoreCase);
    private static readonly Regex HightailSpace = new(@"\A/(?:space|receive|download)/(?<value>[a-z0-9_-]{1,180})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HightailId = new(@"\A[a-z0-9_-]{1,180}\z", RegexOptions.IgnoreCase);
    private static readonly Regex HightailFile = new(@"\A/api/v1/download/(?<space>[a-z0-9_-]{1,180})/(?<file>[a-z0-9_-]{1,180})/(?<version>[a-z0-9_-]{1,180})\z", RegexOptions.IgnoreCase);

    private static bool IsHiDrivePage(Uri page) =>
        (IsPostVideoAddress(page, HiDrive) || IsPostVideoAddress(page, "hidrive.strato.com")) &&
        (HiDriveSingle.IsMatch(page.AbsolutePath) || HiDriveFolder.IsMatch(page.AbsolutePath));

    private async Task<DownloadFile> ResolveQueuedHiDrive(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        bool IsFilePage(Uri address) => IsHiDrivePage(address) &&
            (HiDriveSingle.IsMatch(address.AbsolutePath) || ReadHiDrivePid(address) != null);
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = IsFilePage(saved.FFilePage?.Page) ? saved.FFilePage.Page :
            IsFilePage(saved.Url) ? saved.Url : IsFilePage(source) ? source : null;
        if (page == null) return null;
        string password = saved.FFilePage?.Provider == HiDrive ? SavedAccount.ReadProtectedValue(saved.FFilePage.ProtectedPassword) : null;
        var package = await DiscoverHiDrive(page, destination, false, token, password, allowPrompt: false);
        var current = package?.Files.SingleOrDefault();
        if (!string.Equals(saved.Name, current?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<Package> DiscoverHiDrive(Uri source, string destination, bool expand, CancellationToken token,
        string savedPassword = null, bool allowPrompt = true)
    {
        if (!IsHiDrivePage(source)) return null;
        var page = new UriBuilder(source) { Host = HiDriveApi.Host, Scheme = "https", Port = -1 }.Uri;
        string singleId = FilePageValue(HiDriveSingle, page.AbsolutePath);
        if (singleId.Length > 0)
        {
            var (record, password) = await GetHiDriveFile(singleId, savedPassword, allowPrompt, token);
            string name = Uri.UnescapeDataString(Get(record, "name") ?? singleId);
            var package = new Package { Source = source, Destination = destination, Name = name };
            AddShareFile(package, page, name, Number(record, "size"), null, password);
            return package;
        }

        var match = HiDriveFolder.Match(page.AbsolutePath);
        string id = Uri.UnescapeDataString(match.Groups["value"].Value);
        string selected = ReadHiDrivePid(page);
        if (!expand && selected == null) return null;
        var (session, entered) = await GetHiDriveToken(id, savedPassword, allowPrompt, token);
        string bearer = Get(session, "access_token");
        string root = Get(session, "root_name") ?? id;
        var result = new Package { Source = source, Destination = destination, Name = root };
        if (selected != null)
        {
            var (_, info) = await ReadHiDrive("file?pid=" + Uri.EscapeDataString(selected) + "&fields=name,size", null, bearer, token);
            AddShareFile(result, page, Uri.UnescapeDataString(Get(info, "name") ?? selected), Number(info, "size"), null, entered);
            return result;
        }
        string initialPath = page.Fragment.StartsWith("#$", StringComparison.Ordinal) ? Uri.UnescapeDataString(page.Fragment.Substring(2)) :
            Uri.UnescapeDataString(match.Groups["path"].Value);
        if (string.IsNullOrEmpty(initialPath)) initialPath = "/";
        var folders = new Queue<(string Remote, string Relative)>();
        folders.Enqueue((initialPath, null));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (folders.Count > 0 && seen.Count < 2000)
        {
            var folder = folders.Dequeue();
            if (!seen.Add(folder.Remote)) continue;
            for (int offset = 0; offset < 50000; offset += 5000)
            {
                var (status, data) = await ReadHiDrive("dir?path=" + Uri.EscapeDataString(folder.Remote) +
                    "&fields=members.id,members.name,members.path,members.type,members.size&members=all&sort=none&limit=" +
                    offset + "%2C5000", null, bearer, token);
                if ((int)status != 200) break;
                var entries = ArdObjects(data, "members").ToArray();
                int previous = result.Files.Count + folders.Count;
                foreach (var entry in entries)
                {
                    string name = FileNames.Safe(Uri.UnescapeDataString(Get(entry, "name") ?? ""));
                    if (Get(entry, "type") == "dir")
                    {
                        string remote = Get(entry, "path");
                        if (!string.IsNullOrWhiteSpace(remote))
                            folders.Enqueue((Uri.UnescapeDataString(remote), Path.Combine(folder.Relative ?? "", name)));
                    }
                    else if (Get(entry, "type") == "file" && Get(entry, "id") is { } item && HiDrivePid.IsMatch(item))
                    {
                        var file = new UriBuilder(page) { Path = "/share/" + Uri.EscapeDataString(id), Fragment = "file_id=" + Uri.EscapeDataString(item) }.Uri;
                        AddShareFile(result, file, name, Number(entry, "size"), folder.Relative, entered);
                    }
                }
                if (entries.Length < 5000 || result.Files.Count + folders.Count == previous) break;
            }
        }
        return result.Files.Count == 0 ? null : result;

        void AddShareFile(Package package, Uri link, string name, long? size, string folder, string password)
        {
            AddEGalleryFile(package, link, name, size);
            var file = package.Files.Last();
            file.RelativeFolder = folder;
            file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
            file.FFilePage = new PublishedFilePage(HiDrive, link, null,
                string.IsNullOrEmpty(password) ? null : SavedAccount.ProtectValue(password));
        }
    }

    private static string ReadHiDrivePid(Uri page)
    {
        if (!page.Fragment.StartsWith("#file_id=", StringComparison.Ordinal)) return null;
        string pid = Uri.UnescapeDataString(page.Fragment.Substring(9));
        return HiDrivePid.IsMatch(pid) ? pid : null;
    }

    private async Task<(Dictionary<string, object> Data, string Password)> GetHiDriveFile(string id, string password, bool prompt, CancellationToken token)
    {
        var fields = new Dictionary<string, string> { ["id"] = id, ["fields"] = "name,type,size,mime_type,download_code" };
        if (!string.IsNullOrEmpty(password)) fields["password"] = password;
        var (status, data) = await ReadHiDrive("sharelink/info", fields, null, token);
        if (status == HttpStatusCode.Unauthorized && prompt && RequestAllsyncPassword != null)
        {
            password = await RequestAllsyncPassword(HiDrive, token);
            if (!string.IsNullOrEmpty(password))
            {
                fields["password"] = password;
                (status, data) = await ReadHiDrive("sharelink/info", fields, null, token);
            }
        }
        if (status == HttpStatusCode.Unauthorized) throw new IOException("The HiDrive file requires a valid password.");
        if ((int)status != 200) throw new FileNotFoundException("The HiDrive file is unavailable.");
        return (data, password);
    }

    private async Task<(Dictionary<string, object> Data, string Password)> GetHiDriveToken(string id, string password, bool prompt, CancellationToken token)
    {
        var fields = new Dictionary<string, string> { ["id"] = id };
        if (prompt && string.IsNullOrEmpty(password))
        {
            var (infoStatus, info) = await ReadHiDrive("share/info?id=" + Uri.EscapeDataString(id), null, null, token);
            if ((int)infoStatus != 200) throw new FileNotFoundException("The HiDrive share is unavailable.");
            if (ArdFlag(info, "has_password") && RequestAllsyncPassword != null) password = await RequestAllsyncPassword(HiDrive, token);
        }
        if (!string.IsNullOrEmpty(password)) fields["password"] = password;
        var (status, data) = await ReadHiDrive("share/token", fields, null, token);
        if ((int)status != 200 || string.IsNullOrWhiteSpace(Get(data, "access_token")))
            throw new IOException("HiDrive could not open the share. Check its password and availability.");
        return (data, password);
    }

    private async Task<(HttpStatusCode Status, Dictionary<string, object> Data)> ReadHiDrive(string path,
        Dictionary<string, string> form, string bearer, CancellationToken token)
    {
        using var request = new HttpRequestMessage(form == null ? HttpMethod.Get : HttpMethod.Post, new Uri(HiDriveApi, path));
        if (form != null) request.Content = new FormUrlEncodedContent(form);
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Accept.ParseAdd("application/json");
        using var reply = await SendForHeaders(request, token);
        return (reply.StatusCode, reply.IsSuccessStatusCode ? Parse(await ReadText(reply.Content, token)) : new Dictionary<string, object>());
    }

    private async Task<Uri> ResolveHiDrive(PublishedFilePage saved, CancellationToken token)
    {
        if (!IsHiDrivePage(saved.Page)) return null;
        string password = SavedAccount.ReadProtectedValue(saved.ProtectedPassword);
        string single = FilePageValue(HiDriveSingle, saved.Page.AbsolutePath);
        if (single.Length > 0)
        {
            var (file, _) = await GetHiDriveFile(single, password, true, token);
            string code = Get(file, "download_code");
            return new Uri(HiDriveApi, "sharelink/download?id=" + Uri.EscapeDataString(single) +
                (string.IsNullOrEmpty(code) ? "" : "&download_code=" + Uri.EscapeDataString(code)));
        }
        string pid = ReadHiDrivePid(saved.Page);
        if (pid == null) return null;
        string id = Uri.UnescapeDataString(FilePageValue(HiDriveFolder, saved.Page.AbsolutePath));
        var (access, _) = await GetHiDriveToken(id, password, false, token);
        return new Uri(HiDriveApi, "file?attachment=true&pid=" + Uri.EscapeDataString(pid) +
            "&access_token=" + Uri.EscapeDataString(Get(access, "access_token")));
    }

    private static bool IsHightailFile(Uri address) => IsPostVideoAddress(address, Hightail) &&
        address.Host == HightailDownloads.Host && HightailFile.IsMatch(address.AbsolutePath);

    internal static Uri ReadSavedHightailJobAddress(DownloadFile saved, Uri source)
    {
        if (saved.EngineHost is not (Hightail or "hightailcom" or "hightailcomdecrypter") ||
            saved.FileAccount != null || saved.Offline || saved.DisabledByCrawler) return null;
        return ReadSavedHightailSelection(saved, source)?.File;
    }

    private static (Uri File, Uri[] References, string[] Version)? ReadSavedHightailSelection(DownloadFile saved, Uri source)
    {
        if (saved.RequiresAccount || saved.FileAccount != null || string.IsNullOrWhiteSpace(saved.Name)) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        bool IsSource(Uri address) => IsHightailFile(address) || IsHightailSpace(address);
        var retained = ReadQueuedStreamPages(saved, source, IsSource).Prepend(saved.FFilePage?.Page)
            .Concat(ReadQueuedDescriptorPages(saved, IsSource))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")))
            .Append(DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink"))).Where(IsSource).ToArray();
        var ids = new[] { "spaceid", "fileid", "versionid" }.Select(key =>
            new[] { Get(properties, key), Get(descriptor, key) }.Where(value => HightailId.IsMatch(value ?? ""))
                .Distinct(StringComparer.Ordinal).ToArray()).ToArray();
        if (ids.Any(values => values.Length > 1)) return null;
        var version = ids.Select(values => values.SingleOrDefault()).ToArray();
        var pages = retained.Where(IsHightailFile);
        if (version.All(id => HightailId.IsMatch(id ?? "")))
            pages = pages.Append(new Uri(HightailDownloads, string.Join("/", version)));
        var identities = pages.Select(page => page.AbsolutePath).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        var sizes = new[] { Number(properties, "directsize"), Number(descriptor, "directsize") }
            .Where(bytes => bytes is > 0).Distinct().ToArray();
        if (identities.Length > 1 || sizes.Length > 1 ||
            saved.Size is > 0 && !saved.HasEstimatedSize && sizes.Any(bytes => bytes != saved.Size))
            return null;
        var filePage = identities.Length == 1 ? new Uri(HightailDownloads, identities[0]) : null;
        if (filePage != null)
        {
            var path = HightailFile.Match(filePage.AbsolutePath);
            var pathIds = new[] { path.Groups["space"].Value, path.Groups["file"].Value, path.Groups["version"].Value };
            if (version.Where((id, index) => id != null && id != pathIds[index]).Any()) return null;
        }
        return (filePage, retained, version);
    }

    private static bool IsHightailSpace(Uri address) =>
        (IsPostVideoAddress(address, Hightail) || IsPostVideoAddress(address, "yousendit.com") ||
            IsPostVideoAddress(address, "yousenditdecrypted.com")) && HightailSpace.IsMatch(address.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedHightail(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (ReadSavedHightailSelection(saved, source) is not { } selection) return null;
        var (filePage, retained, version) = selection;
        var checksum = ReadQueuedChecksum(saved);
        var properties = LegacyManifestProperties(saved);
        long? knownSize = saved.Size is > 0 && !saved.HasEstimatedSize ? saved.Size : Number(properties, "directsize");
        if (knownSize is <= 0) knownSize = null;
        if (filePage != null)
        {
            var package = new Package { Source = source ?? filePage, Destination = destination };
            AddHightailFile(package, filePage, saved.Name, null, saved.RelativeFolder);
            var current = package.Files.Single();
            using var response = await OpenFFilePage(current, null, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token, allowBrowser: false);
            if (response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return null;
            current.Size = response.StatusCode switch
            {
                HttpStatusCode.PartialContent when response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
                HttpStatusCode.OK when response.Content.Headers.ContentRange == null => response.Content.Headers.ContentLength,
                _ => null
            };
            if (current.Size is not > 0 || knownSize != null && current.Size != knownSize) return null;
            current.Checksum = checksum;
            return current;
        }

        if (knownSize == null || checksum == null && version[1] == null && version[2] == null) return null;
        var shares = retained.Where(IsHightailSpace)
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        var share = shares.Length == 1 ? shares[0].First() : null;
        if (share == null) return null;
        if (IsPostVideoAddress(share, "yousenditdecrypted.com"))
            share = new UriBuilder(share) { Scheme = "https", Host = Hightail, Port = -1 }.Uri;
        var catalog = await DiscoverHightail(share, destination, true, token);
        var matches = catalog?.Files.Where(file => file.Size == knownSize &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (saved.RelativeFolder == null || string.Equals(file.RelativeFolder, saved.RelativeFolder, StringComparison.OrdinalIgnoreCase)))
            .Select(file => (File: file, Path: HightailFile.Match(file.Url.AbsolutePath)))
            .Where(item => item.Path.Success &&
                (!HightailId.IsMatch(version[0] ?? "") || item.Path.Groups["space"].Value == version[0]) &&
                (!HightailId.IsMatch(version[1] ?? "") || item.Path.Groups["file"].Value == version[1]) &&
                (!HightailId.IsMatch(version[2] ?? "") || item.Path.Groups["version"].Value == version[2]))
            .Select(item => item.File)
            .Take(2).ToArray();
        if (matches?.Length != 1) return null;
        matches[0].Checksum = checksum;
        matches[0].RelativeFolder = saved.RelativeFolder ?? matches[0].RelativeFolder;
        return matches[0];
    }

    private async Task<Package> DiscoverHightail(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (IsHightailFile(source))
        {
            var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            var single = new Package { Source = source, Destination = destination };
            AddHightailFile(single, page, page.Segments[page.Segments.Length - 2].Trim('/'), null, null);
            return single;
        }
        if (!expand || !(IsPostVideoAddress(source, Hightail) || IsPostVideoAddress(source, "yousendit.com"))) return null;
        string id = FilePageValue(HightailSpace, source.AbsolutePath);
        if (id.Length == 0) return null;
        string session = await HightailSession(token);
        if (source.AbsolutePath.StartsWith("/download/", StringComparison.OrdinalIgnoreCase))
        {
            string link = Convert.ToBase64String(Encoding.UTF8.GetBytes(source.AbsolutePath));
            var legacy = await ReadHightail("link/" + Uri.EscapeDataString(link), session, token);
            id = Get(legacy, "spaceUrl");
            if (Uri.TryCreate(id, UriKind.Absolute, out var old) && IsPostVideoAddress(old, Hightail))
                id = FilePageValue(HightailSpace, old.AbsolutePath);
            if (!HightailId.IsMatch(id ?? "")) return null;
        }
        var space = await ReadHightail("spaces/url/" + id + "?status=SEND", session, token);
        string spaceId = Get(space, "id");
        if (!HightailId.IsMatch(spaceId ?? "")) return null;
        var package = new Package { Source = source, Destination = destination, Name = Get(space, "name") };
        var catalog = await ReadHightail("files/" + spaceId + "?depth=30&limit=10000&offset=0&sort=custom", session, token);
        package.Name = FileNames.Safe(Get(catalog, "name") ?? package.Name ?? id);
        AddEntries(catalog, null, 0);
        return package.Files.Count == 0 ? null : package;

        void AddEntries(Dictionary<string, object> folder, string relative, int depth)
        {
            if (depth > 30) return;
            foreach (var entry in ArdObjects(folder, "children"))
            {
                string file = Get(entry, "fileId");
                string version = Get(entry, "versionId");
                string name = FileNames.Safe(Get(entry, "name") ?? file ?? "");
                if (ArdFlag(entry, "isDirectory")) AddEntries(entry, Path.Combine(relative ?? "", name), depth + 1);
                else if (HightailId.IsMatch(file ?? "") && HightailId.IsMatch(version ?? ""))
                    AddHightailFile(package, new Uri(HightailDownloads, spaceId + "/" + file + "/" + version),
                        name, Number(entry, "size"), relative);
            }
        }
    }

    private static void AddHightailFile(Package package, Uri page, string name, long? size, string folder)
    {
        AddEGalleryFile(package, page, name, size);
        var file = package.Files.Last();
        file.RelativeFolder = folder;
        file.FFilePage = new PublishedFilePage(Hightail, page, null, null);
        file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
    }

    private async Task<string> HightailSession(CancellationToken token)
    {
        var api = await ReadHightail("auth/sessionInfo", null, token);
        string session = Get(api, "sessionId");
        if (!HightailId.IsMatch(session ?? "")) throw new IOException("Hightail could not open a download session.");
        return session;
    }

    private async Task<Dictionary<string, object>> ReadHightail(string path, string session, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(HightailApi, path));
        if (session != null) request.Headers.TryAddWithoutValidation("Cookie", "sessionId=" + session);
        using var reply = await SendForHeaders(request, token);
        if (reply.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new FileNotFoundException("The Hightail share is unavailable.");
        reply.EnsureSuccessStatusCode();
        return Parse(await ReadText(reply.Content, token));
    }
}
