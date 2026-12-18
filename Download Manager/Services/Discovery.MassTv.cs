using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string MassTv = "massengeschmack.tv";
    private static readonly Uri MassTvOrigin = new("https://massengeschmack.tv/");
    private static readonly Regex MassTvClip = new(@"\A/(?:play|clip|live)/(?<id>[a-z0-9-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MassTvId = new(@"\A[a-z0-9-]{1,160}\z", RegexOptions.IgnoreCase);
    private static readonly Regex MassTvMarker = new(@"\A#dm-masstv-(?<label>.+)\z");
    private static readonly Regex MassTvMediaList = new("""\bMEDIA\s*=\s*(?<json>\[.*?\])\s*;""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private sealed record MassTvRendition(string Label, Uri Address, long? Size);

    private static string MassTvClipId(Uri address)
    {
        if (!IsPostVideoAddress(address, MassTv)) return "";
        if (address.AbsolutePath == "/index_single.php")
        {
            string id = HttpUtility.ParseQueryString(address.Query)["id"] ?? "";
            return MassTvId.IsMatch(id) ? id : "";
        }
        return MassTvClip.Match(address.AbsolutePath).Groups["id"].Value;
    }

    private static bool IsMassTvFile(Uri address) => IsPostVideoAddress(address, MassTv) &&
        (address.AbsolutePath.StartsWith("/dl", StringComparison.OrdinalIgnoreCase) ||
         address.AbsolutePath.StartsWith("/deliver", StringComparison.OrdinalIgnoreCase));

    private async Task<CookieContainer> OpenMassTvAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: MassTv } ||
            string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(account.Secret()))
            throw new IOException("Enter the Massengeschmack TV email and password.");
        var jar = new CookieContainer();
        var reply = await ReadMassTvApi("listSubscriptions", null, account, jar, token);
        if (reply == null || jar.GetCookies(MassTvOrigin)["_mgtvSession"] == null)
            throw new IOException("Massengeschmack TV did not accept the saved credentials.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<Dictionary<string, object>> ReadMassTvApi(string action, string id, SavedAccount account, CookieContainer jar, CancellationToken token)
    {
        var endpoint = new Uri(MassTvOrigin, "api/v1/?action=" + action + (id == null ? "" : "&identifier=" + Uri.EscapeDataString(id)));
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        string cookie = jar.GetCookieHeader(endpoint);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        else
        {
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(account.Name + ":" + account.Secret()));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
        }
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        if (response.Headers.TryGetValues("Set-Cookie", out var updates))
            foreach (string update in updates)
                try { jar.SetCookies(endpoint, update); }
                catch (CookieException) { }
        string body = (await ReadText(response.Content, token)).TrimStart();
        if (body.StartsWith("[", StringComparison.Ordinal)) body = "{\"subscriptions\":" + body + "}";
        return body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
    }

    private async Task<(Uri Page, string Title, MassTvRendition[] Files, CookieContainer Cookies)> ReadMassTv(Uri source,
        SavedAccount account, CancellationToken token)
    {
        string id = MassTvClipId(source);
        bool live = source.AbsolutePath.StartsWith("/live/", StringComparison.OrdinalIgnoreCase);
        var page = new Uri(MassTvOrigin, (live ? "live/" : "play/") + id);
        var jar = account == null ? new CookieContainer() : await OpenMassTvAccount(account, token);
        var assets = new List<MassTvRendition>();
        string title = id;
        if (account != null && !live)
        {
            var record = await ReadMassTvApi("getClip", id, account, jar, token);
            title = Get(record, "title") ?? title;
            foreach (var item in ArdObjects(record, "files"))
            {
                var address = ReadMediaLink(page, Get(item, "url"));
                if (address == null) continue;
                string label = Get(item, "desc") ?? Get(item, "dimensions") ?? FileNames.Extension(address.AbsolutePath).TrimStart('.');
                assets.Add(new MassTvRendition(label, address, Number(item, "size")));
            }
        }
        if (assets.Count == 0)
        {
            var (current, html) = await ReadScopedMemberPage(MassTvOrigin, page, jar, token, siteName: "Massengeschmack TV");
            page = current;
            title = EGalleryTitle(page, html);
            var downloads = LCatalogLink.Matches(html).Cast<Match>().Select(match => ReadMediaLink(page, match.Groups["url"].Value))
                .Where(IsMassTvFile).Concat(HPublishedVideo(page, html));
            foreach (var address in downloads.Distinct())
                assets.Add(new MassTvRendition(Path.GetFileNameWithoutExtension(address.AbsolutePath), address, null));
            string list = MassTvMediaList.Match(html).Groups["json"].Value;
            if (list.Length > 0)
            {
                try
                {
                    foreach (var item in ArdObjects(Parse("{\"files\":" + list + "}"), "files"))
                    {
                        var address = ReadMediaLink(page, Get(item, "src") ?? Get(item, "url"));
                        if (address == null || assets.Any(value => value.Address == address)) continue;
                        assets.Add(new MassTvRendition(Get(item, "label") ?? Path.GetFileNameWithoutExtension(address.AbsolutePath), address, null));
                    }
                }
                catch (ArgumentException) { }
            }
        }
        return (page, FileNames.Safe(WebUtility.HtmlDecode(title)), assets.Distinct().ToArray(), jar);
    }

    private async Task<IReadOnlyList<Package>> DiscoverMassTv(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, MassTv) || account != null && account.Provider != MassTv) return null;
        if (IsMassTvFile(source))
        {
            var jar = account == null ? new CookieContainer() : await OpenMassTvAccount(account, token);
            var start = JPublicAddress(source);
            using var response = await RequestMassTvFile(start, MassTvOrigin, jar, HttpMethod.Head, null, token);
            if (!response.IsSuccessStatusCode || !HasAnonymousAttachment(response) &&
                response.Content.Headers.ContentType?.MediaType is null or "text/html" or "application/xhtml+xml") return null;
            var (_, name, size) = AnonymousAttachment(response);
            var direct = new Package { Source = source, Name = FileNames.Safe(name), Destination = destination, Account = account };
            AddEGalleryFile(direct, start, name, size);
            BindMassTvFile(direct.Files[0], account);
            return new[] { direct };
        }
        if (MassTvClipId(source).Length == 0) return null;
        var (page, title, files, _) = await ReadMassTv(source, account, token);
        var package = new Package { Source = source, Name = title, Destination = destination, Account = account };
        var results = new List<Package> { package };
        foreach (var group in files.GroupBy(file => file.Label, StringComparer.OrdinalIgnoreCase))
        {
            var file = group.OrderByDescending(item => item.Size ?? 0).First();
            string extension = Path.GetExtension(file.Address.AbsolutePath);
            var marker = new UriBuilder(page) { Fragment = "dm-masstv-" + Uri.EscapeDataString(file.Label) }.Uri;
            if (extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var stream = await DiscoverHlsPackage(marker, file.Address, title, destination, token, page);
                if (stream != null)
                {
                    stream.Account = account;
                    foreach (var rendition in stream.Files) BindMassTvFile(rendition, account);
                    results.Add(stream);
                }
                continue;
            }
            AddEGalleryFile(package, marker, title + " - " + file.Label + (extension.Length == 0 ? ".mp4" : extension), file.Size);
            BindMassTvFile(package.Files.Last(), account);
        }
        return results.Where(result => result.Files.Count > 0).ToArray();
    }

    private static void BindMassTvFile(DownloadFile file, SavedAccount account)
    {
        file.RequiresAccount = account != null;
        file.FileAccount = account == null ? null : new DownloadAccount(account.Provider, account.Name);
        if (file.Hls == null) file.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
    }

    private async Task<DownloadFile> ResolveQueuedMassTv(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.RequiresAccount && account?.Provider != MassTv || saved.FileAccount?.Matches(account) == false) return null;
        bool IsPage(Uri address) => IsMassTvFile(address) || MassTvClipId(address).Length > 0;
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverMassTv(page, destination, account, token);
        if (packages == null) return null;
        if (saved.Hls != null || saved.Size == null || saved.HasEstimatedSize)
        {
            var streams = packages.Select(package => MatchQueuedHlsVariant(saved, package))
                .Where(file => file != null && (!MassTvMarker.IsMatch(page.Fragment) || file.Url.Fragment == page.Fragment))
                .Take(2).ToArray();
            return streams.Length == 1 ? streams[0] : null;
        }

        var matches = packages.SelectMany(package => package.Files).Where(file => file.Hls == null &&
            (!MassTvMarker.IsMatch(page.Fragment) || file.Url.Fragment == page.Fragment) &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var previousAsset = !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, matches[0],
            (file, range, cancellation) => OpenMassTvFile(file, account, range, cancellation), token, previousAsset);
    }

    private async Task<Uri> RenewMassTvPlaylist(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (account?.Provider != MassTv) account = null;
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account == null)
            throw new IOException("Select the Massengeschmack TV account for this file.");
        var (_, _, files, _) = await ReadMassTv(file.Url, account, token);
        string label = Uri.UnescapeDataString(MassTvMarker.Match(file.Url.Fragment).Groups["label"].Value);
        return files.Where(item => item.Label.Equals(label, StringComparison.OrdinalIgnoreCase) && IsPlaylist(item.Address))
            .OrderByDescending(item => item.Size ?? 0).FirstOrDefault()?.Address
            ?? throw new IOException("Massengeschmack TV did not renew the selected playlist.");
    }

    private Task<HttpResponseMessage> RequestMassTvFile(Uri uri, Uri page, CookieContainer jar, HttpMethod method,
        Action<HttpRequestMessage, Uri> range, CancellationToken token) => GetFollowing(uri, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("The download redirected outside web delivery.");
            if (target.Host == uri.Host) request.Headers.Referrer = page;
            range?.Invoke(request, target);
        }, method, jar);

    private async Task<HttpResponseMessage> OpenMassTvFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (account?.Provider != MassTv) account = null;
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account == null)
            throw new IOException("Select the Massengeschmack TV account for this file.");
        var page = JPublicAddress(file.Url);
        var delivery = page;
        CookieContainer jar;
        if (MassTvMarker.IsMatch(file.Url.Fragment))
        {
            var current = await ReadMassTv(file.Url, account, token);
            page = current.Page;
            jar = current.Cookies;
            string label = Uri.UnescapeDataString(MassTvMarker.Match(file.Url.Fragment).Groups["label"].Value);
            delivery = current.Files.Where(item => item.Label.Equals(label, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.Size ?? 0).FirstOrDefault()?.Address;
            if (delivery == null) throw new IOException("The selected Massengeschmack TV download is unavailable.");
        }
        else jar = account == null ? new CookieContainer() : await OpenMassTvAccount(account, token);
        var result = await RequestMassTvFile(delivery, page, jar, HttpMethod.Get, range, token);
        if (result.IsSuccessStatusCode && IsUnexpectedHtml(result, file))
        {
            using (result) throw new IOException("The broadcaster returned a page instead of a media file.");
        }
        return result;
    }
}
