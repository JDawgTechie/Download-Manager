using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string AllDebrid = "alldebrid.com";
    private static readonly Uri AllDebridApi = new("https://api.alldebrid.com/v4/");
    internal sealed class AllDebridLinkExpiredException() : IOException("The AllDebrid download link expired.");
    private sealed class AllDebridInvalidDelayException() : IOException("AllDebrid no longer lists this delayed link.");
    private sealed class AllDebridInvalidMagnetException() : IOException("AllDebrid no longer lists this magnet.");
    private sealed class AllDebridPasswordException() : IOException("AllDebrid needs a valid password for this file.");
    internal Func<Uri, string, CancellationToken, Task> ShowAllDebridAuthorization { get; set; }
    internal Func<string, CancellationToken, Task<string>> RequestAllDebridPassword { get; set; }

    private static void CheckAllDebridSelection(SavedAccount account)
    {
        if (account?.Provider != AllDebrid || !account.Enabled || string.IsNullOrWhiteSpace(account.Name))
            throw new InvalidDataException("Choose an enabled AllDebrid account.");
    }

    private static bool ValidAllDebridToken(string value) =>
        !string.IsNullOrEmpty(value) && value.Length <= 2048 && HttpToken68.IsMatch(value);

    private static string AllDebridKey(SavedAccount account)
    {
        CheckAllDebridSelection(account);
        string key = account.Secret()?.Trim();
        if (!ValidAllDebridToken(key))
            throw new InvalidDataException("Connect your AllDebrid account in Settings.");
        return key;
    }

    private Task<Dictionary<string, object>> ReadAllDebridApi(string resource, string key, CancellationToken token,
        Dictionary<string, string> form = null) =>
        SendAllDebridApi(resource, key, token, form == null ? null : new FormUrlEncodedContent(form));

    private async Task<Dictionary<string, object>> SendAllDebridApi(string resource, string key, CancellationToken token,
        HttpContent content)
    {
        using var request = new HttpRequestMessage(content == null ? HttpMethod.Get : HttpMethod.Post, new Uri(AllDebridApi, resource));
        if (key != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = content;
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new InvalidDataException(key == null ? "AllDebrid rejected the authorization request." : "AllDebrid rejected the saved API key.");
        if ((int)response.StatusCode == 429) throw new InvalidDataException("AllDebrid has limited API requests. Try again later.");
        if ((int)response.StatusCode is >= 300 and < 400)
            throw new InvalidDataException("The AllDebrid API returned an unexpected redirect.");

        var result = Parse(await ReadText(response.Content, token));
        string code = Get(Map(result, "error"), "code");
        if (response.IsSuccessStatusCode && Get(result, "status") == "success" && Map(result, "data") is { } data)
            return data;
        if (code == "DELAYED_INVALID_ID") throw new AllDebridInvalidDelayException();
        if (code == "MAGNET_INVALID_ID") throw new AllDebridInvalidMagnetException();
        if (code == "LINK_PASS_PROTECTED") throw new AllDebridPasswordException();
        if (code == "PIN_EXPIRED") throw new TimeoutException("The AllDebrid PIN expired.");
        throw new InvalidDataException(code switch
        {
            "AUTH_BAD_APIKEY" or "AUTH_MISSING_APIKEY" => "AllDebrid rejected the saved API key.",
            "MUST_BE_PREMIUM" or "FREE_TRIAL_LIMIT_REACHED" => "The AllDebrid account is not eligible for this download.",
            "LINK_HOST_LIMIT_REACHED" or "LINK_TOO_MANY_DOWNLOADS" => "The AllDebrid download limit for this host was reached.",
            "LINK_DOWN" => "AllDebrid reports that the source file is unavailable.",
            "PIN_INVALID" => "AllDebrid rejected the PIN confirmation.",
            "STREAM_INVALID_GEN_ID" or "STREAM_INVALID_STREAM_ID" => "AllDebrid could not prepare the selected stream quality.",
            _ when code?.StartsWith("MAGNET_", StringComparison.Ordinal) == true => AllDebridMagnetError(code),
            _ => "AllDebrid could not complete the request."
        });
    }

    private async Task CheckAllDebridAccount(SavedAccount account, CancellationToken token)
    {
        CheckAllDebridSelection(account);
        bool needsAuthorization = string.IsNullOrEmpty(account.ProtectedSecret);
        string key = needsAuthorization ? await AuthorizeAllDebrid(token) : AllDebridKey(account);
        var result = await ReadAllDebridApi("user", key, token);
        var user = Map(result, "user");
        if (user?.TryGetValue("isPremium", out var value) != true || value is not bool premium)
            throw new InvalidDataException("AllDebrid did not return the account plan.");

        bool trial = user.TryGetValue("isTrial", out var trialStatus) && trialStatus is true;
        long? trialQuota = trial ? Number(user, "remainingTrialQuota") : null;
        token.ThrowIfCancellationRequested();
        if (needsAuthorization) account.SaveSecret(key);
        account.EngineStatus = trial ? "Trial" : premium ? "Premium" : "Free account";
        account.EngineTraffic = trialQuota is long mb && mb <= long.MaxValue / 1_000_000 ? mb * 1_000_000 : null;
        account.EngineUnlimitedTraffic = false;
    }

    private async Task<string> AuthorizeAllDebrid(CancellationToken token)
    {
        var show = ShowAllDebridAuthorization ??
            throw new InvalidDataException("Open account settings to authorize AllDebrid.");
        var challenge = await ReadAllDebridApi("../v4.1/pin/get", null, token);
        string pin = Get(challenge, "pin");
        string check = Get(challenge, "check");
        if (pin == null || pin.Length is < 1 or > 16 ||
            !pin.All(character => character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9') ||
            !ValidAllDebridToken(check) || Number(challenge, "expires_in") is not long expires || expires <= 0)
            throw new InvalidDataException("AllDebrid did not return a valid PIN.");

        var address = new Uri("https://alldebrid.com/pin/?pin=" + pin);
        var form = new Dictionary<string, string> { ["pin"] = pin, ["check"] = check };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(expires, 600)));
        Task dialog = show(address, pin, deadline.Token);
        try
        {
            while (true)
            {
                Task delay = Task.Delay(TimeSpan.FromSeconds(5), deadline.Token);
                await Task.WhenAny(dialog, delay);
                deadline.Token.ThrowIfCancellationRequested();
                if (dialog.IsCompleted) throw new InvalidDataException("AllDebrid authorization was canceled.");

                var result = await ReadAllDebridApi("pin/check", null, deadline.Token, form);
                if (dialog.IsCompleted) throw new InvalidDataException("AllDebrid authorization was canceled.");
                if (result.TryGetValue("activated", out var activated) && activated is false) continue;
                string key = Get(result, "apikey");
                if (activated is true && ValidAllDebridToken(key)) return key;
                throw new InvalidDataException("AllDebrid did not return a valid API key.");
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The AllDebrid PIN expired.");
        }
        finally
        {
            deadline.Cancel();
            try { await dialog; }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }
    }

    private static bool AllDebridCdn(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && (IsHost(uri, "debrid.it") || IsHost(uri, "alldeb.ovh") ||
            IsHost(uri, AllDebrid) && uri.Host != AllDebridApi.Host);

    private static Uri ReadAllDebridAddress(string link, string key)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var supplied) || !IsWeb(supplied) ||
            !supplied.IsDefaultPort || supplied.UserInfo.Length != 0)
            return null;
        var address = new UriBuilder(supplied) { Scheme = Uri.UriSchemeHttps, Port = -1, Fragment = "" }.Uri;
        return AllDebridCdn(address) && Uri.UnescapeDataString(address.AbsoluteUri).IndexOf(key, StringComparison.Ordinal) < 0
            ? address : null;
    }

    private static bool IsAllDebridSource(Uri source) => IsWeb(source) && source.IsDefaultPort && source.UserInfo.Length == 0 &&
        !source.IsLoopback && source.HostNameType == UriHostNameType.Dns && source.Host.Contains('.') &&
        !IsHost(source, "debrid.it") && !IsHost(source, "alldeb.ovh") && (!IsHost(source, AllDebrid) ||
            source.Host == "redirect.alldebrid.com" || IsAllDebridMagnetFile(source));

    private static bool IsAllDebridName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") && !name.Contains('/') && !name.Contains('\\') && !name.Any(char.IsControl);

    internal async Task<IReadOnlyList<Package>> DiscoverViaAllDebrid(Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (IsAllDebridLinks(source)) return new[] { await DiscoverAllDebridLinks(source, destination, account, token) };
        if (IsAllDebridMagnetPage(source)) return await DiscoverAllDebridMagnets(source, destination, account, token);
        if (AllDebridDirectAddress(source) != null)
            return new[] { await DiscoverAllDebridDirect(source, destination, token) ??
                throw new AllDebridLinkExpiredException() };
        if (!IsAllDebridSource(source)) throw new InvalidDataException("Enter a public HTTP or HTTPS link for AllDebrid.");
        source = new UriBuilder(source) { Fragment = "" }.Uri;
        string key = AllDebridKey(account);
        var (reply, protectedPassword) = await ReadAllDebridUnlock(source, key, token, allowPrompt: true);
        var package = new Package { Source = source, Account = account, Destination = destination };
        var address = ReadAllDebridAddress(Get(reply, "link"), key);
        if (address != null || Number(reply, "delayed") is > 0)
            package.Files.Add(BuildAllDebridFile(source, account, reply, address, protectedPassword));
        AddAllDebridStreams(package, reply, protectedPassword, key);
        if (package.Files.Count == 0)
            throw new InvalidDataException("AllDebrid did not provide a downloadable file, delayed link, or stream.");
        package.Name = IsAllDebridName(Get(reply, "filename")) ? Get(reply, "filename") : package.Files[0].Name;
        package.SetAccountStatus(AccountState.Connected);
        return new[] { package };
    }

    private async Task<(Dictionary<string, object> Reply, string ProtectedPassword)> ReadAllDebridUnlock(Uri source, string key,
        CancellationToken token,
        bool allowPrompt, string protectedPassword = null)
    {
        if (source == null || !IsAllDebridSource(source))
            throw new InvalidDataException("Enter a public HTTP or HTTPS link for AllDebrid.");
        var form = new Dictionary<string, string> { ["link"] = source.AbsoluteUri };
        if (protectedPassword != null) form["password"] = SavedAccount.ReadProtectedValue(protectedPassword);
        Dictionary<string, object> reply;
        try
        {
            reply = await ReadAllDebridApi("link/unlock", key, token, form);
        }
        catch (AllDebridPasswordException) when (allowPrompt && RequestAllDebridPassword != null)
        {
            string password = await RequestAllDebridPassword(source.IdnHost, token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(password)) throw new InvalidDataException("AllDebrid file unlock was canceled.");
            form["password"] = password;
            reply = await ReadAllDebridApi("link/unlock", key, token, form);
            protectedPassword = SavedAccount.ProtectValue(password);
        }
        return (reply, protectedPassword);
    }

    private static DownloadFile BuildAllDebridFile(Uri source, SavedAccount account, Dictionary<string, object> reply,
        Uri address, string protectedPassword, AllDebridStream stream = null)
    {
        string name = Get(reply, "filename");
        long? delayed = Number(reply, "delayed");
        if (address == null && delayed is not > 0)
            throw new InvalidDataException("AllDebrid did not provide a downloadable file or delayed link.");
        if (!IsAllDebridName(name))
        {
            if (delayed is not > 0) throw new InvalidDataException("AllDebrid did not provide a valid file name.");
            name = source.Host;
        }

        return new DownloadFile
        {
            Name = name, Url = source, Category = FileNames.Category(name), Size = Number(reply, "filesize"),
            RequiresAccount = true, AllDebridFile = new AllDebridDownload(account.Name, name, address,
                address == null ? delayed : null, protectedPassword, Stream: stream)
        };
    }

    internal async Task<CloudTransferResult[]> PollAllDebridTransfers(DownloadFile[] files, SavedAccount account,
        CancellationToken token)
    {
        string key = AllDebridKey(account);
        var results = new List<CloudTransferResult>();
        foreach (var pending in files)
        {
            if (!string.Equals(pending.AllDebridFile?.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (pending.AllDebridFile.MagnetId is long magnetId)
            {
                var result = await PollAllDebridMagnet(pending.ResumeId, magnetId, account, key, token);
                if (result != null) results.Add(result);
                continue;
            }
            if (pending.AllDebridFile.DelayedId is not > 0 || !IsAllDebridSource(pending.Url)) continue;

            Dictionary<string, object> reply;
            try
            {
                reply = await ReadAllDebridApi("link/delayed", key, token, new Dictionary<string, string>
                {
                    ["id"] = pending.AllDebridFile.DelayedId.Value.ToString(CultureInfo.InvariantCulture)
                });
            }
            catch (AllDebridInvalidDelayException error)
            {
                results.Add(new CloudTransferResult(pending.ResumeId, error.Message, null));
                continue;
            }

            if (Number(reply, "status") == 1) continue;
            var address = ReadAllDebridAddress(Get(reply, "link"), key);
            if (Number(reply, "status") != 2 || address == null)
            {
                results.Add(new CloudTransferResult(pending.ResumeId, "AllDebrid could not prepare this download.", null));
                continue;
            }

            string name = Get(reply, "filename");
            if (!IsAllDebridName(name)) name = pending.AllDebridFile.OriginalName;
            if (name == pending.Url.Host)
            {
                string linkName = Uri.UnescapeDataString(address.Segments.LastOrDefault() ?? "");
                if (IsAllDebridName(linkName)) name = linkName;
            }
            if (pending.AllDebridFile.OriginalName != pending.Url.Host && name != pending.AllDebridFile.OriginalName)
            {
                results.Add(new CloudTransferResult(pending.ResumeId, "AllDebrid returned a different file name for this download.", null));
                continue;
            }
            long? size = Number(reply, "filesize");
            if (pending.Size.HasValue && size.HasValue && pending.Size != size)
            {
                results.Add(new CloudTransferResult(pending.ResumeId, "AllDebrid reported a different file size for this download.", null));
                continue;
            }
            var file = new DownloadFile
            {
                Name = name, Url = pending.Url, Category = FileNames.Category(name), RelativeFolder = pending.RelativeFolder,
                Size = size ?? pending.Size, RequiresAccount = true,
                AllDebridFile = pending.AllDebridFile with { OriginalName = name, Address = address, DelayedId = null }
            };
            results.Add(new CloudTransferResult(pending.ResumeId, null, new[] { file }));
        }
        return results.ToArray();
    }

    internal static DownloadFile ResolveAllDebridDownload(DownloadFile file, SavedAccount account)
    {
        var prepared = file.AllDebridFile;
        _ = AllDebridKey(account);
        if (prepared?.Address == null || !AllDebridCdn(prepared.Address) ||
            !string.Equals(prepared.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Enable the saved AllDebrid account or wait for the download link to be ready.");
        return new DownloadFile
        {
            Name = file.Name, Category = file.Category, Url = prepared.Address, Size = file.Size,
            Checksum = file.Checksum, AllDebridFile = prepared
        };
    }

    internal async Task<AllDebridDownload> RefreshAllDebridDownload(DownloadFile file, SavedAccount account,
        CancellationToken token)
    {
        _ = ResolveAllDebridDownload(file, account);
        var current = await PrepareAllDebridFile(file, account, token, allowPrompt: false);
        if (current.AllDebridFile.OriginalName != file.AllDebridFile.OriginalName ||
            file.Size == null || current.Size != file.Size)
            throw new InvalidDataException("AllDebrid did not return a matching download link. Add the source link again.");
        return current.AllDebridFile;
    }

    private async Task<HttpResponseMessage> OpenAllDebridDownload(Uri address, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, uri) =>
        {
            if (!AllDebridCdn(uri)) throw new InvalidDataException("AllDebrid redirected outside its HTTPS download service.");
            setRange(request, uri);
        });
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            using (response) throw new AllDebridLinkExpiredException();
        }
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is ("text/html" or "application/xhtml+xml") &&
            !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            using (response) throw new IOException("AllDebrid returned a page instead of the requested file.");
        }
        return response;
    }
}
