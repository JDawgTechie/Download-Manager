using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Nutstore = "jianguoyun.com";
    private static readonly Uri NutstoreOrigin = new("https://www.jianguoyun.com/");
    private static readonly Uri NutstoreProfile = new(NutstoreOrigin, "d/ajax/userop/getUserInfo?start=1");
    private static readonly Regex NutstoreShare = new(@"\A/p/(?<id>[A-Za-z0-9_-]+)/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex NutstorePageInfo = new("""\b(?:var|let|const)\s+PageInfo\s*=\s*\{(?<data>.*?)\}\s*;""",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex NutstoreFields = new(
        """(?:^|[,{\n])\s*["']?(?<key>[A-Za-z_][A-Za-z0-9_]*)["']?\s*:\s*(?:"(?<string>(?:\\.|[^"\\])*)"|'(?<string>(?:\\.|[^'\\])*)'|(?<literal>true|false|[0-9]+))""",
        RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex NutstorePassword = new("""\bid\s*=\s*["']pwd-verify-view["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string NutstoreShareId(Uri address) => IsPostVideoAddress(address, Nutstore)
        ? NutstoreShare.Match(address.AbsolutePath).Groups["id"].Value : "";

    private async Task<CookieContainer> OpenNutstoreSession(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account == null) return jar;
        if (account.Provider != Nutstore || !account.Enabled) throw new IOException("Select an enabled Nutstore account.");
        string secret = account.Secret();
        string cookies = ReadSiteCookieHeader(secret, Nutstore, NutstoreOrigin.Host);
        if (cookies != null && cookies.Split(';').Any(pair => pair.TrimStart().StartsWith("umn=", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (string cookie in cookies.Split(';')) jar.SetCookies(NutstoreOrigin, cookie.Trim());
        }
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || !account.Name.Contains('@') || string.IsNullOrWhiteSpace(secret))
                throw new IOException("Enter the Nutstore email address and password or save an authorized browser session.");
            var endpoint = new Uri(NutstoreOrigin, "d/login");
            var (page, html) = await ReadScopedMemberPage(NutstoreOrigin, endpoint, jar, token, siteName: Nutstore);
            if (page.AbsolutePath != endpoint.AbsolutePath || ShareChallenge.IsMatch(html))
                throw new IOException("Complete Nutstore sign-in in the browser and save the resulting session.");
            await ReadScopedMemberPage(NutstoreOrigin, endpoint, jar, token, new Dictionary<string, string>
            {
                ["login_email"] = account.Name, ["login_password"] = secret, ["remember_me"] = "on"
            }, Nutstore);
        }
        if (jar.GetCookies(NutstoreOrigin)["umn"] == null)
            throw new IOException("Nutstore did not accept the saved login.");
        var profile = await ReadNutstoreJson(NutstoreProfile, jar, token);
        if (profile == null || !string.IsNullOrWhiteSpace(Get(profile, "errorCode")))
            throw new IOException("Nutstore did not accept the saved session.");
        account.EngineStatus = Number(profile, "accountExpireLeftTime") > 0 ? "Premium" : "Signed in";
        return jar;
    }

    private async Task<Dictionary<string, object>> ReadNutstoreJson(Uri address, CookieContainer jar, CancellationToken token,
        Dictionary<string, string> fields = null)
    {
        if (!IsTakefileOrigin(NutstoreOrigin, address)) throw new InvalidDataException("Invalid Nutstore endpoint.");
        using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, address);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        string cookies = jar.GetCookieHeader(address);
        if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
        if (fields != null) request.Content = new FormUrlEncodedContent(fields);
        using var response = await SendForHeaders(request, token);
        if (response.Headers.TryGetValues("Set-Cookie", out var received))
            foreach (string value in received)
                try { jar.SetCookies(address, value); } catch (CookieException) { }
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new IOException("Nutstore requires an authorized account or share password.");
        if (!response.IsSuccessStatusCode) return null;
        string text = await ReadText(response.Content, token);
        return text.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(text) : null;
    }

    private async Task<Dictionary<string, string>> ReadNutstoreShare(string id, CookieContainer jar, CancellationToken token,
        bool allowPrompt = true, string password = null, Action<string> rememberPassword = null)
    {
        var page = new Uri(NutstoreOrigin, "p/" + id);
        var (_, html) = await ReadScopedMemberPage(NutstoreOrigin, page, jar, token, siteName: Nutstore);
        if (NutstorePassword.IsMatch(html))
        {
            if (string.IsNullOrEmpty(password))
            {
                if (!allowPrompt) throw new IOException("This Nutstore share requires its password.");
                password = await ReadDropCollectionPassword(id, token);
            }
            var unlock = await ReadNutstoreJson(new Uri(NutstoreOrigin, "d/ajax/pubops/unlockPubObject"), jar, token,
                new Dictionary<string, string> { ["key"] = id, ["sp"] = password });
            if (!Uri.TryCreate(page, Get(unlock, "url"), out var granted) || !IsTakefileOrigin(NutstoreOrigin, granted) ||
                NutstoreShareId(granted) != id) throw new IOException("Nutstore did not accept the share password.");
            (_, html) = await ReadScopedMemberPage(NutstoreOrigin, granted, jar, token, siteName: Nutstore);
            if (NutstorePassword.IsMatch(html)) throw new IOException("Nutstore did not unlock the share.");
            rememberPassword?.Invoke(password);
        }
        var markup = NutstorePageInfo.Match(html);
        string metadata = markup.Success ? markup.Groups["data"].Value : html.TrimStart().StartsWith("{", StringComparison.Ordinal) ? html : "";
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match field in NutstoreFields.Matches(metadata))
        {
            string raw = field.Groups["string"].Success ? field.Groups["string"].Value : field.Groups["literal"].Value;
            result[field.Groups["key"].Value] = WebUtility.HtmlDecode(raw.Replace(@"\'", "'").Replace("\\\"", "\"").Replace(@"\/", "/"));
        }
        return result;
    }

    private async Task<Package> DiscoverNutstore(Uri source, string destination, SavedAccount account, bool expand,
        CancellationToken token, bool allowPrompt = true, string protectedPassword = null)
    {
        string id = NutstoreShareId(source);
        if (id.Length == 0 || account != null && account.Provider != Nutstore) return null;
        var jar = await OpenNutstoreSession(account, token);
        var info = await ReadNutstoreShare(id, jar, token, allowPrompt, SavedAccount.ReadProtectedValue(protectedPassword),
            rememberPassword: password => protectedPassword = SavedAccount.ProtectValue(password));
        if (!info.TryGetValue("isdir", out var directory) || NutstoreDisabled(info)) return null;
        info.TryGetValue("name", out string name);
        var page = new Uri(NutstoreOrigin, "p/" + id);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name ?? id), Account = account };
        if (directory == "false")
        {
            long? size = info.TryGetValue("size", out var rawSize) && long.TryParse(rawSize, NumberStyles.None,
                CultureInfo.InvariantCulture, out long value) ? value : null;
            AddNutstoreFile(package, page, name ?? id, size, "", info.TryGetValue("download_need_signin", out var signed) && signed == "true");
            SaveSharePassword(package.Files[0]);
            return package;
        }
        if (!expand) return null;
        var selection = HttpUtility.ParseQueryString(source.Fragment.TrimStart('#'));
        string leafOnly = selection["file"];
        if (leafOnly != null && (!IsNutstorePath(leafOnly) || leafOnly.EndsWith("/", StringComparison.Ordinal))) return null;
        string selected = leafOnly == null ? selection["dir"] ?? "/" : leafOnly.Substring(0, leafOnly.LastIndexOf('/') + 1);
        if (!IsNutstorePath(selected)) return null;
        var pending = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        string prefix = selected.TrimEnd('/') + "/";
        pending.Enqueue(selected);
        var listing = new Uri(NutstoreOrigin, "d/ajax/dirops/pubDIRBrowse?hash=" + Uri.EscapeDataString(id));
        while (pending.Count > 0)
        {
            string folder = pending.Dequeue();
            if (!visited.Add(folder)) continue;
            var address = new Uri(listing.AbsoluteUri + "&relPath=" + Uri.EscapeDataString(folder));
            var entries = await ReadNutstoreJson(address, jar, token);
            foreach (var item in ArdObjects(entries, "objects"))
            {
                string path = Get(item, "relPath");
                string type = Get(item, "type");
                if (!IsNutstorePath(path) || !path.StartsWith(prefix, StringComparison.Ordinal) || path == folder || path == prefix ||
                    string.IsNullOrWhiteSpace(type) || leafOnly != null && path != leafOnly) continue;
                if (type == "directory")
                {
                    pending.Enqueue(path);
                    continue;
                }
                if (!found.Add(path)) continue;
                var localParts = path.Substring(prefix.Length).Split('/');
                string relative = string.Join(Path.DirectorySeparatorChar.ToString(), localParts.Take(localParts.Length - 1).Select(FileNames.Safe));
                var leaf = new UriBuilder(page) { Fragment = "file=" + Uri.EscapeDataString(path) }.Uri;
                AddNutstoreFile(package, leaf, localParts.Last(), Number(item, "size"), relative, false);
                SaveSharePassword(package.Files.Last());
            }
        }
        return package.Files.Count > 0 ? package : null;

        void SaveSharePassword(DownloadFile file)
        {
            if (!string.IsNullOrEmpty(protectedPassword))
                file.FFilePage = new PublishedFilePage(Nutstore, file.Url, account?.Name, protectedPassword);
        }
    }

    private static bool IsNutstorePath(string path) => path != null && path.StartsWith("/", StringComparison.Ordinal) &&
        !path.Contains('\\') && !path.Contains('\0') && !path.Split('/').Any(piece => piece is "." or "..");

    private static bool NutstoreDisabled(Dictionary<string, string> fields) =>
        new[] { "isdeleted", "isrevoked", "canNotAccess" }.Any(key => fields.TryGetValue(key, out var value) && value == "true");

    private static void AddNutstoreFile(Package package, Uri address, string name, long? size, string relative, bool accountRequired)
    {
        AddEGalleryFile(package, address, name, size);
        var file = package.Files.Last();
        file.RelativeFolder = relative;
        file.RequiresAccount = accountRequired && package.Account != null;
        file.HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumChunks: 1);
    }

    private async Task<HttpResponseMessage> OpenNutstoreFile(DownloadFile file, SavedAccount account, CancellationToken token,
        bool allowPrompt = true)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account is not { Enabled: true, Provider: Nutstore } ||
            file.FFilePage?.AccountName is { } bound && !string.Equals(bound, account?.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved Nutstore account for this download.");
        string id = NutstoreShareId(file.Url);
        var jar = await OpenNutstoreSession(account?.Provider == Nutstore ? account : null, token);
        var info = await ReadNutstoreShare(id, jar, token,
            allowPrompt: allowPrompt,
            password: SavedAccount.ReadProtectedValue(file.FFilePage?.ProtectedPassword),
            rememberPassword: password => file.FFilePage = new PublishedFilePage(Nutstore, file.Url, account?.Name,
                SavedAccount.ProtectValue(password)));
        if (!info.TryGetValue("isdir", out var directory) || NutstoreDisabled(info))
            throw new IOException("Nutstore no longer offers this share.");
        string path = HttpUtility.ParseQueryString(file.Url.Fragment.TrimStart('#'))["file"];
        bool collection = directory == "true";
        if (collection && !IsNutstorePath(path)) throw new IOException("The Nutstore file path is unavailable.");
        info.TryGetValue("name", out string originalName);
        var landing = new Uri(NutstoreOrigin, "p/" + id);
        Uri delivery = null;
        if (account?.Provider != Nutstore && info.TryGetValue("download_need_signin", out string signed) && signed == "true")
            delivery = ReadMediaLink(landing, info.TryGetValue("photoURL", out var photo) ? photo : null);
        if (delivery == null)
        {
            string route = collection ? "dirops/pubDIRLink" : "fileops/pubFileLink";
            string key = collection ? "&dn=null&p=" : "&name=";
            var endpoint = new Uri(NutstoreOrigin, "d/ajax/" + route + "?k=" + Uri.EscapeDataString(id) +
                key + Uri.EscapeDataString(collection ? path : originalName ?? file.Name) + "&forwin=1");
            var response = await ReadNutstoreJson(endpoint, jar, token);
            delivery = ReadMediaLink(landing, Get(response, "url"));
        }
        if (delivery == null) throw new IOException("Nutstore did not publish a download for this file.");
        var result = await GetFollowing(delivery, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("The file redirected to an invalid address.");
            if (target.Host == delivery.Host) request.Headers.Referrer = landing;
            if (IsTakefileOrigin(NutstoreOrigin, target))
            {
                string cookies = jar.GetCookieHeader(target);
                if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
            }
        });
        if (result.IsSuccessStatusCode && IsUnexpectedHtml(result, file))
        {
            using (result) throw new IOException("Nutstore returned a page instead of the file.");
        }
        return result;
    }
}
