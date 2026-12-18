using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Civitai = "civitai.com";
    private static readonly Uri CivitaiOrigin = new("https://civitai.com/");
    private static readonly Regex CivitaiPath = new(
        @"\A/(?<kind>models|images|posts|api/download/models)/(?<id>[0-9]{1,18})(?:/[^/]+)?/?\z",
        RegexOptions.CultureInvariant);

    internal static bool IsCivitaiHost(Uri address) => IsPostVideoAddress(address, Civitai) || IsPostVideoAddress(address, "civitai.red");

    private static bool IsCivitaiDownload(Uri address) => IsCivitaiHost(address) &&
        CivitaiPath.Match(address.AbsolutePath).Groups["kind"].Value == "api/download/models";

    private static bool IsCivitaiImage(Uri address) => address is { Scheme: "https" } && IsPostVideoAddress(address, Civitai) &&
        address.Host.StartsWith("image.", StringComparison.Ordinal);

    private static string CivitaiCredential(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: Civitai }) return null;
        string secret = account.Secret()?.Trim();
        return ValidPortalToken(secret) ? secret : null;
    }

    private async Task<Dictionary<string, object>> ReadCivitai(Uri endpoint, string apiKey, CancellationToken token)
    {
        if (!IsTakefileOrigin(CivitaiOrigin, endpoint) || !endpoint.AbsolutePath.StartsWith("/api/v1/", StringComparison.Ordinal))
            throw new InvalidDataException("Civitai provided an unsupported API address.");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        if (apiKey != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new IOException($"The Civitai API returned HTTP {(int)response.StatusCode}.");
        return Parse(await ReadText(response.Content, token));
    }

    private async Task CheckCivitaiAccount(SavedAccount account, CancellationToken token)
    {
        string key = CivitaiCredential(account);
        if (key == null || await ReadCivitai(new Uri(CivitaiOrigin, "api/v1/me"), key, token) is not { Count: > 0 })
            throw new IOException("Civitai did not accept the saved API key.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Package> DiscoverCivitai(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsCivitaiHost(source) || account != null && account.Provider != Civitai) return null;
        var match = CivitaiPath.Match(source.AbsolutePath);
        if (!match.Success) return null;
        string kind = match.Groups["kind"].Value;
        string id = match.Groups["id"].Value;
        string key = CivitaiCredential(account);
        if (account != null && key == null) throw new IOException("Enter a valid Civitai API key.");
        var page = new Uri(CivitaiOrigin, source.PathAndQuery);
        var package = new Package { Source = page, Destination = destination, Account = account };
        var seen = new HashSet<Uri>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (kind is "models" or "api/download/models")
        {
            string selected = kind == "api/download/models" ? id : HttpUtility.ParseQueryString(page.Query)["modelVersionId"];
            if (selected != null && (!long.TryParse(selected, NumberStyles.None, CultureInfo.InvariantCulture, out long versionId) || versionId <= 0))
                return null;
            var endpoint = new Uri(CivitaiOrigin, selected == null ? "api/v1/models/" + id : "api/v1/model-versions/" + selected);
            var result = await ReadCivitai(endpoint, key, token);
            if (result == null) return null;
            package.Name = FileNames.Safe(Get(Map(result, "model"), "name") ?? Get(result, "name") ?? "Civitai model");
            var versions = selected == null ? ArdObjects(result, "modelVersions") : new[] { result };
            foreach (var version in versions)
            {
                var entries = ArdObjects(version, "files");
                if (kind == "api/download/models")
                {
                    var exact = entries.FirstOrDefault(file => Uri.TryCreate(Get(file, "downloadUrl"), UriKind.Absolute, out var link) &&
                        IsCivitaiDownload(link) && link.PathAndQuery == page.PathAndQuery);
                    var file = exact ?? (page.Query.Length == 0 ? entries.FirstOrDefault(row => ArdFlag(row, "primary")) : null);
                    if (file == null) return null;
                    AddCivitaiFile(package, file, page, key != null, seen, names);
                }
                else foreach (var file in entries)
                {
                    if (!Uri.TryCreate(Get(file, "downloadUrl"), UriKind.Absolute, out var link) || !IsCivitaiDownload(link)) continue;
                    var canonical = new UriBuilder(CivitaiOrigin) { Path = link.AbsolutePath, Query = link.Query.TrimStart('?') }.Uri;
                    AddCivitaiFile(package, file, canonical, key != null, seen, names);
                }
            }
        }
        else
        {
            string filter = kind == "images" ? "imageId" : "postId";
            package.Name = "Civitai " + (kind == "images" ? "image " : "post ") + id;
            var pages = new HashSet<Uri>();
            for (var endpoint = new Uri(CivitaiOrigin, $"api/v1/images?{filter}={id}"); endpoint != null && pages.Add(endpoint);)
            {
                var result = await ReadCivitai(endpoint, key, token);
                foreach (var image in ArdObjects(result, "items"))
                {
                    if (kind == "images" && Get(image, "id") != id ||
                        !Uri.TryCreate(Get(image, "url"), UriKind.Absolute, out var address) || !IsCivitaiImage(address) ||
                        !seen.Add(address)) continue;
                    string name = FileNames.Safe(Uri.UnescapeDataString(address.Segments.Last().Trim('/')));
                    AddDirect(package, address, name, null);
                }
                if (kind == "images") break;
                endpoint = Uri.TryCreate(Get(Map(result, "metadata"), "nextPage"), UriKind.Absolute, out var next) &&
                    IsTakefileOrigin(CivitaiOrigin, next) && next.AbsolutePath == "/api/v1/images" &&
                    HttpUtility.ParseQueryString(next.Query)[filter] == id ? next : null;
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddCivitaiFile(Package package, Dictionary<string, object> data, Uri address, bool authorized,
        HashSet<Uri> seen, HashSet<string> names)
    {
        string label = Get(data, "name");
        var query = HttpUtility.ParseQueryString(address.Query);
        if (string.IsNullOrWhiteSpace(label) || query["token"] != null || query["apiKey"] != null || !seen.Add(address)) return;
        string name = FileNames.Safe(label);
        string extension = FileNames.Extension(name);
        string basename = name.Substring(0, name.Length - extension.Length);
        for (int index = 2; !names.Add(name); index++) name = $"{basename} ({index}){extension}";
        string hash = Get(Map(data, "hashes"), "SHA256");
        bool hasSize = double.TryParse(Get(data, "sizeKB"), NumberStyles.Float, CultureInfo.InvariantCulture, out double kb) &&
            kb >= 0 && kb < long.MaxValue / 1024d;
        package.Files.Add(new DownloadFile
        {
            Url = address, Name = name, Category = FileNames.Category(name), RequiresAccount = authorized,
            Size = hasSize ? (long)Math.Round(kb * 1024) : null, HasEstimatedSize = hasSize,
            Checksum = QueuedHexDigest(hash, 64),
            FileAccount = authorized ? new DownloadAccount(Civitai, package.Account.Name) : null
        });
    }

    private async Task<HttpResponseMessage> OpenCivitai(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false) throw new IOException("Select the saved Civitai account for this file.");
        string key = file.RequiresAccount ? CivitaiCredential(account) : null;
        if (file.RequiresAccount && key == null) throw new IOException("Select the Civitai account for this file.");
        var source = new Uri(CivitaiOrigin, file.Url.PathAndQuery);
        var response = await GetFollowing(source, token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsDebridPublicLink(target))
                throw new InvalidDataException("Civitai returned an invalid delivery address.");
            if (key != null && IsTakefileOrigin(CivitaiOrigin, target))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            range(request, target);
        });
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            response.Content.Headers.ContentType?.MediaType == "application/json" && !HasAnonymousAttachment(response)))
        {
            using (response) throw new IOException("Civitai returned a status page instead of the model file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedCivitai(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.RequiresAccount && account == null || saved.FileAccount?.Matches(account) == false) return null;
        string checksum = ReadQueuedChecksum(saved);
        bool IsModelPage(Uri address) => IsCivitaiHost(address) && CivitaiPath.IsMatch(address.AbsolutePath);
        var page = IsModelPage(saved.Url) ? saved.Url : IsModelPage(source) ? source :
            (ReadQueuedStreamPages(saved, source, IsModelPage) is { Length: 1 } originals ? originals[0] : null);
        Package package = null;
        if (page != null)
        {
            var query = HttpUtility.ParseQueryString(page.Query);
            if (query["token"] != null || query["apiKey"] != null)
            {
                query.Remove("token");
                query.Remove("apiKey");
                page = new UriBuilder(page) { Query = query.ToString() }.Uri;
            }
            package = await DiscoverCivitai(page, destination, account, token);
        }
        var digest = QueuedHexDigest(checksum, 64);
        var confirmed = package?.Files.FirstOrDefault(file => digest != null && string.Equals(digest, file.Checksum, StringComparison.OrdinalIgnoreCase));
        if (confirmed == null && digest != null && (page == null || CivitaiPath.Match(page.AbsolutePath).Groups["kind"].Value is "models" or "api/download/models"))
            confirmed = await FindCivitaiFileByHash(digest, destination, account, token);
        if (confirmed != null)
        {
            confirmed.Name = saved.Name;
            confirmed.RelativeFolder = saved.RelativeFolder;
            if (!saved.HasEstimatedSize && saved.Size.HasValue)
            {
                confirmed.Size = saved.Size;
                confirmed.HasEstimatedSize = false;
            }
            return confirmed;
        }
        var matches = package?.Files.Where(file => string.Equals(saved.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
            (checksum == null || file.Checksum?.Length != checksum.Length ||
                string.Equals(checksum, file.Checksum, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var candidate = matches[0];
        candidate.RelativeFolder = saved.RelativeFolder;
        if (checksum != null && string.Equals(checksum, candidate.Checksum, StringComparison.OrdinalIgnoreCase))
        {
            if (!saved.HasEstimatedSize && saved.Size.HasValue)
            {
                candidate.Size = saved.Size;
                candidate.HasEstimatedSize = false;
            }
            return candidate;
        }
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        void Probe(HttpRequestMessage request, Uri _)
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }
        if (!IsCivitaiDownload(candidate.Url) && !IsCivitaiImage(candidate.Url)) return null;
        using var response = IsCivitaiDownload(candidate.Url)
            ? await OpenCivitai(candidate, account, Probe, token)
            : await GetFollowing(candidate.Url, token, (request, target) =>
            {
                if (!IsCivitaiImage(target)) throw new InvalidDataException("Civitai redirected outside the published image service.");
                Probe(request, target);
            });
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.PartialContent || headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range ||
            range.Length != saved.Size || headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
            IsUnexpectedHtml(response, candidate)) return null;
        candidate.Size = range.Length;
        candidate.HasEstimatedSize = false;
        candidate.Checksum = checksum ?? candidate.Checksum;
        return candidate;
    }

    private async Task<DownloadFile> FindCivitaiFileByHash(string digest, string destination, SavedAccount account, CancellationToken token)
    {
        string key = CivitaiCredential(account);
        if (account != null && key == null) return null;
        var endpoint = new Uri(CivitaiOrigin, "api/v1/model-versions/by-hash/" + digest);
        var result = await ReadCivitai(endpoint, key, token);
        var package = new Package { Source = endpoint, Destination = destination, Account = account };
        var urls = new HashSet<Uri>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in ArdObjects(result, "files"))
        {
            if (!string.Equals(digest, Get(Map(entry, "hashes"), "SHA256"), StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(Get(entry, "downloadUrl"), UriKind.Absolute, out var delivery) || !IsCivitaiDownload(delivery)) continue;
            var address = new Uri(CivitaiOrigin, delivery.PathAndQuery);
            AddCivitaiFile(package, entry, address, key != null, urls, names);
        }
        return package.Files.FirstOrDefault();
    }
}
