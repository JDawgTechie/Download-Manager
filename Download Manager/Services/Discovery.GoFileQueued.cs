using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal Func<string, CancellationToken, Task<string>> RequestGoFilePassword { get; set; }

    private sealed class GoFilePasswordException(string message) : IOException(message) { }

    internal async Task<DownloadFile> ResolveGoFileShareDownload(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (!CanUseGoFileAccount(file, account))
            throw new IOException("The saved GoFile share or account is unavailable.");
        return await FindCurrentGoFile(file, await GoFileToken(account, token), token);
    }

    private async Task<DownloadFile> FindCurrentGoFile(DownloadFile file, string credential, CancellationToken token)
    {
        var access = file.GoFileAccess;
        if (!IsGoFileId(access?.FolderId) || !IsGoFileId(access.FileId))
            throw new IOException("The saved GoFile share or account is unavailable.");
        var package = new Package { Source = file.GoFileFolder, Name = file.Name };
        await ReadGoFileFolder(package, access.FolderId, file.RelativeFolder ?? "", credential,
            new HashSet<string>(StringComparer.Ordinal), token, access.FileId, access.ProtectedPasswordHash);
        if (package.Files.Count != 1 ||
            RestoreIdentifiedQueuedFile(file, package.Files[0], file.Checksum) is not { } current)
            throw new IOException("GoFile did not return the original file.");
        current.GoFileAccountName = file.GoFileAccountName;
        current.RequiresAccount = file.RequiresAccount;
        return current;
    }

    private async Task<DownloadFile> FindGoFileBySavedDigest(DownloadFile file, string credential, CancellationToken token)
    {
        string folder = GoFileShareId(file.GoFileFolder);
        if (folder == null || file.HasEstimatedSize || !file.Size.HasValue ||
            file.Checksum is not { Length: 32 } checksum || !checksum.All(Uri.IsHexDigit))
            return null;

        var package = new Package { Source = file.GoFileFolder, Name = file.Name };
        await ReadGoFileFolder(package, folder, file.RelativeFolder ?? "", credential,
            new HashSet<string>(StringComparer.Ordinal), token, includeSubfolders: false);
        var matches = package.Files.Where(candidate => candidate.GoFileAccess != null &&
            MatchesQueuedMetadata(file, candidate, checksum)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private async Task<DownloadFile> ResolveQueuedGoFile(DownloadFile file, Uri source, SavedAccount account,
        CancellationToken token)
    {
        if (file.Url == null || !IsTrustedGoFile(file.Url) || !CanUseGoFileAccount(file, account)) return null;

        var properties = ReadQueuedProperties(file);
        string fileId = null;
        string folder;
        if (file.Url.Host is GoFile or "www.gofile.io" && file.Url.AbsolutePath == "/" && file.Url.Fragment.Length > 0)
        {
            var query = HttpUtility.ParseQueryString(file.Url.Query);
            folder = query.Count == 1 && query.GetValues("c") is { Length: 1 } values ? values[0] : null;
            fileId = file.Url.Fragment.StartsWith("#file=", StringComparison.Ordinal) ? file.Url.Fragment.Substring(6) : null;
            string savedId = Get(properties, "internal_fileid");
            string savedFolder = Get(properties, "parent_folder_id");
            if (!IsGoFileId(folder) || !IsGoFileId(fileId) ||
                !string.IsNullOrEmpty(savedId) && savedId != fileId ||
                !string.IsNullOrEmpty(savedFolder) && savedFolder != folder)
                return null;
        }
        else
        {
            source ??= file.GoFileFolder;
            folder = GoFileShareId(source);
            if (folder == null) return null;
        }

        var current = new Package { Source = source ?? file.Url };
        try
        {
            await ReadGoFileFolder(current, folder, "", await GoFileToken(account, token),
                new HashSet<string>(StringComparer.Ordinal), token, fileId);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is not GoFilePasswordException &&
            (ex is HttpRequestException or TimeoutException or IOException or InvalidDataException or CryptographicException or FormatException))
        {
            return null;
        }

        string checksum = QueuedChecksum(file, properties);
        bool exactSize = file.Size.HasValue && !file.HasEstimatedSize;
        var matches = current.Files.Where(candidate =>
            candidate.Url == file.Url || exactSize &&
            (fileId != null || checksum != null && string.Equals(checksum, candidate.Checksum, StringComparison.OrdinalIgnoreCase)))
            .Select(candidate => RestoreIdentifiedQueuedFile(file, candidate, checksum))
            .Where(candidate => candidate != null).Take(2).ToArray();
        if (matches.Length != 1) return null;
        matches[0].GoFileAccountName = account?.Name;
        matches[0].RequiresAccount = file.RequiresAccount;
        return matches[0];
    }

    private static bool IsGoFileId(string id) => !string.IsNullOrEmpty(id) &&
        id.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-');

    private static string GoFileShareId(Uri source)
    {
        if (source == null || !IsTrustedGoFile(source) || source.Host is not (GoFile or "www.gofile.io"))
            return null;
        string[] path = source.AbsolutePath.Trim('/').Split('/');
        return path.Length == 2 && path[0] == "d" && IsGoFileId(path[1]) ? path[1] : null;
    }

    private static bool CanUseGoFileAccount(DownloadFile file, SavedAccount account) =>
        account == null ? !file.RequiresAccount :
        account.Enabled && account.Provider == GoFile &&
        (file.GoFileAccountName == null || string.Equals(file.GoFileAccountName, account.Name, StringComparison.OrdinalIgnoreCase));
}
