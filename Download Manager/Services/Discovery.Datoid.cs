using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Datoid = "datoid.cz";
    internal const string Pornoid = "pornoid.cz";
    private static readonly Uri DatoidApi = new("https://api.datoid.cz/v1/");
    private static readonly string[] DatoidDomains = { Datoid, "datoid.sk", "datoid.com", Pornoid, "pornoid.sk" };
    private static readonly Regex DatoidFilePath = new(
        @"\A/(?<id>[a-zA-Z0-9]{2,40})(?:/[^/]+)?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DatoidFolderPath = new(
        @"\A/slozka/[a-zA-Z0-9]+/[a-zA-Z0-9]+/?\z", RegexOptions.CultureInvariant);
    private readonly ConcurrentDictionary<SavedAccount, (string Secret, string Token)> datoidTokens = new();

    private static string DatoidSite(Uri address) =>
        DatoidDomains.FirstOrDefault(domain => IsPostVideoAddress(address, domain));

    internal static bool IsDatoidShare(Uri address) => DatoidSite(address) != null &&
        (IsDatoidFile(address) || DatoidFolderPath.IsMatch(address.AbsolutePath));

    private static bool IsDatoidFile(Uri address) => DatoidSite(address) != null && DatoidFilePath.IsMatch(address.AbsolutePath) &&
        address.Segments[1].Trim('/').ToLowerInvariant() is not
            ("prihlaseni" or "registrace" or "slozka" or "download" or "detail" or "premium" or "api");

    private static bool IsDatoidDelivery(Uri address) => address is { Scheme: "https" } &&
        DatoidSite(address) != null && address.AbsolutePath.StartsWith("/download/", StringComparison.Ordinal);

    private static Uri DatoidSecure(Uri address)
    {
        string host = address.Host is "datoid.sk" or "www.datoid.sk" ? Datoid : address.Host;
        return new UriBuilder(address) { Scheme = "https", Host = host, Port = -1, Fragment = "" }.Uri;
    }

    private async Task<(HttpStatusCode Status, Dictionary<string, object> Data)> ReadDatoid(string path, CancellationToken token,
        Dictionary<string, string> fields = null)
    {
        using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, new Uri(DatoidApi, path));
        request.Headers.Accept.ParseAdd("application/json");
        if (fields != null) request.Content = new FormUrlEncodedContent(fields);
        try
        {
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) return (response.StatusCode, null);
            return (response.StatusCode, Parse(await ReadText(response.Content, token)));
        }
        catch (HttpRequestException) when (!token.IsCancellationRequested) { throw new IOException("Datoid's API could not be reached."); }
        catch (ArgumentException) { throw new IOException("Datoid returned an invalid API response."); }
    }

    private async Task<string> OpenDatoidAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Datoid or Pornoid } || string.IsNullOrWhiteSpace(account.Name) ||
            string.IsNullOrWhiteSpace(account.ProtectedSecret)) throw new IOException("Enter your Datoid account email and password.");
        if (datoidTokens.TryGetValue(account, out var saved) && saved.Secret == account.ProtectedSecret) return saved.Token;
        string secret = account.ProtectedSecret;
        var (_, login) = await ReadDatoid("login", token, new() { ["email"] = account.Name, ["password"] = account.Secret() });
        string access = Get(login, "token");
        if (!ArdFlag(login, "success") || !ValidPortalToken(access)) throw new IOException("Datoid did not accept the saved credentials.");
        datoidTokens[account] = (secret, access);
        return access;
    }

    private async Task<Dictionary<string, object>> ReadDatoidMember(string path, string query, SavedAccount account, CancellationToken token)
    {
        string access = await OpenDatoidAccount(account, token);
        var (status, result) = await ReadDatoid(path + "?token=" + Uri.EscapeDataString(access) + query, token);
        if (status == HttpStatusCode.Unauthorized)
        {
            datoidTokens.TryRemove(account, out _);
            access = await OpenDatoidAccount(account, token);
            (status, result) = await ReadDatoid(path + "?token=" + Uri.EscapeDataString(access) + query, token);
        }
        if (result == null || Get(result, "error") != null)
        {
            if (string.Equals(Get(result, "error"), "Lack of credits", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Datoid has insufficient download credits. Use the browser download option.");
            throw new IOException($"Datoid did not authorize this operation (HTTP {(int)status}).");
        }
        return result;
    }

    private async Task CheckDatoidAccount(SavedAccount account, CancellationToken token)
    {
        var profile = await ReadDatoidMember("get-user-details", "", account, token);
        long? credits = Number(profile, "credits");
        account.EngineStatus = credits.HasValue ? $"Signed in · {credits.Value} credits" : "Signed in";
    }

    private async Task<Package> DiscoverDatoid(Uri source, string destination, SavedAccount account, bool expandFolders,
        CancellationToken token)
    {
        if (!IsDatoidShare(source)) return null;
        var page = DatoidSecure(source);
        bool folder = DatoidFolderPath.IsMatch(page.AbsolutePath);
        if (folder && !expandFolders) return null;
        if (account != null && account.Provider is not (Datoid or Pornoid)) return null;
        var (_, data) = await ReadDatoid((folder ? "getfilesoffolder" : "get-file-details") +
            "?url=" + Uri.EscapeDataString(page.AbsoluteUri), token);
        if (data == null || Get(data, "error") != null) return null;
        string title = Get(data, "name") ?? Get(data, "folder_name");
        var package = new Package { Source = page, Destination = destination, Account = account,
            Name = string.IsNullOrWhiteSpace(title) ? null : FileNames.Safe(title) };
        var seen = new HashSet<Uri>();
        foreach (var item in ArdObjects(data, "files"))
        {
            Uri url = page;
            if (folder)
            {
                if (!Uri.TryCreate(page, Get(item, "url") ?? "", out url) || !IsDatoidFile(url)) continue;
                url = DatoidSecure(url);
            }
            if (!seen.Add(url)) continue;
            string name = Get(item, "filename") ?? Get(item, "name");
            if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(url.Segments.Last().Trim('/'));
            name = FileNames.Safe(name);
            package.Files.Add(new DownloadFile
            {
                Url = url, Name = name, Category = FileNames.Category(name), Size = Number(item, "filesize_bytes"),
                DatoidFile = new DatoidDownload(account?.Name) { Provider = account?.Provider }, RequiresAccount = account != null,
                HttpPolicy = new SavedHttpPolicy(Resume: account != null, Parallel: false, RequestIntervalMilliseconds: 0)
            });
        }
        if (package.Files.Count == 0) return null;
        package.Name ??= folder ? page.Segments.Last().Trim('/') : package.Files[0].Name;
        if (!folder && account == null && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsDatoidDelivery(selected))
            {
                var direct = await DiscoverHttpAttachment(page, selected, destination, token, IsDatoidDelivery, getOnUnsupportedHead: true);
                if (direct != null)
                {
                    var file = direct.Files[0];
                    file.DatoidFile = new DatoidDownload { ProtectedDelivery = SavedAccount.ProtectValue(selected.AbsoluteUri) };
                    file.Url = page;
                    file.HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0);
                    return direct;
                }
            }
            throw new IOException("Select the Datoid download link after completing the browser step.");
        }
        return package;
    }

    private async Task<Uri> ResolveDatoid(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var saved = file.DatoidFile;
        if (saved.AccountName == null)
        {
            if (Uri.TryCreate(SavedAccount.ReadProtectedValue(saved.ProtectedDelivery), UriKind.Absolute, out var guest) && IsDatoidDelivery(guest))
                return guest;
            if (RequestBrowserLink == null) throw new IOException("Open the Datoid share and complete the browser download step.");
            var (selected, _) = await RequestBrowserLink(file.Url, token);
            token.ThrowIfCancellationRequested();
            if (!IsDatoidDelivery(selected)) throw new IOException("Select the published Datoid download link.");
            var package = await DiscoverHttpAttachment(file.Url, selected, "", token, IsDatoidDelivery, getOnUnsupportedHead: true);
            if (package?.Files.SingleOrDefault() is not { } candidate ||
                !string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase) ||
                file.Size.HasValue && !file.HasEstimatedSize && candidate.Size != file.Size)
                throw new IOException("Select the original Datoid file to continue the download.");
            saved.ProtectedDelivery = SavedAccount.ProtectValue(selected.AbsoluteUri);
            return selected;
        }
        if (!string.Equals(account?.Name, saved.AccountName, StringComparison.OrdinalIgnoreCase) ||
            account?.Provider is not (Datoid or Pornoid) || saved.Provider != null && saved.Provider != account.Provider)
            throw new IOException("Select the saved Datoid account for this file.");
        if (Uri.TryCreate(SavedAccount.ReadProtectedValue(saved.ProtectedDelivery), UriKind.Absolute, out var cached) && IsDatoidDelivery(cached))
            return cached;
        var result = await ReadDatoidMember("get-download-link", "&url=" + Uri.EscapeDataString(file.Url.AbsoluteUri), account, token);
        if (!Uri.TryCreate(WebUtility.HtmlDecode(Get(result, "download_link")), UriKind.Absolute, out var issued) ||
            DatoidSite(issued) == null || !IsDatoidDelivery(DatoidSecure(issued)))
            throw new IOException("Datoid did not return a secure download link.");
        var delivery = DatoidSecure(issued);
        saved.ProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
        return delivery;
    }

    private async Task<DownloadFile> ResolveQueuedDatoid(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        string checksum = ReadQueuedChecksum(saved);
        var properties = ReadQueuedProperties(saved);
        var main = DirectHttpAddress(Get(properties, "mainlink"));
        var page = IsDatoidFile(saved.Url) ? saved.Url : IsDatoidFile(source) ? source : IsDatoidFile(main) ? main :
            (ReadQueuedStreamPages(saved, source, IsDatoidFile) is { Length: 1 } originals ? originals[0] : null);
        if (account == null)
        {
            var delivery = Uri.TryCreate(SavedAccount.ReadProtectedValue(saved.DatoidFile?.ProtectedDelivery), UriKind.Absolute, out var stored) &&
                IsDatoidDelivery(stored) ? stored : DirectHttpAddress(saved.Url?.OriginalString);
            if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
            var package = IsDatoidDelivery(delivery)
                ? await DiscoverHttpAttachment(page ?? delivery, delivery, destination, token,
                    IsDatoidDelivery, getOnUnsupportedHead: true)
                : null;
            var direct = package?.Files.SingleOrDefault();
            if (direct == null && page != null && RequestBrowserLink != null)
            {
                package = await DiscoverDatoid(page, destination, null, false, token);
                direct = package?.Files.SingleOrDefault();
                if (!Uri.TryCreate(SavedAccount.ReadProtectedValue(direct?.DatoidFile?.ProtectedDelivery), UriKind.Absolute, out delivery) ||
                    !IsDatoidDelivery(delivery))
                    return null;
            }
            if (direct?.Size != saved.Size || !string.Equals(saved.Name, direct.Name, StringComparison.OrdinalIgnoreCase)) return null;
            using var probe = await GetFollowing(delivery, token, (request, address) =>
            {
                if (!IsDatoidDelivery(address)) throw new InvalidDataException("Datoid redirected outside its download service.");
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            });
            bool resume = probe.StatusCode == HttpStatusCode.PartialContent &&
                probe.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range && range.Length == saved.Size &&
                probe.Content.Headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase)) &&
                !IsUnexpectedHtml(probe, direct);
            direct.HttpPolicy = new SavedHttpPolicy(Resume: resume, Parallel: false, RequestIntervalMilliseconds: 0);
            direct.RelativeFolder = saved.RelativeFolder;
            if (page != null)
            {
                direct.Url = DatoidSecure(page);
                direct.DatoidFile = new DatoidDownload { ProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri) };
            }
            return RestoreIdentifiedQueuedFile(saved, direct, checksum);
        }
        if (account is not { Enabled: true, Provider: Datoid or Pornoid } || page == null || saved.FileAccount?.Matches(account) == false ||
            saved.DatoidFile?.AccountName is { } name && !string.Equals(account.Name, name, StringComparison.OrdinalIgnoreCase) ||
            saved.DatoidFile?.Provider is { } provider && provider != account.Provider)
            return null;
        var listing = await DiscoverDatoid(page, destination, account, false, token);
        var current = listing?.Files.SingleOrDefault();
        if (current != null)
        {
            current.RelativeFolder = saved.RelativeFolder;
            BindFileToAccount(current, account);
        }
        return current?.Size is > 0 && string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase)
            ? RestoreIdentifiedQueuedFile(saved, current, checksum) : null;
    }

    private async Task<HttpResponseMessage> OpenDatoid(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var saved = file.DatoidFile;
        await saved.Gate.WaitAsync(token);
        try
        {
            bool hadCachedDelivery = !string.IsNullOrWhiteSpace(saved.ProtectedDelivery);
            var response = await OpenDelivery(await ResolveDatoid(file, account, token));
            if (hadCachedDelivery && response.StatusCode is (HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.NotFound or HttpStatusCode.Unauthorized))
            {
                response.Dispose();
                saved.ProtectedDelivery = null;
                response = await OpenDelivery(await ResolveDatoid(file, account, token));
            }
            Task<HttpResponseMessage> OpenDelivery(Uri delivery) => GetFollowing(delivery, token, (request, target) =>
            {
                if (!IsDatoidDelivery(target)) throw new InvalidDataException("Datoid redirected outside its download service.");
                range(request, target);
            });
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.NotFound or HttpStatusCode.Unauthorized)
                saved.ProtectedDelivery = null;
            var headers = response.Content?.Headers;
            long? length = headers?.ContentRange?.Length ??
                (response.StatusCode == HttpStatusCode.OK ? headers?.ContentLength : null);
            if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
                length.HasValue && file.Size.HasValue && !file.HasEstimatedSize && length != file.Size))
            {
                using (response) throw new IOException("Datoid returned a different file or an unavailable download.");
            }
            return response;
        }
        finally { saved.Gate.Release(); }
    }
}
