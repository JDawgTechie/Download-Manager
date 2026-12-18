using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string DailyLeech = "dailyleech.com";
    private static readonly Uri DailyLeechApi = new("https://dailyleech.com/v2/api/v1/");
    private readonly SavedHttpSpacing dailyLeechSubmissions = new();
    private static readonly string DailyLeechDraftDirectory = Path.Combine(ResumeQueue.DirectoryPath, "DailyLeech");

    private static string DailyLeechDraftPath(string accountName, Uri source) => Path.Combine(DailyLeechDraftDirectory,
        MediaIdentity(accountName.ToUpperInvariant() + "\0" + source.AbsoluteUri) + ".draft");

    private static DailyLeechDownload ReadDailyLeechDraft(string path)
    {
        if (!File.Exists(path)) return null;
        byte[] data = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        return new JavaScriptSerializer().Deserialize<DailyLeechDownload>(Encoding.UTF8.GetString(data));
    }

    private static void SaveDailyLeechDraft(string path, DailyLeechDownload draft)
    {
        byte[] data = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(draft));
        ResumeQueue.WriteAtomic(path, ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser));
    }

    internal static void ForgetDailyLeechDraft(DownloadFile file)
    {
        if (file.DailyLeechFile is not { AccountName: { Length: > 0 } name } saved || file.Url == null) return;
        string path = DailyLeechDraftPath(name, file.Url);
        if (!File.Exists(path)) return;
        try
        {
            using var locked = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 4096, FileOptions.DeleteOnClose);
            if (ReadDailyLeechDraft(path) is { } draft && string.Equals(draft.SubmissionId, saved.SubmissionId, StringComparison.Ordinal))
                File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or
            ArgumentException or InvalidOperationException) { }
    }

    private async Task<Dictionary<string, object>> CallDailyLeech(SavedAccount account, string endpoint, CancellationToken token,
        Dictionary<string, object> arguments = null, string idempotency = null)
    {
        string key = account?.Secret();
        if (account is not { Enabled: true, Provider: DailyLeech } || string.IsNullOrWhiteSpace(account.Name) ||
            string.IsNullOrWhiteSpace(key)) throw new IOException("Enter your DailyLeech API username and key.");
        var payload = arguments ?? new Dictionary<string, object>();
        payload["apiusername"] = account.Name;
        payload["apikey"] = key;
        var address = new Uri(DailyLeechApi, endpoint);
        using var request = new HttpRequestMessage(HttpMethod.Post, address);
        if (idempotency != null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotency);
            dailyLeechSubmissions.IncreaseInterval(10300);
        }
        request.Content = new StringContent(new JavaScriptSerializer().Serialize(payload), Encoding.UTF8, "application/json");
        using var response = idempotency == null ? await SendForHeaders(request, token) :
            await dailyLeechSubmissions.Send(() => SendForHeaders(request, token), token);
        if ((int)response.StatusCode == 429) throw new IOException("DailyLeech is limiting requests. Try again later.");
        try { return Parse(await ReadText(response.Content, token)); }
        catch (ArgumentException) { throw new IOException("DailyLeech returned an invalid API response."); }
    }

    private static Dictionary<string, object> DailyLeechData(Dictionary<string, object> envelope)
    {
        if (ArdFlag(envelope, "ok") && Map(envelope, "data") is { } data) return data;
        string error = Get(envelope, "code");
        if (error is "AUTH_KEY" or "BLOCKED" or "UNVERIFIED")
            throw new IOException("DailyLeech did not accept the saved API credentials.");
        if (error is "PENDING_LIMIT" or "RATE" or "UNAVAILABLE" or "API_DISABLED")
            throw new IOException("DailyLeech is busy. Try again later.");
        if (error == "FREE_ACCOUNT") throw new IOException("DailyLeech requires a premium account for API downloads.");
        throw new IOException("DailyLeech did not accept the request.");
    }

    private async Task CheckDailyLeechAccount(SavedAccount account, CancellationToken token)
    {
        var profile = DailyLeechData(await CallDailyLeech(account, "me.php", token));
        account.EngineStatus = ArdFlag(profile, "premium") ? "Premium account" : "Free account";
        account.EngineTraffic = Number(Map(profile, "quota"), "traffic_left_bytes");
    }

    private async Task<Uri> ResolveDailyLeech(Uri source, DailyLeechDownload saved, SavedAccount account, CancellationToken token)
    {
        await saved.Gate.WaitAsync(token);
        try
        {
            string fileToken = SavedAccount.ReadProtectedValue(saved.ProtectedFileToken);
            if (!string.IsNullOrWhiteSpace(fileToken))
            {
                var result = await CallDailyLeech(account, "file.php", token, new() { ["token"] = fileToken });
                if (Get(result, "code") != "EXPIRED") return DailyLeechDelivery(DailyLeechData(result));
                saved.ProtectedFileToken = null;
                saved.JobId = null;
                saved.SubmissionId = Guid.NewGuid().ToString("D");
                saved.Persist?.Invoke();
            }

            if (string.IsNullOrWhiteSpace(saved.SubmissionId))
            {
                saved.SubmissionId = Guid.NewGuid().ToString("D");
                saved.Persist?.Invoke();
            }
            if (string.IsNullOrWhiteSpace(saved.JobId))
            {
                var queued = DailyLeechData(await CallDailyLeech(account, "submit.php", token,
                    new() { ["links"] = new[] { source.AbsoluteUri } }, saved.SubmissionId));
                saved.JobId = Get(queued, "job_id");
                if (string.IsNullOrWhiteSpace(saved.JobId)) throw new IOException("DailyLeech did not return a job ID.");
                saved.Persist?.Invoke();
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(20));
            try
            {
                while (true)
                {
                    var job = DailyLeechData(await CallDailyLeech(account, "job.php", deadline.Token,
                        new() { ["job_id"] = saved.JobId }));
                    string state = Get(job, "state");
                    if (state is "done" or "failed")
                    {
                        var file = Map(ArdObjects(job, "links").FirstOrDefault(), "file");
                        fileToken = Get(file, "token");
                        saved.JobId = null;
                        if (state != "done" || string.IsNullOrWhiteSpace(fileToken))
                        {
                            saved.SubmissionId = Guid.NewGuid().ToString("D");
                            saved.Persist?.Invoke();
                            throw new IOException("DailyLeech could not prepare the requested file.");
                        }
                        saved.ProtectedFileToken = SavedAccount.ProtectValue(fileToken);
                        saved.Persist?.Invoke();
                        var result = await CallDailyLeech(account, "file.php", deadline.Token, new() { ["token"] = fileToken });
                        return DailyLeechDelivery(DailyLeechData(result));
                    }
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, Math.Min(120, Number(job, "poll_after_seconds") ?? 5))),
                        deadline.Token);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new IOException("DailyLeech is still preparing the file. Try again to continue the same request.");
            }
        }
        finally { saved.Gate.Release(); }
    }

    private static Uri DailyLeechDelivery(Dictionary<string, object> data) =>
        Uri.TryCreate(Get(data, "url"), UriKind.Absolute, out var address) && IsDailyLeechDelivery(address)
            ? address : throw new IOException("DailyLeech did not publish a downloadable link.");

    private static bool IsDailyLeechDelivery(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address);

    internal async Task<IReadOnlyList<Package>> DiscoverViaDailyLeech(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsDebridPublicLink(source)) throw new IOException("Enter a public URL for the DailyLeech generator.");
        if (account is not { Enabled: true, Provider: DailyLeech } || string.IsNullOrWhiteSpace(account.Name))
            throw new IOException("Select the saved DailyLeech account.");
        string path = DailyLeechDraftPath(account.Name, source);
        Directory.CreateDirectory(DailyLeechDraftDirectory);
        using var locked = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 4096, FileOptions.DeleteOnClose);
        var saved = ReadDailyLeechDraft(path) ?? new DailyLeechDownload { AccountName = account.Name };
        if (!string.Equals(saved.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the original DailyLeech account to continue the saved request.");
        saved.Persist = () => SaveDailyLeechDraft(path, saved);
        Uri address;
        try { address = await ResolveDailyLeech(source, saved, account, token); }
        finally { saved.Persist = null; }
        var package = await DiscoverHttpAttachment(source, address, destination, token, IsDailyLeechDelivery,
            getOnUnsupportedHead: true, allowInline: true);
        if (package == null) throw new IOException("DailyLeech did not return a downloadable attachment.");
        package.Account = account;
        var file = package.Files.Single();
        file.Url = source;
        file.RequiresAccount = true;
        file.DailyLeechFile = saved;
        file.HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0);
        return new[] { package };
    }

    private async Task<HttpResponseMessage> OpenDailyLeech(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (!string.Equals(account?.Name, file.DailyLeechFile.AccountName, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved DailyLeech account for this file.");
        var address = await ResolveDailyLeech(file.Url, file.DailyLeechFile, account, token);
        var response = await GetFollowing(address, token, (request, next) =>
        {
            if (!IsDailyLeechDelivery(next)) throw new InvalidDataException("DailyLeech redirected outside the download service.");
            range(request, next);
        });
        var headers = response.Content?.Headers;
        long? length = headers?.ContentRange?.Length ??
            (response.StatusCode == HttpStatusCode.OK ? headers?.ContentLength : null);
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            length.HasValue && file.Size.HasValue && !file.HasEstimatedSize && length != file.Size))
        {
            using (response) throw new IOException("DailyLeech returned a different file or an unavailable download.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedDailyLeech(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (account is not { Provider: DailyLeech, Enabled: true } || saved.Size is not > 0 || saved.HasEstimatedSize ||
            saved.FileAccount?.Matches(account) == false ||
            saved.DailyLeechFile?.AccountName is { } name && !string.Equals(name, account.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var properties = ReadQueuedProperties(saved);
        var original = saved.DailyLeechFile != null ? saved.Url :
            new[] { "mainlink", "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER" }
                .Select(key => Uri.TryCreate(Get(properties, key), UriKind.Absolute, out var address) ? address : null)
                .Prepend(source).FirstOrDefault(address => IsDebridPublicLink(address) && !IsPostVideoAddress(address, DailyLeech));
        if (!IsDebridPublicLink(original) || IsPostVideoAddress(original, DailyLeech)) return null;
        if (saved.DailyLeechFile != null)
        {
            var address = await ResolveDailyLeech(original, saved.DailyLeechFile, account, token);
            var attachment = await DiscoverHttpAttachment(original, address, destination, token, IsDailyLeechDelivery,
                getOnUnsupportedHead: true, allowInline: true);
            var current = attachment?.Files.SingleOrDefault();
            if (current == null || current.Size != saved.Size || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase))
                return null;
            current.Url = original;
            current.RequiresAccount = true;
            current.DailyLeechFile = saved.DailyLeechFile;
            current.HttpPolicy = saved.HttpPolicy;
            return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        }
        var packages = await DiscoverViaDailyLeech(original, destination, account, token);
        var candidate = packages.Single().Files.Single();
        if (!string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }
}
