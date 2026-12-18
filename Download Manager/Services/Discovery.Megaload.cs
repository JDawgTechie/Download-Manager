using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Megaload = "megaload.org";
    private static readonly Uri MegaloadOrigin = new("https://megaload.org/");
    private static readonly Regex MegaloadShortCode = new(@"\A[A-Za-z0-9]{1,100}\z");
    private static readonly Regex MegaloadFileName = new("""\bclass\s*=\s*["']file-details["'][^>]*>(?:<h[0-9]\b[^>]*>)?\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex MegaloadFileSize = new("""\bclass\s*=\s*["']download-meta["'][^>]*>(?:<h[0-9]\b[^>]*>)?\s*(?<value>[0-9. TGMKB]+)""", RegexOptions.IgnoreCase);

    internal static bool IsMegaloadFile(Uri address) => MegaloadId(address).Length != 0;
    private static string MegaloadId(Uri address)
    {
        if (!IsPostVideoAddress(address, Megaload)) return "";
        var query = HttpUtility.ParseQueryString(address.Query);
        if (address.AbsolutePath.Equals("/File.aspx", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParseExact(query["id"], "D", out var id)) return id.ToString("D");
        if (address.AbsolutePath.Equals("/s.ashx", StringComparison.OrdinalIgnoreCase) && MegaloadShortCode.IsMatch(query["c"] ?? ""))
            return query["c"];
        return "";
    }

    private async Task<Dictionary<string, object>> RequestMegaload(string route, string bearer,
        Dictionary<string, object> payload, CancellationToken token)
    {
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, new Uri(MegaloadOrigin, "API/" + route));
        if (payload != null) request.Content = new StringContent(new JavaScriptSerializer().Serialize(payload), Encoding.UTF8, "application/json");
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd("MEGALOAD-Desktop/2.1.8");
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 426) throw new IOException("Megaload requires a newer Downloader API client.");
        if ((int)response.StatusCode == 403) throw new IOException("The Megaload account does not have access to this download.");
        if (!response.IsSuccessStatusCode) throw new IOException($"Megaload returned HTTP {(int)response.StatusCode}.");
        string body = (await ReadText(response.Content, token)).TrimStart();
        return body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
    }

    private async Task<(string Bearer, Dictionary<string, object> Profile)> OpenMegaloadAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Megaload } || string.IsNullOrWhiteSpace(account.Name) ||
            string.IsNullOrWhiteSpace(account.Secret())) throw new IOException("Enter the Megaload Downloader API account credentials.");
        var result = await RequestMegaload("Desktop.ashx?action=login", null, new Dictionary<string, object>
        {
            ["identity"] = account.Name, ["password"] = account.Secret()
        }, token);
        string bearer = Get(result, "token");
        var profile = Map(result, "profile");
        if (profile == null || bearer is not { Length: > 0 and <= 4096 } || !HttpToken68.IsMatch(bearer))
            throw new IOException("Megaload did not authorize the Downloader API session.");
        if (KFileTrue(profile, "downloadBlocked")) throw new IOException("Megaload has disabled downloads for this account.");
        string plan = Get(profile, "planName");
        account.EngineStatus = string.IsNullOrWhiteSpace(plan) ? "Signed in" : "Plan: " + plan;
        account.EngineUnlimitedTraffic = KFileTrue(profile, "dailyTrafficUnlimited");
        account.EngineTraffic = Number(profile, "dailyTrafficRemainingBytes");
        return (bearer, profile);
    }

    private static SavedHttpPolicy MegaloadPolicy(Dictionary<string, object> profile)
    {
        bool advanced = KFileTrue(Map(profile, "modules"), "advanced_download");
        bool resume = advanced && KFileTrue(profile, "supportsResume");
        int maximum = (int)Math.Min(int.MaxValue, Number(profile, "simultaneousDownloads") ?? 0);
        int chunks = advanced ? (int)Math.Min(int.MaxValue, Number(profile, "maxThreadsPerDownload") ?? 1) : 1;
        return new SavedHttpPolicy(resume, resume && chunks != 1, 0, MaximumActiveFiles: maximum, MaximumChunks: chunks, ProbeRanges: false);
    }

    private async Task<Package> DiscoverMegaload(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string id = MegaloadId(source);
        if (id.Length == 0 || account != null && account.Provider != Megaload) return null;
        var package = new Package { Source = source, Destination = destination, Account = account };
        var page = JPublicAddress(source);
        string name;
        long? size;
        if (account == null)
        {
            var (_, html) = await ReadPublicVideoPost(page, Megaload, token);
            if (html == null) return null;
            name = FilePageValue(MegaloadFileName, html);
            size = ParseDataHuSize(FilePageValue(MegaloadFileSize, html));
        }
        else
        {
            var (bearer, profile) = await OpenMegaloadAccount(account, token);
            var info = await ReadMegaloadFile(id, bearer, token);
            name = Get(info, "name");
            size = Number(info, "size");
            if (Guid.TryParseExact(Get(info, "fileId"), "D", out var fileId))
                page = new Uri(MegaloadOrigin, "File.aspx?id=" + fileId.ToString("D"));
            AddEGalleryFile(package, page, string.IsNullOrWhiteSpace(name) ? id : name, size);
            package.Files[0].HttpPolicy = MegaloadPolicy(profile);
        }
        if (package.Files.Count == 0)
        {
            AddEGalleryFile(package, page, string.IsNullOrWhiteSpace(name) ? id : name, size);
            package.Files[0].HttpPolicy = MegaloadPolicy(null);
        }
        package.Name = package.Files[0].Name;
        package.Files[0].RequiresAccount = true;
        if (account != null) package.Files[0].FileAccount = new DownloadAccount(account.Provider, account.Name);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedMegaload(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Megaload } || saved.FileAccount?.Matches(account) == false ||
            saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var address = IsMegaloadFile(saved.Url) ? saved.Url : IsMegaloadFile(source) ? source : null;
        if (address == null) return null;
        var package = await DiscoverMegaload(address, destination, account, token);
        var candidate = package?.Files.SingleOrDefault();
        if (!string.Equals(candidate?.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        candidate.RelativeFolder = saved.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }

    private async Task<Dictionary<string, object>> ReadMegaloadFile(string id, string bearer, CancellationToken token)
    {
        var info = await RequestMegaload("DesktopFileInfo.ashx?id=" + Uri.EscapeDataString(id), bearer, null, token);
        string availability = Get(info, "availability");
        if (availability == "processing") throw new IOException("Megaload is still processing this file.");
        if (availability is not ("online" or "restricted")) throw new FileNotFoundException("The Megaload file is unavailable.");
        return info;
    }

    internal async Task<DownloadFile> ResolveMegaloadDownload(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false)
            throw new IOException("Select the saved Megaload account for this download.");
        var (bearer, profile) = await OpenMegaloadAccount(account, token);
        string id = MegaloadId(file.Url);
        if (id.Length == 0) throw new InvalidDataException("The saved Megaload file address is invalid.");
        var info = await ReadMegaloadFile(id, bearer, token);
        if (Guid.TryParseExact(Get(info, "fileId"), "D", out var guid)) id = guid.ToString("D");
        if (!Guid.TryParseExact(id, "D", out _)) throw new IOException("Megaload did not provide the file ID.");
        if (file.Size.HasValue && Number(info, "size") is { } current && file.Size.Value != current)
            throw new InvalidDataException("The Megaload file size changed.");
        if (Number(profile, "waitSeconds") is long seconds && seconds > 0)
            await Task.Delay(TimeSpan.FromSeconds(seconds <= 3600 ? seconds : throw new IOException("Megaload asked for a longer wait.")), token);
        var ticket = await RequestMegaload("Desktop.ashx?action=download_ticket", bearer, new Dictionary<string, object> { ["fileId"] = id }, token);
        var address = ReadMediaLink(MegaloadOrigin, Get(ticket, "downloadUrl"));
        if (address == null) throw new IOException("Megaload did not return a downloadable file.");
        return new DownloadFile { Name = file.Name, Url = address, Size = Number(info, "size") ?? file.Size, Category = file.Category,
            HttpPolicy = MegaloadPolicy(profile) };
    }
}
