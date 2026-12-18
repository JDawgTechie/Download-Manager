using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Rapidb = "rapidb.it";
    private static readonly Uri RapidbApi = new("https://rapidb.it/api/");
    private readonly ConcurrentDictionary<SavedAccount, (string Credential, string Access)> rapidbSessions = new();
    private static readonly string RapidbDraftDirectory = Path.Combine(ResumeQueue.DirectoryPath, "Rapidb");

    private async Task<Dictionary<string, object>> ReadRapidb(string route, object fields, string access, CancellationToken token)
    {
        using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, new Uri(RapidbApi, route));
        request.Headers.Accept.ParseAdd("application/json");
        if (access != null) request.Headers.TryAddWithoutValidation("Auth", access);
        if (fields != null)
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(fields), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new UnauthorizedAccessException("Rapidb did not accept the account session.");
        if (!response.IsSuccessStatusCode) throw new IOException($"Rapidb returned HTTP {(int)response.StatusCode}.");
        var result = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (Number(result, "error") == 106 || Number(result, "error_code") == 106)
            throw new UnauthorizedAccessException("The Rapidb session expired.");
        return result ?? throw new IOException("Rapidb returned an invalid response.");
    }

    private async Task<string> OpenRapidb(SavedAccount account, CancellationToken token)
    {
        string credential = account.ProtectedSecret;
        if (rapidbSessions.TryGetValue(account, out var session) && credential == session.Credential) return session.Access;
        var result = await ReadRapidb("users/login", new { email = account.Name, password = PremiumPassword(account), googleauth = (string)null },
            null, token);
        string access = Get(result, "access_token");
        if (!ValidPortalToken(access)) throw new IOException("Rapidb did not accept the account sign-in.");
        rapidbSessions[account] = (credential, access);
        return access;
    }

    private async Task<Dictionary<string, object>> ReadRapidbAccount(SavedAccount account, string route, object fields, CancellationToken token)
    {
        string access = await OpenRapidb(account, token);
        try { return await ReadRapidb(route, fields, access, token); }
        catch (UnauthorizedAccessException) when (!token.IsCancellationRequested)
        {
            rapidbSessions.TryRemove(account, out _);
            access = await OpenRapidb(account, token);
            return await ReadRapidb(route, fields, access, token);
        }
    }

    private async Task CheckRapidb(SavedAccount account, CancellationToken token)
    {
        var profile = await ReadRapidbAccount(account, "users/me", null, token);
        if (profile.Count == 0 || Number(profile, "error") > 0 || Number(profile, "error_code") > 0)
            throw new IOException("Rapidb did not return account details.");
        account.EngineStatus = "Link generator available";
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateRapidb(SavedAccount account, Uri source,
        CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Rapidb } || string.IsNullOrWhiteSpace(account.Name) || !IsDebridPublicLink(source))
            throw new IOException("Select the Rapidb account and enter a public file address.");
        source = new UriBuilder(source) { Fragment = "" }.Uri;
        Directory.CreateDirectory(RapidbDraftDirectory);
        string path = RapidbDraftPath(account, source);
        string id;
        using (await LockRapidbDraft(path, token))
        {
            id = ReadRapidbDraft(path);
            if (id == null)
            {
                var prepared = await ReadRapidbAccount(account, "services/downloadfile", new
                {
                    url = source.AbsoluteUri, group_id = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), notif_db = false, notif_email = false
                }, token);
                id = Get(prepared, "file_id");
                if (!IsRapidbFileId(id)) throw new IOException("Rapidb did not accept the download.");
                WriteRapidbDraft(path, id);
            }
        }
        for (int attempt = 0; attempt < 20; attempt++)
        {
            var queued = await ReadRapidbAccount(account, "files?id=" + id + "&sort=id&order=asc&offset=0&limit=1", null, token);
            var rows = AlfafileRows(queued, "result").Take(2).ToArray();
            if (rows.Length > 1 || rows.Length == 1 && (Get(rows[0], "id") ?? Get(rows[0], "file_id")) is { } returned && returned != id)
                throw new InvalidDataException("Rapidb returned a different remote download.");
            var row = rows.SingleOrDefault();
            var original = DirectHttpAddress(Get(row, "url") ?? Get(row, "source_url"));
            if (original != null && new UriBuilder(original) { Fragment = "" }.Uri != source)
                throw new InvalidDataException("Rapidb returned a download for a different source link.");
            if (ArdFlag(row, "deleted") || Get(row, "status") is "deleted" or "cancelled" or "failed")
            {
                using (await LockRapidbDraft(path, token))
                {
                    if (ReadRapidbDraft(path) == id) File.Delete(path);
                }
                throw new IOException("Rapidb ended the remote download. Add the source link again to retry.");
            }
            var media = ReadMediaLink(RapidbApi, Get(row, "download_url"));
            if (IsPublishedFileDelivery(media))
                return (media, new SavedHttpPolicy(true, false, 0, ProbeRanges: false, MaximumChunks: 1), null);
            if (attempt < 19) await Task.Delay(TimeSpan.FromSeconds(10), token);
        }
        throw new IOException("Rapidb is still preparing the download.");
    }

    private static bool IsRapidbFileId(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0;

    private static string RapidbDraftPath(SavedAccount account, Uri source) => Path.Combine(RapidbDraftDirectory,
        MediaIdentity(account.Name.Trim().ToUpperInvariant() + "\0" + account.ProtectedSecret + "\0" + source.AbsoluteUri) + ".draft");

    private static void WriteRapidbDraft(string path, string id) =>
        ResumeQueue.WriteAtomic(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(id), null, DataProtectionScope.CurrentUser));

    private async Task RememberRapidbJob(DownloadFile saved, SavedAccount account, Uri source, CancellationToken token)
    {
        string id = Get(ReadQueuedProperties(saved), "rapidb.it_file_id") ??
            Get(ReadProviderJsonObject(saved.EngineLink), "rapidb.it_file_id");
        if (!IsRapidbFileId(id)) return;
        source = new UriBuilder(source) { Fragment = "" }.Uri;
        Directory.CreateDirectory(RapidbDraftDirectory);
        string path = RapidbDraftPath(account, source);
        using var locked = await LockRapidbDraft(path, token);
        if (ReadRapidbDraft(path) != null) return;
        if (saved.FileAccount?.Matches(account) == true ||
            string.Equals(saved.GeneratedLinkAccountName, account.Name, StringComparison.OrdinalIgnoreCase))
        {
            WriteRapidbDraft(path, id);
            return;
        }
        var queued = await ReadRapidbAccount(account, "files?id=" + id + "&sort=id&order=asc&offset=0&limit=1", null, token);
        var rows = AlfafileRows(queued, "result").Take(2).ToArray();
        if (rows.Length != 1 || (Get(rows[0], "id") ?? Get(rows[0], "file_id")) != id) return;
        var original = DirectHttpAddress(Get(rows[0], "url") ?? Get(rows[0], "source_url"));
        if (original != null && new UriBuilder(original) { Fragment = "" }.Uri == source)
            WriteRapidbDraft(path, id);
    }

    private static string ReadRapidbDraft(string path)
    {
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > 8192) throw new IOException("The saved Rapidb job is invalid.");
        byte[] protectedId = File.ReadAllBytes(path);
        string value = Encoding.UTF8.GetString(ProtectedData.Unprotect(protectedId, null, DataProtectionScope.CurrentUser));
        return IsRapidbFileId(value) ? value : throw new IOException("The saved Rapidb job is invalid.");
    }

    private static async Task<FileStream> LockRapidbDraft(string path, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
            }
            catch (IOException) when (attempt < 39) { await Task.Delay(250, token); }
        }
    }
}
