using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string GoPro = "gopro.com";
    private static readonly Uri GoProApi = new("https://api.gopro.com/");
    private static readonly Regex GoProShare = new(@"\A/v/(?<collection>[a-z0-9]{1,64})(?:/(?<id>[a-z0-9]{1,64}))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GoProLibrary = new(@"\A/media-library(?:/(?<id>[a-z0-9]{1,64}))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GoProDownload = new(@"\A/download(?<access>free|premium)/(?<id>[a-z0-9]{1,64})/(?<variant>[a-z0-9_-]{1,100})(?:/part_(?<part>[0-9]+))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GoProId = new(@"\A[a-z0-9]{1,64}\z", RegexOptions.IgnoreCase);
    private static readonly Regex GoProToken = new(@"\A[a-z0-9._~+/-]{20,8192}={0,2}\z", RegexOptions.IgnoreCase);
    private static readonly Regex GoProReflect = new(@"\bwindow\.__reflectData\s*=\s*(?<start>\{)", RegexOptions.None, TimeSpan.FromSeconds(1));

    internal static bool IsGoPro(Uri address) => IsPostVideoAddress(address, GoPro) &&
        (GoProShare.IsMatch(address.AbsolutePath) || GoProLibrary.IsMatch(address.AbsolutePath) || GoProDownload.IsMatch(address.AbsolutePath));

    private sealed class GoProAccessDenied(string message) : IOException(message);

    internal static bool IsGoProBrowserAccount(SavedAccount account) =>
        account?.Provider == GoPro && string.IsNullOrEmpty(account.ProtectedGoProToken) && LegacyGoProAccessToken(account) == null;

    private static string GoProAccessToken(SavedAccount account)
    {
        if (account == null) return null;
        if (!string.IsNullOrEmpty(account.ProtectedGoProToken))
            return NormalizeGoProAccessToken(SavedAccount.ReadProtectedValue(account.ProtectedGoProToken));

        return LegacyGoProAccessToken(account);
    }

    private static string LegacyGoProAccessToken(SavedAccount account)
    {
        try
        {
            string saved = account.Secret()?.TrimStart();
            return saved?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true
                ? NormalizeGoProAccessToken(saved)
                : null;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }

    internal static string NormalizeGoProAccessToken(string value)
    {
        string token = value?.Trim();
        if (token?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true) token = token.Substring(7).Trim();
        return GoProToken.IsMatch(token ?? "") ? token : null;
    }

    private async Task<Dictionary<string, object>> ReadGoProApi(string path, SavedAccount account, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(GoProApi, path));
        request.Headers.Accept.ParseAdd("application/vnd.gopro.jk.media+json; version=2.0.0");
        if (account != null)
        {
            string secret = GoProAccessToken(account);
            if (!account.Enabled || account.Provider != GoPro || secret == null)
                throw new IOException("Enter a GoPro Cloud access token for this account, or select a file using the GoPro website.");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new GoProAccessDenied(account == null ? "This GoPro media requires account access." : "GoPro did not accept the access token.");
        response.EnsureSuccessStatusCode();
        return Parse(await ReadText(response.Content, token));
    }

    private async Task CheckGoProAccount(SavedAccount account, CancellationToken token)
    {
        if (IsGoProBrowserAccount(account))
            throw new InvalidDataException("Sign in to your GoPro library in your browser when selecting the file.");
        var response = await ReadGoProApi("media/search?fields=id&per_page=1&page=1", account, token);
        if (!response.ContainsKey("_embedded") && !response.ContainsKey("media") && !response.ContainsKey("_pages"))
            throw new IOException("The token did not provide access to the GoPro media library.");
        account.EngineStatus = "Media library connected";
    }

    private async Task<IReadOnlyList<Package>> DiscoverGoPro(Uri source, string destination, SavedAccount selected, bool expand, CancellationToken token)
    {
        try { return await DiscoverGoProApi(source, destination, selected, expand, token); }
        catch (GoProAccessDenied) when (!token.IsCancellationRequested && RequestBrowserLink != null &&
            selected is { Enabled: true, Provider: GoPro } && (GoProLibrary.IsMatch(source.AbsolutePath) ||
                GoProDownload.Match(source.AbsolutePath).Groups["access"].Value == "premium"))
        {
            var chosen = await DiscoverGoProBrowserDownload(source, destination, selected, token);
            return chosen == null ? null : new[] { chosen };
        }
    }

    private async Task<IReadOnlyList<Package>> DiscoverGoProApi(Uri source, string destination, SavedAccount selected, bool expand, CancellationToken token)
    {
        if (!IsGoPro(source)) return null;
        var share = GoProShare.Match(source.AbsolutePath);
        var library = GoProLibrary.Match(source.AbsolutePath);
        var direct = GoProDownload.Match(source.AbsolutePath);
        bool privateMedia = library.Success || direct.Groups["access"].Value == "premium";
        if (privateMedia && (selected is not { Enabled: true, Provider: GoPro }))
            throw new IOException("Select a GoPro account to access this media library.");
        var account = privateMedia ? selected : null;
        if (privateMedia && GoProAccessToken(account) == null && RequestBrowserLink != null)
        {
            var browser = await DiscoverGoProBrowserDownload(source, destination, account, token);
            return browser == null ? null : new[] { browser };
        }
        string id = share.Success ? share.Groups["id"].Value : library.Success ? library.Groups["id"].Value : direct.Groups["id"].Value;
        string collectionName = null;
        var entries = new Dictionary<string, string>();
        if (share.Success)
        {
            var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            var (_, html) = await ReadPublicVideoPost(page, GoPro, token);
            if (html == null) return null;
            var state = ReadScriptObject(html, GoProReflect);
            collectionName = Get(Map(state, "collection"), "title");
            foreach (var item in ArdObjects(state, "collectionMedia"))
            {
                string mediaId = Get(item, "id");
                if (GoProId.IsMatch(mediaId ?? "") && (id.Length == 0 || mediaId == id))
                    entries[mediaId] = Get(item, "filename");
            }
            if (entries.Count == 0 && GoProId.IsMatch(id))
                entries[id] = null;
        }
        else if (id.Length > 0) entries[id] = null;
        else if (expand && library.Success)
        {
            for (int page = 1; page <= 100; page++)
            {
                var data = await ReadGoProApi("media/search?fields=id,filename&per_page=100&page=" +
                    page.ToString(System.Globalization.CultureInfo.InvariantCulture), account, token);
                var rows = ArdObjects(Map(data, "_embedded"), "media");
                if (rows.Length == 0) rows = ArdObjects(data, "media");
                if (rows.Length == 0) break;
                foreach (var row in rows)
                {
                    string mediaId = Get(row, "id");
                    if (GoProId.IsMatch(mediaId ?? "")) entries[mediaId] = Get(row, "filename");
                }
                if (page >= (Number(Map(data, "_pages"), "total_pages") ?? page)) break;
            }
        }
        var packages = new List<Package>();
        foreach (var entry in entries.Take(10000))
        {
            var data = await ReadGoProApi("media/" + entry.Key + "/download", account, token);
            var package = new Package { Source = source, Destination = destination, Account = account,
                Name = FileNames.Safe(collectionName ?? Get(data, "filename") ?? entry.Value ?? entry.Key) };
            foreach (var variant in GoProVariants(data))
            {
                if (direct.Success && (variant.Label != direct.Groups["variant"].Value || direct.Groups["part"].Success &&
                    variant.Part.ToString(System.Globalization.CultureInfo.InvariantCulture) != direct.Groups["part"].Value)) continue;
                string suffix = direct.Success && !direct.Groups["part"].Success ? "" : "/part_" + variant.Part;
                var route = new Uri("https://gopro.com/download" + (privateMedia ? "premium" : "free") + "/" +
                    entry.Key + "/" + variant.Label + suffix);
                string name = Uri.UnescapeDataString(variant.Address.Segments.Last());
                if (FileNames.Extension(name).Length == 0)
                {
                    string fallback = Get(data, "filename") ?? entry.Value;
                    string ext = FileNames.Extension(fallback ?? "");
                    if (ext.Length == 0) ext = ".mp4";
                    name = Path.GetFileNameWithoutExtension(fallback ?? entry.Key) + " - " + variant.Label + suffix.Replace("/", " ") + ext;
                }
                AddEGalleryFile(package, route, name);
                var file = package.Files.Last();
                file.FFilePage = new PublishedFilePage(GoPro, route, account?.Name, null);
                file.RequiresAccount = account != null;
            }
            if (package.Files.Count > 0) packages.Add(package);
        }
        return packages;
    }

    private static bool IsGoProBrowserDelivery(Uri address) => IsPublishedFileDelivery(address) && address.Scheme == "https" &&
        !IsGoPro(address) && !IsPostVideoAddress(address, "accounts.gopro.com");

    private static Uri GoProBrowserPage(Uri source)
    {
        var direct = GoProDownload.Match(source.AbsolutePath);
        return direct.Success ? new Uri("https://gopro.com/media-library/" + direct.Groups["id"].Value) : JPublicAddress(source);
    }

    private async Task<Package> DiscoverGoProBrowserDownload(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var page = GoProBrowserPage(source);
        var (address, _) = await RequestBrowserLink(page, token);
        token.ThrowIfCancellationRequested();
        if (!IsGoProBrowserDelivery(address)) return null;
        var package = await DiscoverHttpAttachment(source, address, destination, token, IsGoProBrowserDelivery,
            getOnUnsupportedHead: true, allowInline: true);
        if (package == null) return null;
        package.Account = account;
        var file = package.Files.Single();
        file.Url = page;
        file.RequiresAccount = true;
        file.FFilePage = new PublishedFilePage(GoPro, page, account.Name, null);
        file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
        return package;
    }

    private async Task<HttpResponseMessage> OpenGoProBrowserDownload(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: GoPro } ||
            !string.Equals(file.FFilePage.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved GoPro account to continue this download.");
        if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var saved) &&
            IsGoProBrowserDelivery(saved))
        {
            var response = await OpenAdditionalUFile(file, file.Url, saved, IsGoProBrowserDelivery, range, token);
            if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound or HttpStatusCode.Gone))
                return response;
            response.Dispose();
        }
        if (RequestBrowserLink == null) throw new IOException("Open the GoPro Media Library to refresh this download.");
        var (address, _) = await RequestBrowserLink(file.Url, token);
        token.ThrowIfCancellationRequested();
        if (!IsGoProBrowserDelivery(address)) throw new IOException("GoPro did not return a download link.");
        var package = await DiscoverHttpAttachment(file.Url, address, null, token, IsGoProBrowserDelivery,
            getOnUnsupportedHead: true, allowInline: true);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || file.Size == null || candidate.Size != file.Size ||
            !string.Equals(candidate.Name, file.Name, StringComparison.Ordinal))
            throw new IOException("Select the original GoPro file to refresh this download.");
        var renewed = await OpenAdditionalUFile(file, file.Url, address, IsGoProBrowserDelivery, range, token);
        if (renewed.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
        return renewed;
    }

    private async Task<Package> DiscoverQueuedGoPro(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsGoPro(source) || !GoProDownload.IsMatch(source.AbsolutePath)) return null;
        var route = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        bool privateMedia = GoProDownload.Match(route.AbsolutePath).Groups["access"].Value.Equals("premium", StringComparison.OrdinalIgnoreCase);
        if (privateMedia && account is not { Enabled: true, Provider: GoPro }) return null;
        var saved = new PublishedFilePage(GoPro, route, privateMedia ? account.Name : null, null);
        if (privateMedia && GoProAccessToken(account) == null)
            return RequestBrowserLink == null ? null : await DiscoverGoProBrowserDownload(route, destination, account, token);

        Uri address;
        try { address = await ResolveGoPro(saved, privateMedia ? account : null, token); }
        catch (GoProAccessDenied) when (privateMedia && RequestBrowserLink != null && !token.IsCancellationRequested)
        {
            return await DiscoverGoProBrowserDownload(route, destination, account, token);
        }
        if (!IsGoProBrowserDelivery(address)) return null;
        var package = await DiscoverHttpAttachment(route, address, destination, token, IsGoProBrowserDelivery,
            getOnUnsupportedHead: true, allowInline: true);
        if (package == null) return null;
        var file = package.Files.Single();
        package.Account = privateMedia ? account : null;
        file.Url = route;
        file.FFilePage = saved;
        file.RequiresAccount = privateMedia;
        return package;
    }

    private static IEnumerable<(string Label, long Part, Uri Address)> GoProVariants(Dictionary<string, object> data)
    {
        var embedded = Map(data, "_embedded") ?? Map(data, "embedded");
        var selected = new HashSet<(string, long)>();
        foreach (string type in new[] { "files", "sidecar_files", "variations" })
            foreach (var item in ArdObjects(embedded, type))
            {
                string label = Get(item, "label") ?? Get(item, "type") ?? (type == "files" ? "source" : "");
                long part = Number(item, "item_number") ?? 0;
                if (!Regex.IsMatch(label, @"\A[a-z0-9_-]{1,100}\z", RegexOptions.IgnoreCase) || part < 0 || part > int.MaxValue ||
                    !Uri.TryCreate(Get(item, "url"), UriKind.Absolute, out var address) || !IsPublishedFileDelivery(address) ||
                    !selected.Add((label, part))) continue;
                yield return (label, part, address);
            }
    }

    private async Task<Uri> ResolveGoPro(PublishedFilePage saved, SavedAccount account, CancellationToken token)
    {
        var route = GoProDownload.Match(saved.Page.AbsolutePath);
        if (!route.Success) return null;
        var data = await ReadGoProApi("media/" + route.Groups["id"].Value + "/download", account, token);
        var matches = GoProVariants(data).Where(item => item.Label.Equals(route.Groups["variant"].Value, StringComparison.OrdinalIgnoreCase) &&
            (!route.Groups["part"].Success || item.Part.ToString(System.Globalization.CultureInfo.InvariantCulture) == route.Groups["part"].Value))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Address : null;
    }
}
