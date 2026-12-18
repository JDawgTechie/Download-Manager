using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string TransferIt = "transfer.it";
    private const string TransferNow = "transfernow.net";
    private const string Transfiles = "transfiles.ru";
    private static readonly Uri TransferItApi = new("https://bt7.api.mega.co.nz/cs");
    private static readonly Uri TransferNowOrigin = new("https://www.transfernow.net/");
    private static readonly Regex TransferItPath = Route(@"/t/(?<value>[a-z0-9_-]{12,160})");
    private static readonly Regex TransferItNode = new(@"\A#file-(?<value>[a-zA-Z0-9_-]{8})\z");
    private static readonly Regex TransferNowPath = Route(@"/dl/(?<id>[a-z0-9]+)(?:/(?<secret>[a-z0-9]+))?");
    private static readonly Regex TransferNowAlias = Route(@"/[a-z]{2,8}/dltransfer");
    private static readonly Regex TransferNowToken = new(@"\A[a-zA-Z0-9]{1,160}\z");
    private static readonly Regex TransfilesPath = Route(@"/(?<value>[a-z0-9]{3,160})");
    private static readonly Regex TransfilesServer = new("""
        \bvar\s+DIP\s*=\s*["'](?<value>https?://[^"']+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TransfilesDownload = new("""
        \bvar\s+UP_URL\s*=\s*["'](?<value>[0-9]+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TransfilesSize = new(@"The total size:\s*<span>(?<value>[^<]+)",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsTransferIt(Uri source) => IsPostVideoAddress(source, TransferIt) && TransferItPath.IsMatch(source.AbsolutePath);

    private async Task<(Dictionary<string, object> Data, int? Code)> ReadTransferIt(string transfer, string proof,
        Dictionary<string, object> command, CancellationToken token)
    {
        var parameters = HttpUtility.ParseQueryString("");
        parameters["id"] = Interlocked.Increment(ref transferItSequence).ToString(CultureInfo.InvariantCulture);
        parameters["v"] = "3";
        parameters["domain"] = "transferit";
        if (transfer != null) parameters["x"] = transfer;
        if (!string.IsNullOrEmpty(proof)) parameters["pw"] = proof;
        var address = new UriBuilder(TransferItApi) { Query = parameters.ToString() }.Uri;
        string json = new JavaScriptSerializer().Serialize(new[] { command });
        using var request = new HttpRequestMessage(HttpMethod.Post, address)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"Transfer.it returned HTTP {(int)response.StatusCode}.");
        object item = ParseSProviderBody(await ReadText(response.Content, token));
        if (item is IList values && values.Count == 1) item = values[0];
        if (item is Dictionary<string, object> result)
        {
            if (int.TryParse(Get(result, "e"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int error)) return (null, error);
            return (result, null);
        }
        return int.TryParse(Convert.ToString(item, CultureInfo.InvariantCulture), out int code) ? (null, code) : default;
    }

    private static int transferItSequence;

    private static string CreateTransferItProof(string id, string password)
    {
        var outer = MegaPublicLink.Decode(id);
        var raw = id.Length == 12 ? outer : outer == null ? null : MegaPublicLink.Decode(Encoding.ASCII.GetString(outer));
        int offset = (raw?.Length ?? 0) - (id.Length == 12 ? 6 : 7);
        if (offset < 0) throw new IOException("The Transfer.it password challenge uses an unsupported link identifier.");
        byte[] salt = new byte[18];
        for (int index = 0; index < salt.Length; index++) salt[index] = raw[offset + index % 6];
        using var hash = new Rfc2898DeriveBytes(password.Trim(), salt, 100000, HashAlgorithmName.SHA256);
        return MegaPublicLink.Encode(hash.GetBytes(32));
    }

    private static string TransferItNodeName(Dictionary<string, object> row)
    {
        string handle = Get(row, "h");
        byte[] key = MegaPublicLink.Decode(Get(row, "k"));
        if (key is not { Length: 16 or 32 }) return handle;
        if (key.Length == 32)
        {
            var first = new byte[16];
            for (int i = 0; i < first.Length; i++) first[i] = (byte)(key[i] ^ key[i + 16]);
            key = first;
        }
        try
        {
            string name = Get(Parse(MegaPublicLink.ReadAttributes(Get(row, "a"), key)), "n");
            return string.IsNullOrWhiteSpace(name) ? handle : name;
        }
        catch (Exception error) when (error is CryptographicException or ArgumentException or InvalidDataException or InvalidOperationException)
        {
            return handle;
        }
    }

    private async Task<Package> DiscoverTransferIt(Uri source, string destination, CancellationToken token)
    {
        if (!IsTransferIt(source)) return null;
        string id = FilePageValue(TransferItPath, source.AbsolutePath);
        var (info, issue) = await ReadTransferIt(null, null, new Dictionary<string, object> { ["a"] = "xi", ["xh"] = id }, token);
        if (info == null) throw new IOException($"Transfer.it could not open this transfer (code {issue}).");
        var listCommand = new Dictionary<string, object> { ["a"] = "f", ["c"] = 1, ["r"] = 1 };
        string passwordProof = null;
        bool protectedShare = Get(info, "pw") is { Length: > 0 } notice &&
            !notice.Equals("false", StringComparison.OrdinalIgnoreCase) && notice != "0";
        Dictionary<string, object> listing = null;
        if (!protectedShare) (listing, issue) = await ReadTransferIt(id, null, listCommand, token);
        if (protectedShare || issue == -14)
        {
            string password = RequestPastePassword == null ? null : await RequestPastePassword("Transfer.it", token);
            if (string.IsNullOrWhiteSpace(password)) throw new IOException("Enter the Transfer.it password.");
            passwordProof = CreateTransferItProof(id, password);
            (listing, issue) = await ReadTransferIt(id, passwordProof, listCommand, token);
        }
        if (listing == null) throw new IOException(issue == -14 ? "Transfer.it did not accept the share password." :
            $"Transfer.it could not list the files (code {issue}).");
        byte[] title = MegaPublicLink.Decode(Get(info, "t"));
        string label = title == null ? null : Encoding.UTF8.GetString(title);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(string.IsNullOrWhiteSpace(label) ? id : label) };
        string selectedFile = FilePageValue(TransferItNode, source.Fragment);
        var nodes = ArdObjects(listing, "f").Where(row => MegaPublicLink.IsHandle(Get(row, "h")))
            .GroupBy(row => Get(row, "h"), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var folders = new Dictionary<string, string>(StringComparer.Ordinal);
        string protectedProof = passwordProof == null ? null : SavedAccount.ProtectValue(passwordProof);
        foreach (var pair in nodes)
        {
            if (Number(pair.Value, "t") != 0 || selectedFile.Length > 0 && selectedFile != pair.Key) continue;
            var parts = new Stack<string>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            for (string parent = Get(pair.Value, "p"); parent != null && visited.Add(parent) && nodes.TryGetValue(parent, out var folder);
                parent = Get(folder, "p"))
            {
                if (!folders.TryGetValue(parent, out string folderName))
                    folders[parent] = folderName = FileNames.Safe(TransferItNodeName(folder));
                parts.Push(folderName);
            }
            var stable = new UriBuilder(JPublicAddress(source)) { Query = "", Fragment = "file-" + pair.Key }.Uri;
            AddEGalleryFile(package, stable, TransferItNodeName(pair.Value), Number(pair.Value, "s"));
            var file = package.Files.Last();
            file.RelativeFolder = parts.Count == 0 ? null : Path.Combine(parts.ToArray());
            file.FFilePage = new PublishedFilePage(TransferIt, stable, null, protectedProof);
            file.HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumChunks: 5);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static DownloadFile RestoreQueuedTransferIt(DownloadFile legacy)
    {
        var properties = ReadQueuedProperties(legacy);
        string id = Get(properties, "transfer_id");
        string node = Get(properties, "node_id");
        if (id == null || !TransferItPath.IsMatch("/t/" + id) || !MegaPublicLink.IsHandle(node)) return null;
        var address = new Uri("https://transfer.it/t/" + id + "#file-" + node);
        string proof = Get(properties, "password_hash");
        if (proof != null && MegaPublicLink.Decode(proof) is not { Length: 32 }) return null;
        return new DownloadFile
        {
            Url = address, Name = legacy.Name, Size = legacy.Size, Checksum = QueuedChecksum(legacy, properties),
            Category = legacy.Category, RelativeFolder = legacy.RelativeFolder,
            FFilePage = new PublishedFilePage(TransferIt, address, null, proof == null ? null : SavedAccount.ProtectValue(proof)),
            HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumChunks: 5)
        };
    }

    private async Task<HttpResponseMessage> OpenTransferIt(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string id = FilePageValue(TransferItPath, file.Url.AbsolutePath);
        string node = FilePageValue(TransferItNode, file.Url.Fragment);
        if (!MegaPublicLink.IsHandle(node)) throw new IOException("The saved Transfer.it file has no node identifier.");
        string proof = SavedAccount.ReadProtectedValue(file.FFilePage?.ProtectedPassword);
        var command = new Dictionary<string, object> { ["a"] = "g", ["n"] = node, ["pt"] = 1, ["g"] = 1, ["ssl"] = 1 };
        var (data, issue) = await ReadTransferIt(id, proof, command, token);
        if (issue == -14 && RequestPastePassword != null)
        {
            string password = await RequestPastePassword("Transfer.it", token);
            if (!string.IsNullOrWhiteSpace(password))
            {
                proof = CreateTransferItProof(id, password);
                (data, issue) = await ReadTransferIt(id, proof, command, token);
                if (data != null) file.FFilePage = new PublishedFilePage(TransferIt, file.Url, null, SavedAccount.ProtectValue(proof));
            }
        }
        var delivery = ReadMediaLink(file.Url, Get(data, "g"));
        if (!IsPublishedFileDelivery(delivery))
            throw new IOException(issue == -17 ? "The Transfer.it download quota has been reached." :
                $"Transfer.it did not renew the selected file (code {issue}).");
        if (file.Size is long size && Number(data, "s") is long live && size != live)
            throw new IOException("The Transfer.it file size changed.");
        return await OpenKFileDelivery(file, delivery, range, token);
    }

    private static (string Id, string Secret) TransferNowSelection(Uri source)
    {
        if (!IsPostVideoAddress(source, TransferNow)) return default;
        var path = TransferNowPath.Match(source.AbsolutePath);
        if (path.Success) return (path.Groups["id"].Value, path.Groups["secret"].Value);
        if (!TransferNowAlias.IsMatch(source.AbsolutePath)) return default;
        var query = HttpUtility.ParseQueryString(source.Query);
        string id = query["utm_source"], secret = query["utm_medium"];
        return TransferNowToken.IsMatch(id ?? "") && (string.IsNullOrEmpty(secret) || TransferNowToken.IsMatch(secret)) ?
            (id, secret ?? "") : default;
    }

    private static Uri TransferNowRoute(string action, string id, string secret, string file = null, string password = null)
    {
        var query = HttpUtility.ParseQueryString("");
        query["transferId"] = id;
        query["userSecret"] = secret ?? "";
        query["preview"] = "false";
        if (file != null) query["fileId"] = file;
        if (password != null) query["password"] = password;
        return new Uri(TransferNowOrigin, "api/transfer/downloads/" + action + "?" + query);
    }

    private async Task<(string Id, string Secret, Dictionary<string, object> Data)> ReadTransferNow(Uri address, CancellationToken token)
    {
        var (id, secret) = TransferNowSelection(address);
        if (id == null) return default;
        var data = await ReadSProviderJson(TransferNowRoute("metadata", id, secret), token) as Dictionary<string, object>;
        return string.Equals(Get(data, "status"), "ENABLED", StringComparison.OrdinalIgnoreCase) ? (id, secret, data) : default;
    }

    private async Task<Package> DiscoverTransferNow(Uri source, string destination, CancellationToken token)
    {
        var (id, _, data) = await ReadTransferNow(source, token);
        if (data == null) return null;
        var files = ArdObjects(data, "files");
        if (files.Length == 0) return null;
        string title = Get(data, "transferName") ?? id;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title) };
        string name = files.Length == 1 ? Get(files[0], "name") ?? id : title + ".zip";
        long? size = files.Length == 1 ? Number(files[0], "size") : null;
        AddEGalleryFile(package, JPublicAddress(source), name, size);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, true, 0);
        return package;
    }

    private async Task<HttpResponseMessage> OpenTransferNow(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowPrompt = true)
    {
        var (id, secret, data) = await ReadTransferNow(file.Url, token);
        if (data == null) throw new IOException("This TransferNow share is unavailable.");
        var files = ArdObjects(data, "files");
        string identity = files.Length == 1 ? Get(files[0], "id") ?? "" : "";
        bool locked = IsArchiveFlagSet(Get(data, "needPassword"));
        string password = locked ? SavedAccount.ReadProtectedValue(file.FFilePage?.ProtectedPassword) : null;
        if (locked && string.IsNullOrWhiteSpace(password) && allowPrompt && RequestPastePassword != null)
            password = await RequestPastePassword("TransferNow", token);
        if (locked && string.IsNullOrWhiteSpace(password)) throw new IOException("Enter the TransferNow password.");
        using var request = new HttpRequestMessage(HttpMethod.Get, TransferNowRoute("link", id, secret, identity, password));
        request.Headers.Referrer = new Uri(TransferNowOrigin, "dl/" + id);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.Forbidden && locked)
        {
            file.FFilePage = null;
            throw new IOException("TransferNow did not accept the password.");
        }
        if (!response.IsSuccessStatusCode) throw new IOException($"TransferNow returned HTTP {(int)response.StatusCode}.");
        var address = ReadMediaLink(file.Url, Get(ReadProviderJsonObject(await ReadText(response.Content, token)), "url"));
        if (!IsPublishedFileDelivery(address)) throw new IOException("TransferNow did not renew this file.");
        if (locked) file.FFilePage = new PublishedFilePage(TransferNow, file.Url, null, SavedAccount.ProtectValue(password));
        return await OpenKFileDelivery(file, address, range, token);
    }

    private static bool IsTransfiles(Uri address) => IsPostVideoAddress(address, Transfiles) && TransfilesPath.IsMatch(address.AbsolutePath);

    private async Task<(Uri Page, Uri Address, long? Size)> ReadTransfiles(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Transfiles, token);
        if (html == null || html.IndexOf("files_deleted", StringComparison.OrdinalIgnoreCase) >= 0) return default;
        var server = ReadMediaLink(page, FilePageValue(TransfilesServer, html));
        string id = FilePageValue(TransfilesDownload, html);
        if (!IsPostVideoAddress(server, Transfiles) || id.Length == 0) return default;
        var file = new Uri(JPublicAddress(server), "/getFiles/" + id);
        return (page, file, ReadPublishedSize(FilePageValue(TransfilesSize, html)));
    }

    private async Task<Package> DiscoverTransfiles(Uri source, string destination, CancellationToken token)
    {
        if (!IsTransfiles(source)) return null;
        var (page, address, size) = await ReadTransfiles(source, token);
        if (address == null) return null;
        string name = FilePageValue(TransfilesPath, source.AbsolutePath) + ".zip";
        var package = new Package { Source = page, Destination = destination, Name = name };
        AddEGalleryFile(package, page, name, size);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumChunks: 1, ProbeRanges: false);
        return package;
    }

    private async Task<HttpResponseMessage> OpenTransfiles(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, address, _) = await ReadTransfiles(file.Url, token);
        if (address == null) throw new IOException("Transfiles did not renew this archive.");
        return await OpenKFileDelivery(file, address, (_, _) => { }, token, page);
    }

    private async Task<DownloadFile> ResolveQueuedTTransferPage(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia) return null;
        bool transferNow = saved.EngineHost == "transfernownet";
        bool IsPage(Uri address) => transferNow ? TransferNowSelection(address).Id != null : IsTransfiles(address);
        var page = IsPage(saved.Url) ? saved.Url : IsPage(saved.FFilePage?.Page) ? saved.FFilePage.Page : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = transferNow ? await DiscoverTransferNow(page, destination, token) : await DiscoverTransfiles(page, destination, token);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (transferNow && saved.FFilePage?.Provider == TransferNow)
            current.FFilePage = saved.FFilePage with { Page = current.Url };
        return await ProbeQueuedFile(saved, current,
            (file, range, cancel) => transferNow ? OpenTransferNow(file, range, cancel, allowPrompt: false) : OpenTransfiles(file, range, cancel),
            token, !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}

