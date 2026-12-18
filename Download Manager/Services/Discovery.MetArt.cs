using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly HashSet<string> MetArtDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "alsscan.com", "domai.com", "eroticbeauty.com", "errotica-archives.com", "eternaldesire.com",
        "goddessnudes.com", "lovehairy.com", "metart.com", "metartnetwork.com", "metartx.com", "rylskyart.com",
        "sexart.com", "straplez.com", "stunning18.com", "thelifeerotic.com", "vivthomas.com"
    };
    private static readonly Regex MetArtFilePath = new(
        @"\A/api/download-media/(?<id>[a-f0-9]{32})/(?<kind>photos|film)/(?<variant>[a-z0-9_-]{1,35})/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string MetArtProvider(Uri address)
    {
        if (address is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } || !IsWeb(address)) return null;
        string host = address.Host.StartsWith("www.", StringComparison.Ordinal) ? address.Host.Substring(4) : address.Host;
        return MetArtDomains.Contains(host) ? host : null;
    }

    private static Uri MetArtFileAddress(Uri address)
    {
        string host = MetArtProvider(address);
        if (host == null || !MetArtFilePath.IsMatch(address.AbsolutePath)) return null;
        return new UriBuilder(address) { Scheme = "https", Host = "www." + host, Port = -1, Fragment = "" }.Uri;
    }

    private static string MetArtSession(SavedAccount account) =>
        account is { Enabled: true, Provider: not null } && MetArtDomains.Contains(account.Provider)
            ? ReadSiteCookieHeader(ReadAbbyWintersCookieHeader(account.Secret()), account.Provider, "www." + account.Provider) : null;

    private async Task CheckMetArtAccount(SavedAccount account, string cookie, CancellationToken token)
    {
        string signIn = $"Sign in to {account.Provider} in your browser, then paste that site's Cookie header into the saved account.";
        if (cookie == null) throw new InvalidDataException(signIn);
        var address = new Uri("https://www." + account.Provider + "/api/user-data");
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType == "text/html")
            throw new InvalidDataException(signIn);
        var user = Map(Map(Map(Parse(await ReadText(response.Content, token)), "initialState"), "auth"), "user");
        if (string.IsNullOrWhiteSpace(Get(user, "email"))) throw new InvalidDataException(signIn);
        if (SavedHttpFlag(user, "accountNeedsAgeVerification"))
            throw new InvalidDataException($"Complete account verification on {account.Provider} in your browser.");
        account.EngineStatus = SavedHttpFlag(user, "isDownloadsBlocked") ? "Downloads unavailable" :
            SavedHttpFlag(user, "hasAnyValidSubscription") ? "Member session" : "Signed in";
        account.EngineTraffic = null;
        account.EngineUnlimitedTraffic = false;
    }

    private Task<HttpResponseMessage> ReadMetArtFile(Uri address, string cookie, HttpMethod method,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        string site = MetArtProvider(address);
        return GetFollowing(address, token, (request, target) =>
        {
            if (target.Scheme != "https" || !target.IsDefaultPort || target.UserInfo.Length != 0 ||
                !IsHost(target, site) && !IsHost(target, "metartnetwork.com") && !IsHost(target, "metart.network"))
                throw new InvalidDataException("MetArt redirected outside its file delivery service.");
            if (target == address) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            setRange?.Invoke(request, target);
        }, method);
    }

    private static bool IsMetArtFile(HttpResponseMessage response)
    {
        string type = response.Content.Headers.ContentType?.MediaType ?? "";
        if (type is "text/html" or "application/xhtml+xml" or "application/json") return false;
        return type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
            type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
            type is ("application/zip" or "application/x-zip-compressed" or "application/octet-stream") ||
            string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<DownloadFile> DiscoverMetArtFile(Uri address, SavedAccount account, string cookie, CancellationToken token)
    {
        using var head = await ReadMetArtFile(address, cookie, HttpMethod.Head,
            (request, _) => request.Headers.AcceptEncoding.ParseAdd("identity"), token);
        using var probe = head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ||
            head.IsSuccessStatusCode && head.Content.Headers.ContentLength == null
            ? await ReadMetArtFile(address, cookie, HttpMethod.Get, (request, _) =>
            {
                request.Headers.AcceptEncoding.ParseAdd("identity");
                request.Headers.Range = new RangeHeaderValue(0, 0);
            }, token)
            : null;
        var response = probe ?? head;
        if (!response.IsSuccessStatusCode || !IsMetArtFile(response)) return null;
        var headers = response.Content.Headers;
        long? size = headers.ContentLength;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            if (headers.ContentRange is not { Unit: "bytes", From: 0, To: 0, Length: > 0 } contentRange)
                return null;
            size = contentRange.Length;
        }
        var selection = MetArtFilePath.Match(address.AbsolutePath);
        bool archive = selection.Groups["kind"].Value.Equals("photos", StringComparison.OrdinalIgnoreCase);
        string name = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"');
        if (string.IsNullOrWhiteSpace(name))
            name = selection.Groups["id"].Value + "_" + selection.Groups["variant"].Value + (archive ? ".zip" : ".mp4");
        return new DownloadFile
        {
            Name = FileNames.Safe(name), Url = address, Size = size,
            Category = archive ? FileCategory.Archives : FileCategory.Video, MetArtAccountName = account.Name, RequiresAccount = true,
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
        };
    }

    private async Task<Package> DiscoverMetArt(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var address = MetArtFileAddress(source);
        if (address == null || MetArtProvider(address) != account?.Provider || MetArtSession(account) is not { } cookie) return null;
        var file = await DiscoverMetArtFile(address, account, cookie, token);
        if (file == null) return null;
        var package = new Package { Source = address, Destination = destination, Name = file.Name, Account = account };
        package.Files.Add(file);
        return package;
    }

    private async Task<HttpResponseMessage> OpenMetArt(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var address = MetArtFileAddress(file.Url);
        if (address == null || MetArtProvider(address) != account?.Provider ||
            !string.Equals(file.MetArtAccountName, account.Name, StringComparison.OrdinalIgnoreCase) || MetArtSession(account) is not { } cookie)
            throw new IOException("Select the saved MetArt site account for this download.");
        var response = await ReadMetArtFile(address, cookie, HttpMethod.Get, setRange, token);
        if (response.IsSuccessStatusCode && !IsMetArtFile(response))
        {
            using (response) throw new IOException("MetArt did not return a file. Check access on the member site.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedMetArt(DownloadFile file, string destination, SavedAccount account, CancellationToken token)
    {
        try
        {
            var package = await DiscoverMetArt(file.Url, destination, account, token);
            var current = package?.Files.SingleOrDefault();
            if (!MatchesQueuedMetadata(file, current, null) ||
                !string.Equals(file.Name, current.Name, StringComparison.OrdinalIgnoreCase) &&
                (!file.Size.HasValue || file.HasEstimatedSize || file.Size != current.Size))
                return null;
            current.Name = file.Name;
            current.Checksum = QueuedChecksum(file, ReadQueuedProperties(file));
            return current;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or ArgumentException)
        {
            return null;
        }
    }
}
