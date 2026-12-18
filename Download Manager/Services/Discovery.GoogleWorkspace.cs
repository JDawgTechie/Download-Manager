using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private sealed record WorkspaceExport(Uri Address, string Id, string Kind, string Format, string MediaType, bool Explicit);

    private static readonly Regex GoogleWorkspacePath = new(
        @"\A/(?<kind>document|spreadsheets|presentation|drawings)/(?:u/[0-9]+/)?d/(?<id>[A-Za-z0-9_-]+)(?:/(?:edit|preview|view)|(?<export>/export)(?:/(?<format>[a-z0-9]+))?)?/?\z",
        RegexOptions.CultureInvariant);

    private static WorkspaceExport GoogleWorkspaceExport(Uri source, string savedFormat = null)
    {
        if (source == null || !IsWeb(source) || source.Host != "docs.google.com" || !source.IsDefaultPort ||
            source.UserInfo.Length != 0)
            return null;
        var path = GoogleWorkspacePath.Match(source.AbsolutePath);
        if (!path.Success) return null;

        var query = HttpUtility.ParseQueryString(source.Query);
        string kind = path.Groups["kind"].Value;
        string id = path.Groups["id"].Value;
        string key = query["resourcekey"];
        if (!GoogleDriveToken(id) || key != null && !GoogleDriveToken(key)) return null;

        bool explicitExport = path.Groups["export"].Success;
        string pathFormat = path.Groups["format"].Value;
        string queryFormat = query["format"];
        if (explicitExport && pathFormat.Length != 0 && queryFormat != null && queryFormat != pathFormat) return null;
        string format = explicitExport ? (pathFormat.Length != 0 ? pathFormat : queryFormat) : savedFormat ?? (kind switch
        {
            "document" => "docx",
            "spreadsheets" => "xlsx",
            "presentation" => "pptx",
            _ => "pdf"
        });
        if (format == null || savedFormat != null && format != savedFormat) return null;

        string mediaType = (kind, format) switch
        {
            ("document", "docx") => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ("spreadsheets", "xlsx") => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ("presentation", "pptx") => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ("document", "odt") => "application/vnd.oasis.opendocument.text",
            ("spreadsheets", "ods") => "application/vnd.oasis.opendocument.spreadsheet",
            ("presentation", "odp") => "application/vnd.oasis.opendocument.presentation",
            ("document", "rtf") => "application/rtf",
            ("document", "epub") => "application/epub+zip",
            ("document", "md") => "text/markdown",
            ("document" or "presentation", "txt") => "text/plain",
            ("document", "html") => "text/html",
            ("document" or "spreadsheets", "zip") => "application/zip",
            ("spreadsheets", "csv") => "text/csv",
            ("spreadsheets", "tsv") => "text/tab-separated-values",
            ("drawings", "png") => "image/png",
            ("drawings", "jpg" or "jpeg") => "image/jpeg",
            ("drawings", "svg") => "image/svg+xml",
            (_, "pdf") => "application/pdf",
            _ => null
        };
        if (mediaType == null) return null;

        if (explicitExport)
        {
            var address = new UriBuilder(source) { Scheme = Uri.UriSchemeHttps, Port = -1, Fragment = "" }.Uri;
            return new WorkspaceExport(address, id, kind, format, mediaType, true);
        }
        var target = new UriBuilder(Uri.UriSchemeHttps, "docs.google.com") { Path = $"/{kind}/d/{id}/export" };
        if (kind is "presentation" or "drawings") target.Path += "/" + format;
        else target.Query = "format=" + format;
        if (key != null)
            target.Query = string.Join("&", new[] { target.Query.TrimStart('?'), "resourcekey=" + key }.Where(part => part.Length > 0));
        return new WorkspaceExport(target.Uri, id, kind, format, mediaType, false);
    }

    private async Task<Package> DiscoverGoogleWorkspaceFile(Uri source, WorkspaceExport export, string destination,
        CancellationToken token)
    {
        using var response = await OpenGoogleWorkspaceFile(export, null, token);
        response.EnsureSuccessStatusCode();
        var headers = response.Content.Headers;
        string name = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"');
        var package = new Package { Source = source, Destination = destination };
        AddDirect(package, export.Address, GoogleWorkspaceFileName(name, export), headers.ContentLength);
        package.Files[0].HasEstimatedSize = true;
        return package;
    }

    private static string GoogleWorkspaceFileName(string title, WorkspaceExport export)
    {
        string name = string.IsNullOrWhiteSpace(title) ? (export.Kind switch
        {
            "document" => "Google Docs",
            "spreadsheets" => "Google Sheets",
            "presentation" => "Google Slides",
            _ => "Google Drawings"
        }) : title;
        if ((export.Format is "jpg" or "jpeg") && FileNames.Extension(name).ToLowerInvariant() is (".jpg" or ".jpeg"))
            return name;
        string extension = "." + export.Format;
        return name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? name : name + extension;
    }

    private async Task<HttpResponseMessage> OpenGoogleWorkspaceFile(WorkspaceExport export,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var response = await GetFollowing(export.Address, token, (request, uri) =>
        {
            if (uri.Host == "accounts.google.com")
                throw new InvalidDataException("This Google Workspace file requires sign-in.");
            if (!IsGoogleDriveFileServer(uri) && !(uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
                uri.UserInfo.Length == 0 && uri.Host == "docs.google.com"))
                throw new InvalidDataException("Google Workspace redirected outside its download service.");
            setRange?.Invoke(request, uri);
        });
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            using (response) throw new InvalidDataException("Google Workspace did not allow this file to be downloaded.");
        }
        if (response.IsSuccessStatusCode)
        {
            var headers = response.Content.Headers;
            bool attachment = string.Equals(headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase);
            if (!string.Equals(headers.ContentType?.MediaType, export.MediaType, StringComparison.OrdinalIgnoreCase) ||
                export.Format == "html" && !attachment)
            {
                using (response) throw new InvalidDataException("Google Workspace did not return the requested export format.");
            }
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedGoogleWorkspaceFile(DownloadFile file, Uri packageSource, string destination,
        Dictionary<string, object> properties, SavedAccount account, CancellationToken token)
    {
        string format = Get(properties, "GOOGLE_DOCUMENT_FILE_EXTENSION")?.TrimStart('.').ToLowerInvariant();
        var export = GoogleWorkspaceExport(file.Url, format);
        var driveFile = GoogleDriveDownloadAddress(file.Url);
        string originalId = export?.Id ?? (driveFile == null ? null : HttpUtility.ParseQueryString(driveFile.Query)["id"]);
        if (originalId == null) return null;
        string targetId = Get(properties, "real_file_id");
        if (string.IsNullOrEmpty(targetId)) targetId = originalId;
        bool shortcut = targetId != originalId;
        if (shortcut && (!GoogleDriveToken(targetId) || !file.Size.HasValue || file.HasEstimatedSize)) return null;

        if (shortcut || export == null || !export.Explicit)
        {
            Uri.TryCreate(Get(properties, "FORCED_FINAL_DOWNLOADURL"), UriKind.Absolute, out var savedAddress);
            var saved = new[] { GoogleWorkspaceExport(savedAddress, format), GoogleWorkspaceExport(packageSource, format) }
                .FirstOrDefault(choice => choice?.Id == targetId && (export == null || choice.Kind == export.Kind));
            if (saved != null) export = saved;
            else if (shortcut) return null;
        }
        if (export == null) return null;
        try
        {
            var package = account == null ? await DiscoverGoogleWorkspaceFile(file.Url, export, destination, token) :
                await DiscoverGoogleDriveAccount(export.Address, destination, account, token);
            var candidate = package?.Files.SingleOrDefault();
            if (candidate == null) return null;
            if (account != null)
            {
                using var response = await OpenCloudShareFile(candidate, account, (_, _) => { }, token);
                var headers = response.Content?.Headers;
                if (!response.IsSuccessStatusCode ||
                    !string.Equals(headers?.ContentType?.MediaType, export.MediaType, StringComparison.OrdinalIgnoreCase) ||
                    export.Format == "html" && !string.Equals(headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
                    return null;
                candidate.Size = headers.ContentLength;
                candidate.HasEstimatedSize = true;
                candidate.HttpPolicy = new SavedHttpPolicy(false, false, 0);
            }
            if (!MatchesQueuedMetadata(file, candidate, null)) return null;
            candidate.Checksum = QueuedChecksum(file, properties);
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or
            InvalidDataException or TimeoutException)
        {
            return null;
        }
    }
}
