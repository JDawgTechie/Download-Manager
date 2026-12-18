using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri SwissTransferV2Origin = new("https://swisstransfer.infomaniak.com/");

    private static bool IsSwissTransferV2Id(string id) => id is { Length: > 0 and <= 128 } &&
        id.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_' or '-');

    private static (string LinkId, string FileId) SwissTransferV2Identity(Uri source)
    {
        if (source == null || !IsWeb(source) || !source.IsDefaultPort || source.UserInfo.Length != 0 ||
            source.Host is not (SwissTransfer or "www.swisstransfer.com" or "swisstransfer.infomaniak.com"))
            return default;
        string[] segments = source.AbsolutePath.Trim('/').Split('/');
        if (segments.Length == 2 && segments[0] == "dl" && IsSwissTransferV2Id(segments[1]))
            return (segments[1], null);
        if (source.Host == SwissTransferV2Origin.Host && segments.Length == 6 &&
            segments[0] == "api" && segments[1] == "1" && segments[2] == "links" && segments[4] == "files" &&
            IsSwissTransferV2Id(segments[3]) && IsSwissTransferV2Id(segments[5]))
            return (segments[3], segments[5]);
        return default;
    }

    private static Uri SwissTransferV2FileAddress(string linkId, string fileId) =>
        new(SwissTransferV2Origin, "api/1/links/" + linkId + "/files/" + fileId);

    private async Task<Package> ReadSwissTransferV2(string linkId, string selectedFileId, string destination,
        CancellationToken token, bool allowPrompt)
    {
        var address = new Uri(SwissTransferV2Origin, "api/1/links/" + linkId + "?with=transfer");
        string protectedPassword = null;
        Dictionary<string, object> link;
        try { link = await ReadSwissTransferV2Api(address, null, token); }
        catch (SwissTransferPasswordRequired) when (allowPrompt && RequestSwissTransferPassword != null)
        {
            string password = await RequestSwissTransferPassword(SwissTransfer, token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(password)) throw new InvalidDataException("SwissTransfer password entry was canceled.");
            link = await ReadSwissTransferV2Api(address, password, token);
            protectedPassword = SavedAccount.ProtectValue(password);
        }

        var transfer = Map(link, "transfer");
        string transferId = Get(transfer, "id");
        if (Get(link, "id") != linkId || !IsSwissTransferV2Id(transferId) ||
            !transfer.TryGetValue("files", out var files) || files is not IList entries)
            throw new InvalidDataException("SwissTransfer returned an invalid transfer listing.");

        string title = Get(transfer, "title")?.Trim();
        var package = new Package
        {
            Source = new Uri(SwissTransferV2Origin, "dl/" + linkId),
            Name = string.IsNullOrWhiteSpace(title) ? "SwissTransfer" : title,
            Destination = destination
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in entries.OfType<Dictionary<string, object>>())
        {
            string id = Get(row, "id");
            string filePath = Get(row, "path");
            if (!IsSwissTransferV2Id(id) || string.IsNullOrWhiteSpace(filePath) || filePath.EndsWith("/", StringComparison.Ordinal) ||
                selectedFileId != null && id != selectedFileId || !seen.Add(id))
                continue;
            string[] segments = filePath.TrimStart('/').Split('/');
            if (segments.Any(segment => string.IsNullOrWhiteSpace(segment) || segment is "." or ".." ||
                segment.Contains('\\') || segment.Any(char.IsControl)))
                continue;
            string name = segments[segments.Length - 1];
            package.Files.Add(new DownloadFile
            {
                Name = name, Category = FileNames.Category(name), Size = Number(row, "size"),
                RelativeFolder = segments.Length == 1 ? null : Path.Combine(segments.Take(segments.Length - 1).Select(FileNames.Safe).ToArray()),
                Url = SwissTransferV2FileAddress(linkId, id),
                SwissTransferFile = new SwissTransferDownload(linkId, transferId, id, protectedPassword, Modern: true)
            });
        }
        if (package.Files.Count == 0) throw new InvalidDataException("SwissTransfer did not list any downloadable files for this link.");
        if (package.Files.Count == 1 && string.IsNullOrWhiteSpace(title)) package.Name = package.Files[0].Name;
        return package;
    }

    private async Task<Dictionary<string, object>> ReadSwissTransferV2Api(Uri address, string password, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (!string.IsNullOrEmpty(password))
        {
            if (password.Any(char.IsControl)) throw new InvalidDataException("The SwissTransfer password contains an unsupported character.");
            request.Headers.TryAddWithoutValidation("Transfer-Password", password);
        }
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429)
            throw new InvalidDataException("SwissTransfer reports that the download limit has been reached.");
        if (response.StatusCode == HttpStatusCode.Gone)
            throw new InvalidDataException("This SwissTransfer link has expired.");
        Dictionary<string, object> reply;
        try { reply = Parse(await ReadText(response.Content, token)); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException("SwissTransfer returned an invalid response.");
        }
        if (response.IsSuccessStatusCode && Get(reply, "result") == "success" && Map(reply, "data") is { } data)
            return data;
        string code = Get(Map(reply, "error"), "code") ?? Get(reply, "code");
        if (code == "access_denied" && string.IsNullOrEmpty(password)) throw new SwissTransferPasswordRequired();
        throw new InvalidDataException(code switch
        {
            "invalid_password" => "SwissTransfer rejected the transfer password.",
            "transfer_cancelled" or "transfer_expired" or "object_not_found" => "This SwissTransfer link is unavailable or has expired.",
            "download_limit_reached" => "SwissTransfer reports that the download limit has been reached.",
            "transfer_scan_virus_pending" => "SwissTransfer is still scanning this transfer.",
            "transfer_virus_detected" => "SwissTransfer blocked this transfer after scanning it.",
            _ => "SwissTransfer did not grant access to this transfer."
        });
    }

    private static bool SwissTransferV2Storage(Uri address) =>
        address.Scheme == Uri.UriSchemeHttps && address.IsDefaultPort && address.UserInfo.Length == 0 &&
        (IsHost(address, "infomaniak.cloud") || IsHost(address, "infomaniak.com") || IsHost(address, SwissTransfer));

    private async Task<HttpResponseMessage> OpenSwissTransferV2File(SwissTransferDownload file,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        if (!IsSwissTransferV2Id(file.LinkId) || !IsSwissTransferV2Id(file.ContainerId) || !IsSwissTransferV2Id(file.FileId))
            throw new InvalidDataException("The saved SwissTransfer file ID is invalid.");
        var reply = await ReadSwissTransferV2Api(SwissTransferV2FileAddress(file.LinkId, file.FileId),
            SavedAccount.ReadProtectedValue(file.ProtectedPassword), token);
        if (!Uri.TryCreate(Get(reply, "url"), UriKind.Absolute, out var address) || !SwissTransferV2Storage(address))
            throw new InvalidDataException("SwissTransfer returned an invalid download address.");
        return await OpenSwissTransferPayload(address, SwissTransferV2Storage, setRange, token);
    }
}
