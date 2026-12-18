using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string CopyCase = "copycase.com";
    private const string Uxlo = "uxlo.com";
    private static readonly Regex CopyCaseFilePath = new(
        @"\A/(?:(?:file|download)/|folder/(?<folder>[A-Za-z0-9]+)/file/)(?<id>[A-Za-z0-9]{16})(?:/[^/]+)?/?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex CopyCaseFolderPath = new(
        @"\A/folder/(?<path>[a-zA-Z0-9]+(?:/folder/[a-zA-Z0-9]+)?)/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CopyCaseKey = new(@"\A[a-zA-Z0-9]{1,100}\z", RegexOptions.CultureInvariant);
    internal Func<string, CancellationToken, Task<string>> RequestCopyCasePassword { get; set; }

    private static string CopyCaseDomain(Uri address) => IsPostVideoAddress(address, CopyCase) ? CopyCase :
        IsPostVideoAddress(address, Uxlo) ? Uxlo : null;

    private static string CopyCaseEndpoint(Match file)
    {
        string id = file.Groups["id"].Value;
        return file.Groups["folder"].Success
            ? "file-folders/" + file.Groups["folder"].Value + "/file/" + id : "files/" + id;
    }

    private async Task<(HttpStatusCode Status, Dictionary<string, object> Body)> ReadCopyCase(
        string site, string path, string credential, CancellationToken token, object data = null)
    {
        using var request = new HttpRequestMessage(data == null ? HttpMethod.Get : HttpMethod.Post,
            new Uri("https://" + site + "/api/v1/" + path));
        request.Headers.Accept.ParseAdd("application/json");
        if (credential != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        if (data != null)
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(data), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("CopyCase is limiting requests. Try again later.");
        if (response.Content.Headers.ContentType?.MediaType != "application/json") return (response.StatusCode, null);
        try { return (response.StatusCode, Parse(await ReadText(response.Content, token))); }
        catch (ArgumentException) { throw new IOException("CopyCase returned an invalid response."); }
    }

    private async Task<string> CopyCaseCredential(SavedAccount account, string site, CancellationToken token)
    {
        if (account == null) return null;
        if (!account.Enabled || account.Provider != site) throw new IOException("Select the account saved for this CopyCase site.");
        string secret = account.Secret()?.Trim();
        if (secret?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
        {
            string credential = secret.Substring(7).Trim();
            if (ValidPortalToken(credential)) return credential;
            throw new IOException("CopyCase requires a valid bearer token.");
        }
        if (string.IsNullOrEmpty(account.Name) || string.IsNullOrEmpty(secret))
            throw new IOException("Enter the CopyCase login or a bearer token.");
        var (_, login) = await ReadCopyCase(site, "auth/login", null, token, new { email = account.Name, password = secret });
        string key = Get(login, "token");
        if (ValidPortalToken(key)) return key;
        if (ArdFlag(login, "captcha") || Get(login, "status") == "two_factor_auth")
            throw new IOException("Complete CopyCase sign-in in your browser and enter the resulting bearer token.");
        throw new IOException("CopyCase did not accept the saved credentials.");
    }

    private async Task CheckCopyCaseAccount(SavedAccount account, CancellationToken token)
    {
        string key = await CopyCaseCredential(account, account.Provider, token);
        var (_, profile) = await ReadCopyCase(account.Provider, "account", key, token);
        if (Map(profile, "me") is not { Count: > 0 }) throw new IOException("CopyCase did not accept the saved session.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Package> DiscoverCopyCase(Uri source, string destination, SavedAccount account, CancellationToken token,
        bool allowPasswordPrompt = true, string protectedPassword = null)
    {
        string site = CopyCaseDomain(source);
        if (site == null) return null;
        var single = CopyCaseFilePath.Match(source.AbsolutePath);
        var folder = CopyCaseFolderPath.Match(source.AbsolutePath);
        if (!single.Success && !folder.Success) return null;
        string credential = await CopyCaseCredential(account, site, token);
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (single.Success)
        {
            string endpoint = CopyCaseEndpoint(single);
            string password = SavedAccount.ReadProtectedValue(protectedPassword);
            var (status, result) = await ReadCopyCase(site,
                password == null ? endpoint : endpoint + "?password=" + Uri.EscapeDataString(password), credential, token);
            var item = Map(result, "data");
            if (item == null && allowPasswordPrompt && RequestCopyCasePassword != null &&
                (status == HttpStatusCode.Forbidden || Get(result, "error") == "password_required"))
            {
                password = await RequestCopyCasePassword(single.Groups["id"].Value, token);
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(password)) return null;
                (_, result) = await ReadCopyCase(site, endpoint + "?password=" + Uri.EscapeDataString(password), credential, token);
                item = Map(result, "data");
                if (item != null) protectedPassword = SavedAccount.ProtectValue(password);
            }
            if (item == null || Get(item, "status") == "deleted") return null;
            AddCopyCaseFile(package, source, item, null, protectedPassword, account, Get(result, "error") == "password_required");
        }
        else
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            await ReadCopyCaseFolder(package, site, folder.Groups["path"].Value, null, protectedPassword, seen, credential, account, token,
                allowPasswordPrompt);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static void AddCopyCaseFile(Package package, Uri source, Dictionary<string, object> item, string folder,
        string password, SavedAccount account, bool needsPassword)
    {
        string name = Get(item, "name");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = FileNames.Safe(name);
        if (package.Name == null) package.Name = name;
        var file = new DownloadFile { Url = source, Name = name, Size = Number(item, "size"), Category = FileNames.Category(name) };
        package.Files.Add(file);
        file.RelativeFolder = folder;
        file.CopyCaseFile = new CopyCaseDownload(account?.Name, account?.Provider, password, needsPassword);
        file.RequiresAccount = account != null;
        file.HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0);
    }

    private async Task ReadCopyCaseFolder(Package package, string site, string path, string parent, string protectedPassword,
        HashSet<string> seen, string credential, SavedAccount account, CancellationToken token, bool allowPasswordPrompt)
    {
        if (!seen.Add(path) || seen.Count > 10000) return;
        string label = null;
        int pages = 1;
        for (int page = 1; page <= pages; page++)
        {
            token.ThrowIfCancellationRequested();
            string endpoint = "file-folders/" + path + "?page=" + page;
            string password = SavedAccount.ReadProtectedValue(protectedPassword);
            var (status, result) = await ReadCopyCase(site, endpoint + CopyCasePasswordQuery(password), credential, token);
            if (status == HttpStatusCode.Forbidden && allowPasswordPrompt && RequestCopyCasePassword != null)
            {
                password = await RequestCopyCasePassword(path, token);
                if (string.IsNullOrEmpty(password)) throw new IOException("CopyCase requires a folder password.");
                (status, result) = await ReadCopyCase(site, endpoint + CopyCasePasswordQuery(password), credential, token);
                if (status == HttpStatusCode.Forbidden) throw new IOException("CopyCase did not accept the folder password.");
                protectedPassword = SavedAccount.ProtectValue(password);
            }
            if (status == HttpStatusCode.Forbidden)
            {
                if (!allowPasswordPrompt) return;
                throw new IOException("CopyCase requires a folder password.");
            }
            var metadata = Map(result, "data");
            if (metadata == null) return;
            if (label == null)
            {
                string name = FileNames.Safe(Get(metadata, "name") ?? path.Split('/').Last());
                label = parent == null ? name : Path.Combine(parent, name);
                if (package.Name == null) package.Name = name;
            }
            pages = (int)Math.Min(Number(Map(result, "pagination"), "pages") ?? 1, 10000);
            foreach (var item in ArdObjects(result, "files"))
            {
                string folderId = Get(item, "folder_share_key") ?? path.Split('/').Last();
                string fileId = Get(item, "key") ?? "";
                if (!CopyCaseKey.IsMatch(folderId) || !CopyCaseKey.IsMatch(fileId) || fileId.Length != 16) continue;
                var source = new Uri($"https://{site}/folder/{folderId}/file/{fileId}");
                if (seen.Add(source.AbsoluteUri)) AddCopyCaseFile(package, source, item, label, protectedPassword, account, false);
            }
            foreach (var child in ArdObjects(result, "subfolders"))
            {
                string folderId = Get(child, "folder_share_key") ?? path.Split('/').Last();
                string childId = Get(child, "key") ?? "";
                if (!CopyCaseKey.IsMatch(folderId) || !CopyCaseKey.IsMatch(childId)) continue;
                await ReadCopyCaseFolder(package, site, folderId + "/folder/" + childId, label, protectedPassword,
                    seen, credential, account, token, allowPasswordPrompt);
            }
        }
    }

    private static string CopyCasePasswordQuery(string password) =>
        password == null ? "" : "&password=" + Uri.EscapeDataString(password);

    private async Task<HttpResponseMessage> OpenCopyCase(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string site = CopyCaseDomain(file.Url);
        if (site == null || !CopyCaseFilePath.Match(file.Url.AbsolutePath).Success)
            throw new IOException("The saved CopyCase file link is invalid.");
        var saved = file.CopyCaseFile;
        if (saved.AccountName != null && (account?.Provider != saved.Provider ||
            !string.Equals(saved.AccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved account for this CopyCase file.");
        string credential = await CopyCaseCredential(account, site, token);
        string endpoint = CopyCaseEndpoint(CopyCaseFilePath.Match(file.Url.AbsolutePath)) + "/download";
        string password = SavedAccount.ReadProtectedValue(saved.ProtectedPassword);
        if (password == null && saved.NeedsPassword && RequestCopyCasePassword != null)
            password = await RequestCopyCasePassword(file.Name, token);
        var (status, result) = await ReadCopyCase(site, endpoint, credential, token, new { password });
        if ((status == HttpStatusCode.Forbidden || Get(result, "error") == "password_required") && RequestCopyCasePassword != null)
        {
            password = await RequestCopyCasePassword(file.Name, token);
            if (string.IsNullOrEmpty(password)) throw new IOException("CopyCase requires a file password.");
            (_, result) = await ReadCopyCase(site, endpoint, credential, token, new { password });
        }
        if (!Uri.TryCreate(Get(result, "redirect"), UriKind.Absolute, out var address) ||
            address.Scheme != "https" || !IsDebridPublicLink(address))
            throw new IOException("CopyCase did not return a downloadable link.");
        if (password != null) file.CopyCaseFile = saved with { ProtectedPassword = SavedAccount.ProtectValue(password) };
        var response = await GetFollowing(address, token, (request, next) =>
        {
            if (next.Scheme != "https" || !IsDebridPublicLink(next))
                throw new InvalidDataException("CopyCase redirected to an unsupported download address.");
            range(request, next);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("CopyCase returned a page instead of the file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedCopyCase(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || saved.FileAccount?.Matches(account) == false ||
            saved.RequiresAccount && account == null ||
            saved.CopyCaseFile?.AccountName is { } name && (account?.Provider != saved.CopyCaseFile.Provider ||
                !string.Equals(account.Name, name, StringComparison.OrdinalIgnoreCase))) return null;
        string provider = saved.CopyCaseFile?.Provider ?? saved.EngineHost;
        bool IsOriginal(Uri address) => address != null && CopyCaseDomain(address) == provider &&
            (CopyCaseFilePath.IsMatch(address.AbsolutePath) || CopyCaseFolderPath.IsMatch(address.AbsolutePath));
        var original = IsOriginal(saved.Url) ? saved.Url : IsOriginal(source) ? source :
            (ReadQueuedStreamPages(saved, source, IsOriginal).Concat(ReadQueuedDescriptorPages(saved, IsOriginal))
                .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray() is
                { Length: 1 } originals ? originals[0].First() : null);
        if (CopyCaseDomain(original) != provider || account != null && account.Provider != provider) return null;
        var package = await DiscoverCopyCase(original, destination, account, token, allowPasswordPrompt: false,
            protectedPassword: saved.CopyCaseFile?.ProtectedPassword);
        var matches = package?.Files.Where(item => item.Size == saved.Size &&
            string.Equals(item.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(saved.RelativeFolder) || CopyCaseFilePath.IsMatch(original.AbsolutePath) ||
                string.Equals(item.RelativeFolder?.Replace('\\', '/'), saved.RelativeFolder.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var replacement = RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved));
        if (replacement != null && string.IsNullOrWhiteSpace(replacement.RelativeFolder)) replacement.RelativeFolder = saved.RelativeFolder;
        if (replacement?.CopyCaseFile != null && saved.CopyCaseFile?.ProtectedPassword is { } password &&
            original == saved.Url && replacement.Url == saved.Url)
            replacement.CopyCaseFile = replacement.CopyCaseFile with { ProtectedPassword = password };
        return replacement;
    }
}
