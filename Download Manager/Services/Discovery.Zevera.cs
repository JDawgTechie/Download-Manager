using System.Collections;
using System.IO;
using System.Net.Http;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Zevera = "zevera.com";
    private static readonly Uri ZeveraOrigin = new("https://www.zevera.com/");

    private static string ZeveraFileId(Uri source) =>
        IsPostVideoAddress(source, Zevera) && source.AbsolutePath == "/file" &&
        HttpUtility.ParseQueryString(source.Query)["id"] is { Length: <= 128 } id && IsPremiumizeId(id) ? id : null;

    private static bool IsZeveraFolder(Uri source) => IsPostVideoAddress(source, Zevera) &&
        source.AbsolutePath.TrimEnd('/') == "/files" &&
        (HttpUtility.ParseQueryString(source.Query)["folder_id"] is not { } id || id.Length <= 128 && IsPremiumizeId(id));

    private async Task<Dictionary<string, object>> ReadZevera(string path, SavedAccount account, CancellationToken token, Uri source = null)
    {
        string secret = account?.Secret()?.Trim();
        if (account is not { Enabled: true, Provider: Zevera } || !ValidPortalToken(secret))
            throw new IOException("Select the saved Zevera API key.");
        var url = new UriBuilder(new Uri(ZeveraOrigin, "api/" + path));
        var query = HttpUtility.ParseQueryString(url.Query);
        query["apikey"] = secret;
        url.Query = query.ToString();
        using var request = new HttpRequestMessage(source == null ? HttpMethod.Get : HttpMethod.Post, url.Uri);
        request.Headers.Accept.ParseAdd("application/json");
        if (source != null)
            request.Content = new MultipartFormDataContent
            {
                { new StringContent(source.AbsoluteUri), "src" },
                { new StringContent("null"), "folder_id" }
            };
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"Zevera returned HTTP {(int)response.StatusCode}.");
        var data = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (Get(data, "status") is "deferred" or "queued")
            throw new IOException("Zevera is still preparing this file.");
        if (Get(data, "status") != "success") throw new IOException("Zevera did not accept the account or file link.");
        return data;
    }

    private async Task CheckZeveraAccount(SavedAccount account, CancellationToken token)
    {
        var profile = await ReadZevera("account/info", account, token);
        if (string.IsNullOrWhiteSpace(Get(profile, "customer_id"))) throw new IOException("Zevera did not confirm the API key.");
        account.EngineStatus = "Signed in";
    }

    private async Task<(Uri Asset, string Name, long? Size)> ResolveZevera(Uri source, SavedAccount account, CancellationToken token,
        Dictionary<string, object> direct = null)
    {
        string id = ZeveraFileId(source);
        var data = id != null
            ? await ReadZevera("item/details?id=" + Uri.EscapeDataString(id), account, token)
            : direct ?? await ReadZevera("transfer/directdl", account, token, source);
        if (id != null)
        {
            data = Map(data, "details") ?? data;
            if (Get(data, "id") is { } returnedId && !string.Equals(returnedId, id, StringComparison.Ordinal) ||
                Get(data, "type") == "folder")
                throw new InvalidDataException("Zevera did not return the selected cloud file.");
        }
        else
        {
            var files = AlfafileRows(data, "content").Where(row => Get(row, "type") != "folder").Take(2).ToArray();
            if (files.Length > 1) throw new IOException("Zevera returned multiple files. Add each cloud file separately.");
            if (files.Length == 1) data = files[0];
        }
        var asset = ReadMediaLink(ZeveraOrigin, Get(data, "link") ?? Get(data, "location"));
        if (!IsPublishedFileDelivery(asset) || asset.Scheme != "https" || ZeveraFileId(asset) != null)
            throw new IOException("Zevera did not return a file download.");
        return (asset, Get(data, "name"), Number(data, "size"));
    }

    private async Task<Package> DiscoverZevera(Uri source, string destination, SavedAccount account, bool submit, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Zevera }) return null;
        if (IsZeveraFolder(source)) return await DiscoverZeveraFolder(source, destination, account, token);
        if (ZeveraFileId(source) == null && (!submit || !IsDebridPublicLink(source) || IsPostVideoAddress(source, Zevera))) return null;
        Dictionary<string, object> direct = null;
        if (ZeveraFileId(source) == null)
        {
            direct = await ReadZevera("transfer/directdl", account, token, source);
            var entries = AlfafileRows(direct, "content").Where(row => Get(row, "type") != "folder").ToArray();
            if (entries.Length > 1)
            {
                var collection = new Package { Source = source, Name = "Zevera", Destination = destination, Account = account };
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in entries)
                {
                    string id = Get(entry, "id");
                    string label = Get(entry, "name");
                    if (id is not { Length: <= 128 } || !IsPremiumizeId(id) || !seen.Add(id) || string.IsNullOrWhiteSpace(label))
                        throw new IOException("Zevera did not return a distinct cloud ID and name for every file.");
                    var page = new Uri(ZeveraOrigin, "file?id=" + Uri.EscapeDataString(id));
                    var delivery = ReadMediaLink(ZeveraOrigin, Get(entry, "link") ?? Get(entry, "location"));
                    AddZeveraFile(collection, page, label, Number(entry, "size"), null,
                        IsPublishedFileDelivery(delivery) && delivery.Scheme == "https" && ZeveraFileId(delivery) == null ? delivery : null);
                }
                return collection;
            }
        }
        var (asset, name, size) = await ResolveZevera(source, account, token, direct);
        if (string.IsNullOrWhiteSpace(name))
        {
            var detected = await DiscoverHttpAttachment(source, asset, destination, token, IsPublishedFileDelivery,
                getOnUnsupportedHead: true, allowInline: true);
            if (detected == null) return null;
            name = detected.Files[0].Name;
            size ??= detected.Files[0].Size;
        }
        var package = new Package { Source = source, Name = FileNames.Safe(name), Destination = destination, Account = account };
        AddZeveraFile(package, source, name, size, null, asset);
        return package;
    }

    private async Task<Package> DiscoverZeveraFolder(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var package = new Package { Source = source, Destination = destination, Account = account };
        var pending = new Queue<(string Id, string Relative)>();
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue((HttpUtility.ParseQueryString(source.Query)["folder_id"], null));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (id, relative) = pending.Dequeue();
            if (!folders.Add(id ?? "")) continue;
            var data = await ReadZevera(id == null ? "folder/list" : "folder/list?id=" + Uri.EscapeDataString(id), account, token);
            if (id != null && Get(data, "folder_id") is { Length: > 0 } returnedId && returnedId != id)
                throw new InvalidDataException("Zevera returned a different cloud folder.");
            package.Name ??= FileNames.Safe(Get(data, "name") ?? "Zevera");
            if (!data.TryGetValue("content", out var content) || content is not IList rows)
                throw new InvalidDataException("Zevera did not return the selected folder contents.");
            foreach (var row in rows.OfType<Dictionary<string, object>>())
            {
                token.ThrowIfCancellationRequested();
                string child = Get(row, "id");
                string name = Get(row, "name");
                if (child is not { Length: <= 128 } || !IsPremiumizeId(child) || string.IsNullOrWhiteSpace(name)) continue;
                if (Get(row, "type") == "folder")
                {
                    pending.Enqueue((child, Path.Combine(relative ?? "", FileNames.Safe(name))));
                    continue;
                }
                if (Get(row, "type") != "file" || !files.Add(child)) continue;
                var page = new Uri(ZeveraOrigin, "file?id=" + Uri.EscapeDataString(child));
                var asset = ReadMediaLink(ZeveraOrigin, Get(row, "link") ?? Get(row, "location"));
                AddZeveraFile(package, page, name, Number(row, "size"), relative,
                    IsPublishedFileDelivery(asset) && ZeveraFileId(asset) == null ? asset : null);
            }
        }
        if (package.Files.Count == 0) return null;
        package.SetAccountStatus(AccountState.Connected);
        return package;
    }

    private static void AddZeveraFile(Package package, Uri source, string name, long? size, string relative, Uri asset)
    {
        AddEGalleryFile(package, source, FileNames.Safe(name), size is >= 0 ? size : null);
        var file = package.Files.Last();
        file.RelativeFolder = relative;
        file.GeneratedLinkAccountName = package.Account.Name;
        file.GeneratedLinkProvider = Zevera;
        file.GeneratedLinkProtectedDelivery = asset == null ? null : SavedAccount.ProtectValue(asset.AbsoluteUri);
        BindFileToAccount(file, package.Account);
        file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
    }

    private async Task<HttpResponseMessage> OpenZevera(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Zevera } || file.FileAccount?.Matches(account) == false ||
            !string.Equals(account.Name, file.GeneratedLinkAccountName, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved Zevera account for this download.");
        if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var cached) &&
            cached.Scheme == "https" && IsPublishedFileDelivery(cached))
        {
            try
            {
                var existing = await OpenKFileDelivery(file, cached, range, token);
                if (existing.StatusCode is not (System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden or
                    System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone))
                    return RequireSavedDeliverySize(existing, file, "Zevera");
                existing.Dispose();
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
            { }
            file.GeneratedLinkProtectedDelivery = null;
        }
        var (address, name, size) = await ResolveZevera(file.Url, account, token);
        if (ZeveraFileId(file.Url) == null && !string.IsNullOrWhiteSpace(name) && FileNames.Safe(name) != file.Name ||
            size.HasValue && file.Size.HasValue && size != file.Size)
            throw new IOException("Zevera did not renew the matching file.");
        var response = RequireSavedDeliverySize(await OpenKFileDelivery(file, address, range, token), file, "Zevera");
        if (response.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
        return response;
    }
}
