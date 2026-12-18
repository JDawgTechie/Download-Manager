using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string BbUpload = "bbupload.to";
    private static readonly Uri BbUploadApi = new("https://download.bbupload.to/");
    private static readonly Regex BbUploadParameter = new(
        @"(?:\?|&)v=(?<id>[A-Z0-9]{8})(?:&|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BbUploadLegacyId = new(
        @"\Abbupload\.(?:to|cc|com)://(?<id>[A-Z0-9]{8})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string BbUploadId(Uri uri) =>
        uri is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0, Host: "download.bbupload.to" or
            "download.bbupload.cc" or "download.bbupload.com" } && IsWeb(uri) &&
        uri.AbsolutePath.Equals("/download", StringComparison.OrdinalIgnoreCase)
            ? BbUploadParameter.Match(uri.Query).Groups["id"].Value : "";

    private static bool IsBbUploadDelivery(Uri uri) =>
        uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        (IsHost(uri, BbUpload) || IsHost(uri, "bbupload.cc") || IsHost(uri, "bbupload.com"));

    private sealed record BbUploadFile(string Name, long Size, Uri Delivery);

    private async Task<BbUploadFile> ReadBbUpload(string id, CancellationToken token)
    {
        var endpoint = new Uri(BbUploadApi, "ajax.php?action=getdownload&data=" + id);
        using var response = await GetFollowing(endpoint, token, (request, address) =>
        {
            if (!IsBbUploadDelivery(address) || address.Host != BbUploadApi.Host)
                throw new InvalidDataException("The BBupload metadata redirected outside its API.");
            request.Headers.Accept.ParseAdd("application/json");
        });
        if (!response.IsSuccessStatusCode) return null;
        string body = await ReadText(response.Content, token);
        if (!body.TrimStart().StartsWith("{", StringComparison.Ordinal)) return null;
        var data = Map(ReadProviderJsonObject(body), "data");
        string name = Get(data, "FileName");
        if (string.IsNullOrWhiteSpace(name) || Number(data, "filesize") is not long size || size < 0 ||
            !Uri.TryCreate(BbUploadApi, Get(data, "downloadUrl"), out var uri) || !IsBbUploadDelivery(uri)) return null;
        return new BbUploadFile(FileNames.Safe(name), size, uri);
    }

    private async Task<Package> DiscoverBbUpload(Uri source, string destination, CancellationToken token)
    {
        string id = BbUploadId(source);
        if (id.Length == 0 || await ReadBbUpload(id, token) is not { } metadata) return null;
        var stable = new Uri(BbUploadApi, "download?v=" + id);
        var package = new Package { Name = metadata.Name, Source = source, Destination = destination };
        AddDirect(package, stable, metadata.Name, metadata.Size);
        return package;
    }

    private async Task<HttpResponseMessage> OpenBbUpload(DownloadFile file, string id, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var metadata = await ReadBbUpload(id, token);
        if (metadata == null || file.Size is long size && size != metadata.Size)
            throw new IOException("BBupload did not return the same file for this share.");
        var response = await GetFollowing(metadata.Delivery, token, (request, address) =>
        {
            if (!IsBbUploadDelivery(address)) throw new InvalidDataException("The file redirected outside BBupload.");
            range(request, address);
        });
        if (response.IsSuccessStatusCode && !HasAnonymousAttachment(response) && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("BBupload returned a page instead of a file.");
        }
        return RequireSavedDeliverySize(response, file, "BBupload");
    }

    private async Task<DownloadFile> ResolveQueuedBbUpload(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.Size == null || file.HasEstimatedSize) return null;
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        var originals = ReadQueuedStreamPages(file, source, address => BbUploadId(address).Length > 0)
            .GroupBy(BbUploadId, StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        var share = BbUploadId(file.Url).Length > 0 ? file.Url : BbUploadId(source).Length > 0 ? source :
            originals.Length == 1 ? originals[0].First() : null;
        if (share == null && BbUploadLegacyId.Match(Get(properties, "LINKDUPEID") ?? Get(descriptor, "LINKDUPEID") ?? "") is { Success: true } savedId)
            share = new Uri(BbUploadApi, "download?v=" + savedId.Groups["id"].Value);
        string checksum = QueuedChecksum(file, properties);
        try
        {
            if (share != null)
            {
                var package = await DiscoverBbUpload(share, destination, token);
                var recovered = package?.Files.SingleOrDefault();
                if (MatchesQueuedMetadata(file, recovered, null) &&
                    string.Equals(file.Name, recovered.Name, StringComparison.OrdinalIgnoreCase))
                {
                    recovered.Checksum = checksum;
                    recovered.RelativeFolder = file.RelativeFolder;
                    return recovered;
                }
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException)
        { }
        foreach (var address in new[] { file.Url, DirectHttpAddress(Get(properties, "directurl")),
            DirectHttpAddress(Get(properties, "free_directlink")), DirectHttpAddress(Get(descriptor, "URL")) }.Distinct())
        {
            if (!IsBbUploadDelivery(address) || BbUploadId(address).Length != 0 ||
                address.AbsolutePath.Equals("/ajax.php", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var cached = await DiscoverHttpAttachment(share ?? address, address, destination, token, IsBbUploadDelivery,
                    getOnUnsupportedHead: true, allowInline: true);
                var candidate = cached?.Files.SingleOrDefault();
                if (!MatchesQueuedMetadata(file, candidate, null) ||
                    !string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)) continue;
                candidate.Checksum = checksum;
                candidate.RelativeFolder = file.RelativeFolder;
                return candidate;
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or InvalidDataException or HttpRequestException or TimeoutException)
            { }
        }
        return null;
    }
}
