using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string RapidGator = "rapidgator.net";
    private static readonly Uri RapidGatorOrigin = new("https://rapidgator.net/");
    private static readonly Uri RapidGatorApi = new(RapidGatorOrigin, "api/v2/");
    private static readonly Regex RapidGatorId = new(@"\A(?:[0-9]+|[a-fA-F0-9]{32})\z", RegexOptions.CultureInvariant);
    private readonly ConditionalWeakTable<SavedAccount, RapidGatorSession> rapidGatorSessions = new();

    private sealed class RapidGatorSession
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal string Token;
        internal string Credential;
    }

    private sealed class RapidGatorSessionExpiredException() : IOException("Rapidgator did not accept the download session.");

    internal static bool IsRapidGatorHost(Uri uri) =>
        uri.Host is (RapidGator or "www.rapidgator.net" or "rapidgator.asia" or "www.rapidgator.asia" or "rg.to" or "www.rg.to");

    private static string RapidGatorFileId(Uri address)
    {
        if (address == null || !IsWeb(address) || !address.IsDefaultPort || address.UserInfo.Length != 0 || !IsRapidGatorHost(address))
            return null;
        string[] parts = address.AbsolutePath.Trim('/').Split('/');
        return parts.Length is (2 or 3) && parts[0] == "file" && RapidGatorId.IsMatch(parts[1]) ? parts[1] : null;
    }

    private static bool RapidGatorMirror(Uri address) =>
        address.Scheme == Uri.UriSchemeHttps && address.IsDefaultPort && address.UserInfo.Length == 0 &&
        (IsHost(address, RapidGator) || IsHost(address, "rapidgator.asia") || IsHost(address, "rg.to"));

    private async Task<Dictionary<string, object>> ReadRapidGatorApi(string resource, string parameter, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(RapidGatorApi, resource + parameter));
        request.Headers.Accept.ParseAdd("application/json");
        HttpResponseMessage response;
        try { response = await SendForHeaders(request, token); }
        catch (HttpRequestException) { throw new IOException("Rapidgator could not be reached."); }
        using (response)
        {
            int status = (int)response.StatusCode;
            if (status == 401) throw new RapidGatorSessionExpiredException();
            if (status == 429) throw new InvalidDataException("Rapidgator has limited API requests. Try again later.");
            if (status == 404) throw new FileNotFoundException("Rapidgator could not find the requested file.");
            if (status is not (200 or 400 or 402 or 403 or 423)) throw new IOException($"Rapidgator returned HTTP {status}.");

            Dictionary<string, object> result;
            try { result = Parse(await ReadText(response.Content, token)); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
                throw new InvalidDataException("Rapidgator returned an invalid API response.");
            }
            long reply = Number(result, "status") ?? Number(result, "response_status") ?? status;
            string details = Get(result, "details") ?? Get(result, "response_details") ?? "";
            if (reply == 401 || details.IndexOf("Session not exist", StringComparison.OrdinalIgnoreCase) >= 0 ||
                details.IndexOf("Session doesn't exist", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new RapidGatorSessionExpiredException();
            if (reply == 423) throw new InvalidDataException("Rapidgator reports that the account's download quota is exhausted.");
            if (reply == 404) throw new FileNotFoundException("Rapidgator could not find the requested file.");
            if (reply == 429 || details.IndexOf("Please wait", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new InvalidDataException("Rapidgator has limited API requests. Try again later.");
            if (status != 200 || reply != 200)
                throw new InvalidDataException($"Rapidgator declined the API request (status {reply}). Check the account and file access.");
            return Map(result, "response") ?? throw new InvalidDataException("Rapidgator did not return the requested data.");
        }
    }

    private async Task<string> RapidGatorToken(SavedAccount account, CancellationToken token, string rejected = null)
    {
        if (account?.Provider != RapidGator || !account.Enabled || string.IsNullOrWhiteSpace(account.Name))
            throw new InvalidDataException("Choose an enabled Rapidgator account.");
        var state = rapidGatorSessions.GetValue(account, _ => new RapidGatorSession());
        await state.Gate.WaitAsync(token);
        try
        {
            if (!string.IsNullOrEmpty(state.Token) && state.Token != rejected && state.Credential == account.ProtectedSecret)
                return state.Token;

            string password = account.Secret();
            if (string.IsNullOrEmpty(password) || password.Length > 4096 || account.Name.Length > 512)
                throw new InvalidDataException("Enter a valid Rapidgator email address and password.");
            string credential = account.ProtectedSecret;
            state.Token = null;
            Dictionary<string, object> login;
            try
            {
                login = await ReadRapidGatorApi("user/login", "?login=" + Uri.EscapeDataString(account.Name) +
                    "&password=" + Uri.EscapeDataString(password), token);
            }
            catch (RapidGatorSessionExpiredException)
            {
                throw new InvalidDataException("Rapidgator rejected the saved email address or password.");
            }

            string signedIn = Get(login, "token");
            if (string.IsNullOrEmpty(signedIn) || signedIn.Length > 2048 || signedIn.Any(char.IsControl))
                throw new InvalidDataException("Rapidgator did not provide a sign-in session.");
            state.Credential = credential;
            return state.Token = signedIn;
        }
        finally { state.Gate.Release(); }
    }

    private async Task<(Dictionary<string, object> Data, string Token)> ReadRapidGatorAccountApi(string resource, string parameters,
        SavedAccount account, CancellationToken token)
    {
        string session = await RapidGatorToken(account, token);
        try
        {
            return (await ReadRapidGatorApi(resource, "?token=" + Uri.EscapeDataString(session) + parameters, token), session);
        }
        catch (RapidGatorSessionExpiredException)
        {
            session = await RapidGatorToken(account, token, session);
            return (await ReadRapidGatorApi(resource, "?token=" + Uri.EscapeDataString(session) + parameters, token), session);
        }
    }

    private async Task CheckRapidGatorAccount(SavedAccount account, CancellationToken token)
    {
        var (profile, _) = await ReadRapidGatorAccountApi("user/info", "", account, token);
        var user = Map(profile, "user");
        if (user?.TryGetValue("is_premium", out var value) != true || value is not bool premium)
            throw new InvalidDataException("Rapidgator did not return the account plan.");
        account.EngineStatus = premium ? "Premium" : "Free account";
        account.EngineTraffic = Number(Map(user, "traffic"), "left");
        account.EngineUnlimitedTraffic = false;
    }

    private async Task<Package> DiscoverRapidGatorFile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string id = RapidGatorFileId(source);
        if (id == null || account?.Provider != RapidGator) return null;
        var (data, _) = await ReadRapidGatorAccountApi("file/info", "&file_id=" + Uri.EscapeDataString(id), account, token);
        var metadata = Map(data, "file");
        string name = Get(metadata, "name");
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\') ||
            name.Any(char.IsControl))
            throw new InvalidDataException("Rapidgator did not return a valid file name.");
        string returnedId = Get(metadata, "file_id") ?? Get(metadata, "id");
        if (returnedId != null && !returnedId.Equals(id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Rapidgator returned data for a different file.");

        var page = new Uri(RapidGatorOrigin, "file/" + id);
        var package = new Package { Name = name, Source = page, Destination = destination, Account = account };
        package.Files.Add(new DownloadFile
        {
            Name = name, Url = page, Size = Number(metadata, "size"), Checksum = ReadHexDigest(metadata, "hash", 32),
            Category = FileNames.Category(name), RequiresAccount = true, RapidGatorFile = new RapidGatorDownload(id, account.Name)
        });
        package.SetAccountStatus(AccountState.Connected);
        return package;
    }

    internal async Task<DownloadFile> ResolveRapidGatorDownload(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var saved = file.RapidGatorFile;
        if (saved == null || saved.FileId == null || !RapidGatorId.IsMatch(saved.FileId) ||
            account?.Provider != RapidGator || !string.Equals(account.Name, saved.AccountName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Enable the saved Rapidgator account to download this file.");

        var (reply, session) = await ReadRapidGatorAccountApi("file/download", "&file_id=" + Uri.EscapeDataString(saved.FileId),
            account, token);
        if (!Uri.TryCreate(Get(reply, "download_url"), UriKind.Absolute, out var supplied) || !IsWeb(supplied))
            throw new InvalidDataException("Rapidgator did not return an active download link.");
        var address = new UriBuilder(supplied) { Scheme = Uri.UriSchemeHttps, Port = supplied.IsDefaultPort ? -1 : supplied.Port }.Uri;
        if (!RapidGatorMirror(address) || Uri.UnescapeDataString(address.PathAndQuery).IndexOf(session, StringComparison.Ordinal) >= 0)
            throw new InvalidDataException("Rapidgator did not return a secure download server.");

        return new DownloadFile
        {
            Name = file.Name, Url = address, Size = file.Size, Checksum = file.Checksum, RapidGatorFile = saved
        };
    }

    private async Task<DownloadFile> ResolveQueuedRapidGator(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (account == null && file.RapidGatorFile?.AccountName == null && file.FileAccount == null)
            return await ResolveQueuedBrowserRelay(file, source, destination, address => RapidGatorFileId(address) != null, token);
        if (account is not { Enabled: true, Provider: RapidGator } || file.FileAccount?.Matches(account) == false ||
            file.RapidGatorFile is { } saved && !string.Equals(saved.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        bool IsFilePage(Uri address) => RapidGatorFileId(address) != null;
        var savedId = file.RapidGatorFile?.FileId;
        if (savedId != null && !RapidGatorId.IsMatch(savedId)) return null;
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        var retained = ReadSavedCrawlerValues(descriptor, properties, "URL", "url", "mainlink", "URL_CONTENT",
            "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER").Select(DirectHttpAddress).Where(IsFilePage);
        const string identityPrefix = RapidGator + "://";
        var storedIds = ReadSavedCrawlerValues(descriptor, properties, "LINKDUPEID")
            .Where(value => value.StartsWith(identityPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(value => value.Substring(identityPrefix.Length)).ToArray();
        if (storedIds.Any(id => !RapidGatorId.IsMatch(id))) return null;
        var pages = ReadQueuedStreamPages(file, source, IsFilePage)
            .Concat(retained)
            .Select(RapidGatorFileId).Append(savedId).Concat(storedIds).Where(id => id != null)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (pages.Length != 1) return null;
        try
        {
            var package = await DiscoverRapidGatorFile(new Uri(RapidGatorOrigin, "file/" + pages[0]), destination, account, token);
            var candidate = package?.Files.SingleOrDefault();
            if (candidate == null) return null;
            candidate.RelativeFolder = file.RelativeFolder;
            return RestoreIdentifiedQueuedFile(file, candidate, QueuedChecksum(file, properties));
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is IOException or InvalidDataException or TimeoutException)
        {
            return null;
        }
    }
}
