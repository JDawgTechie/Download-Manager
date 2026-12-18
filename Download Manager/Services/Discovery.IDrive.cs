using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string IDrive = "idrive.com";
    private static readonly Uri IDriveHome = new("https://www.idrive.com/");
    private static readonly Regex IDriveShare = new(@"\A/idrive/sh/sh(?:/(?<value>[a-z0-9]{2,120})(?<path>/.*)?)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex IDriveId = new(@"\A[a-z0-9]{2,120}\z", RegexOptions.IgnoreCase);
    private static readonly Regex IDrivePrefetch = new("""\bvar\s+share_Response\s*=\s*(?<value>\{.*?\})\s*;""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex IDriveToken = new("""\bvar\s+evsTokenUrl\s*=\s*["'](?<value>[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private sealed record IDriveSession(Uri Server, CookieContainer Cookies, string Password, Dictionary<string, object>[] Contents);

    private static string IDriveShareId(Uri source)
    {
        if (!IsPostVideoAddress(source, IDrive)) return null;
        var match = IDriveShare.Match(source.AbsolutePath);
        if (!match.Success) return null;
        string id = match.Groups["value"].Value;
        if (id.Length == 0) id = HttpUtility.ParseQueryString(source.Query)["k"];
        return IDriveId.IsMatch(id ?? "") ? id : null;
    }

    private static bool IsIDriveServer(Uri address) => IsPublishedFileDelivery(address) &&
        (IsHost(address, IDrive) || IsHost(address, "evssync.com") || IsHost(address, "idriveonline.com"));

    private async Task<IDriveSession> OpenIDrive(string id, string password, CancellationToken token, bool allowPrompt = true)
    {
        var jar = new CookieContainer();
        var address = new Uri(IDriveHome, "idrive/sh/sh/" + id);
        var (page, html) = await ReadScopedMemberPage(IDriveHome, address, jar, token, siteName: IDrive);
        var (passwordAction, fields) = ReadRegionalForm(IDriveHome, page, html,
            (_, form) => form.IndexOf("name=\"password\"", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         form.IndexOf("name='password'", StringComparison.OrdinalIgnoreCase) >= 0);
        if (passwordAction != null)
        {
            if (string.IsNullOrEmpty(password) && allowPrompt && RequestAllsyncPassword != null)
                password = await RequestAllsyncPassword(IDrive, token);
            if (string.IsNullOrEmpty(password)) throw new IOException("The IDrive share needs a password.");
            fields["password"] = password;
            (page, html) = await ReadScopedMemberPage(IDriveHome, passwordAction, jar, token, fields, IDrive);
            if (ReadRegionalForm(IDriveHome, page, html, (_, form) => form.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0).Address != null)
                throw new IOException("IDrive did not accept the share password.");
        }
        string state = IDrivePrefetch.Match(html).Groups["value"].Value.Trim();
        if (state.Length == 0) throw new IOException("The IDrive share did not publish file information.");
        var prefetch = Parse(state);
        var tokenUrl = ReadMediaLink(page, FilePageValue(IDriveToken, html));
        if (IsIDriveServer(tokenUrl))
        {
            using var handshake = await GetFollowing(tokenUrl, token, (request, target) =>
            {
                if (!IsIDriveServer(target)) throw new InvalidDataException("The IDrive session redirected outside the storage service.");
                ApplyIDriveCookies(request, target, jar);
            }, HttpMethod.Head);
            RememberIDriveCookies(handshake, handshake.RequestMessage.RequestUri, jar);
            handshake.EnsureSuccessStatusCode();
        }
        string shareid = Get(prefetch, "shareid");
        if (!IDriveId.IsMatch(shareid ?? "")) shareid = id;
        var properties = await ReadIDriveApi(new Uri(IDriveHome, "idrive/home/shareProperties"),
            new Dictionary<string, string> { ["shareid"] = shareid }, jar, token);
        string host = Get(properties, "serverAddress") ?? Get(prefetch, "serverAddress");
        if (string.IsNullOrWhiteSpace(host)) throw new IOException("The IDrive share has no storage server.");
        var server = ReadMediaLink(page, host.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? host : "https://" + host);
        if (!IsIDriveServer(server)) throw new InvalidDataException("IDrive returned an invalid storage server.");
        var contents = ArdObjects(properties, "contents");
        return new IDriveSession(server, jar, password, contents.Length == 0 ? ArdObjects(prefetch, "contents") : contents);
    }

    private static void ApplyIDriveCookies(HttpRequestMessage request, Uri address, CookieContainer jar)
    {
        string cookie = jar.GetCookieHeader(address);
        if (cookie.Length != 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
    }

    private static void RememberIDriveCookies(HttpResponseMessage response, Uri address, CookieContainer jar)
    {
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (string value in values)
                try { jar.SetCookies(address, value); }
                catch (CookieException) { }
    }

    private async Task<Dictionary<string, object>> ReadIDriveApi(Uri address, Dictionary<string, string> fields,
        CookieContainer jar, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new FormUrlEncodedContent(fields) };
        ApplyIDriveCookies(request, address, jar);
        request.Headers.Referrer = IDriveHome;
        request.Headers.Accept.ParseAdd("application/json");
        using var reply = await SendForHeaders(request, token);
        RememberIDriveCookies(reply, address, jar);
        reply.EnsureSuccessStatusCode();
        return Parse(await ReadText(reply.Content, token));
    }

    private async Task<DownloadFile> ResolveQueuedIDrive(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var marker = saved.FFilePage?.Provider == IDrive ? saved.FFilePage.Page : saved.Url;
        var share = IDriveShareId(source) != null ? source : IDriveShareId(marker) != null ? marker : null;
        string id = IDriveShareId(share);
        if (id == null) return null;
        string path = IDriveShareId(marker) == id
            ? HttpUtility.ParseQueryString(marker.Fragment.TrimStart('#'))["path"]
            : IsIDriveServer(saved.Url) && saved.Url.AbsolutePath.Equals("/evs/downloadFile", StringComparison.Ordinal)
                ? HttpUtility.ParseQueryString(saved.Url.Query)["p"] : null;
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096) return null;
        string password = saved.FFilePage?.Provider == IDrive ? SavedAccount.ReadProtectedValue(saved.FFilePage.ProtectedPassword) : null;
        var package = await DiscoverIDrive(share, destination, true, token, password, allowPrompt: false);
        var matches = package?.Files.Where(file =>
            HttpUtility.ParseQueryString(file.Url.Fragment.TrimStart('#'))["path"] == path &&
            string.Equals(saved.Name, file.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches?.Length == 1 ? RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved)) : null;
    }

    private async Task<Package> DiscoverIDrive(Uri source, string destination, bool expand, CancellationToken token,
        string savedPassword = null, bool allowPrompt = true)
    {
        string id = IDriveShareId(source);
        if (id == null || !expand) return null;
        var session = await OpenIDrive(id, savedPassword, token, allowPrompt);
        var result = new Package { Source = source, Destination = destination, Name = id };
        string qualifier = Uri.UnescapeDataString(IDriveShare.Match(source.AbsolutePath).Groups["path"].Value).Trim('/');
        var folders = new Queue<(string Remote, string Relative)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in session.Contents)
        {
            string remote = Get(item, "resourcePath");
            if (string.IsNullOrWhiteSpace(remote)) continue;
            string name = FileNames.Safe(Get(item, "name") ?? remote.Split('/').Last());
            if (Get(item, "resourceType") == "0")
            {
                string selected = remote.TrimEnd('/') + "/" + (qualifier.Length == 0 ? "" : qualifier + "/");
                folders.Enqueue((selected, qualifier.Length > 0 ? FileNames.Safe(qualifier.Split('/').Last()) : name));
            }
            else if (qualifier.Length == 0 || qualifier == name) AddFile(item, remote, name, null);
        }
        while (folders.Count > 0 && seen.Count < 1500)
        {
            var folder = folders.Dequeue();
            if (!seen.Add(folder.Remote)) continue;
            var listing = await ReadIDriveApi(new Uri(session.Server, "/evs/browseFolder"), new Dictionary<string, string>
            {
                ["p"] = folder.Remote, ["json"] = "yes", ["device_id"] = ""
            }, session.Cookies, token);
            if (!string.Equals(Get(listing, "message"), "SUCCESS", StringComparison.OrdinalIgnoreCase)) continue;
            string parent = Get(listing, "path") ?? folder.Remote;
            foreach (var item in ArdObjects(listing, "contents"))
            {
                string name = Get(item, "name");
                if (string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(new[] { '/', '\\' }) >= 0) continue;
                string remote = parent.TrimEnd('/') + "/" + name;
                if (ArdFlag(item, "is_dir")) folders.Enqueue((remote + "/", Path.Combine(folder.Relative, FileNames.Safe(name))));
                else AddFile(item, remote, FileNames.Safe(name), folder.Relative);
            }
        }
        return result.Files.Count == 0 ? null : result;

        void AddFile(Dictionary<string, object> metadata, string remote, string name, string folder)
        {
            var marker = new UriBuilder(new Uri(IDriveHome, "idrive/sh/sh/" + id)) { Fragment = "path=" + Uri.EscapeDataString(remote) }.Uri;
            AddEGalleryFile(result, marker, name, Number(metadata, "size"));
            var file = result.Files.Last();
            file.RelativeFolder = folder;
            file.FFilePage = new PublishedFilePage(IDrive, marker, null,
                string.IsNullOrEmpty(session.Password) ? null : SavedAccount.ProtectValue(session.Password));
        }
    }

    private async Task<HttpResponseMessage> OpenIDriveFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var saved = file.FFilePage;
        string id = IDriveShareId(saved.Page);
        string path = HttpUtility.ParseQueryString(saved.Page.Fragment.TrimStart('#'))["path"];
        if (id == null || string.IsNullOrWhiteSpace(path) || path.Length > 4096) throw new IOException("The saved IDrive file is unavailable.");
        var session = await OpenIDrive(id, SavedAccount.ReadProtectedValue(saved.ProtectedPassword), token);
        var address = new Uri(session.Server, "/evs/downloadFile?version=0&p=" + Uri.EscapeDataString(path));
        return await GetFollowing(address, token, (request, target) =>
        {
            if (!IsIDriveServer(target)) throw new InvalidDataException("The IDrive file redirected outside its storage service.");
            ApplyIDriveCookies(request, target, session.Cookies);
            request.Headers.Referrer = IDriveHome;
            range(request, target);
        });
    }
}
