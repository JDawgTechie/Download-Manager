using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Ddownload = "ddownload.com";

    private static readonly Uri DdownloadAccountInfo = new("https://api-v2.ddownload.com/api/account/info");
    private static readonly Regex DdownloadKey = new(@"\A[a-zA-Z0-9_~-]{16,256}\z");
    private readonly ConditionalWeakTable<DownloadFile, SemaphoreSlim> ddownloadRenewal = new();
    private static readonly string[] DdownloadHosts = { "ddownload.com", "ddl.to", "ddl.ch" };

    internal static bool IsDdownloadBrowserAccount(SavedAccount account) =>
        account?.Provider == Ddownload && string.IsNullOrEmpty(account.ProtectedDdownloadKey);

    internal static string ReadDdownloadApiKeyEntry(string value)
    {
        string key = value?.Trim() ?? "";
        if (key.StartsWith("key:", StringComparison.OrdinalIgnoreCase)) key = key.Substring(4).Trim();
        return DdownloadKey.IsMatch(key) ? key : null;
    }

    private async Task CheckDdownloadAccount(SavedAccount account, CancellationToken token)
    {
        if (IsDdownloadBrowserAccount(account))
            throw new InvalidDataException("Sign in to DDownload in your browser when selecting the file.");
        string key = SavedAccount.ReadProtectedValue(account.ProtectedDdownloadKey);
        if (!DdownloadKey.IsMatch(key))
            throw new InvalidDataException("Enter a valid DDownload API key.");

        var address = new UriBuilder(DdownloadAccountInfo) { Query = "key=" + Uri.EscapeDataString(key) }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        Dictionary<string, object> data;
        try
        {
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode)
                throw new InvalidDataException((int)response.StatusCode == 429
                    ? "DDownload is limiting account requests. Try again later."
                    : $"DDownload returned HTTP {(int)response.StatusCode} during the account check.");
            data = ReadProviderJsonObject(await ReadText(response.Content, token));
        }
        catch (HttpRequestException) when (!token.IsCancellationRequested)
        {
            throw new InvalidDataException("DDownload did not respond to the account check.");
        }

        var profile = Map(data, "result");
        if (Number(data, "status") != 200 || string.IsNullOrWhiteSpace(Get(profile, "email")))
            throw new InvalidDataException("DDownload did not confirm the API key.");

        const string timestamp = "yyyy-MM-dd HH:mm:ss";
        bool ultimate = DateTime.TryParseExact(Get(data, "server_time"), timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var now) &&
            DateTime.TryParseExact(Get(profile, "premium_expire"), timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires) &&
            expires > now;
        account.EngineStatus = ultimate ? "Ultimate" : "API account";
        account.EngineTraffic = null;
        account.EngineUnlimitedTraffic = false;
    }

    internal static bool IsDdownloadShare(Uri address) => address is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(address) && DdownloadHosts.Any(domain => IsHost(address, domain)) && XFileSharePath.IsMatch(address.AbsolutePath);

    private static bool IsDdownloadDelivery(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (DdownloadHosts.Any(domain => IsHost(address, domain)) || IsHost(address, "ucdn.to")) && !IsDdownloadShare(address);

    private async Task<Package> DiscoverDdownload(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsDdownloadShare(source) || RequestBrowserLink == null) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (package, delivery) = await ReadDdownloadAttachment(page, destination, token);
        return BindDdownload(package, page, delivery, account);
    }

    private static Package BindDdownload(Package package, Uri page, Uri delivery, SavedAccount account)
    {
        var bound = account is { Enabled: true, Provider: Ddownload } ? account : null;
        bool verified = bound?.Status == "Connected" &&
            bound.EngineStatus?.IndexOf("ultimate", StringComparison.OrdinalIgnoreCase) >= 0;
        var file = package.Files.Single();
        package.Account = bound;
        file.Url = page;
        file.FFilePage = new PublishedFilePage(Ddownload, page, bound?.Name, null);
        file.RequiresAccount = bound != null;
        file.FileAccount = bound == null ? null : new DownloadAccount(bound.Provider, bound.Name);
        file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
        file.HttpPolicy = new SavedHttpPolicy(Resume: verified, Parallel: verified, RequestIntervalMilliseconds: 0,
            MaximumActiveFiles: verified ? 0 : 1, ProbeRanges: verified);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedDdownload(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize ||
            (saved.RequiresAccount || account != null) && account is not { Enabled: true, Provider: Ddownload } ||
            saved.FileAccount?.Matches(account) == false ||
            saved.FFilePage?.AccountName is { } name && !string.Equals(name, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var properties = ReadQueuedProperties(saved);
        var page = saved.FFilePage?.Page;
        if (!IsDdownloadShare(page))
        {
            var matches = ReadQueuedStreamPages(saved, source, IsDdownloadShare)
                .GroupBy(address => address.AbsolutePath.Split('/')[1], StringComparer.Ordinal).Take(2).ToArray();
            if (matches.Length != 1) return null;
            page = matches[0].First();
        }
        page = new UriBuilder(page) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var legacyKeys = account == null ? new[] { "freelink" } : new[] { "premlink", "freelink2" };
        var deliveries = legacyKeys.Select(key => DirectHttpAddress(Get(properties, key)))
            .Prepend(DirectHttpAddress(saved.Url?.OriginalString))
            .Prepend(DirectHttpAddress(SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery)))
            .Where(IsDdownloadDelivery).Distinct();
        foreach (var delivery in deliveries)
        {
            Package package;
            try
            {
                package = await DiscoverHttpAttachment(page, delivery, destination, token, IsDdownloadDelivery,
                    getOnUnsupportedHead: true, allowInline: true);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or HttpRequestException)
            {
                continue;
            }
            var candidate = package?.Files.SingleOrDefault();
            if (candidate?.Size != saved.Size || !string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase))
                continue;
            BindDdownload(package, page, delivery, account);
            if (await FinalizeQueuedDdownload(saved, candidate, token) is { } restored) return restored;
        }
        if (RequestBrowserLink == null) return null;
        var refreshed = await DiscoverDdownload(page, destination, account, token);
        var selected = refreshed?.Files.SingleOrDefault();
        return selected != null && string.Equals(selected.Name, saved.Name, StringComparison.OrdinalIgnoreCase)
            ? await FinalizeQueuedDdownload(saved, selected, token) : null;
    }

    private async Task<DownloadFile> FinalizeQueuedDdownload(DownloadFile saved, DownloadFile current, CancellationToken token)
    {
        current = RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        if (current == null) return null;
        current.RelativeFolder = saved.RelativeFolder;
        if (current.HttpPolicy.Resume ||
            !Uri.TryCreate(SavedAccount.ReadProtectedValue(current.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var delivery) ||
            !IsDdownloadDelivery(delivery)) return current;
        using var probe = await OpenAdditionalUFile(current, current.Url, delivery, IsDdownloadDelivery, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        if (probe.StatusCode == HttpStatusCode.PartialContent &&
            probe.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } received &&
            received.Length == current.Size &&
            probe.Content.Headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase)) &&
            !IsUnexpectedHtml(probe, current))
            current.HttpPolicy = current.HttpPolicy with { Resume = true, ProbeRanges = true };
        return current;
    }

    private async Task<(Package Package, Uri Delivery)> ReadDdownloadAttachment(Uri page, string destination, CancellationToken token)
    {
        if (RequestBrowserLink == null) throw new IOException("Open the DDownload page to refresh this download.");
        var (delivery, _) = await RequestBrowserLink(page, token);
        token.ThrowIfCancellationRequested();
        if (!IsDdownloadDelivery(delivery))
            throw new IOException("Select the file download link after completing the DDownload browser step.");
        var package = await DiscoverHttpAttachment(page, delivery, destination, token, IsDdownloadDelivery,
            getOnUnsupportedHead: true, allowInline: true);
        if (package == null) throw new IOException("DDownload did not return a downloadable file.");
        return (package, delivery);
    }

    private async Task<HttpResponseMessage> OpenDdownload(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var page = file.FFilePage.Page;
        string accountName = file.FFilePage.AccountName;
        if (!IsDdownloadShare(page) || page.Scheme != "https") throw new IOException("The saved DDownload page is invalid.");
        if (accountName != null && (account is not { Enabled: true, Provider: Ddownload } ||
            !string.Equals(accountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved DDownload account to continue this download.");

        var gate = ddownloadRenewal.GetValue(file, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(token);
        try
        {
            if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var saved) &&
                IsDdownloadDelivery(saved))
            {
                var response = await OpenAdditionalUFile(file, page, saved, IsDdownloadDelivery, range, token);
                if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone))
                    return RequireSavedDeliverySize(response, file, "DDownload");
                response.Dispose();
            }

            var (package, delivery) = await ReadDdownloadAttachment(page, null, token);
            var candidate = package.Files.Single();
            if (!string.Equals(file.Name, candidate.Name, StringComparison.Ordinal) ||
                file.Size == null || file.Size != candidate.Size)
                throw new IOException("Select the original DDownload file to refresh this download.");

            var renewed = RequireSavedDeliverySize(
                await OpenAdditionalUFile(file, page, delivery, IsDdownloadDelivery, range, token), file, "DDownload");
            if (renewed.IsSuccessStatusCode)
                file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
            return renewed;
        }
        finally { gate.Release(); }
    }
}
