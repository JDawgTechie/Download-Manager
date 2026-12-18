using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Degoo = "degoo.com";
    private static readonly Uri DegooApi = new("https://rest-api.degoo.com/");
    private static readonly Uri DegooShare = new("https://cloud.degoo.com/share/");
    private static readonly Uri DegooWeb = new("https://app.degoo.com/");
    private static readonly Uri DegooGraph = new("https://production-appsync.degoo.com/graphql");
    private static readonly Regex DegooSharePath = new(
        @"\A/share/(?<share>[A-Za-z0-9_-]{1,200})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DegooScriptTag = new(
        """<script\b(?<attributes>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DegooWebKey = new(
        """\bAPI_KEY\s*=\s*(?:this\.useProduction\(\)\s*\?\s*)?["'](?<key>da2-[a-zA-Z0-9_-]{12,96})["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private readonly ConcurrentDictionary<SavedAccount, (string Secret, string Token, DateTimeOffset Expires)> degooSessions = new();
    private readonly SemaphoreSlim degooWebKeyGate = new(1, 1);
    private (string Value, DateTimeOffset Expires) degooWebKey;

    private static (string Share, long? Item) DegooSelection(Uri address)
    {
        if (!IsPostVideoAddress(address, Degoo) || address.Host is not ("cloud.degoo.com" or "app.degoo.com")) return default;
        var match = DegooSharePath.Match(address.AbsolutePath);
        if (!match.Success) return default;
        string id = HttpUtility.ParseQueryString(address.Query)["ID"];
        if (id == null) return (match.Groups["share"].Value, null);
        return long.TryParse(id, out long item) && item > 0 ? (match.Groups["share"].Value, item) : default;
    }

    private async Task<Dictionary<string, object>> ReadDegoo(string endpoint, object input, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(DegooApi, endpoint));
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = new StringContent(new JavaScriptSerializer().Serialize(input), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("Degoo is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) return null;
        try { return Parse(await ReadText(response.Content, token)); }
        catch (ArgumentException) { throw new IOException("Degoo returned an invalid API response."); }
    }

    private async Task<string> OpenDegooAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Degoo })
            throw new IOException("Select the saved Degoo account.");
        string secret = account.ProtectedSecret;
        if (degooSessions.TryGetValue(account, out var existing) && existing.Secret == secret && existing.Expires > DateTimeOffset.UtcNow)
            return existing.Token;
        string password = account.Secret();
        if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(password))
            throw new IOException("Enter the Degoo account email and password.");
        var login = await ReadDegoo("login", new { Username = account.Name, Password = password, GenerateToken = true }, token);
        string refresh = Get(login, "RefreshToken");
        string access = Get(login, "Token") ?? Get(login, "AccessToken");
        if (!ValidPortalToken(access) && ValidPortalToken(refresh))
            access = Get(await ReadDegoo("access-token/v2", new { RefreshToken = refresh }, token), "AccessToken");
        if (!ValidPortalToken(access)) throw new IOException("Degoo did not accept the saved credentials or issue an access token.");
        degooSessions[account] = (secret, access, DateTimeOffset.UtcNow.AddMinutes(10));
        return access;
    }

    private async Task<string> ReadDegooWebKey(CancellationToken token)
    {
        await degooWebKeyGate.WaitAsync(token);
        try
        {
            if (degooWebKey.Expires > DateTimeOffset.UtcNow) return degooWebKey.Value;
            void ValidateOrigin(HttpRequestMessage _, Uri uri)
            {
                if (uri.Scheme != "https" || uri.Host != DegooWeb.Host || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
                    throw new InvalidDataException("Degoo's web client redirected outside its origin.");
            }
            using var page = await GetFollowing(DegooWeb, token, ValidateOrigin);
            if (!page.IsSuccessStatusCode) return null;
            string html = await ReadText(page.Content, token);
            var scripts = DegooScriptTag.Matches(html).Cast<Match>()
                .Select(match => WebUtility.HtmlDecode(ReadHtmlAttribute(match.Groups["attributes"].Value, "src")))
                .Where(value => !string.IsNullOrEmpty(value))
                .Select(value => Uri.TryCreate(DegooWeb, value, out var address) ? address : null)
                .Where(address => address is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
                    address.Host == DegooWeb.Host && address.AbsolutePath.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
                .Distinct().Take(12);
            foreach (var script in scripts)
            {
                using var response = await GetFollowing(script, token, ValidateOrigin);
                if (!response.IsSuccessStatusCode) continue;
                var match = DegooWebKey.Match(await ReadText(response.Content, token));
                if (!match.Success) continue;
                string key = match.Groups["key"].Value;
                degooWebKey = (key, DateTimeOffset.UtcNow.AddHours(1));
                return key;
            }
            return null;
        }
        finally { degooWebKeyGate.Release(); }
    }

    private async Task<Dictionary<string, object>> ReadDegooGraph(string field, string query, object variables, CancellationToken token)
    {
        string publicKey = await ReadDegooWebKey(token);
        if (publicKey == null) return null;
        using var request = new HttpRequestMessage(HttpMethod.Post, DegooGraph);
        request.Headers.TryAddWithoutValidation("x-api-key", publicKey);
        request.Headers.TryAddWithoutValidation("Origin", DegooWeb.GetLeftPart(UriPartial.Authority));
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = new StringContent(new JavaScriptSerializer().Serialize(new { query, variables }), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        return Map(Map(Parse(await ReadText(response.Content, token)), "data"), field);
    }

    private async Task CheckDegooAccount(SavedAccount account, CancellationToken token)
    {
        string access = await OpenDegooAccount(account, token);
        account.EngineStatus = "Signed in";
        try
        {
            var profile = await ReadDegooGraph("getUserInfo3",
                "query ($Token: String!) { getUserInfo3(Token: $Token) { AccountType UsedQuota TotalQuota } }",
                new { Token = access }, token);
            if (profile == null) return;
            string plan = Get(profile, "AccountType") switch
            {
                "1" => "Free account",
                "2" => "Pro account",
                "3" => "Ultimate account",
                _ => "Signed in"
            };
            account.EngineStatus = Number(profile, "UsedQuota") is long used && Number(profile, "TotalQuota") is long total
                ? $"{plan} · {Display.Bytes(used)} of {Display.Bytes(total)} used" : plan;
            account.EngineUnlimitedTraffic = true;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or ArgumentException or TimeoutException or RegexMatchTimeoutException)
        {
            account.EngineStatus = "Signed in · Storage usage unavailable";
        }
    }

    private async Task<Dictionary<string, object>> ReadDegooFile(string share, long item, SavedAccount account, CancellationToken token)
    {
        if (account != null)
        {
            string access = await OpenDegooAccount(account, token);
            var profile = await ReadDegooGraph("getOverlay4",
                "query ($Token: String!, $ID: IDType!) { getOverlay4(Token: $Token, ID: $ID) { ID Name Size URL Data } }",
                new { Token = access, ID = new { FileID = item.ToString(CultureInfo.InvariantCulture) } }, token);
            if (Number(profile, "ID") == item &&
                (Uri.TryCreate(Get(profile, "URL"), UriKind.Absolute, out var delivery) && IsDegooDelivery(delivery) ||
                    !string.IsNullOrEmpty(Get(profile, "Data"))))
                return profile;
        }
        return await ReadDegoo("overlay", new { HashValue = share, FileID = item }, token);
    }

    private async Task<Package> DiscoverDegoo(Uri source, string destination, SavedAccount account, bool expandFolders, CancellationToken token)
    {
        var (share, selected) = DegooSelection(source);
        if (share == null || account != null && account is not { Enabled: true, Provider: Degoo }) return null;
        var package = new Package { Source = source, Destination = destination, Name = share, Account = account };
        if (selected is long item)
        {
            var result = await ReadDegooFile(share, item, account, token);
            if (result != null && !ArdFlag(result, "IsContainer") &&
                (!string.IsNullOrEmpty(Get(result, "URL")) || !string.IsNullOrEmpty(Get(result, "Data"))))
            {
                AddDegooFile(package, share, item, result, null);
                if (package.Files.Count == 1)
                {
                    package.Name = package.Files[0].Name;
                    return package;
                }
            }
        }
        if (!expandFolders) return null;

        var seen = new HashSet<long>();
        var pending = new Queue<(long? Id, string Folder)>();
        if (selected.HasValue) seen.Add(selected.Value);
        pending.Enqueue((selected, null));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (id, folder) = pending.Dequeue();
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string cursor = null;
            do
            {
                var result = await ReadDegoo("shared", new
                {
                    HashValue = share, FileID = id?.ToString(System.Globalization.CultureInfo.InvariantCulture), Limit = 100, NextToken = cursor
                }, token);
                if (result == null) break;
                foreach (var node in ArdObjects(result, "Items"))
                {
                    long? nodeId = Number(node, "ID");
                    if (nodeId is not > 0 || !seen.Add(nodeId.Value)) continue;
                    if (seen.Count > 100000) throw new IOException("This Degoo share contains too many items.");
                    if (ArdFlag(node, "IsContainer"))
                    {
                        string name = FileNames.Safe(Get(node, "Name") ?? nodeId.Value.ToString());
                        pending.Enqueue((nodeId, Path.Combine(folder ?? "", name)));
                    }
                    else AddDegooFile(package, share, nodeId.Value, node, folder);
                }
                cursor = Get(result, "NextToken");
            } while (!string.IsNullOrEmpty(cursor) && cursors.Add(cursor) && cursors.Count <= 10000);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static void AddDegooFile(Package package, string share, long id, Dictionary<string, object> data, string folder)
    {
        string name = Get(data, "Name");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = FileNames.Safe(name);
        package.Files.Add(new DownloadFile
        {
            Url = new Uri(DegooShare, share + "?ID=" + id), Name = name, Size = Number(data, "Size"),
            Category = FileNames.Category(name), RelativeFolder = folder, RequiresAccount = package.Account != null,
            FileAccount = package.Account == null ? null : new DownloadAccount(Degoo, package.Account.Name),
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0)
        });
    }

    private async Task<DownloadFile> ResolveQueuedDegoo(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize ||
            (saved.RequiresAccount || account != null) && account is not { Enabled: true, Provider: Degoo } ||
            saved.FileAccount?.Matches(account) == false)
            return null;
        var identities = ReadQueuedStreamPages(saved, source, address => DegooSelection(address).Share != null)
            .Select(DegooSelection).Distinct().ToArray();
        if (identities.Select(identity => identity.Share).Distinct(StringComparer.Ordinal).Count() != 1) return null;
        var items = identities.Where(identity => identity.Item.HasValue).Take(2).ToArray();
        if (items.Length != 1) return null;
        var (share, item) = items[0];
        var page = new Uri(DegooShare, share + "?ID=" + item.Value.ToString(CultureInfo.InvariantCulture));
        var package = await DiscoverDegoo(page, destination, account, false, token);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(saved.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)) return null;
        candidate.RelativeFolder = saved.RelativeFolder ?? candidate.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenDegoo(DownloadFile file, SavedAccount account, RangeHeaderValue range,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var (share, id) = DegooSelection(file.Url);
        if (share == null || id == null) throw new IOException("The Degoo file link is invalid.");
        if (file.RequiresAccount && (account is not { Enabled: true, Provider: Degoo } || file.FileAccount?.Matches(account) != true))
            throw new IOException("Select the saved Degoo account to continue this download.");
        var data = await ReadDegooFile(share, id.Value, file.RequiresAccount ? account : null, token);
        if (data == null || ArdFlag(data, "IsContainer")) throw new IOException("This Degoo file is unavailable.");
        if (Number(data, "Size") is long size && file.Size.HasValue && !file.HasEstimatedSize && file.Size != size)
            throw new IOException("Degoo returned a file with a different size.");
        if (Uri.TryCreate(Get(data, "URL"), UriKind.Absolute, out var address) && IsDegooDelivery(address))
        {
            var result = await GetFollowing(address, token, (request, next) =>
            {
                if (!IsDegooDelivery(next)) throw new InvalidDataException("Degoo redirected to an unsupported download address.");
                setRange(request, next);
            });
            if (result.IsSuccessStatusCode && IsUnexpectedHtml(result, file))
            {
                using (result) throw new IOException("Degoo returned a page instead of the file.");
            }
            return RequireSavedDeliverySize(result, file, "Degoo");
        }
        string base64 = Get(data, "Data");
        if (base64 == null || base64.Length > 16 * 1024 * 1024) throw new IOException("Degoo did not return a downloadable file.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); }
        catch (FormatException) { throw new IOException("Degoo returned invalid inline file data."); }
        if (file.Size.HasValue && !file.HasEstimatedSize && file.Size != bytes.LongLength)
            throw new IOException("Degoo returned a different inline file size.");
        if (range == null) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        var selection = range.Ranges.Single();
        long requestedEnd = selection.To ?? (bytes.LongLength - 1);
        long first = selection.From ?? Math.Max(0, bytes.LongLength - Math.Max(0, requestedEnd));
        long last = selection.From.HasValue ? Math.Min(requestedEnd, bytes.LongLength - 1) : bytes.LongLength - 1;
        if (first >= bytes.LongLength || last < first)
        {
            var rejected = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent(Array.Empty<byte>()) };
            rejected.Content.Headers.ContentRange = new ContentRangeHeaderValue(bytes.LongLength);
            return rejected;
        }
        var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(bytes, (int)first, (int)(last - first + 1))
        };
        partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(first, last, bytes.LongLength);
        return partial;
    }

    private static bool IsDegooDelivery(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address);
}
