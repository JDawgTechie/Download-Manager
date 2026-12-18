using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Pliko = "pliko.pl";
    private const string Pobierz = "pobierz.biz";
    private static readonly Uri PlikoApi = new("https://pliko.pl/jd2/");
    private static readonly Uri PobierzOrigin = new("https://www.pobierz.biz/");
    private static readonly Uri PobierzPanel = new(PobierzOrigin, "index.php");
    private static readonly Regex PobierzReady = new("""\bid\s*=\s*["']fstatus_(?<value>[0-9]+)_0["'][^>]*>\s*Gotowy\s*<""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PobierzFile = new("""\bid\s*=\s*["']fstatus_(?<value>[0-9]+)_0["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PobierzResult = new(@"<textarea\b[^>]*>\s*(?<value>https?://[^<\s]+)\s*</textarea>",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private readonly ConcurrentDictionary<(string Account, string Secret, string Source), string> plikoJobs = new();
    private readonly SemaphoreSlim plikoGate = new(1);
    private readonly SemaphoreSlim pobierzGate = new(1);

    private async Task<Dictionary<string, object>> PlikoRequest(string action, Dictionary<string, string> values, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(PlikoApi, action))
        {
            Content = new FormUrlEncodedContent(values)
        };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"Pliko returned HTTP {(int)response.StatusCode}.");
        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (data == null) throw new IOException("Pliko returned an invalid service response.");
        string status = Get(data, "status");
        if (!string.Equals(Get(data, "success"), "true", StringComparison.OrdinalIgnoreCase) && status != "0")
        {
            if (status is "102" or "105") throw new FileNotFoundException("Pliko reports that the file is unavailable.");
            throw new IOException(status is "1" or "2" or "3" or "4" ?
                "Pliko did not accept the saved account or API session." : $"Pliko could not prepare this file (status {status ?? "unknown"}).");
        }
        return data;
    }

    private async Task<Dictionary<string, object>> PlikoProfile(SavedAccount account, CancellationToken token)
    {
        string password = account.Secret() ?? "";
        if (string.IsNullOrWhiteSpace(account.Name) || password.Length == 0) throw new IOException("Enter the Pliko username and password.");
        var result = await PlikoRequest("account.php", new() { ["login"] = account.Name, ["password"] = password }, token);
        var profile = Map(result, "data");
        if (string.IsNullOrWhiteSpace(Get(profile, "apikey"))) throw new IOException("Pliko did not issue an API session.");
        account.EngineStatus = string.Equals(Get(profile, "premium"), "true", StringComparison.OrdinalIgnoreCase) ? "Premium account" : "Signed in";
        account.EngineTraffic = Number(profile, "trafficleft");
        account.EngineUnlimitedTraffic = false;
        return profile;
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GeneratePliko(Uri source, SavedAccount account,
        CancellationToken token)
    {
        if (!IsDebridPublicLink(source)) throw new IOException("Enter a public file link for Pliko.");
        string key = Get(await PlikoProfile(account, token), "apikey");
        var identity = (account.Name, account.ProtectedSecret, source.AbsoluteUri);
        await plikoGate.WaitAsync(token);
        try
        {
            var fields = new Dictionary<string, string> { ["apikey"] = key };
            bool existing = plikoJobs.TryGetValue(identity, out string jobId);
            if (existing) fields["job_id"] = jobId;
            else fields["link"] = source.AbsoluteUri;
            var result = await PlikoRequest(existing ? "status.php" : "download.php", fields, token);
            for (int attempt = 0; attempt <= 30; attempt++)
            {
                var data = Map(result, "data");
                if (string.Equals(Get(data, "ready"), "true", StringComparison.OrdinalIgnoreCase))
                {
                    var address = ReadMediaLink(PlikoApi, Get(data, "direct_url"));
                    if (!IsGeneratedFile(address, Pliko)) throw new IOException("Pliko did not issue a valid file link.");
                    plikoJobs.TryRemove(identity, out _);
                    bool resume = string.Equals(Get(data, "resumable"), "true", StringComparison.OrdinalIgnoreCase);
                    int chunks = (int)Math.Max(1, Math.Min(16, Number(data, "maxchunks") ?? 1));
                    return (address, new SavedHttpPolicy(resume, resume && chunks > 1, 0, MaximumChunks: chunks), null);
                }
                jobId = Get(result, "job_id") ?? Get(data, "job_id") ?? jobId;
                if (string.IsNullOrWhiteSpace(jobId)) throw new IOException("Pliko did not return a job identifier.");
                plikoJobs[identity] = jobId;
                long delay = Number(result, "retry_in_seconds") ?? Number(data, "retry_in_seconds") ?? 2;
                if (attempt == 30 || delay > 300) break;
                if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), token);
                result = await PlikoRequest("status.php", new() { ["apikey"] = key, ["job_id"] = jobId }, token);
            }
            throw new IOException("Pliko is still preparing the file. Retry to check the existing job.");
        }
        finally { plikoGate.Release(); }
    }

    private async Task<(CookieContainer Jar, string Html)> PobierzSession(SavedAccount account, CancellationToken token)
    {
        string secret = account.Secret() ?? "";
        var jar = new CookieContainer();
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, PobierzOrigin, secret, Pobierz);
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0) throw new IOException("Enter the Pobierz username and password.");
            await ReadScopedMemberPage(PobierzOrigin, PobierzOrigin, jar, token, siteName: "Pobierz");
            await ReadScopedMemberPage(PobierzOrigin, new Uri(PobierzOrigin, "login"), jar, token,
                new() { ["login"] = account.Name, ["password"] = secret, ["redirect"] = "", ["fr"] = "1" }, "Pobierz",
                request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
        }
        var (_, html) = await ReadScopedMemberPage(PobierzOrigin, new Uri(PobierzOrigin, "files"), jar, token, siteName: "Pobierz");
        if (html.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) < 0 &&
            html.IndexOf(">Wyloguj<", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("Pobierz did not accept the saved account.");
        account.EngineStatus = "Signed in";
        return (jar, html);
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GeneratePobierz(Uri source, SavedAccount account,
        CancellationToken token)
    {
        if (!IsDebridPublicLink(source)) throw new IOException("Enter a public file link for Pobierz.");
        await pobierzGate.WaitAsync(token);
        try
        {
            var (jar, html) = await PobierzSession(account, token);
            string user = TakefileInputs.Matches(html).Cast<Match>().Select(match => match.Groups["attributes"].Value)
                .Where(attributes => ReadHtmlAttribute(attributes, "name") == "usr")
                .Select(attributes => ReadHtmlAttribute(attributes, "value")).FirstOrDefault(PixivId.IsMatch);
            if (user == null) throw new IOException("Pobierz did not identify the signed-in download account.");
            var baseline = new HashSet<string>(PobierzFile.Matches(html).Cast<Match>().Select(match => match.Groups["value"].Value));
            var (_, checkedSource) = await ReadScopedMemberPage(PobierzOrigin, PobierzPanel, jar, token,
                new() { ["v"] = "usr,sprawdzone|usr,linki", ["c"] = "pob", ["f"] = "sprawdzLinki", ["usr"] = user,
                    ["progress_type"] = "check", ["linki"] = source.AbsoluteUri }, "Pobierz");
            if (checkedSource.IndexOf("file_error", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new IOException("Pobierz rejected the supplied file link.");
            var (_, state) = await ReadScopedMemberPage(PobierzOrigin, PobierzPanel, jar, token,
                new() { ["v"] = "usr,pliki|usr,linki", ["c"] = "pob", ["f"] = "zapiszRozpoczete", ["usr"] = user,
                    ["progress_type"] = "verified", ["link_ok[1]"] = source.AbsoluteUri }, "Pobierz");
            string fileId = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var ready = PobierzReady.Matches(state).Cast<Match>().Select(match => match.Groups["value"].Value)
                    .Where(id => !baseline.Contains(id)).Distinct().Take(2).ToArray();
                if (ready.Length > 1) throw new IOException("Pobierz returned multiple new jobs for the supplied link.");
                if (ready.Length == 1)
                {
                    fileId = ready[0];
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(3), token);
                (_, state) = await ReadScopedMemberPage(PobierzOrigin, PobierzPanel, jar, token, siteName: "Pobierz");
            }
            if (fileId == null) throw new IOException("Pobierz has not prepared this file yet.");
            var (page, result) = await ReadScopedMemberPage(PobierzOrigin, PobierzPanel, jar, token,
                new() { ["v"] = "usr,pliki", ["c"] = "fil", ["f"] = "usunUsera", ["perm"] = "wygeneruj linki",
                    ["fil[" + fileId + "]"] = "on" }, "Pobierz");
            var delivery = ReadMediaLink(page, FilePageValue(PobierzResult, result));
            if (!IsGeneratedFile(delivery, Pobierz)) throw new IOException("Pobierz did not issue a valid file link.");
            return (delivery, new SavedHttpPolicy(true, false, 0, MaximumChunks: 1), null);
        }
        finally { pobierzGate.Release(); }
    }
}
