using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string EroScripts = "discuss.eroscripts.com";
    private static readonly Uri EroOrigin = new("https://discuss.eroscripts.com/");
    private static readonly Regex EroTopicPath = new(
        @"\A/t/(?:[a-z0-9_-]+/)?(?<id>[0-9]+)(?:/[0-9]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex EroUploadPath = new(
        @"\A/(?:secure-)?uploads/[^/]+(?:/[^/]+)+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex EroContentAddress = new(
        @"\A(?<sha1>[a-f0-9]{40})\.[a-z0-9]{1,16}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private sealed record EroSession(CookieContainer Cookies, string Key);

    private static bool IsEroUpload(Uri address) => IsPostVideoAddress(address, EroScripts) && address.Host == EroScripts &&
        EroUploadPath.IsMatch(address.AbsolutePath);

    private static void ApplyEroSession(HttpRequestMessage request, EroSession session)
    {
        if (session.Key != null) request.Headers.TryAddWithoutValidation("User-Api-Key", session.Key);
    }

    private async Task<EroSession> OpenEroSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: EroScripts }) throw new IOException("Select an EroScripts account.");
        string secret = account.Secret()?.TrimStart();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter an EroScripts password, session cookies, or user API key.");
        var jar = new CookieContainer();
        string key = null;
        if (secret.StartsWith("key:", StringComparison.OrdinalIgnoreCase))
        {
            key = secret.Substring(4).Trim();
            if (!ValidPortalToken(key)) throw new IOException("Enter a valid EroScripts user API key.");
        }
        else if (IsAbbyWintersCookie(secret) || secret.StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, EroOrigin, secret, EroScripts);
        else
        {
            var (_, data) = await ReadScopedMemberPage(EroOrigin, new Uri(EroOrigin, "session/csrf"), jar, token, siteName: "EroScripts",
                headers: request => request.Headers.Accept.ParseAdd("application/json"));
            string csrf = Get(Parse(data), "csrf");
            if (!ValidPortalToken(csrf)) throw new IOException("EroScripts did not issue a sign-in token.");
            var fields = new Dictionary<string, string> { ["login"] = account.Name, ["password"] = secret };
            var (_, reply) = await ReadScopedMemberPage(EroOrigin, new Uri(EroOrigin, "session"), jar, token, fields, "EroScripts", request =>
            {
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                request.Headers.TryAddWithoutValidation("Origin", EroOrigin.GetLeftPart(UriPartial.Authority));
                request.Headers.Referrer = new Uri(EroOrigin, "login");
            });
            var result = Parse(reply);
            if (Get(result, "reason")?.IndexOf("factor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                ArdFlag(result, "second_factor_required"))
                throw new IOException("Complete EroScripts two-factor sign-in in your browser and enter your session cookies.");
            if (!string.IsNullOrWhiteSpace(Get(result, "error"))) throw new IOException("EroScripts did not accept the saved credentials.");
        }
        var session = new EroSession(jar, key);
        var profile = await ReadEroJson("session/current.json", session, token);
        if (string.IsNullOrWhiteSpace(Get(Map(profile, "current_user"), "username")))
            throw new IOException("EroScripts did not accept the saved session.");
        account.EngineStatus = "Signed in";
        return session;
    }

    private async Task<Dictionary<string, object>> ReadEroJson(string route, EroSession session, CancellationToken token)
    {
        var (_, json) = await ReadScopedMemberPage(EroOrigin, new Uri(EroOrigin, route), session.Cookies, token,
            siteName: "EroScripts", headers: request =>
            {
                request.Headers.Accept.ParseAdd("application/json");
                ApplyEroSession(request, session);
            });
        return Parse(json);
    }

    private Task<HttpResponseMessage> SendEroUpload(Uri address, EroSession session, HttpMethod method,
        Action<HttpRequestMessage, Uri> range, CancellationToken token) =>
        GetFollowing(address, token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsDebridPublicLink(target)) throw new InvalidDataException("EroScripts redirected to an unsupported upload address.");
            if (IsTakefileOrigin(EroOrigin, target))
            {
                string cookie = session.Cookies.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
                ApplyEroSession(request, session);
            }
            range?.Invoke(request, target);
        }, method);

    private static bool IsEroFile(HttpResponseMessage response) => response.IsSuccessStatusCode &&
        response.Content.Headers.ContentType?.MediaType is not ("text/html" or "application/xhtml+xml");

    private async Task<Package> DiscoverEroScripts(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, EroScripts) || source.Host != EroScripts) return null;
        var topic = EroTopicPath.Match(source.AbsolutePath);
        if (!IsEroUpload(source) && !(expand && topic.Success)) return null;
        if (account == null) return null;
        var session = await OpenEroSession(account, token);
        var package = new Package { Source = source, Destination = destination, Account = account };
        var links = new Dictionary<Uri, string>();
        var previewImages = new List<Uri>();
        if (topic.Success)
        {
            string route = "t/" + topic.Groups["id"].Value;
            var result = await ReadEroJson(route + ".json", session, token);
            package.Name = FileNames.Safe(Get(result, "title") ?? topic.Groups["id"].Value);
            var postStream = Map(result, "post_stream");
            var posts = ArdObjects(postStream, "posts");
            foreach (var post in posts) AddPost(post);
            var already = new HashSet<long>(posts.Select(post => Number(post, "id") ?? 0));
            if (postStream?.TryGetValue("stream", out var ids) == true && ids is System.Collections.IList stream)
            {
                var remaining = stream.Cast<object>().Select(item => long.TryParse(item?.ToString(), out long id) ? id : 0)
                    .Where(id => id > 0 && already.Add(id)).ToArray();
                for (int offset = 0; offset < remaining.Length; offset += 20)
                {
                    string query = string.Join("&", remaining.Skip(offset).Take(20).Select(id => "post_ids%5B%5D=" + id));
                    var detail = await ReadEroJson(route + "/posts.json?" + query, session, token);
                    foreach (var post in ArdObjects(Map(detail, "post_stream"), "posts")) AddPost(post);
                }
            }
        }
        else links.Add(new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri, null);
        string primaryScript = links.Values.FirstOrDefault(name => FileNames.Extension(name ?? "").Equals(".funscript", StringComparison.OrdinalIgnoreCase));
        string previewBase = FileNames.Safe(primaryScript == null ? package.Name : Path.GetFileNameWithoutExtension(primaryScript).Split('.')[0]);
        for (int index = 0; index < previewImages.Count; index++)
        {
            var preview = previewImages[index];
            string extension = FileNames.Extension(preview.AbsolutePath);
            links[preview] = $"{previewBase}-{index + 1}{extension}";
        }
        foreach (var entry in links)
        {
            using var response = await SendEroUpload(entry.Key, session, HttpMethod.Head, null, token);
            if (!IsEroFile(response) && response.StatusCode is not (HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)) continue;
            string name = previewImages.Contains(entry.Key) ? entry.Value : response.Content.Headers.ContentDisposition?.FileNameStar ??
                response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? entry.Value ??
                Uri.UnescapeDataString(entry.Key.Segments.Last());
            name = FileNames.Safe(name);
            package.Name ??= name;
            package.Files.Add(new DownloadFile
            {
                Url = entry.Key, Name = name, Size = IsEroFile(response) ? response.Content.Headers.ContentLength : null,
                Category = FileNames.Category(name), RequiresAccount = true,
                FileAccount = new DownloadAccount(account.Provider, account.Name)
            });
        }
        return package.Files.Count == 0 ? null : package;

        void AddPost(Dictionary<string, object> post)
        {
            string html = Get(post, "cooked") ?? "";
            foreach (Match item in AlphaEpisodeAnchors.Matches(html))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(item.Groups["attributes"].Value, "href"));
                if (!Uri.TryCreate(EroOrigin, href, out var address) || !IsEroUpload(address)) continue;
                string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(item.Groups["label"].Value, "")).Trim();
                links[new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri] = Path.HasExtension(label) ? label : null;
            }
            if (Number(post, "post_number") != 1) return;
            foreach (Match item in EhTags.Matches(html))
            {
                string attrs = item.Groups["attrs"].Value;
                string value = ReadHtmlAttribute(attrs, "data-original");
                if (value.Length == 0) value = ReadHtmlAttribute(attrs, "src");
                value = WebUtility.HtmlDecode(value);
                if (Uri.TryCreate(EroOrigin, value, out var address) && IsEroUpload(address) &&
                    FileNames.Category(address.AbsolutePath) == FileCategory.Images && !previewImages.Contains(address))
                    previewImages.Add(address);
            }
        }
    }

    private async Task<DownloadFile> ResolveQueuedEroScripts(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize ||
            account is not { Enabled: true, Provider: EroScripts } ||
            saved.FileAccount is { } bound && (bound.Provider != account.Provider ||
                !string.Equals(bound.Name, account.Name, StringComparison.OrdinalIgnoreCase)))
            return null;
        var properties = ReadQueuedProperties(saved);
        var mainLink = DirectHttpAddress(Get(properties, "mainlink"));
        var uploads = ReadQueuedStreamPages(saved, source, IsEroUpload).Append(mainLink).Where(IsEroUpload)
            .GroupBy(address => address.AbsolutePath, StringComparer.Ordinal).Take(2).ToArray();
        var upload = IsEroUpload(saved.Url) ? saved.Url : uploads.Length == 1 ? uploads[0].First() : null;
        string checksum = ReadQueuedChecksum(saved);
        string identity = saved.Url is { Scheme: "https" } && IsDebridPublicLink(saved.Url)
            ? EroContentAddress.Match(saved.Url.Segments.Last().Trim('/')).Groups["sha1"].Value : "";
        if (identity.Length == 0 && checksum?.Length == 40) identity = checksum;
        bool IsTopic(Uri address) => IsPostVideoAddress(address, EroScripts) && EroTopicPath.IsMatch(address.AbsolutePath);
        var topics = ReadQueuedStreamPages(saved, source, IsTopic).Append(mainLink).Where(IsTopic)
            .GroupBy(address => EroTopicPath.Match(address.AbsolutePath).Groups["id"].Value, StringComparer.Ordinal)
            .Take(2).ToArray();
        var topic = topics.Length == 1 ? topics[0].First() : null;
        DownloadFile current = null;
        if (upload != null)
            current = (await DiscoverEroScripts(upload, destination, account, false, token))?.Files.SingleOrDefault();
        if (current == null && identity.Length > 0 && topic != null)
        {
            var package = await DiscoverEroScripts(topic, destination, account, true, token);
            var candidates = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(EroContentAddress.Match(file.Url.Segments.Last().Trim('/')).Groups["sha1"].Value,
                    identity, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (candidates?.Length == 1)
            {
                current = candidates[0];
                checksum ??= identity;
            }
        }
        if (current == null || !string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Size == null)
        {
            using var response = await OpenEroUpload(current, account, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token);
            if (response.StatusCode != HttpStatusCode.PartialContent ||
                response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
                response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range) return null;
            current.Size = range.Length;
        }
        return RestoreIdentifiedQueuedFile(saved, current, checksum);
    }

    private async Task<HttpResponseMessage> OpenEroUpload(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount is { } bound && (account?.Provider != bound.Provider ||
            !string.Equals(account?.Name, bound.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the EroScripts account used to add this file.");
        var session = await OpenEroSession(account, token);
        var response = await SendEroUpload(file.Url, session, HttpMethod.Get, range, token);
        if (response.IsSuccessStatusCode && !IsEroFile(response))
        {
            using (response) throw new IOException("EroScripts returned a page instead of the upload.");
        }
        return RequireSavedDeliverySize(response, file, EroScripts);
    }
}
