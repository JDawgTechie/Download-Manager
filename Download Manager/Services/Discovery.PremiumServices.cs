using System.Collections;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Prembox = "prembox.com";
    private const string RpNet = "premium.rpnet.biz";
    private const string PremiumTo = "premium.to";
    private const string Proleech = "proleech.link";
    private static readonly Uri PremboxApi = new("https://prembox.com/uapi/");
    private static readonly Uri RpNetApi = new("https://premium.rpnet.biz/client_api.php");
    private static readonly Uri PremiumToApi = new("https://api.premium.to/api/");
    private static readonly Uri PremiumToStorage = new("https://storage.premium.to/api/2/");
    private static readonly Uri PremiumToTorrent = new("https://torrent.premium.to/api/2/");
    private static readonly Uri ProleechApi = new("https://proleech.link/dl/debrid/deb_api.php");
    private static readonly Regex PremiumToId = new(@"\A[A-Za-z0-9]+\z", RegexOptions.CultureInvariant);

    private static bool IsPremiumGenerator(string provider) => provider is Prembox or RpNet or PremiumTo or Proleech or Rapidb || IsRapidProvider(provider);

    private static Uri PremiumRequestUri(Uri address, IReadOnlyDictionary<string, string> fields)
    {
        var query = HttpUtility.ParseQueryString("");
        foreach (var field in fields) query[field.Key] = field.Value;
        return new UriBuilder(address) { Query = query.ToString() }.Uri;
    }

    private static string PremiumPassword(SavedAccount account)
    {
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(secret))
            throw new IOException($"Enter the {account.Provider} username and password or API key.");
        return secret;
    }

    private async Task<Dictionary<string, object>> ReadPremiumJson(Uri endpoint, CancellationToken token,
        IReadOnlyDictionary<string, string> fields = null, string key = null)
    {
        using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        if (fields != null) request.Content = new FormUrlEncodedContent(fields);
        if (key != null) request.Headers.TryAddWithoutValidation("API", key);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"{endpoint.Host} returned HTTP {(int)response.StatusCode}.");
        return ReadProviderJsonObject(await ReadText(response.Content, token)) ??
            throw new IOException($"{endpoint.Host} returned an invalid account or download response.");
    }

    private async Task<Dictionary<string, object>> PostPrembox(SavedAccount account, string path, Uri source,
        string direct, CancellationToken token)
    {
        var fields = new Dictionary<string, string> { ["login"] = account.Name, ["pass"] = PremiumPassword(account) };
        if (source != null) fields["url"] = source.AbsoluteUri;
        if (direct != null) fields["directDownload"] = direct;
        var result = await ReadPremiumJson(new Uri(PremboxApi, path), token, fields);
        if (!ArdFlag(result, "success")) throw new IOException("Prembox did not accept the account or download request.");
        return result;
    }

    private async Task<Dictionary<string, object>> ReadRpNet(SavedAccount account, string action,
        CancellationToken token, Uri source = null, long? queueId = null)
    {
        var fields = new Dictionary<string, string>
        {
            ["username"] = account.Name, ["password"] = PremiumPassword(account), ["action"] = action
        };
        if (source != null) fields["links"] = source.AbsoluteUri;
        if (queueId.HasValue)
        {
            fields["type"] = "queue";
            fields["ids[]"] = queueId.Value.ToString(CultureInfo.InvariantCulture);
        }
        return await ReadPremiumJson(PremiumRequestUri(RpNetApi, fields), token);
    }

    private async Task<Dictionary<string, object>> ReadProleech(SavedAccount account, Uri source, CancellationToken token)
    {
        var fields = new Dictionary<string, string>
        {
            ["apiusername"] = account.Name, ["apikey"] = PremiumPassword(account),
            [source == null ? "account" : "link"] = source?.AbsoluteUri ?? ""
        };
        var result = await ReadPremiumJson(PremiumRequestUri(ProleechApi, fields), token);
        if (Number(result, "error") != 0) throw new IOException("Proleech did not accept the saved API credentials or download request.");
        return result;
    }

    private async Task CheckPremiumGenerator(SavedAccount account, CancellationToken token)
    {
        if (IsRapidProvider(account.Provider))
        {
            await CheckRapidProvider(account, token);
            return;
        }
        switch (account.Provider)
        {
            case Prembox:
                await PostPrembox(account, "login", null, null, token);
                break;
            case RpNet:
                var details = Map(await ReadRpNet(account, "showAccountInformation", token), "accountInfo");
                if (string.IsNullOrWhiteSpace(Get(details, "currentServer")))
                    throw new IOException("RPNet did not accept the saved credentials.");
                account.EngineStatus = Number(details, "premiumExpiry") > 0 ? "Premium account" : "Subscription expired";
                return;
            case PremiumTo:
                var traffic = await ReadPremiumJson(new Uri(PremiumToApi, "traffic.php"), token, key: account.Name + PremiumPassword(account));
                if (Number(traffic, "traffic") == null && Number(traffic, "specialtraffic") == null)
                    throw new IOException("Premium.to did not accept the saved API credentials.");
                break;
            case Proleech:
                await ReadProleech(account, null, token);
                break;
            case Rapidb:
                await CheckRapidb(account, token);
                return;
        }
        account.EngineStatus = "Link generator available";
    }

    private static Dictionary<string, object> FirstPremiumResult(Dictionary<string, object> response, string field)
    {
        if (!response.TryGetValue(field, out var value)) return null;
        return value as Dictionary<string, object> ?? (value as IList)?.OfType<Dictionary<string, object>>().FirstOrDefault();
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GeneratePremiumService(SavedAccount account,
        Uri source, CancellationToken token)
    {
        if (account.Provider == Rapidb) return await GenerateRapidb(account, source, token);
        if (IsRapidProvider(account.Provider)) return await GenerateRapidProvider(account, source, token);
        string link;
        bool resume = true;
        int chunks = 1;
        int simultaneous = 0;
        if (account.Provider == Prembox)
        {
            var supported = await ReadPremiumJson(new Uri(PremboxApi, "supportedHosts"), token);
            var host = (supported.TryGetValue("data", out var data) ? data as IList : null)?.OfType<Dictionary<string, object>>()
                .FirstOrDefault(row => Get(row, "host") is { Length: > 0 } domain && IsHost(source, domain));
            bool server = Number(host, "serverOnly") == 1;
            resume = host == null || ArdFlag(host, "resumable");
            chunks = PremiumLimit(Number(host, "maxChunks"));
            simultaneous = PremiumLimit(Number(host, "maxDownloads"), 0);
            link = Get(await PostPrembox(account, "downloadLink", source, server ? "0" : "1", token), "downloadLink");
            for (int attempt = 0; server && !Uri.TryCreate(link, UriKind.Absolute, out _) && attempt < 15; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(20), token);
                link = Get(await PostPrembox(account, "serverFileStatus", source, null, token), "downloadLink");
            }
        }
        else if (account.Provider == RpNet)
        {
            var response = await ReadRpNet(account, "generate", token, source);
            var item = FirstPremiumResult(response, "downloads") ?? FirstPremiumResult(response, "links");
            link = Get(item, "generated");
            long? queue = Number(item, "id");
            for (int attempt = 0; string.IsNullOrWhiteSpace(link) && queue > 0 && attempt < 20; attempt++)
            {
                var state = await ReadRpNet(account, "downloadsInformation", token, queueId: queue);
                item = FirstPremiumResult(state, "downloads") ?? throw new IOException("RPNet no longer lists the queued download.");
                link = Get(item, "rpnet_link");
                if (!string.IsNullOrWhiteSpace(link)) break;
                if (attempt < 19) await Task.Delay(TimeSpan.FromSeconds(15), token);
            }
            chunks = PremiumLimit(Number(item, "max_connections"));
        }
        else
        {
            var response = await ReadProleech(account, source, token);
            link = Get(response, "link");
            chunks = PremiumLimit(Number(response, "max_chunks"));
        }
        if (!Uri.TryCreate(link, UriKind.Absolute, out var address) || !IsPublishedFileDelivery(address))
            throw new IOException($"{account.Provider} did not return a secure downloadable link.");
        return (address, new SavedHttpPolicy(resume, resume && chunks > 1, 0, ProbeRanges: false,
            MaximumActiveFiles: simultaneous, MaximumChunks: chunks), null);
    }

    private static int PremiumLimit(long? limit, int fallback = 1) => limit is > 0 and <= int.MaxValue ? (int)limit.Value : fallback;

    private static Package DiscoverPremiumTo(Uri source, string destination, SavedAccount account)
    {
        string name = FileNames.Safe(Uri.UnescapeDataString(source.Segments.Last().Trim('/')));
        if (string.IsNullOrWhiteSpace(name)) name = "Premium.to download";
        var package = new Package { Source = source, Destination = destination, Name = name, Account = account };
        AddEGalleryFile(package, source, name);
        var file = package.Files.Single();
        file.GeneratedLinkProvider = PremiumTo;
        file.GeneratedLinkAccountName = account.Name;
        file.RequiresAccount = true;
        file.HttpPolicy = new SavedHttpPolicy(true, false, 0, ProbeRanges: false, MaximumChunks: 1);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedPremiumTo(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: PremiumTo } || saved.Size is not > 0 || saved.HasEstimatedSize ||
            saved.GeneratedLinkAccountName != null &&
            !string.Equals(saved.GeneratedLinkAccountName, account.Name, StringComparison.OrdinalIgnoreCase)) return null;
        bool IsOwned(Uri uri) => IsDebridPublicLink(uri) &&
            (uri.Host == PremiumToStorage.Host && uri.AbsolutePath.StartsWith("/file/", StringComparison.Ordinal) ||
                uri.Host == PremiumToTorrent.Host &&
                (uri.AbsolutePath.StartsWith("/t/", StringComparison.Ordinal) || uri.AbsolutePath.StartsWith("/z/", StringComparison.Ordinal)));
        var page = IsOwned(saved.Url) ? saved.Url : IsOwned(source) ? source :
            saved.GeneratedLinkProvider == PremiumTo && IsDebridPublicLink(saved.Url) ? saved.Url : null;
        if (page == null) return null;
        var current = DiscoverPremiumTo(page, destination, account).Files.Single();
        if (IsOwned(page)) current.Name = saved.Name;
        return await ProbeQueuedFile(saved, current,
            (file, range, cancellation) => OpenPremiumTo(file, account, range, cancellation), token);
    }

    private static Uri PremiumToFileEndpoint(Uri source, SavedAccount account, string secret)
    {
        var parts = source.Segments.Skip(1).Select(part => part.TrimEnd('/')).ToArray();
        var fields = new Dictionary<string, string> { ["userid"] = account.Name, ["apikey"] = secret };
        if (source.Host == PremiumToStorage.Host && parts.Length == 2 && parts[0] == "file" && PremiumToId.IsMatch(parts[1]))
        {
            fields["file"] = parts[1];
            return PremiumRequestUri(new Uri(PremiumToStorage, "getstoragefile.php"), fields);
        }
        if (source.Host == PremiumToTorrent.Host && parts.Length >= 2 && parts[0] is "t" or "z" && PremiumToId.IsMatch(parts[1]))
        {
            fields["torrent"] = parts[1];
            if (parts[0] == "z") return PremiumRequestUri(new Uri(PremiumToTorrent, "getzip.php"), fields);
            if (parts.Length < 3 || !PremiumToId.IsMatch(parts[2])) throw new IOException("The Premium.to torrent file ID is invalid.");
            fields["file"] = parts[2];
            return PremiumRequestUri(new Uri(PremiumToTorrent, "getfile.php"), fields);
        }
        return PremiumRequestUri(new Uri(PremiumToApi, "getfile.php"), new Dictionary<string, string>
        {
            ["url"] = source.AbsoluteUri, ["link"] = source.AbsoluteUri
        });
    }

    private async Task<HttpResponseMessage> OpenPremiumTo(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string secret = PremiumPassword(account);
        var endpoint = PremiumToFileEndpoint(file.Url, account, secret);
        var response = await GetFollowing(endpoint, token, (request, candidate) =>
        {
            if (!IsPublishedFileDelivery(candidate)) throw new InvalidDataException("Premium.to redirected outside secure delivery.");
            if (candidate == endpoint && endpoint.Host == PremiumToApi.Host)
                request.Headers.TryAddWithoutValidation("API", account.Name + secret);
            range(request, candidate);
        });
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            response.Content.Headers.ContentType?.MediaType == "application/json"))
        {
            using (response) throw new IOException("Premium.to did not return a downloadable file.");
        }
        return response;
    }
}
