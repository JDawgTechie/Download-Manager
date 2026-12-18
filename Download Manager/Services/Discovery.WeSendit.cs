using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string WeSendit = "wesendit.com";
    private static readonly Uri WeSenditHome = new("https://www.wesendit.com/");
    private static readonly Uri WeSenditApi = new("https://api-prod.wesendit.com/web2/api/files/transfers/");
    private static readonly Regex WeSenditShare = Route(@"/(?:dl/)?(?<transfer>[a-zA-Z0-9]{4,128})(?:/(?<recipient>[a-zA-Z0-9]{1,128}))?");
    private static readonly Regex WeSenditFileFragment = new(@"\A#file-(?<value>[0-9]{1,19})\z", RegexOptions.CultureInvariant);
    private static readonly SavedHttpPolicy WeSenditPolicy = new(Resume: true, Parallel: true, RequestIntervalMilliseconds: 0);

    private static (string Transfer, string Recipient) WeSenditSelection(Uri address)
    {
        if (!IsPostVideoAddress(address, WeSendit) && !IsPostVideoAddress(address, "w-si.link")) return default;
        var selection = WeSenditShare.Match(address.AbsolutePath);
        string transfer = selection.Groups["transfer"].Value;
        return transfer.Any(char.IsUpper) ? (transfer, selection.Groups["recipient"].Value) : default;
    }

    private async Task<Dictionary<string, object>> ReadWeSenditTransfer(string transfer, CancellationToken token)
    {
        var result = await PostKFileJson(WeSenditApi, "public/details", new Dictionary<string, object> { ["publicId"] = transfer },
            token, referrer: WeSenditHome, includeOrigin: true);
        return Get(result, "publicId") == transfer ? result : null;
    }

    private async Task<Package> DiscoverWeSendit(Uri source, string destination, CancellationToken token)
    {
        var (transfer, recipient) = WeSenditSelection(source);
        if (transfer == null) return null;
        var root = await ReadWeSenditTransfer(transfer, token);
        if (root == null || !root.TryGetValue("files", out var collection) || collection is not IList rows)
            return null;
        var page = new Uri(WeSenditHome, "dl/" + transfer + (recipient.Length == 0 ? "" : "/" + recipient));
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(Get(root, "name") ?? transfer) };
        string requested = FilePageValue(WeSenditFileFragment, source.Fragment);
        var seen = new HashSet<long>();
        foreach (var row in rows.OfType<Dictionary<string, object>>())
        {
            if (Number(row, "id") is not long id || id <= 0 || Number(row, "size") is not long size || size < 0 ||
                Get(row, "name") is not { Length: > 0 } name || !seen.Add(id)) continue;
            string identity = id.ToString(CultureInfo.InvariantCulture);
            if (requested.Length > 0 && identity != requested) continue;
            var address = new UriBuilder(page) { Fragment = "file-" + identity }.Uri;
            AddEGalleryFile(package, address, name, size);
            package.Files.Last().HttpPolicy = WeSenditPolicy;
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<HttpResponseMessage> OpenWeSenditFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (transfer, recipient) = WeSenditSelection(file.Url);
        string identity = FilePageValue(WeSenditFileFragment, file.Url.Fragment);
        if (transfer == null || !long.TryParse(identity, NumberStyles.None, CultureInfo.InvariantCulture, out long id))
            throw new IOException("The WeSendit file is missing its transfer identity.");
        var latest = await DiscoverWeSendit(file.Url, null, token);
        var candidate = latest?.Files.SingleOrDefault();
        if (candidate == null || candidate.Name != file.Name || candidate.Size != file.Size)
            throw new IOException("WeSendit did not return the matching transfer file.");

        using var originResponse = await GetFollowing(WeSenditHome, token, (_, target) =>
        {
            if (!IsTakefileOrigin(WeSenditHome, target)) throw new InvalidDataException("WeSendit redirected outside its transfer site.");
        });
        string viewer = originResponse.Headers.TryGetValues("CloudFront-Viewer-Address", out var values) ? values.FirstOrDefault() : null;
        int portSeparator = viewer?.LastIndexOf(':') ?? -1;
        if (portSeparator < 1 || !ushort.TryParse(viewer.Substring(portSeparator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
            !IPAddress.TryParse(viewer.Substring(0, portSeparator).Trim('[', ']'), out var address))
            throw new IOException("WeSendit did not return the network address required for this transfer.");
        var fields = new Dictionary<string, object>
        {
            ["publicId"] = transfer, ["fileId"] = id, ["isDownloadAll"] = false, ["downloaderIpAddress"] = address.ToString()
        };
        if (recipient.Length > 0) fields["recipient"] = recipient;
        var result = await PostKFileJson(WeSenditApi, "download", fields, token, referrer: WeSenditHome, includeOrigin: true);
        var delivery = ReadMediaLink(WeSenditHome, Get(result, "downloadUrl"));
        if (!IsPublishedFileDelivery(delivery)) throw new IOException("WeSendit did not authorize a download for this file.");
        return await OpenKFileDelivery(file, delivery, range, token, WeSenditHome);
    }

    private async Task<DownloadFile> ResolveQueuedWeSendit(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        var properties = ReadQueuedProperties(file);
        string transfer = Get(properties, "folder_id");
        string identity = Get(properties, "file_id");
        string recipient = Get(properties, "recipient_id") ?? "";
        if (transfer == null || !long.TryParse(identity, NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
            return null;
        var page = new Uri(WeSenditHome, "dl/" + Uri.EscapeDataString(transfer) +
            (recipient.Length == 0 ? "" : "/" + Uri.EscapeDataString(recipient)));
        var selected = WeSenditSelection(page);
        if (selected.Transfer != transfer || selected.Recipient != recipient) return null;
        if (WeSenditSelection(source).Transfer is { } sourceTransfer && sourceTransfer != transfer) return null;
        try
        {
            var address = new UriBuilder(page) { Fragment = "file-" + id.ToString(CultureInfo.InvariantCulture) }.Uri;
            var package = await DiscoverWeSendit(address, destination, token);
            var candidate = package?.Files.SingleOrDefault();
            return candidate != null && candidate.Name == file.Name &&
                MatchesQueuedMetadata(file, candidate, QueuedChecksum(file, properties)) ? candidate : null;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }
}
