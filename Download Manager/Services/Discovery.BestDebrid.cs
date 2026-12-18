using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string BestDebrid = "bestdebrid.com";
    private static readonly Uri BestDebridApi = new("https://bestdebrid.com/api/v1/");
    private const string BestDebridHistory = "downloadsHistory?num=300";
    private sealed class BestDebridPasswordRequired() : IOException("BestDebrid requires the file password.");

    private static string BestDebridKey(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: BestDebrid }) return null;
        string key = account.Secret()?.Trim();
        return key is { Length: > 0 and <= 512 } && key.All(character => character is >= '!' and <= '~') ? key : null;
    }

    private async Task<Dictionary<string, object>> ReadBestDebrid(string operation, SavedAccount account, CancellationToken token,
        Dictionary<string, string> fields = null)
    {
        string key = BestDebridKey(account) ?? throw new IOException("Enter the BestDebrid API key from your account profile.");
        using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post,
            new Uri(BestDebridApi, operation));
        request.Headers.TryAddWithoutValidation("Authorization", key);
        request.Headers.Accept.ParseAdd("application/json");
        if (fields != null) request.Content = new FormUrlEncodedContent(fields);
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new IOException("BestDebrid rejected the API key or the account lacks access.");
        if (!response.IsSuccessStatusCode) throw new IOException($"BestDebrid returned HTTP {(int)response.StatusCode}.");
        var result = Parse(await ReadText(response.Content, token));
        long? status = Number(result, "error");
        if (status == 0) return result;
        if (operation == BestDebridHistory && result != null && !result.ContainsKey("error") &&
            result.Keys.All(key => int.TryParse(key, out _))) return result;
        string message = Get(result, "message") ?? "";
        if (operation == "generateLink" && status == 1 &&
            message.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0 &&
            message.IndexOf("API key", StringComparison.OrdinalIgnoreCase) < 0)
            throw new BestDebridPasswordRequired();
        throw new IOException(status switch
        {
            1 => "BestDebrid rejected the API key, link, or file password.",
            3 => "BestDebrid does not support this link for the selected account.",
            4 or 21 => "This BestDebrid request requires a premium account.",
            9 or 19 or 121 => "BestDebrid reached the account or file host's download limit.",
            55 => "BestDebrid is temporarily unavailable.",
            122 => "BestDebrid is still preparing other links. Try again shortly.",
            _ => status.HasValue ? $"BestDebrid rejected the request (code {status})." : "BestDebrid did not return a valid response."
        });
    }

    private async Task CheckBestDebridAccount(SavedAccount account, CancellationToken token)
    {
        var profile = await ReadBestDebrid("user", account, token);
        if (string.IsNullOrEmpty(Get(profile, "username"))) throw new IOException("BestDebrid did not return an account profile.");
        account.EngineStatus = ArdFlag(profile, "premium") ? "Premium account" : "Free account";
    }

    private static bool IsBestDebridDelivery(Uri address) =>
        address is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } && IsHost(address, BestDebrid);

    private static bool IsBestDebridOriginal(Uri address) => IsDebridPublicLink(address) && !IsHost(address, BestDebrid);

    private async Task<(Uri Link, string Name)> GenerateBestDebridLink(Uri source, SavedAccount account, CancellationToken token,
        string password = null)
    {
        if (!IsDebridPublicLink(source)) throw new IOException("Enter a public file URL for BestDebrid.");
        var fields = new Dictionary<string, string> { ["link"] = source.AbsoluteUri };
        if (!string.IsNullOrEmpty(password)) fields["pass"] = password;
        var response = await ReadBestDebrid("generateLink", account, token, fields);
        if (!Uri.TryCreate(Get(response, "link"), UriKind.Absolute, out var delivery) || !IsBestDebridDelivery(delivery))
            throw new IOException("BestDebrid did not provide a secure link on its download servers.");
        string filename = Get(response, "filename") ?? Uri.UnescapeDataString(delivery.Segments.Last().Trim('/'));
        return (delivery, FileNames.Safe(filename));
    }

    internal async Task<IReadOnlyList<Package>> DiscoverViaBestDebrid(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string password = null;
        var sources = new[] { source };
        if (IsBestDebridOriginal(source) &&
            (IsHost(source, "gofile.io") && source.AbsolutePath.StartsWith("/d/", StringComparison.OrdinalIgnoreCase) ||
             IsHost(source, "mega.nz") && source.AbsolutePath.StartsWith("/folder/", StringComparison.OrdinalIgnoreCase) ||
             IsHost(source, "terabox.com") && source.AbsolutePath.StartsWith("/s/", StringComparison.OrdinalIgnoreCase) ||
             IsHost(source, "youtube.com") && source.AbsolutePath.Equals("/playlist", StringComparison.OrdinalIgnoreCase)))
        {
            var folder = await ReadBestDebrid("hostfolder", account, token, new() { ["link"] = source.AbsoluteUri });
            if (!folder.TryGetValue("message", out var message) || message is not System.Collections.IList links)
                throw new IOException("BestDebrid did not return a folder listing.");
            sources = links.OfType<string>()
                .Select(link => Uri.TryCreate(link, UriKind.Absolute, out var address) ? address : null)
                .Where(IsBestDebridOriginal).Distinct().ToArray();
            if (sources.Length == 0) throw new IOException("BestDebrid did not find downloadable files in the folder.");
        }
        var package = new Package { Source = source, Destination = destination, Name = source.Host, Account = account };
        foreach (var item in sources)
        {
            Uri delivery;
            string name;
            try { (delivery, name) = await GenerateBestDebridLink(item, account, token, password); }
            catch (BestDebridPasswordRequired) when (!token.IsCancellationRequested && RequestAllsyncPassword != null)
            {
                password = await RequestAllsyncPassword(BestDebrid, token);
                if (string.IsNullOrEmpty(password)) throw;
                (delivery, name) = await GenerateBestDebridLink(item, account, token, password);
            }
            if (sources.Length == 1) package.Name = name;
            package.Files.Add(new DownloadFile
            {
                Name = name, Url = item, Category = FileNames.Category(name), RequiresAccount = true,
                BestDebridFile = new BestDebridFile(account.Name, delivery)
                {
                    ProtectedPassword = password == null ? null : SavedAccount.ProtectValue(password)
                },
                HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
            });
        }
        return new[] { package };
    }

    private async Task<DownloadFile> ResolveQueuedBestDebrid(DownloadFile file, Uri source, SavedAccount account,
        CancellationToken token)
    {
        if (BestDebridKey(account) == null || file.FileAccount?.Matches(account) == false || file.Size is not > 0 || file.HasEstimatedSize ||
            file.BestDebridFile is { } saved && !string.Equals(saved.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var properties = ReadQueuedProperties(file);
        var retained = ReadQueuedStreamPages(file, source, IsBestDebridOriginal).Take(2).ToArray();
        var original = IsBestDebridOriginal(file.Url) ? file.Url : retained.Length == 1 ? retained[0] : null;
        try
        {
            string protectedPassword = file.BestDebridFile?.ProtectedPassword;
            if (protectedPassword == null && Get(properties, "downloadPassword") is { Length: > 0 and <= 1024 } savedPassword)
                protectedPassword = SavedAccount.ProtectValue(savedPassword);
            var cached = file.BestDebridFile?.Delivery ?? file.Url;
            if (original == null && IsBestDebridDelivery(cached))
            {
                try
                {
                    var history = await ReadBestDebrid(BestDebridHistory, account, token);
                    var originals = history.Values.OfType<Dictionary<string, object>>()
                        .Where(entry => Uri.TryCreate(Get(entry, "link"), UriKind.Absolute, out var link) &&
                            link == cached && string.Equals(Get(entry, "name"), file.Name, StringComparison.OrdinalIgnoreCase))
                        .Select(entry => Uri.TryCreate(Get(entry, "original"), UriKind.Absolute, out var address) ? address : null)
                        .Where(IsBestDebridOriginal).Distinct().Take(2).ToArray();
                    if (originals.Length == 1) original = originals[0];
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is IOException or InvalidDataException or HttpRequestException or TimeoutException)
                { }
            }
            Uri link;
            if (original == null)
            {
                if (!IsBestDebridDelivery(cached)) return null;
                link = cached;
            }
            else
            {
                var renewed = await GenerateBestDebridLink(original, account, token, SavedAccount.ReadProtectedValue(protectedPassword));
                if (!string.Equals(file.Name, renewed.Name, StringComparison.OrdinalIgnoreCase)) return null;
                link = renewed.Link;
            }
            using var probe = await DownloadBestDebrid(link, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token);
            if (probe.StatusCode != HttpStatusCode.PartialContent || IsUnexpectedHtml(probe, file) ||
                probe.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range || range.Length != file.Size ||
                (original == null && (!HasAnonymousAttachment(probe) ||
                    !string.Equals(AnonymousAttachment(probe).Name, file.Name, StringComparison.OrdinalIgnoreCase))))
                return null;
            return new DownloadFile
            {
                Url = original ?? cached, Name = file.Name, Size = file.Size, Category = file.Category, RelativeFolder = file.RelativeFolder,
                Checksum = ReadQueuedChecksum(file), RequiresAccount = true,
                FileAccount = new DownloadAccount(account.Provider, account.Name),
                BestDebridFile = new BestDebridFile(account.Name, link) { ProtectedPassword = protectedPassword },
                HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
            };
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> OpenBestDebrid(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var selection = file.BestDebridFile;
        if (BestDebridKey(account) == null || !string.Equals(selection.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved BestDebrid account for this download.");

        var link = selection.Delivery;
        string password = SavedAccount.ReadProtectedValue(selection.ProtectedPassword);
        if (!IsBestDebridDelivery(link))
            link = await Renew();
        var response = await DownloadBestDebrid(link, range, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            response.Dispose();
            link = await Renew();
            response = await DownloadBestDebrid(link, range, token);
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("BestDebrid returned a page instead of the file.");
        }
        response = RequireSavedDeliverySize(response, file, "BestDebrid");
        if (response.IsSuccessStatusCode) file.BestDebridFile = selection with { Delivery = link };
        return response;

        async Task<Uri> Renew()
        {
            if (!IsBestDebridOriginal(file.Url)) throw new IOException("The cached BestDebrid link expired. Add the original source link to renew it.");
            return (await GenerateBestDebridLink(file.Url, account, token, password)).Link;
        }
    }

    private Task<HttpResponseMessage> DownloadBestDebrid(Uri url, Action<HttpRequestMessage, Uri> range, CancellationToken token) =>
        GetFollowing(url, token, (request, address) =>
        {
            if (!IsBestDebridDelivery(address)) throw new InvalidDataException("The file redirected outside BestDebrid's delivery service.");
            range(request, address);
        });
}
