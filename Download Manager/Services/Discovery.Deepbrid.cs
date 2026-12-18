using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Deepbrid = "deepbrid.com";
    private static readonly Uri DeepbridApi = new("https://www.deepbrid.com/api/v1/");
    private static readonly Regex DeepbridDirect = new(@"\A/(?:d|dl)/[^/]+(?:/[^/]+)*\z", RegexOptions.CultureInvariant);
    private static readonly Regex DeepbridTorrentId = new(@"\A[0-9]{1,18}\z", RegexOptions.CultureInvariant);
    private static readonly Regex DeepbridTorrentFileId = new(@"\A[a-zA-Z0-9]{1,128}\z", RegexOptions.CultureInvariant);
    private sealed class DeepbridPasswordRequired() : IOException("Deepbrid requires the correct file password.");

    private static bool IsDeepbridDelivery(Uri address) => address is { Scheme: "https" } &&
        IsDebridPublicLink(address) && IsHost(address, Deepbrid) && DeepbridDirect.IsMatch(address.AbsolutePath);

    private static (string Torrent, string File) DeepbridTorrentFile(Uri address)
    {
        if (!IsPostVideoAddress(address, Deepbrid) || address.AbsolutePath != "/mytorrents") return default;
        var fields = HttpUtility.ParseQueryString(address.Query);
        string torrent = fields["torrent"];
        string file = fields["file"];
        return torrent != null && file != null && DeepbridTorrentId.IsMatch(torrent) && DeepbridTorrentFileId.IsMatch(file)
            ? (torrent, file) : default;
    }

    private async Task<Dictionary<string, object>> ReadDeepbrid(SavedAccount account, string path,
        Dictionary<string, string> fields, CancellationToken token)
    {
        string key = account.Secret()?.Trim() ?? "";
        if (key.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) key = key.Substring(7).Trim();
        if (!ValidPortalToken(key)) throw new IOException("Enter the API key from Deepbrid's Devices & API page.");
        var address = new Uri(DeepbridApi, path);
        using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.Accept.ParseAdd("application/json");
        if (fields != null) request.Content = new FormUrlEncodedContent(fields);
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("Deepbrid is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) throw new IOException($"Deepbrid returned HTTP {(int)response.StatusCode}.");
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<string> RequestDeepbrid(SavedAccount account, Uri source, CancellationToken token, string password = null)
    {
        var fields = source == null ? null : new Dictionary<string, string> { ["link"] = source.AbsoluteUri };
        if (fields != null && !string.IsNullOrEmpty(password)) fields["pass"] = password;
        var result = await ReadDeepbrid(account, fields == null ? "user" : "generate/link", fields, token);
        if (result == null || Get(result, "error") is { } error && error != "0")
        {
            if (fields != null && (Get(result, "message") ?? "").IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new DeepbridPasswordRequired();
            throw new IOException("Deepbrid did not authorize the request.");
        }
        if (fields == null && Get(result, "error") == null && !ArdFlag(result, "success") &&
            string.IsNullOrWhiteSpace(Get(result, "username")))
            throw new IOException("Deepbrid did not confirm the saved API key.");
        return fields == null ? "" : Get(result, "link");
    }

    private static bool IsDeepbridTransfer(Uri address, Uri source) =>
        IsDeepbridDelivery(address) || address is { Scheme: "https" } &&
        DeepbridTorrentFile(address) is { Torrent: not null } match && match == DeepbridTorrentFile(source);

    private static Uri DeepbridTorrentSource(Uri address)
    {
        var (torrent, file) = DeepbridTorrentFile(address);
        return torrent == null ? address : new Uri($"https://www.deepbrid.com/mytorrents?torrent={torrent}&file={file}");
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateDeepbrid(
        SavedAccount account, Uri source, string password, bool allowPrompt, CancellationToken token)
    {
        var identity = DeepbridTorrentFile(source);
        if (identity.Torrent != null)
        {
            var info = await ReadDeepbrid(account, "torrents/info?id=" + identity.Torrent, null, token);
            if (Get(info, "error") != "0" || Get(info, "id") != identity.Torrent || Get(info, "status") != "downloaded")
                throw new IOException("The Deepbrid cloud torrent is unavailable or has not finished downloading.");
            var addresses = (info.TryGetValue("links", out var entries) ? entries as object[] : null) ?? Array.Empty<object>();
            var matches = addresses.OfType<string>().Select(DirectHttpAddress)
                .Where(address => address is { Scheme: "https" } && DeepbridTorrentFile(address) == identity)
                .Distinct().Take(2).ToArray();
            if (matches.Length != 1) throw new IOException("Deepbrid did not return the selected cloud torrent file.");
            return (matches[0], GeneratedDownloadPolicy(Deepbrid), null);
        }
        if (!IsDebridPublicLink(source)) throw new IOException("Enter a file host link Deepbrid supports.");
        string link;
        try { link = await RequestDeepbrid(account, source, token, password); }
        catch (DeepbridPasswordRequired) when (allowPrompt && RequestAllsyncPassword != null && !token.IsCancellationRequested)
        {
            password = await RequestAllsyncPassword("Deepbrid", token);
            if (string.IsNullOrEmpty(password)) throw;
            link = await RequestDeepbrid(account, source, token, password);
        }
        if (!Uri.TryCreate(link, UriKind.Absolute, out var delivery) || !IsDeepbridDelivery(delivery))
            throw new IOException("Deepbrid did not return a downloadable link.");
        return (delivery, GeneratedDownloadPolicy(Deepbrid), password);
    }

    private async Task<DownloadFile> ResolveQueuedDeepbrid(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Deepbrid } || saved.Size is not > 0 || saved.HasEstimatedSize ||
            saved.FileAccount?.Matches(account) == false || saved.GeneratedLinkAccountName is { } name &&
            !string.Equals(name, account.Name, StringComparison.OrdinalIgnoreCase))
            return null;

        var properties = ReadQueuedProperties(saved);
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        bool IsOriginal(Uri address) => DeepbridTorrentFile(address).Torrent != null ||
            IsDebridPublicLink(address) && !IsHost(address, Deepbrid);
        var explicitSource = IsOriginal(saved.Url) ? DeepbridTorrentSource(saved.Url) : null;
        var knownSources = new[] { "mainlink", "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER" }
            .SelectMany(key => new[] { Get(properties, key), Get(descriptor, key) })
            .Select(DirectHttpAddress).Prepend(source).Where(IsOriginal).Select(DeepbridTorrentSource)
            .Distinct().Take(2).ToArray();
        var original = explicitSource ?? (knownSources.Length == 1 ? knownSources[0] : null);
        var cached = DirectHttpAddress(SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery));
        if (!IsDeepbridTransfer(cached, original))
            cached = DirectHttpAddress(Get(properties, "deepbrid.comdirectlink") ?? Get(descriptor, "deepbrid.comdirectlink"));
        if (cached == null && IsDeepbridDelivery(saved.Url)) cached = saved.Url;
        if (original == null && IsDeepbridDelivery(cached))
            original = await FindDeepbridDownloadSource(account, saved, cached, token);
        if (original == null) return null;
        bool Allowed(Uri address) => IsDeepbridTransfer(address, original);
        string password = SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedPassword);
        if (string.IsNullOrEmpty(password)) password = Get(properties, "pass");
        var package = Allowed(cached) ? await DiscoverHttpAttachment(original, cached, destination, token, Allowed,
            getOnUnsupportedHead: true, allowInline: true) : null;
        if (package == null)
        {
            (cached, _, password) = await GenerateDeepbrid(account, original, password, false, token);
            package = await DiscoverHttpAttachment(original, cached, destination, token, Allowed,
                getOnUnsupportedHead: true, allowInline: true);
        }
        var file = package?.Files.SingleOrDefault();
        if (file?.Size != saved.Size || !string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        file.Url = original;
        file.GeneratedLinkAccountName = account.Name;
        file.GeneratedLinkProvider = Deepbrid;
        file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(cached.AbsoluteUri);
        if (!string.IsNullOrEmpty(password)) file.GeneratedLinkProtectedPassword = SavedAccount.ProtectValue(password);
        BindFileToAccount(file, account);
        file.RelativeFolder = saved.RelativeFolder;
        file.HttpPolicy = GeneratedDownloadPolicy(Deepbrid);
        return RestoreIdentifiedQueuedFile(saved, file, ReadQueuedChecksum(saved));
    }

    private async Task<Uri> FindDeepbridDownloadSource(SavedAccount account, DownloadFile saved, Uri delivery,
        CancellationToken token)
    {
        const int pageSize = 500;
        Uri original = null;
        long offset = 0;
        long? total = null;
        do
        {
            var result = await ReadDeepbrid(account, $"downloads?limit={pageSize}&offset={offset}", null, token);
            if (result == null || !ArdFlag(result, "success") || !result.TryGetValue("data", out var data) ||
                data is not object[] rows || rows.Length > pageSize ||
                Number(result, "offset") is long returnedOffset && returnedOffset != offset) return null;
            if (rows.Length == 0) break;
            total ??= Number(result, "count");
            foreach (var row in rows.OfType<Dictionary<string, object>>())
            {
                if (DirectHttpAddress(Get(row, "download")) != delivery ||
                    !string.Equals(Get(row, "filename"), saved.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var source = DirectHttpAddress(Get(row, "original"));
                if (!IsDebridPublicLink(source) || IsHost(source, Deepbrid)) continue;
                if (original != null && original != source) return null;
                original = source;
            }
            offset += rows.Length;
        } while (offset < total);
        return original;
    }

    private async Task<Package> DiscoverDeepbridDirect(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Deepbrid)) return null;
        bool legacy = source.AbsolutePath == "/dl" &&
            Regex.IsMatch(HttpUtility.ParseQueryString(source.Query)["f"] ?? "", @"\A[a-fA-F0-9]{32}\z");
        if (!legacy && !DeepbridDirect.IsMatch(source.AbsolutePath)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var direct = legacy ? null : await DiscoverHttpAttachment(source, address, destination, token, IsDeepbridDelivery,
            getOnUnsupportedHead: true, allowInline: true);
        if (direct != null || RequestBrowserLink == null) return direct;
        var (selected, _) = await RequestBrowserLink(address, token);
        return IsDeepbridDelivery(selected) ? await DiscoverHttpAttachment(source, selected, destination, token,
            IsDeepbridDelivery, getOnUnsupportedHead: true, allowInline: true) : null;
    }
}
