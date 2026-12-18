using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal Func<string, CancellationToken, Task<string>> RequestDropboxPassword { get; set; }
    private readonly ConditionalWeakTable<DownloadFile, SemaphoreSlim> dropboxShareRenewal = new();

    private sealed class DropboxShareAccessException() : IOException("Dropbox denied access to the shared link.");

    private static async Task<bool> DropboxShareAccessDenied(HttpResponseMessage response, CancellationToken token)
    {
        if (response.Content?.Headers.ContentType?.MediaType != "application/json") return false;
        try
        {
            var error = Map(Parse(await ReadText(response.Content, token)), "error");
            return Get(error, ".tag") == "shared_link_access_denied";
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static bool DropboxDownloadDenied(Dictionary<string, object> item) =>
        Map(item, "link_permissions")?.TryGetValue("allow_download", out var allowed) == true && allowed is false ||
        item?.TryGetValue("is_downloadable", out var downloadable) == true && downloadable is false;

    private static string DropboxFileDigest(Dictionary<string, object> item) =>
        ReadHexDigest(item, "content_hash", 64) is { } value ? DropboxContentHash.Prefix + value : null;

    private Task<Dictionary<string, object>> ReadDropboxSharePage(Uri share, string bearer, string password,
        string path, string cursor, CancellationToken token)
    {
        if (cursor != null) return ReadDropboxApi("files/list_folder/continue", bearer, new { cursor }, token);
        var grant = new Dictionary<string, string> { ["url"] = share.AbsoluteUri };
        if (!string.IsNullOrEmpty(password)) grant["password"] = password;
        return ReadDropboxApi("files/list_folder", bearer,
            new { path, recursive = false, shared_link = grant, include_non_downloadable_files = false }, token);
    }

    private static string NextDropboxSharePage(Dictionary<string, object> page, HashSet<string> cursors)
    {
        if (!ArdFlag(page, "has_more")) return null;
        string cursor = Get(page, "cursor");
        if (string.IsNullOrEmpty(cursor) || !cursors.Add(cursor)) throw new InvalidDataException("Dropbox did not advance the folder listing.");
        return cursor;
    }

    private async Task ListDropboxSharedFolder(Package package, Uri share, string bearer, string password,
        string protectedPassword, string relativePath, CancellationToken token)
    {
        var pending = new Queue<(string Path, string LocalFolder)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Enqueue((relativePath ?? "", null));
        while (pending.Count > 0)
        {
            var folder = pending.Dequeue();
            if (!visited.Add(folder.Path)) continue;
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string cursor = null;
            do
            {
                var page = await ReadDropboxSharePage(share, bearer, password, folder.Path, cursor, token);
                foreach (var item in ArdObjects(page, "entries"))
                {
                    string name = Get(item, "name");
                    if (string.IsNullOrEmpty(name) || DropboxDownloadDenied(item)) continue;
                    string relative = folder.Path + "/" + name;
                    if (!IsDropboxPathSegment(name) || DropboxSavedChild(share, relative, out _) is not { } address) continue;
                    switch (Get(item, ".tag"))
                    {
                        case "folder":
                            pending.Enqueue((relative, Path.Combine(folder.LocalFolder ?? "", FileNames.Safe(name))));
                            break;
                        case "file":
                            AddDropboxSharedFile(package, item, address, share, relative, folder.LocalFolder, protectedPassword);
                            break;
                    }
                }
                cursor = NextDropboxSharePage(page, cursors);
            } while (cursor != null);
        }
    }

    private static void AddDropboxSharedFile(Package package, Dictionary<string, object> item, Uri address, Uri share,
        string path, string localFolder, string protectedPassword)
    {
        string name = FileNames.Safe(Get(item, "name"));
        package.Files.Add(new DownloadFile
        {
            Url = address, Name = name, Size = Number(item, "size"), Category = FileNames.Category(name), RequiresAccount = true,
            RelativeFolder = localFolder, Checksum = DropboxFileDigest(item),
            CloudShareFile = new CloudShareDownload(Dropbox, package.Account.Name, share.AbsoluteUri)
            {
                DropboxPath = path, DropboxProtectedPassword = protectedPassword,
                DropboxFileId = Get(item, "id"), DropboxRevision = Get(item, "rev")
            }
        });
    }

    internal async Task<string> ReadDropboxSharedFileDigest(DownloadFile file, SavedAccount account, long size, CancellationToken token)
    {
        if (file.CloudShareFile is not { Provider: Dropbox, DropboxPath: { } path } grant ||
            account is not { Enabled: true, Provider: Dropbox } || !string.Equals(account.Name, grant.AccountName, StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(grant.Identity, UriKind.Absolute, out var address) || DropboxFolderShare(address) is not { } share ||
            DropboxRelativePath(path) is not { } parts) return null;
        if (await CloudShareToken(account, token) is not { } bearer) return null;

        string parent = path.Substring(0, path.LastIndexOf('/'));
        string password = SavedAccount.ReadProtectedValue(grant.DropboxProtectedPassword);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string cursor = null;
        do
        {
            var page = await ReadDropboxSharePage(share, bearer, password, parent, cursor, token);
            foreach (var item in ArdObjects(page, "entries"))
            {
                if (Get(item, ".tag") != "file" || !string.Equals(Get(item, "name"), parts.Last(), StringComparison.OrdinalIgnoreCase)) continue;
                string id = Get(item, "id");
                string revision = Get(item, "rev");
                string digest = DropboxFileDigest(item);
                if (DropboxDownloadDenied(item) || Number(item, "size") != size || string.IsNullOrEmpty(id) || string.IsNullOrEmpty(revision) ||
                    grant.DropboxFileId != null && grant.DropboxFileId != id || grant.DropboxRevision != null && grant.DropboxRevision != revision ||
                    digest == null) return null;
                file.CloudShareFile = grant with { DropboxFileId = id, DropboxRevision = revision };
                return digest;
            }
            cursor = NextDropboxSharePage(page, cursors);
        } while (cursor != null);
        return null;
    }

    private static bool MatchesDropboxRevision(HttpResponseMessage response, CloudShareDownload grant)
    {
        if (string.IsNullOrEmpty(grant.DropboxFileId) && string.IsNullOrEmpty(grant.DropboxRevision)) return true;
        if (!response.Headers.TryGetValues("Dropbox-API-Result", out var values)) return false;
        string metadata = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(metadata)) return false;
        try
        {
            var result = Parse(metadata);
            return (string.IsNullOrEmpty(grant.DropboxFileId) || Get(result, "id") == grant.DropboxFileId) &&
                (string.IsNullOrEmpty(grant.DropboxRevision) || Get(result, "rev") == grant.DropboxRevision);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private async Task<HttpResponseMessage> OpenDropboxSharedFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var gate = dropboxShareRenewal.GetValue(file, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(token);
        try
        {
            var grant = file.CloudShareFile;
            if (!Uri.TryCreate(grant.Identity, UriKind.Absolute, out var share) || !IsDropboxDownloadAddress(share))
                throw new InvalidDataException("The saved Dropbox share is invalid.");
            string bearer = await CloudShareToken(account, token) ?? throw new IOException("Enter the authorized access token for this Dropbox file.");
            string password = SavedAccount.ReadProtectedValue(grant.DropboxProtectedPassword);
            var address = new Uri(DropboxContent, "sharing/get_shared_link_file");
            async Task<HttpResponseMessage> Open(string linkPassword)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, address);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                var arguments = DropboxShareArguments(share, grant.DropboxPath, linkPassword);
                string argument = new JavaScriptSerializer().Serialize(arguments);
                var header = new StringBuilder(argument.Length);
                foreach (char character in argument)
                {
                    if (character < 127) header.Append(character);
                    else header.Append(@"\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                }
                request.Headers.TryAddWithoutValidation("Dropbox-API-Arg", header.ToString());
                range(request, address);
                return await SendForHeaders(request, token);
            }

            var response = await Open(password);
            string updatedPassword = null;
            if (response.StatusCode == HttpStatusCode.Conflict && RequestDropboxPassword != null && !string.IsNullOrEmpty(password))
            {
                bool accessDenied;
                try { accessDenied = await DropboxShareAccessDenied(response, token); }
                catch { response.Dispose(); throw; }
                if (accessDenied)
                {
                    response.Dispose();
                    updatedPassword = await RequestDropboxPassword(file.Name, token);
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(updatedPassword)) throw new DropboxShareAccessException();
                    response = await Open(updatedPassword);
                }
            }
            if (response.IsSuccessStatusCode)
            {
                if (!MatchesDropboxRevision(response, grant))
                {
                    using (response) throw new IOException("Dropbox returned a different file or revision. Add the current file again to download it.");
                }
                if (IsUnexpectedHtml(response, file))
                {
                    using (response) throw new IOException("The cloud service returned a page instead of the file.");
                }
                if (updatedPassword != null)
                    file.CloudShareFile = grant with { DropboxProtectedPassword = SavedAccount.ProtectValue(updatedPassword) };
            }
            return response;
        }
        finally { gate.Release(); }
    }
}
