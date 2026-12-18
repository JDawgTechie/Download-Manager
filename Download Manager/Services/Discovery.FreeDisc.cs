using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string FreeDisc = "freedisc.pl";
    private static readonly Uri FreeDiscOrigin = new("https://freedisc.pl/");
    private static readonly Regex FreeDiscPath = new(@"\A/(?<user>[a-z0-9_-]{1,160}),(?<kind>f|d)-(?<id>[0-9]{1,20})(?:,[a-z0-9_-]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FreeDiscEmbed = new(@"\A/embed/(?:audio|video)/(?<id>[0-9]{1,20})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FreeDiscSlug = new(@"\A[a-z0-9_-]{1,300}\z", RegexOptions.IgnoreCase);
    private static readonly Regex FreeDiscLogout = new("""\bid\s*=\s*["']btnLogout["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FreeDiscStream = new("""\bdata-video-url\s*=\s*["'](?<url>https://[^"'\s<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<Dictionary<string, object>> ReadFreeDisc(string path, CookieContainer jar, CancellationToken token, object payload = null)
    {
        var address = new Uri(FreeDiscOrigin, path);
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, address);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        string cookie = jar.GetCookieHeader(address);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (payload != null)
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (string value in values)
                try { jar.SetCookies(address, value); }
                catch (CookieException) { }
        if (!response.IsSuccessStatusCode) return null;
        string json = (await ReadText(response.Content, token)).TrimStart();
        return json.StartsWith("{", StringComparison.Ordinal) ? Parse(json) : null;
    }

    private async Task<CookieContainer> OpenFreeDiscAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: FreeDisc }) throw new IOException("Select an enabled FreeDisc account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the FreeDisc password or browser session cookies.");
        var cookies = new CookieContainer();
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(cookies, FreeDiscOrigin, secret, FreeDisc);
        var (_, page) = await ReadScopedMemberPage(FreeDiscOrigin, FreeDiscOrigin, cookies, token, siteName: FreeDisc);
        if (!FreeDiscLogout.IsMatch(page) && !ShareChallenge.IsMatch(page) && !IsAbbyWintersCookie(secret) && !secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
        {
            var login = await ReadFreeDisc("account/signin_set", cookies, token,
                new { email_login = account.Name, password_login = secret, remember_login = 1, provider_login = "" });
            page = Get(Map(login, "response"), "html") ?? "";
        }
        if (!FreeDiscLogout.IsMatch(page)) throw new IOException("FreeDisc did not confirm the account. Complete any verification in the browser.");
        account.EngineStatus = "Signed in";
        return cookies;
    }

    private async Task<Package> DiscoverFreeDisc(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, FreeDisc) || account != null && (account.Provider != FreeDisc || !account.Enabled)) return null;
        Uri start = new(FreeDiscOrigin, source.AbsolutePath.TrimStart('/'));
        var match = FreeDiscPath.Match(start.AbsolutePath);
        var embed = FreeDiscEmbed.Match(start.AbsolutePath);
        if (!match.Success && !embed.Success) return null;
        string id = (match.Success ? match : embed).Groups["id"].Value;
        string user = match.Groups["user"].Value;
        bool folder = match.Groups["kind"].Value.Equals("d", StringComparison.OrdinalIgnoreCase);
        if (folder && !expand) return null;
        var jar = account == null ? new CookieContainer() : await OpenFreeDiscAccount(account, token);
        var package = new Package { Source = source, Destination = destination, Account = account, Name = id };
        if (!folder)
        {
            Dictionary<string, object> info = null;
            if (match.Success)
            {
                var data = await ReadFreeDisc("file/file_data/get/" + user + "/" + id, jar, token);
                var wrapper = Map(Map(data, "response"), "data") ?? Map(data, "data") ?? data;
                info = Map(wrapper, "file_data") ?? wrapper;
            }
            string name = Get(info, "fileName");
            if (string.IsNullOrWhiteSpace(name))
            {
                var (page, html) = await ReadScopedMemberPage(FreeDiscOrigin, start, jar, token, siteName: FreeDisc);
                name = EGalleryTitle(page, html);
            }
            else
            {
                string extension = Get(info, "fileExtension");
                if (!string.IsNullOrWhiteSpace(extension) && FreeDiscSlug.IsMatch(extension) &&
                    !name.EndsWith("." + extension, StringComparison.OrdinalIgnoreCase)) name += "." + extension;
            }
            package.Name = FileNames.Safe(name);
            AddFile(start, name, Number(info, "fileSize"), null);
            return package;
        }

        var tree = await ReadFreeDisc("directory/directory_data/get_tree/" + user, jar, token);
        var directory = Map(Map(tree, "response"), "data");
        var queued = new Queue<(string Id, string Folder)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        queued.Enqueue((id, null));
        while (queued.Count > 0 && seen.Count < 150)
        {
            var item = queued.Dequeue();
            if (!seen.Add(item.Id)) continue;
            var entries = await ReadFreeDisc("directory/directory_data/get/" + user + "/" + item.Id, jar, token);
            var wrapper = Map(Map(entries, "response"), "data");
            var content = Map(wrapper, "data");
            if (item.Id == id) package.Name = FileNames.Safe(Get(wrapper, "name") ?? id);
            foreach (var value in (Map(directory, item.Id)?.Values ?? Enumerable.Empty<object>())
                .Concat(content?.Values ?? Enumerable.Empty<object>()).OfType<Dictionary<string, object>>())
            {
                string key = Get(value, "id");
                string type = Get(value, "type")?.ToLowerInvariant();
                string name = Get(value, "name");
                if (key == null || !long.TryParse(key, out _) || string.IsNullOrWhiteSpace(name)) continue;
                if (type == "d")
                {
                    string label = FileNames.Safe(name);
                    queued.Enqueue((key, item.Folder == null ? label : Path.Combine(item.Folder, label)));
                    continue;
                }
                if (type != "f" || !files.Add(key)) continue;
                string slug = Get(value, "name_url");
                Uri page = new(FreeDiscOrigin, user + ",f-" + key + (slug != null && FreeDiscSlug.IsMatch(slug) ? "," + slug : ""));
                AddFile(page, name, Number(value, "size") ?? ParseDataHuSize(Get(value, "size_format") ?? ""), item.Folder);
            }
        }
        return package.Files.Count == 0 ? null : package;

        void AddFile(Uri page, string name, long? size, string path)
        {
            AddEGalleryFile(package, page, name, size);
            var file = package.Files[package.Files.Count - 1];
            file.FFilePage = new PublishedFilePage(FreeDisc, page, account?.Name, null);
            file.RequiresAccount = account != null;
            file.RelativeFolder = path;
            file.HttpPolicy = new SavedHttpPolicy(true, false, 0);
        }
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveFreeDisc(PublishedFilePage saved, SavedAccount account, CancellationToken token)
    {
        var page = saved.Page;
        if (!IsTakefileOrigin(FreeDiscOrigin, page)) return default;
        var jar = account == null ? new CookieContainer() : await OpenFreeDiscAccount(account, token);
        var match = FreeDiscPath.Match(page.AbsolutePath);
        var embed = FreeDiscEmbed.Match(page.AbsolutePath);
        if (match.Success && match.Groups["kind"].Value.Equals("f", StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(match.Groups["id"].Value, out long number))
        {
            string id = match.Groups["id"].Value;
            var result = await ReadFreeDisc("download/payment_info", jar, token,
                new { item_id = id, item_type = 1, code = "", file_id = number, no_headers = 1, menu_visible = 0 });
            var download = Map(Map(result, "response"), "download_data");
            string prefix = Get(download, "download_url"), item = Get(download, "item_id"), timestamp = Get(download, "time");
            if (prefix != null && item != null && timestamp != null && FreeDiscSlug.IsMatch(item) && FreeDiscSlug.IsMatch(timestamp) &&
                Uri.TryCreate(prefix + item + "/" + timestamp, UriKind.Absolute, out var direct) && IsPublishedFileDelivery(direct))
                return (direct, jar);
        }
        if (embed.Success)
        {
            var (_, html) = await ReadScopedMemberPage(FreeDiscOrigin, page, jar, token, siteName: FreeDisc);
            if (Uri.TryCreate(FreeDiscStream.Match(html).Groups["url"].Value, UriKind.Absolute, out var stream) && IsPublishedFileDelivery(stream))
                return (stream, jar);
        }
        return (null, jar);
    }
}
