using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string FShare = "fshare.vn";
    private static readonly Uri FShareOrigin = new("https://www.fshare.vn/");
    private static readonly Regex FSharePath = new(@"\A/(?<kind>file|folder)/(?<id>[a-z0-9]{1,160})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FShareCode = new(@"\A[a-z0-9]{1,160}\z", RegexOptions.IgnoreCase);
    private static readonly Regex FShareLoginState = new("""/(?:site/)?logout|/account/logout|(?:class|id)\s*=\s*["'][^"']*\buser-menu\b""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FShareName = new("""\bid\s*=\s*["']file-name-r["'][^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FShareSize = new("""\bfa-hdd-o["'][^>]*></i>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FShareDelivery = new("""["'](?<url>https://[a-z0-9.-]+\.fshare\.vn/(?:vip|dl|download)/[^"'<>\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FShareWait = new("""\bvar\s+count\s*=\s*["']?(?<value>[0-9]{1,4})""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsFShare(Uri source) => (IsPostVideoAddress(source, FShare) || IsPostVideoAddress(source, "mega.1280.com")) &&
        FSharePath.IsMatch(source.AbsolutePath);

    private async Task<CookieContainer> OpenFShareAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: FShare }) throw new IOException("Select an enabled Fshare account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the Fshare password or signed-in session cookies.");
        var jar = new CookieContainer();
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, FShareOrigin, secret, FShare);
        else
        {
            var (page, login) = await ReadScopedMemberPage(FShareOrigin, new Uri(FShareOrigin, "site/login"), jar, token, siteName: FShare);
            var (action, fields) = ReadRegionalForm(FShareOrigin, page, login, (endpoint, contents) =>
                endpoint.AbsolutePath == "/site/login" && contents.IndexOf("LoginForm", StringComparison.OrdinalIgnoreCase) >= 0);
            if (action == null)
                throw new IOException("Complete Fshare sign-in in your browser and enter the session cookies.");
            fields["LoginForm[email]"] = account.Name;
            fields["LoginForm[password]"] = secret;
            await ReadScopedMemberPage(FShareOrigin, action, jar, token, fields, FShare);
        }
        var (_, profile) = await ReadScopedMemberPage(FShareOrigin, new Uri(FShareOrigin, "account/profile"), jar, token, siteName: FShare);
        if (!FShareLoginState.IsMatch(profile)) throw new IOException("Fshare did not confirm the saved account.");
        account.EngineStatus = Regex.IsMatch(profile, @"\bVIP\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)) ? "Signed in (Premium)" : "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverFShare(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsFShare(source) || account != null && (!account.Enabled || account.Provider != FShare)) return null;
        var match = FSharePath.Match(source.AbsolutePath);
        bool folder = match.Groups["kind"].Value.Equals("folder", StringComparison.OrdinalIgnoreCase);
        if (folder && !expand) return null;
        string id = match.Groups["id"].Value;
        Uri start = new(FShareOrigin, (folder ? "folder/" : "file/") + id);
        var jar = account == null ? new CookieContainer() : await OpenFShareAccount(account, token);
        var package = new Package { Source = source, Destination = destination, Name = id, Account = account };
        if (!folder)
        {
            var (page, html) = await ReadScopedMemberPage(FShareOrigin, start, jar, token, siteName: FShare);
            string name = FilePageValue(FShareName, html);
            if (name.Length == 0) name = EGalleryTitle(page, html).Replace(" - Fshare", "").Replace("Fshare - ", "").Trim();
            package.Name = FileNames.Safe(name);
            string sizeLabel = FilePageValue(FShareSize, html);
            AddFile(id, name, ParseDataHuSize(sizeLabel), null);
            package.Files[0].HasEstimatedSize = package.Files[0].Size.HasValue && IsFFileSizeEstimate(sizeLabel);
            return package;
        }

        var pending = new Queue<(string Id, string Path)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Enqueue((id, null));
        while (pending.Count > 0 && visited.Count < 120)
        {
            var item = pending.Dequeue();
            if (!visited.Add(item.Id)) continue;
            Uri listing = new(FShareOrigin, "api/v3/files/folder?linkcode=" + item.Id + "&sort=type,name");
            var pages = new HashSet<Uri>();
            while (listing != null && pages.Count < 100 && pages.Add(listing))
            {
                var (_, body) = await ReadScopedMemberPage(FShareOrigin, listing, jar, token, siteName: FShare);
                var payload = body.TrimStart();
                if (!payload.StartsWith("{", StringComparison.Ordinal)) break;
                var data = Parse(payload);
                if (item.Id == id) package.Name = FileNames.Safe(Get(Map(data, "current"), "name") ?? id);
                foreach (var entry in ArdObjects(data, "items"))
                {
                    string code = Get(entry, "linkcode");
                    string name = Get(entry, "name");
                    long? size = Number(entry, "size");
                    if (code == null || !FShareCode.IsMatch(code) || string.IsNullOrWhiteSpace(name)) continue;
                    if (string.IsNullOrEmpty(Get(entry, "mimetype")) && (size ?? 0) == 0)
                    {
                        string part = FileNames.Safe(name);
                        pending.Enqueue((code, item.Path == null ? part : Path.Combine(item.Path, part)));
                    }
                    else if (files.Add(code)) AddFile(code, name, size, item.Path);
                }
                string next = Get(Map(data, "_links"), "next");
                if (next != null && next.StartsWith("/v3/", StringComparison.Ordinal)) next = "/api" + next;
                listing = Uri.TryCreate(FShareOrigin, next, out var target) && IsTakefileOrigin(FShareOrigin, target) &&
                    target.AbsolutePath == "/api/v3/files/folder" ? target : null;
            }

            if (pages.Count == 1 && !files.Any() && pending.Count == 0)
            {
                Uri folderPage = new(FShareOrigin, "folder/" + item.Id);
                var (page, html) = await ReadScopedMemberPage(FShareOrigin, folderPage, jar, token, siteName: FShare);
                foreach (Match link in AlphaEpisodeAnchors.Matches(html))
                {
                    string raw = ReadHtmlAttribute(link.Groups["attributes"].Value, "href");
                    if (!Uri.TryCreate(page, WebUtility.HtmlDecode(raw), out var address) || !IsTakefileOrigin(FShareOrigin, address)) continue;
                    var found = FSharePath.Match(address.AbsolutePath);
                    if (!found.Success || found.Groups["kind"].Value != "file" || !files.Add(found.Groups["id"].Value)) continue;
                    string title = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
                    AddFile(found.Groups["id"].Value, title.Length == 0 ? found.Groups["id"].Value : title, null, item.Path);
                }
            }
        }
        return package.Files.Count == 0 ? null : package;

        void AddFile(string code, string name, long? size, string path)
        {
            var page = new Uri(FShareOrigin, "file/" + code);
            AddEGalleryFile(package, page, name, size);
            var file = package.Files[package.Files.Count - 1];
            file.FFilePage = new PublishedFilePage(FShare, page, account?.Name, null);
            file.RequiresAccount = account != null;
            file.RelativeFolder = path;
            bool premium = account?.EngineStatus == "Signed in (Premium)";
            file.HttpPolicy = new SavedHttpPolicy(true, premium, 0, MaximumActiveFiles: premium ? 0 : 1);
        }
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveFShare(PublishedFilePage saved, SavedAccount account, CancellationToken token)
    {
        var start = saved.Page;
        if (!IsTakefileOrigin(FShareOrigin, start) || !FSharePath.IsMatch(start.AbsolutePath)) return default;
        var jar = account == null ? new CookieContainer() : await OpenFShareAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(FShareOrigin, start, jar, token, siteName: FShare);
        for (int step = 0; step < 3; step++)
        {
            if (ShareChallenge.IsMatch(html)) break;
            int.TryParse(FilePageValue(FShareWait, html), out int seconds);
            if (seconds > 180) break;
            if (seconds > 0) await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            string raw = FShareDelivery.Match(html.Replace(@"\/", "/")).Groups["url"].Value;
            if (Uri.TryCreate(WebUtility.HtmlDecode(raw), UriKind.Absolute, out var ready) && IsPublishedFileDelivery(ready) && IsHost(ready, FShare))
                return (ready, jar);
            var (endpoint, fields) = ReadRegionalForm(FShareOrigin, page, html, (uri, _) =>
                uri.AbsolutePath is "/download/get" or "/download/Get");
            if (endpoint == null) break;
            if (html.IndexOf("DownloadForm[pwd]", StringComparison.OrdinalIgnoreCase) >= 0 &&
                Regex.IsMatch(html, """<input[^>]*type\s*=\s*["']password["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
                fields["DownloadForm[pwd]"] = await ReadDropCollectionPassword(FSharePath.Match(start.AbsolutePath).Groups["id"].Value, token);
            fields["ajax"] = "download-form";
            (page, html) = await ReadScopedMemberPage(FShareOrigin, endpoint, jar, token, fields, FShare,
                request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
            if (html.TrimStart().StartsWith("{", StringComparison.Ordinal))
            {
                var data = Parse(html);
                if (Uri.TryCreate(Get(data, "url") ?? Get(data, "location"), UriKind.Absolute, out var direct) &&
                    IsPublishedFileDelivery(direct) && IsHost(direct, FShare)) return (direct, jar);
            }
        }
        return (null, jar);
    }
}
