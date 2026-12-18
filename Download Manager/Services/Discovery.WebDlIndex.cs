using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string WebDlIndex = "cdn.web-dl.eu.org";
    private static readonly Uri WebDlOrigin = new("https://cdn.web-dl.eu.org/");

    private Task<HttpResponseMessage> ReadWebDlIndex(Uri address, SavedAccount account, CancellationToken token,
        Action<HttpRequestMessage, Uri> range = null, HttpMethod method = null) =>
        GetFollowing(address, token, (request, target) =>
        {
            bool sameHost = IsTakefileOrigin(WebDlOrigin, target);
            if (!sameHost && !(target.Scheme == "https" && IsPostVideoAddress(target, "googleusercontent.com")))
                throw new InvalidDataException("The directory index redirected outside its download service.");
            if (sameHost && account is { Enabled: true, Provider: WebDlIndex } && !string.IsNullOrWhiteSpace(account.Name))
            {
                string password = string.IsNullOrEmpty(account.ProtectedSecret) ? "" : account.Secret();
                string secret = Convert.ToBase64String(Encoding.UTF8.GetBytes(account.Name + ":" + password));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", secret);
            }
            if (sameHost) request.Headers.Referrer = address;
            range?.Invoke(request, target);
        }, method);

    private async Task CheckWebDlIndexAccount(SavedAccount account, CancellationToken token)
    {
        if (!account.Enabled || string.IsNullOrWhiteSpace(account.Name) || account.Name.Contains(":"))
            throw new IOException("Enter the username for the directory index.");
        using var response = await ReadWebDlIndex(WebDlOrigin, account, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"The directory index rejected the account (HTTP {(int)response.StatusCode}).");
        account.EngineStatus = "Signed in";
    }

    private async Task<Package> DiscoverWebDlIndex(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, WebDlIndex) || source.Host != WebDlIndex ||
            account != null && account.Provider != WebDlIndex) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var probe = await ReadWebDlIndex(address, account, token, method: HttpMethod.Head);
        using var retry = probe.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ||
            probe.IsSuccessStatusCode && (!probe.Content.Headers.ContentLength.HasValue ||
                probe.Content.Headers.ContentType?.MediaType == "text/html" && !HasAnonymousAttachment(probe))
            ? await ReadWebDlIndex(address, account, token) : null;
        var response = retry ?? probe;
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new IOException("The directory index requires an authorized account.");
        if (!response.IsSuccessStatusCode || !HasAnonymousAttachment(response) &&
            response.Content.Headers.ContentType?.MediaType is null or "text/html" or "application/json") return null;
        var headers = response.Content.Headers;
        string name = FileNames.Safe(headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"') ??
            Uri.UnescapeDataString(address.Segments.Last().Trim('/')));
        var package = new Package { Name = name, Source = address, Destination = destination, Account = account };
        package.Files.Add(new DownloadFile
        {
            Url = address, Name = name, Category = FileNames.Category(name), Size = headers.ContentLength, RequiresAccount = account != null,
            WebDlAccountName = account?.Name
        });
        return package;
    }

    private async Task<HttpResponseMessage> OpenWebDlIndex(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (file.RequiresAccount && account is not { Enabled: true, Provider: WebDlIndex } ||
            file.WebDlAccountName != null && !string.Equals(file.WebDlAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select an authorized directory index account.");
        var response = await ReadWebDlIndex(file.Url, file.RequiresAccount ? account : null, token, range);
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            file.Size is long expected && (response.Content.Headers.ContentRange?.Length ??
                response.Content.Headers.ContentLength) is long size && size != expected))
        {
            using (response) throw new IOException("The directory index did not return the saved file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedWebDlIndex(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || saved.RequiresAccount && account == null ||
            saved.WebDlAccountName != null && !string.Equals(saved.WebDlAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var original = IsPostVideoAddress(saved.Url, WebDlIndex) ? saved.Url :
            IsPostVideoAddress(saved.Url, "googleusercontent.com") && IsPostVideoAddress(source, WebDlIndex) ? source : null;
        if (original == null) return null;
        var package = await DiscoverWebDlIndex(original, destination, account, token);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }
}
