using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri MediaFireOrigin = new("https://www.mediafire.com/");
    private static readonly Regex MediaFireInputs = new(@"<input\b(?<attributes>[^>]*)>",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsMediaFireKey(string value) =>
        !string.IsNullOrEmpty(value) && Regex.IsMatch(value, @"\A[A-Za-z0-9]{1,64}\z", RegexOptions.CultureInvariant);

    private static bool IsMediaFireName(string value) =>
        !string.IsNullOrWhiteSpace(value) && value is not ("." or "..") &&
        !value.Contains('/') && !value.Contains('\\') && !value.Any(char.IsControl);

    private static bool TryMediaFireShare(Uri source, out string key, out bool folder)
    {
        key = null;
        folder = false;
        if (source is not { IsAbsoluteUri: true } || !IsWeb(source) || source.Host is not ("mediafire.com" or "www.mediafire.com") ||
            !source.IsDefaultPort || source.UserInfo.Length > 0)
            return false;

        string[] path = source.AbsolutePath.Trim('/').Split('/');
        folder = path[0] == "folder";
        if (path.Length >= 2 && path[0] is ("folder" or "file" or "download" or "listen" or "watch" or "view"))
            key = path[1];
        else if (source.AbsolutePath is ("/" or "/download.php" or "/i"))
        {
            var query = HttpUtility.ParseQueryString(source.Query);
            key = query["quickkey"] ?? query.GetValues(null)?.FirstOrDefault();
            folder = source.AbsolutePath == "/" && key?.Length == 13;
        }
        return IsMediaFireKey(key);
    }

    private async Task<Package> DiscoverMediaFireShare(Uri source, string destination, CancellationToken token, SavedAccount account = null)
    {
        if (!TryMediaFireShare(source, out string key, out bool folder)) return null;
        var package = new Package { Source = source, Destination = destination, Account = account };
        string session = account == null ? null : (await OpenMediaFireAccount(account, token)).Session;
        if (folder)
            await ReadMediaFireFolders(package, key, token, session);
        else
        {
            var response = await ReadMediaFireApi("file/get_info.php?quick_key=" + key, token, session);
            var metadata = Map(response, "file_info");
            if (!string.Equals(Get(metadata, "quickkey"), key, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("MediaFire did not return the selected file.");
            var file = CreateMediaFireFile(metadata, null, session != null);
            package.Name = file.Name;
            package.Files.Add(file);
        }
        if (account != null)
            foreach (var file in package.Files) file.MediaFireAccountName = account.Name;
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedMediaFireFile(DownloadFile file, Uri source, string destination, CancellationToken token,
        SavedAccount account)
    {
        var properties = ReadQueuedProperties(file);
        bool privateFile = file.RequiresAccount || SavedHttpFlag(properties, "privatefile");
        if (account == null && privateFile || account != null && !IsMediaFireAccountFor(file, account))
            return null;

        string storedKey = Get(properties, "fileid");
        if (storedKey != null && !IsMediaFireKey(storedKey) || privateFile && storedKey == null && file.MediaFirePage == null)
            return null;
        var page = file.MediaFirePage ?? file.Url;
        if (TryMediaFireShare(page, out string key, out bool folder) && !folder)
        {
            if (storedKey != null && !key.Equals(storedKey, StringComparison.OrdinalIgnoreCase)) return null;
        }
        else if (storedKey != null && IsMediaFireDownloadServer(file.Url, storedKey))
        {
            key = storedKey;
            page = new Uri(MediaFireOrigin, "file/" + key);
        }
        else if (storedKey != null && (folder || TryMediaFireShare(source, out _, out bool sourceFolder) && sourceFolder))
        {
            var listed = await DiscoverMediaFireShare(folder ? page : source, destination, token, account);
            var match = listed?.Files.SingleOrDefault(item => TryMediaFireShare(item.MediaFirePage, out string listedKey, out _) &&
                listedKey.Equals(storedKey, StringComparison.OrdinalIgnoreCase));
            return RestoreIdentifiedQueuedFile(file, match, QueuedChecksum(file, properties));
        }
        else return null;

        var package = await DiscoverMediaFireShare(page, destination, token, account);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate != null) candidate.RelativeFolder = file.RelativeFolder;
        return RestoreIdentifiedQueuedFile(file, candidate, QueuedChecksum(file, properties));
    }

    private static bool IsMediaFireAccountFor(DownloadFile file, SavedAccount account) =>
        account is { Enabled: true, Provider: MediaFireAccount } &&
        (file.MediaFireAccountName == null ||
         string.Equals(file.MediaFireAccountName, account.Name, StringComparison.OrdinalIgnoreCase));

    private async Task ReadMediaFireFolders(Package package, string root, CancellationToken token, string session = null)
    {
        var pending = new Queue<(string Key, string Parent)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
        pending.Enqueue((root, null));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (key, parent) = pending.Dequeue();
            var response = await ReadMediaFireApi("folder/get_info.php?folder_key=" + key, token, session);
            var info = Map(response, "folder_info");
            string name = Get(info, "name");
            if (!IsMediaFireName(name) || session == null && string.Equals(Get(info, "privacy"), "private", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("MediaFire did not return a public folder.");

            package.Name ??= name;
            string path = Path.Combine(parent ?? "", FileNames.Safe(name));
            if (Number(info, "file_count") != 0)
            {
                foreach (var file in await ReadMediaFireFolderContent(key, "files", "quickkey", token, session))
                    package.Files.Add(CreateMediaFireFile(file, path, session != null));
            }
            if (Number(info, "folder_count") != 0)
            {
                foreach (var folder in await ReadMediaFireFolderContent(key, "folders", "folderkey", token, session))
                {
                    string child = Get(folder, "folderkey");
                    if (!visited.Add(child)) throw new InvalidDataException("MediaFire returned a repeated folder.");
                    pending.Enqueue((child, path));
                }
            }
        }
    }

    private async Task<List<Dictionary<string, object>>> ReadMediaFireFolderContent(string key, string type,
        string keyProperty, CancellationToken token, string session)
    {
        var result = new List<Dictionary<string, object>>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int chunk = 1; ; chunk++)
        {
            var response = await ReadMediaFireApi("folder/get_content.php?folder_key=" + key +
                "&content_type=" + type + "&chunk=" + chunk.ToString(CultureInfo.InvariantCulture), token, session);
            var content = Map(response, "folder_content");
            string more = Get(content, "more_chunks")?.ToLowerInvariant();
            if (more is not ("yes" or "no") || Number(content, "chunk_number") is long number && number != chunk ||
                !content.TryGetValue(type, out object value) || value is not IList entries || entries.Count == 0 && more == "yes")
                throw new InvalidDataException("MediaFire returned an incomplete folder listing.");

            foreach (object entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var item = entry as Dictionary<string, object>;
                string itemKey = Get(item, keyProperty);
                if (!IsMediaFireKey(itemKey) || !visited.Add(itemKey))
                    throw new InvalidDataException("MediaFire returned an invalid or duplicate folder entry.");
                result.Add(item);
            }
            if (more == "no") return result;
        }
    }

    private static DownloadFile CreateMediaFireFile(Dictionary<string, object> metadata, string relativeFolder, bool authenticated = false)
    {
        string key = Get(metadata, "quickkey");
        string name = Get(metadata, "filename");
        if (!IsMediaFireKey(key) || !IsMediaFireName(name) ||
            !authenticated && string.Equals(Get(metadata, "privacy"), "private", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MediaFire did not return a public file.");

        var page = new Uri(MediaFireOrigin, "file/" + key);
        string hash = Get(metadata, "hash");
        return new DownloadFile
        {
            Name = name, Url = page, MediaFirePage = page, RelativeFolder = relativeFolder,
            Size = Number(metadata, "size"), Category = FileNames.Category(name), RequiresAccount = authenticated,
            Offline = Regex.IsMatch(Get(metadata, "delete_date") ?? "", @"\A\d{4}-\d{2}-\d{2}", RegexOptions.CultureInvariant),
            Checksum = hash?.Length == 64 && hash.All(Uri.IsHexDigit) ? hash : null
        };
    }

    private async Task<Dictionary<string, object>> ReadMediaFireApi(string path, CancellationToken token, string session = null)
    {
        string suffix = session == null ? "" : "&session_token=" + Uri.EscapeDataString(session);
        var result = await ReadMProviderJson(new Uri(MediaFireOrigin, "api/1.5/" + path + "&response_format=json" + suffix), MediaFireOrigin, token);
        var response = Map(result, "response");
        if (!string.Equals(Get(response, "result"), "Success", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MediaFire did not return public share information.");
        return response;
    }

    internal async Task<DownloadFile> ResolveMediaFireDownload(DownloadFile file, CancellationToken token)
    {
        if (file.RequiresAccount || file.MediaFireAccountName != null)
            throw new InvalidDataException("Select the saved MediaFire account for this file.");
        if (file.MediaFirePage == null || !TryMediaFireShare(file.MediaFirePage, out string key, out bool folder) || folder)
            throw new InvalidDataException("The saved MediaFire link is invalid.");

        var page = new Uri(MediaFireOrigin, "file/" + key);
        using var response = await GetFollowing(page, token);
        response.EnsureSuccessStatusCode();
        var address = response.RequestMessage.RequestUri;
        Uri download = null;
        if (IsMediaFireDownloadServer(address, key))
            download = address;
        else if (address.Scheme == Uri.UriSchemeHttps && address.Host is ("mediafire.com" or "www.mediafire.com"))
        {
            string html = await ReadText(response.Content, token);
            download = await ResolveMediaFirePageLink(page, address, html, key, token);
        }

        if (download == null)
            throw new InvalidDataException("The MediaFire page did not provide a public download link.");
        return new DownloadFile { Name = file.Name, Url = download, Size = file.Size, Checksum = file.Checksum, HttpPolicy = file.HttpPolicy };
    }

    private async Task<Uri> ResolveMediaFirePageLink(Uri originalPage, Uri page, string html, string key, CancellationToken token)
    {
        bool passwordRequired = MediaFireInputs.Matches(html).Cast<Match>().Any(input =>
            string.Equals(ReadHtmlAttribute(input.Groups["attributes"].Value, "name"), "downloadp", StringComparison.OrdinalIgnoreCase));
        if (passwordRequired)
        {
            if (RequestBrowserLink == null)
                throw new InvalidDataException("Open the MediaFire link in your browser and enter the file password.");
            var (selected, _) = await RequestBrowserLink(originalPage, token);
            token.ThrowIfCancellationRequested();
            if (!IsMediaFireDownloadServer(selected, key))
                throw new InvalidDataException("Select the download link for the original MediaFire file after entering its password.");
            return selected;
        }

        foreach (Match anchor in LRelayAnchor.Matches(html))
        {
            string attributes = anchor.Groups["attributes"].Value;
            if (ReadHtmlAttribute(attributes, "id") != "downloadButton") continue;
            var candidate = ReadMediaLink(page, ReadHtmlAttribute(attributes, "href"));
            return IsMediaFireDownloadServer(candidate, key) ? candidate : null;
        }
        return null;
    }

    private static bool IsMediaFireDownloadServer(Uri address, string key) =>
        address is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        Regex.IsMatch(address.Host, @"\Adownload[0-9]+\.mediafire(?:cdn)?\.com\z", RegexOptions.CultureInvariant) &&
        address.Segments.Length >= 4 && address.Segments[2].TrimEnd('/').Equals(key, StringComparison.OrdinalIgnoreCase);
}
