using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private async Task<DownloadFile> ResolveQueuedDropboxFile(DownloadFile file, string destination, Uri source,
        SavedAccount account, CancellationToken token)
    {
        var properties = ReadQueuedProperties(file);
        if (file.RequiresAccount && account == null || account != null && (!account.Enabled || account.Provider != Dropbox) ||
            file.FileAccount?.Matches(account) == false || file.CloudShareFile?.AccountName is { } accountName &&
            !string.Equals(account?.Name, accountName, StringComparison.OrdinalIgnoreCase) ||
            properties?.TryGetValue("is_officially_downloadable", out object downloadable) == true && downloadable is false)
            return null;

        var addresses = ReadQueuedStreamPages(file, source, candidate => DropboxDownloadAddress(candidate) != null)
            .Append(DirectHttpAddress(Get(properties, "mainlink")))
            .Select(DropboxDownloadAddress).Where(candidate => candidate != null).Distinct().Take(2).ToArray();
        var address = DropboxDownloadAddress(file.Url) ?? (addresses.Length == 1 ? addresses[0] : null);
        string expectedName = null;
        string relativePath = null;
        Uri folderRoot = null;
        if (properties?.ContainsKey("serverside_path_to_file_relative") == true)
        {
            if (!IsWeb(file.Url) || !file.Url.IsDefaultPort || file.Url.UserInfo.Length != 0 ||
                file.Url.Host is not ("dropbox.com" or "www.dropbox.com" or "dropboxdecrypted.com"))
                return null;
            string savedRoot = Get(properties, "mainlink");
            if (!string.IsNullOrEmpty(savedRoot))
            {
                if (!Uri.TryCreate(savedRoot, UriKind.Absolute, out source)) return null;
            }
            folderRoot = source;
            relativePath = Get(properties, "serverside_path_to_file_relative");
            address = DropboxSavedChild(folderRoot, relativePath, out expectedName);
            if (address == null) return null;
            var original = DropboxDownloadAddress(file.Url);
            if (original != null && !string.Equals(original.AbsolutePath, address.AbsolutePath, StringComparison.Ordinal) &&
                !string.Equals(original.AbsolutePath.TrimEnd('/'), source.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal))
                return null;
        }

        if (address == null) return null;
        string checksum = QueuedChecksum(file, properties);
        if (Get(properties, "password_cookie") is { Length: > 0 } passwordCookie &&
            DropboxDownloadAddress(address) is { Host: "www.dropbox.com" or Dropbox } delivery &&
            file.Size is > 0 && !file.HasEstimatedSize)
        {
            string cookie = "sm_auth=" + passwordCookie;
            string session = account == null ? null : CloudShareCookie(account, delivery);
            if (!string.IsNullOrEmpty(session))
                cookie = string.Join("; ", session.Split(';').Select(part => part.Trim())
                    .Where(part => part.Length > 0 && !part.StartsWith("sm_auth=", StringComparison.Ordinal)).Append(cookie));
            if (IsSupportedSavedHttpHeader("Cookie", cookie, allowCredentials: true))
            {
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Cookie"] = cookie };
                var matched = (await DiscoverHttpAttachment(address, delivery, destination,
                    token, target => IsDropboxDownloadAddress(target), getOnUnsupportedHead: true,
                    savedHeaders: headers, allowCredentials: true))?.Files.SingleOrDefault();
                if (matched?.Size == file.Size && string.Equals(matched.Name, file.Name, StringComparison.OrdinalIgnoreCase))
                {
                    matched.ProtectedHttpHeaders = ProtectSavedHttpRequest(delivery, headers, null);
                    matched.RequiresAccount = file.RequiresAccount;
                    if (account != null) matched.FileAccount = new DownloadAccount(Dropbox, account.Name);
                    matched.RelativeFolder = file.RelativeFolder;
                    return RestoreIdentifiedQueuedFile(file, matched, checksum);
                }
            }
        }

        var package = account == null ? await DiscoverDropboxFile(address, destination, token) :
            await DiscoverDropboxAccount(address, destination, account, token, folderRoot, relativePath);
        var candidate = package?.Files.Count == 1 ? package.Files[0] : null;
        if (!MatchesQueuedMetadata(file, candidate, null) ||
            expectedName != null && !string.Equals(candidate.Name, expectedName, StringComparison.Ordinal) &&
            (account == null || !string.Equals(candidate.Name, FileNames.Safe(expectedName), StringComparison.Ordinal)))
            return null;
        candidate.RelativeFolder = file.RelativeFolder ?? candidate.RelativeFolder;
        return RestoreIdentifiedQueuedFile(file, candidate, checksum);
    }

    private static Uri DropboxFolderShare(Uri source)
    {
        if (source == null || !IsWeb(source) || !source.IsDefaultPort || source.UserInfo.Length != 0 ||
            source.Host is not ("dropbox.com" or "www.dropbox.com"))
            return null;

        string[] root = source.AbsolutePath.Trim('/').Split('/');
        bool folder = root.Length == 3 && root[0] == "sh" ||
            root.Length == 4 && root[0] == "scl" && root[1] == "fo";
        if (!folder || root.Any(segment => !IsDropboxPathSegment(Uri.UnescapeDataString(segment))))
            return null;
        var query = HttpUtility.ParseQueryString(source.Query);
        if (query.GetValues("rlkey") is { Length: > 1 } || query["subfolder_path"] != null) return null;
        query.Remove("raw");
        query.Remove("dl");
        return new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "", Query = query.ToString() }.Uri;
    }

    private static (Uri Root, string Path) DropboxFolderChild(Uri source)
    {
        if (source is not { IsAbsoluteUri: true, Host: "dropbox.com" or "www.dropbox.com" }) return default;
        string[] segments = source.AbsolutePath.Trim('/').Split('/');
        int rootLength = segments[0] == "sh" ? 3 : segments.Length >= 2 && segments[0] == "scl" && segments[1] == "fo" ? 4 : 0;
        if (rootLength == 0 || segments.Length < rootLength) return default;
        var query = HttpUtility.ParseQueryString(source.Query);
        var subfolder = query.GetValues("subfolder_path");
        if (subfolder is { Length: > 1 } || subfolder != null && segments.Length != rootLength) return default;
        query.Remove("subfolder_path");
        var root = DropboxFolderShare(new UriBuilder(source)
        {
            Path = "/" + string.Join("/", segments.Take(rootLength)), Query = query.ToString()
        }.Uri);
        if (root == null) return default;
        if (subfolder != null)
        {
            string relative = "/" + subfolder[0].Trim('/');
            return DropboxRelativePath(relative) == null ? default : (root, relative);
        }
        if (segments.Length == rootLength) return default;
        string[] child = segments.Skip(rootLength).Select(Uri.UnescapeDataString).ToArray();
        if (!child.All(IsDropboxPathSegment)) return default;
        string path = "/" + string.Join("/", child);
        return DropboxRelativePath(path) == null ? default : (root, path);
    }

    private static Uri DropboxSavedChild(Uri source, string relativePath, out string name)
    {
        name = null;
        var root = DropboxFolderShare(source);
        var child = DropboxRelativePath(relativePath);
        if (root == null || child == null) return null;
        name = child.Last();
        return new UriBuilder(root)
        {
            Path = root.AbsolutePath.TrimEnd('/') + "/" + string.Join("/", child.Select(Uri.EscapeDataString))
        }.Uri;
    }

    private static string[] DropboxRelativePath(string path)
    {
        if (path == null || !path.StartsWith("/", StringComparison.Ordinal)) return null;
        string[] segments = path.Substring(1).Split('/');
        return segments.All(segment => IsDropboxPathSegment(segment) && IsDropboxPathSegment(Uri.UnescapeDataString(segment)))
            ? segments : null;
    }

    private static bool IsDropboxPathSegment(string segment) => segment.Length > 0 && segment is not ("." or "..") &&
        !segment.Contains('/') && !segment.Contains('\\') && !segment.Any(char.IsControl);

    private async Task<Package> DiscoverDropboxFile(Uri source, string destination, CancellationToken token)
    {
        var download = DropboxDownloadAddress(source);
        if (download == null) return null;
        string[] path = source.AbsolutePath.Trim('/').Split('/');
        bool folder = path[0] == "sh" || path.Length > 1 && path[0] == "scl" && path[1] == "fo";
        bool explicitArchive = folder && HttpUtility.ParseQueryString(source.Query)["dl"] == "1";
        bool folderChild = folder && path.Length > (path[0] == "sh" ? 3 : 4);
        var package = await DiscoverHttpAttachment(source, download, destination, token,
            uri => IsDropboxDownloadAddress(uri), getOnUnsupportedHead: true);
        if (package == null) return null;
        if (explicitArchive && !folderChild &&
            !string.Equals(FileNames.Extension(package.Name), ".zip", StringComparison.OrdinalIgnoreCase))
            return null;
        if (folderChild && !explicitArchive &&
            !string.Equals(package.Name, Uri.UnescapeDataString(path.Last()), StringComparison.Ordinal))
            return null;
        return package;
    }

    private static Uri DropboxDownloadAddress(Uri source)
    {
        if (!IsWeb(source) || !IsDropboxDownloadAddress(source, allowHttp: true))
            return null;
        string[] path = source.AbsolutePath.Trim('/').Split('/');
        var query = HttpUtility.ParseQueryString(source.Query);
        bool hostedFile = source.Host == "dl.dropboxusercontent.com" && path.Length == 3 && path[0] == "s";
        bool shareSite = source.Host is "dropbox.com" or "www.dropbox.com";
        bool sharedFile = shareSite && (path.Length == 3 && path[0] == "s" ||
            path.Length == 4 && path[0] == "scl" && path[1] == "fi");
        bool modernFolder = shareSite && path.Length >= 4 && path[0] == "scl" && path[1] == "fo";
        bool legacyFolder = shareSite && path.Length >= 3 && path[0] == "sh";
        bool folderChild = modernFolder && path.Length > 4 || legacyFolder && path.Length > 3;
        bool explicitArchive = (modernFolder || legacyFolder) && query.Get("dl") == "1";
        if ((!hostedFile && !sharedFile && !folderChild && !explicitArchive) || path.Any(string.IsNullOrEmpty))
            return null;

        query.Remove("raw");
        query.Set("dl", "1");
        return new UriBuilder(source)
        {
            Scheme = Uri.UriSchemeHttps, Port = -1, Query = query.ToString(), Fragment = ""
        }.Uri;
    }

    private static bool IsDropboxDownloadAddress(Uri address, bool allowHttp = false) =>
        address is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        (address.Scheme == Uri.UriSchemeHttps || allowHttp && address.Scheme == Uri.UriSchemeHttp) &&
        (IsHost(address, "dropbox.com") || IsHost(address, "dropboxusercontent.com"));
}
