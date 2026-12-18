using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string GoogleDrive = "drive.google.com";
    private static readonly Regex GoogleDriveFilePath = new(
        @"\A/file/(?:u/[0-9]+/)?d/([A-Za-z0-9_-]+)(?:/(?:view|preview|edit))?/?\z", RegexOptions.CultureInvariant);

    private static bool GoogleDriveToken(string token) => token is { Length: > 0 and <= 300 } &&
        token.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '-' or '_');

    private static Uri GoogleDriveDownloadAddress(Uri source)
    {
        if (source == null || !IsWeb(source) || !source.IsDefaultPort || source.UserInfo.Length != 0 ||
            source.Host is not (GoogleDrive or "docs.google.com" or "drive.usercontent.google.com"))
            return null;
        string path = source.AbsolutePath.TrimEnd('/');
        var query = HttpUtility.ParseQueryString(source.Query);
        if (query["confirm"] != null || query["uuid"] != null) return null;

        string id;
        if (source.Host == GoogleDrive && path.StartsWith("/file/", StringComparison.Ordinal))
        {
            var match = GoogleDriveFilePath.Match(source.AbsolutePath);
            if (!match.Success) return null;
            id = match.Groups[1].Value;
        }
        else if (source.Host == GoogleDrive && (path is "/uc" or "/open") ||
            source.Host == "docs.google.com" && path == "/uc" ||
            source.Host == "drive.usercontent.google.com" && path == "/download")
        {
            id = query["id"];
        }
        else return null;

        string resourceKey = query["resourcekey"];
        if (!GoogleDriveToken(id) || resourceKey != null && !GoogleDriveToken(resourceKey)) return null;
        return GoogleDriveDownloadAddress(id, resourceKey);
    }

    private static Uri GoogleDriveDownloadAddress(string id, string resourceKey)
    {
        string address = "https://drive.usercontent.google.com/download?export=download&id=" + id;
        if (resourceKey != null) address += "&resourcekey=" + resourceKey;
        return new Uri(address);
    }

    private static bool IsGoogleDriveFileServer(Uri address) =>
        address.Scheme == Uri.UriSchemeHttps && address.IsDefaultPort && address.UserInfo.Length == 0 &&
        (address.Host is GoogleDrive or "drive.usercontent.google.com" || IsHost(address, "googleusercontent.com"));

    private async Task<Package> DiscoverGoogleDriveFile(Uri source, string destination, CancellationToken token)
    {
        var address = GoogleDriveDownloadAddress(source);
        return address == null ? null : await DiscoverHttpAttachment(source, address, destination, token,
            IsGoogleDriveFileServer, preferGet: true);
    }

    private async Task<DownloadFile> ResolveQueuedGoogleDriveFile(DownloadFile file, string destination, Uri packageSource,
        SavedAccount account, CancellationToken token)
    {
        if (file.RequiresAccount && account == null || account != null && (!account.Enabled || account.Provider != GoogleDrive) ||
            file.FileAccount?.Matches(account) == false || file.CloudShareFile?.AccountName is { } accountName &&
            !string.Equals(account?.Name, accountName, StringComparison.OrdinalIgnoreCase))
            return null;
        var properties = ReadQueuedProperties(file);
        if (properties?.TryGetValue("CAN_DOWNLOAD", out var allowed) == true && allowed is false) return null;
        if (properties?.ContainsKey("GOOGLE_DOCUMENT_FILE_EXTENSION") == true ||
            properties?.TryGetValue("IS_GOOGLE_DOCUMENT", out var document) == true && document is true ||
            GoogleWorkspaceExport(file.Url) != null)
            return await ResolveQueuedGoogleWorkspaceFile(file, packageSource, destination, properties, account, token);

        var knownAddresses = ReadQueuedStreamPages(file, packageSource, candidate => GoogleDriveDownloadAddress(candidate) != null)
            .Append(DirectHttpAddress(Get(properties, "mainlink")))
            .Select(GoogleDriveDownloadAddress).Where(candidate => candidate != null).Distinct().ToArray();
        string targetId = Get(properties, "real_file_id");
        var address = GoogleDriveDownloadAddress(file.Url) ?? knownAddresses.FirstOrDefault(candidate =>
            GoogleDriveToken(targetId) && HttpUtility.ParseQueryString(candidate.Query)["id"] == targetId);
        if (address == null && !GoogleDriveToken(targetId))
        {
            var ids = knownAddresses.GroupBy(candidate => HttpUtility.ParseQueryString(candidate.Query)["id"],
                StringComparer.Ordinal).Take(2).ToArray();
            if (ids.Length == 1) address = ids[0].First();
        }
        if (address == null && GoogleDriveToken(targetId) && file.Size is > 0 && !file.HasEstimatedSize)
            address = GoogleDriveDownloadAddress(targetId, null);
        if (address == null) return null;
        var fileQuery = HttpUtility.ParseQueryString(address.Query);
        if (!string.IsNullOrEmpty(targetId) && targetId != fileQuery["id"])
        {
            if (!GoogleDriveToken(targetId) || !file.Size.HasValue || file.HasEstimatedSize)
                return null;
            address = GoogleDriveDownloadAddress(targetId, null);
            fileQuery = HttpUtility.ParseQueryString(address.Query);
        }
        if (fileQuery["resourcekey"] == null)
        {
            var keyed = knownAddresses.Select(candidate => HttpUtility.ParseQueryString(candidate.Query))
                .Where(query => query["id"] == fileQuery["id"] && query["resourcekey"] != null)
                .Select(query => query["resourcekey"]).Distinct(StringComparer.Ordinal).Take(2).ToArray();
            if (keyed.Length > 1) return null;
            string key = keyed.SingleOrDefault();
            if (key == null && GoogleDriveToken(targetId) && targetId == fileQuery["id"])
                key = Get(properties, "targetResourceKey");
            if (GoogleDriveToken(key)) address = GoogleDriveDownloadAddress(fileQuery["id"], key);
        }

        string checksum = QueuedChecksum(file, properties);
        if (account != null)
        {
            var signedIn = await DiscoverGoogleDriveAccount(address, destination, account, token, checksum);
            var signedFile = signedIn?.Files.SingleOrDefault();
            if (signedFile == null || signedFile.CloudShareFile?.ExportMediaType != null) return null;
            signedFile.RelativeFolder = file.RelativeFolder ?? signedFile.RelativeFolder;
            return RestoreIdentifiedQueuedFile(file, signedFile, checksum);
        }
        var package = await DiscoverGoogleDriveFile(address, destination, token);
        if (package == null && GoogleDriveFolderIdentity(packageSource).Id != null)
        {
            var query = HttpUtility.ParseQueryString(address.Query);
            if (query["resourcekey"] != null) return null;
            var folder = await DiscoverGoogleDriveFolder(packageSource, destination, token);
            var addresses = folder?.Files.Where(entry => GoogleDriveDownloadAddress(entry.Url) == entry.Url &&
                    HttpUtility.ParseQueryString(entry.Url.Query)["id"] == query["id"])
                .Select(entry => entry.Url).Distinct().Take(2).ToArray();
            if (addresses?.Length != 1 || addresses[0] == address) return null;
            package = await DiscoverGoogleDriveFile(addresses[0], destination, token);
        }
        var candidate = package?.Files.SingleOrDefault();
        if (candidate != null) candidate.RelativeFolder = file.RelativeFolder ?? candidate.RelativeFolder;
        return RestoreIdentifiedQueuedFile(file, candidate, checksum);
    }

    private async Task<HttpResponseMessage> OpenGoogleDriveFile(Uri address, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, uri) =>
        {
            if (!IsGoogleDriveFileServer(uri)) throw new InvalidDataException("Google Drive redirected outside its download service.");
            setRange(request, uri);
        });
        if (response.IsSuccessStatusCode)
        {
            var headers = response.Content.Headers;
            bool attachment = string.Equals(headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase);
            bool binaryRange = response.StatusCode == HttpStatusCode.PartialContent && headers.ContentRange != null &&
                headers.ContentType?.MediaType is not ("text/html" or "application/xhtml+xml");
            if (!attachment && !binaryRange)
            {
                using (response) throw new InvalidDataException("Google Drive returned a page instead of the shared file.");
            }
        }
        return response;
    }
}
