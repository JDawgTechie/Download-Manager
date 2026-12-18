using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml;
using System.Xml.Linq;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string WebShare = "webshare.cz";
    private static readonly Uri WebShareWeb = new("https://webshare.cz/");
    private static readonly Regex WebSharePath = Route(@"/(?<kind>file|folder)/(?<value>[a-zA-Z0-9]{8,64})(?:/[^/]+)?");
    private static readonly Regex WebShareShort = Route(@"/(?<value>[a-zA-Z0-9]{10})");
    private static readonly Regex WebShareIdentifier = new(@"\A[a-zA-Z0-9]{8,64}\z", RegexOptions.CultureInvariant);
    private const string CryptAlphabet = "./0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    private static (string Kind, string Id) WebShareSelection(Uri source)
    {
        if (!IsPostVideoAddress(source, WebShare)) return default;
        string path = source.Fragment.StartsWith("#/", StringComparison.Ordinal) ? source.Fragment.Substring(1) : source.AbsolutePath;
        var item = WebSharePath.Match(path);
        if (item.Success) return (item.Groups["kind"].Value.ToLowerInvariant(), item.Groups["value"].Value);
        string alias = source.AbsolutePath == "/" ? HttpUtility.ParseQueryString(source.Query)["fhash"] :
            FilePageValue(WebShareShort, source.AbsolutePath);
        return WebShareIdentifier.IsMatch(alias ?? "") ? ("file", alias) : default;
    }

    internal static bool IsWebShareSource(Uri source) => WebShareSelection(source).Id != null;

    private static string WebShareMd5Crypt(string secret, string rawSalt)
    {
        if (rawSalt?.StartsWith("$1$", StringComparison.Ordinal) == true) rawSalt = rawSalt.Substring(3);
        string saltText = new(rawSalt?.Take(8).TakeWhile(character => CryptAlphabet.IndexOf(character) >= 0).ToArray() ?? Array.Empty<char>());
        if (saltText.Length == 0) throw new IOException("Webshare did not provide a usable password salt.");
        byte[] password = Encoding.UTF8.GetBytes(secret);
        byte[] salt = Encoding.ASCII.GetBytes(saltText);
        byte[] magic = { 36, 49, 36 };
        using var md5 = MD5.Create();
        using var buffer = new MemoryStream();
        void Append(byte[] value) => buffer.Write(value, 0, value.Length);
        byte[] Finish()
        {
            buffer.Position = 0;
            byte[] digest = md5.ComputeHash(buffer);
            buffer.SetLength(0);
            return digest;
        }

        Append(password);
        Append(salt);
        Append(password);
        byte[] alternate = Finish();
        Append(password);
        Append(magic);
        Append(salt);
        for (int offset = 0; offset < password.Length; offset += alternate.Length)
            buffer.Write(alternate, 0, Math.Min(alternate.Length, password.Length - offset));
        for (int bits = password.Length; bits > 0; bits >>= 1)
            buffer.WriteByte((bits & 1) == 1 ? (byte)0 : password[0]);
        byte[] current = Finish();
        for (int round = 0; round < 1000; round++)
        {
            bool odd = (round & 1) != 0;
            Append(odd ? password : current);
            if (round % 3 != 0) Append(salt);
            if (round % 7 != 0) Append(password);
            Append(odd ? current : password);
            current = Finish();
        }
        int[] order = { 12, 6, 0, 13, 7, 1, 14, 8, 2, 15, 9, 3, 5, 10, 4, 11 };
        var encoded = new StringBuilder(22);
        int accumulator = 0;
        int bitsAvailable = 0;
        foreach (int offset in order)
        {
            accumulator |= current[offset] << bitsAvailable;
            bitsAvailable += 8;
            while (bitsAvailable >= 6)
            {
                encoded.Append(CryptAlphabet[accumulator & 63]);
                accumulator >>= 6;
                bitsAvailable -= 6;
            }
        }
        if (bitsAvailable > 0) encoded.Append(CryptAlphabet[accumulator & 63]);
        return "$1$" + saltText + "$" + encoded;
    }

    private static string WebShareSecretDigest(string secret, string salt)
    {
        using var sha1 = SHA1.Create();
        return Hex(sha1.ComputeHash(Encoding.UTF8.GetBytes(WebShareMd5Crypt(secret, salt))));
    }

    private async Task<XElement> WebShareRequest(string endpoint, Dictionary<string, string> fields, string session, CancellationToken token)
    {
        fields["wst"] = session ?? "";
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(WebShareWeb, "api/" + endpoint + "/"));
        request.Headers.Accept.ParseAdd("text/xml");
        request.Content = new FormUrlEncodedContent(fields);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        using var content = new StringReader(await ReadText(response.Content, token));
        using var reader = XmlReader.Create(content, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024
        });
        return XDocument.Load(reader).Root;
    }

    private static string WebShareValue(XElement node, string key) => node?.Element(key)?.Value.Trim();
    private static bool WebShareSuccess(XElement result) => WebShareValue(result, "status") == "OK";
    private static long? WebShareSize(XElement node) => long.TryParse(WebShareValue(node, "size"),
        NumberStyles.Integer, CultureInfo.InvariantCulture, out long size) && size >= 0 ? size : null;

    private async Task<string> OpenWebShareAccount(SavedAccount account, CancellationToken token)
    {
        if (account == null) return null;
        if (account is not { Provider: WebShare, Enabled: true }) throw new IOException("Select the saved Webshare account for this file.");
        string secret = account.Secret();
        if (string.IsNullOrEmpty(secret) || string.IsNullOrWhiteSpace(account.Name))
            throw new IOException("Enter the Webshare username and password.");
        string session = SCookies(account, WebShareWeb, WebShare).GetCookies(WebShareWeb)["wst"]?.Value;
        if (string.IsNullOrWhiteSpace(session))
        {
            var fields = new Dictionary<string, string> { ["username_or_email"] = account.Name };
            var salt = await WebShareRequest("salt", fields, null, token);
            if (!WebShareSuccess(salt)) throw new IOException("Webshare did not recognize the account name.");
            fields["password"] = WebShareSecretDigest(secret, WebShareValue(salt, "salt"));
            using var md5 = MD5.Create();
            fields["digest"] = Hex(md5.ComputeHash(Encoding.UTF8.GetBytes(account.Name + ":Webshare:" + secret)));
            fields["keep_logged_in"] = "1";
            var login = await WebShareRequest("login", fields, null, token);
            if (!WebShareSuccess(login)) throw new IOException("Webshare did not accept the saved credentials.");
            session = WebShareValue(login, "token");
        }
        if (string.IsNullOrWhiteSpace(session)) throw new IOException("Webshare did not return a session token.");
        var profile = await WebShareRequest("user_data", new Dictionary<string, string>(), session, token);
        if (!WebShareSuccess(profile)) throw new IOException("Webshare did not accept the saved session.");
        bool premium = new[] { "vip_days", "vip_hours", "vip_minutes" }.Any(key =>
            int.TryParse(WebShareValue(profile, key), out int duration) && duration > 0);
        account.EngineStatus = premium ? "Signed in (Premium)" : "Signed in";
        return session;
    }

    private static SavedHttpPolicy WebSharePolicy(SavedAccount account)
    {
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        return new SavedHttpPolicy(account != null, premium, 0, MaximumActiveFiles: premium ? 0 : 1,
            ProbeRanges: account != null, MaximumChunks: premium ? 0 : 1);
    }

    private async Task<(XElement Metadata, string Digest)> ReadWebShareFile(string id, string session, string digest,
        bool prompt, CancellationToken token)
    {
        var fields = new Dictionary<string, string> { ["ident"] = id };
        if (digest != null) fields["password"] = digest;
        var info = await WebShareRequest("file_info", fields, session, token);
        bool needsPassword = WebShareValue(info, "code") == "FILE_INFO_FATAL_2" ||
            WebShareValue(info, "password") == "1" && digest == null;
        if (needsPassword && prompt && RequestPastePassword != null)
        {
            var provided = await RequestPastePassword("Webshare", token);
            if (string.IsNullOrEmpty(provided)) return default;
            var salt = await WebShareRequest("file_password_salt", new Dictionary<string, string> { ["ident"] = id }, session, token);
            if (!WebShareSuccess(salt)) throw new IOException("Webshare did not provide the file password salt.");
            digest = WebShareSecretDigest(provided, WebShareValue(salt, "salt"));
            fields["password"] = digest;
            info = await WebShareRequest("file_info", fields, session, token);
            if (!WebShareSuccess(info)) throw new IOException("Webshare did not accept the file password.");
        }
        return WebShareSuccess(info) ? (info, digest) : default;
    }

    private static void AddWebShareFile(Package package, string id, XElement item, string digest, SavedAccount account, string relative)
    {
        string name = WebShareValue(item, "name");
        if (!WebShareIdentifier.IsMatch(id ?? "") || string.IsNullOrWhiteSpace(name)) return;
        var address = new Uri(WebShareWeb, "#/file/" + id);
        AddEGalleryFile(package, address, name, WebShareSize(item));
        var file = package.Files.Last();
        file.RelativeFolder = relative;
        file.RequiresAccount = account != null;
        file.HttpPolicy = WebSharePolicy(account);
        file.FFilePage = new PublishedFilePage(WebShare, address, account?.Name, digest == null ? null : SavedAccount.ProtectValue(digest));
    }

    private async Task<Package> DiscoverWebShare(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        var (kind, id) = WebShareSelection(source);
        if (id == null || account != null && account is not { Provider: WebShare, Enabled: true }) return null;
        if (kind == "folder" && !expand) return null;
        string session = await OpenWebShareAccount(account, token);
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (kind == "file")
        {
            var (info, digest) = await ReadWebShareFile(id, session, null, true, token);
            if (info == null) return null;
            AddWebShareFile(package, id, info, digest, account, null);
            package.Name = package.Files.FirstOrDefault()?.Name;
            return package.Files.Count == 0 ? null : package;
        }

        var pending = new Queue<(string Id, string Relative)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue((id, null));
        while (pending.Count > 0 && visited.Count < 200 && package.Files.Count < 10000)
        {
            var folder = pending.Dequeue();
            if (!visited.Add(folder.Id)) continue;
            for (int offset = 0; offset < 10000;)
            {
                var listing = await WebShareRequest("folder", new Dictionary<string, string>
                {
                    ["ident"] = folder.Id, ["offset"] = offset.ToString(CultureInfo.InvariantCulture), ["limit"] = "100", ["subfolders"] = "1"
                }, session, token);
                if (!WebShareSuccess(listing)) break;
                if (folder.Id == id && offset == 0) package.Name = FileNames.Safe(WebShareValue(listing, "name") ?? id);
                var entries = listing.Elements().Where(item => item.Name.LocalName is "folder" or "file").ToArray();
                if (entries.Length == 0) break;
                foreach (var item in entries)
                {
                    string identifier = WebShareValue(item, "ident");
                    if (!WebShareIdentifier.IsMatch(identifier ?? "")) continue;
                    if (item.Name.LocalName == "file") AddWebShareFile(package, identifier, item, null, account, folder.Relative);
                    else
                    {
                        string relative = FileNames.Safe(WebShareValue(item, "name") ?? identifier);
                        if (!string.IsNullOrWhiteSpace(folder.Relative)) relative = Path.Combine(folder.Relative, relative);
                        pending.Enqueue((identifier, relative));
                    }
                }
                offset += entries.Length;
                if (int.TryParse(WebShareValue(listing, "total"), out int total) ? offset >= total : entries.Length < 100) break;
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<DownloadFile> ResolveQueuedWebShare(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (file.HasSegmentedMedia || file.RequiresAccount && account is not { Enabled: true, Provider: WebShare } ||
            file.FFilePage?.AccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var address = WebShareSelection(file.Url).Kind == "file" ? file.Url : source;
        var (kind, id) = WebShareSelection(address);
        if (kind != "file" || id == null) return null;
        try
        {
            var properties = ReadQueuedProperties(file);
            string digest = SavedAccount.ReadProtectedValue(file.FFilePage?.ProtectedPassword);
            if (digest.Length == 0) digest = Get(properties, "downloadpasswordhash");
            if (digest?.Length != 40 || !digest.All(Uri.IsHexDigit)) digest = null;
            string session = await OpenWebShareAccount(account, token);
            var (info, resolvedDigest) = await ReadWebShareFile(id, session, digest, false, token);
            if (info == null || digest == null && WebShareValue(info, "password") == "1") return null;
            var package = new Package { Source = address, Destination = destination, Account = account };
            AddWebShareFile(package, id, info, resolvedDigest, account, file.RelativeFolder);
            var candidate = package.Files.SingleOrDefault();
            if (!string.Equals(candidate?.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
            return RestoreIdentifiedQueuedFile(file, candidate, QueuedChecksum(file, properties));
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or XmlException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> OpenWebShareFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (file.RequiresAccount && (account is not { Enabled: true, Provider: WebShare } ||
            file.FFilePage?.AccountName is { } expected && !string.Equals(expected, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved Webshare account for this file.");
        string id = WebShareSelection(file.Url).Id;
        string session = file.RequiresAccount ? await OpenWebShareAccount(account, token) : null;
        string savedDigest = SavedAccount.ReadProtectedValue(file.FFilePage?.ProtectedPassword);
        var (info, digest) = await ReadWebShareFile(id, session, savedDigest.Length == 0 ? null : savedDigest, true, token);
        if (info == null || FileNames.Safe(WebShareValue(info, "name")) != file.Name ||
            file.Size.HasValue && WebShareSize(info) != file.Size)
            throw new IOException("Webshare did not return the matching file.");
        string name = file.FFilePage?.AccountName;
        file.FFilePage = new PublishedFilePage(WebShare, file.Url, name, digest == null ? null : SavedAccount.ProtectValue(digest));
        var fields = new Dictionary<string, string> { ["ident"] = id, ["download_type"] = "file_download", ["force_https"] = "1" };
        if (digest != null) fields["password"] = digest;
        var result = await WebShareRequest("file_link", fields, session, token);
        var asset = ReadMediaLink(WebShareWeb, WebShareValue(result, "link"));
        if (!WebShareSuccess(result) || !IsPublishedFileDelivery(asset))
            throw new IOException("Webshare did not authorize a download link for this file.");
        return await OpenKFileDelivery(file, asset, range, token, WebShareWeb);
    }
}
