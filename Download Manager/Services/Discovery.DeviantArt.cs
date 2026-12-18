using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string DeviantArt = "deviantart.com";
    private static readonly Uri DeviantOrigin = new("https://www.deviantart.com/");
    private static readonly Uri DeviantApi = new(DeviantOrigin, "api/v1/oauth2/");
    private static readonly Regex DeviantArtPath = new(
        @"\A/[a-z0-9_-]+/art/[a-z0-9_-]+-(?<id>[0-9]+)/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DeviantCollectionPath = new(
        @"\A/(?<artist>[a-z0-9_-]+)/(?<section>gallery|favourites)(?:/(?:(?<view>all|scraps)|(?<folder>[0-9]+)(?:/[^/]+)?))?/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DeviantProfilePath = new(
        @"\A/(?<artist>(?!(?:about|core-membership|search|developers|join|users|login|logout|shop|notifications|watch|settings|browse)/?\z)[a-z0-9_-]+)/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DeviantPageToken = new(
        """(?:\b__CSRF_TOKEN__\s*=|["']?\bcsrfToken["']?\s*:)\s*["'](?<value>[a-zA-Z0-9=_+./~-]{8,512})["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex DeviantShortPath = new(@"\A/[a-z0-9]+/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DeviantUuid = new(
        """["'](?:deviationid|deviationId|uuid)["']\s*:\s*["'](?<value>[a-f0-9-]{36})["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsDeviantShort(Uri address) => IsPostVideoAddress(address, "fav.me") && DeviantShortPath.IsMatch(address.AbsolutePath);
    private static bool IsDeviantArtwork(Uri address) =>
        IsPostVideoAddress(address, DeviantArt) && DeviantArtPath.IsMatch(address.AbsolutePath);
    private static bool IsDeviantDelivery(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (IsHost(address, DeviantArt) || IsHost(address, "deviantart.net") || IsHost(address, "wixmp.com"));

    private static string DeviantBearer(SavedAccount account)
    {
        string secret = account?.Secret()?.Trim();
        if (secret?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) != true) return null;
        secret = secret.Substring(7).Trim();
        return ValidPortalToken(secret) ? secret : null;
    }

    private static CookieContainer DeviantCookies(SavedAccount account)
    {
        var jar = new CookieContainer();
        if (account == null || DeviantBearer(account) != null) return jar;
        string secret = account.Secret()?.TrimStart();
        if (string.IsNullOrWhiteSpace(secret) || !IsAbbyWintersCookie(secret) && !secret.StartsWith("[", StringComparison.Ordinal))
            throw new IOException("Enter DeviantArt session cookies or an authorized Bearer token.");
        ImportTakefileSession(jar, DeviantOrigin, secret, DeviantArt);
        return jar;
    }

    private async Task<Dictionary<string, object>> ReadDeviantApi(string path, string bearer, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DeviantApi, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("DeviantArt is limiting requests. Try again later.");
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new IOException("The DeviantArt access token has expired or is invalid.");
        return response.IsSuccessStatusCode ? Parse(await ReadText(response.Content, token)) : null;
    }

    private async Task CheckDeviantAccount(SavedAccount account, CancellationToken token)
    {
        if (DeviantBearer(account) is { } bearer)
        {
            var result = await ReadDeviantApi("placebo", bearer, token);
            if (Get(result, "status") != "success") throw new IOException("DeviantArt did not confirm the access token.");
        }
        else
        {
            var (_, html) = await ReadScopedMemberPage(DeviantOrigin, DeviantOrigin, DeviantCookies(account),
                token, siteName: "DeviantArt");
            if (html.IndexOf("/users/logout", StringComparison.OrdinalIgnoreCase) < 0)
                throw new IOException("DeviantArt did not accept the saved session.");
        }
        account.EngineStatus = "Signed in";
    }

    private async Task<Uri> ExpandDeviantShort(Uri source, CancellationToken token)
    {
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location == null) return null;
            var target = new Uri(address, response.Headers.Location);
            if (target.Scheme != "https") return null;
            if (IsDeviantArtwork(target) || IsPostVideoAddress(target, DeviantArt) && DeviantCollectionPath.IsMatch(target.AbsolutePath))
                return target;
            if (!IsDeviantShort(target) || target == address) return null;
            address = target;
        }
        return null;
    }

    private async Task<Dictionary<string, object>> ReadDeviantCollection(Uri page, string html, Match listing,
        CookieContainer session, long offset, CancellationToken token)
    {
        string csrf = DeviantPageToken.Match(html ?? "").Groups["value"].Value;
        if (csrf.Length == 0 || !listing.Success) return null;
        var query = HttpUtility.ParseQueryString("");
        query["type"] = listing.Groups["section"].Value.Equals("favourites", StringComparison.OrdinalIgnoreCase) ? "collection" : "gallery";
        query["username"] = listing.Groups["artist"].Value;
        query["limit"] = "24";
        query["offset"] = offset.ToString(System.Globalization.CultureInfo.InvariantCulture);
        query["csrf_token"] = csrf;
        if (listing.Groups["folder"].Success) query["folderid"] = listing.Groups["folder"].Value;
        else query[listing.Groups["view"].Value.Equals("scraps", StringComparison.OrdinalIgnoreCase)
            ? "scraps_folder" : "all_folder"] = "true";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DeviantOrigin, "_puppy/dashared/gallection/contents?" + query));
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        string cookies = session.GetCookieHeader(request.RequestUri);
        if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("DeviantArt is limiting requests. Try again later.");
        return response.IsSuccessStatusCode ? ReadProviderJsonObject(await ReadText(response.Content, token)) : null;
    }

    private async Task<(Uri Address, string Name, long? Size)> ResolveDeviantDownload(Uri source, Guid? id,
        CookieContainer session, string bearer, CancellationToken token)
    {
        string title = Uri.UnescapeDataString(source.Segments.Last().Trim('/'));
        if (id == null)
        {
            var (page, html) = await ReadScopedMemberPage(DeviantOrigin, source, session, token, siteName: "DeviantArt");
            string display = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
            if (display.Length > 0) title = display;
            if (bearer != null && Guid.TryParse(DeviantUuid.Match(html).Groups["value"].Value, out var parsed))
                id = parsed;
            else
            {
                foreach (Match item in AlphaEpisodeAnchors.Matches(html))
                {
                    string attributes = item.Groups["attributes"].Value;
                    string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
                    string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(item.Groups["label"].Value, "")).Trim();
                    if (!Uri.TryCreate(page, href, out var address) || !IsDeviantDelivery(address) || address == page) continue;
                    bool downloadPath = address.AbsolutePath.StartsWith("/download/", StringComparison.OrdinalIgnoreCase);
                    if (!downloadPath && !ReadHtmlAttribute(attributes, "data-hook").Equals("download_button", StringComparison.OrdinalIgnoreCase) &&
                        !label.Equals("Download", StringComparison.OrdinalIgnoreCase)) continue;
                    string filename = Uri.UnescapeDataString(address.Segments.Last().Trim('/'));
                    return (address, FileNames.Safe(Path.HasExtension(filename) ? filename : title), null);
                }
                return default;
            }
        }
        if (bearer == null) return default;
        var result = await ReadDeviantApi("deviation/download/" + id.Value.ToString("D"), bearer, token);
        if (!Uri.TryCreate(Get(result, "src"), UriKind.Absolute, out var file) || !IsDeviantDelivery(file)) return default;
        string name = Get(result, "filename");
        if (string.IsNullOrWhiteSpace(name)) name = title + Path.GetExtension(file.AbsolutePath);
        return (file, FileNames.Safe(name), Number(result, "filesize"));
    }

    private async Task<Package> DiscoverDeviantArt(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, DeviantArt) && !IsDeviantShort(source) ||
            account != null && (account.Provider != DeviantArt || !account.Enabled)) return null;
        if (IsDeviantShort(source)) source = await ExpandDeviantShort(source, token);
        if (source == null) return null;
        var listing = DeviantCollectionPath.Match(source.AbsolutePath);
        if (expand && !listing.Success && DeviantProfilePath.Match(source.AbsolutePath) is { Success: true } profile)
        {
            source = new Uri(DeviantOrigin, profile.Groups["artist"].Value + "/gallery/all");
            listing = DeviantCollectionPath.Match(source.AbsolutePath);
        }
        if (!IsDeviantArtwork(source) && !(expand && listing.Success)) return null;
        var address = new UriBuilder(source) { Scheme = "https", Host = DeviantOrigin.Host, Port = -1, Fragment = "" }.Uri;
        var session = DeviantCookies(account);
        string bearer = DeviantBearer(account);
        var package = new Package { Source = address, Destination = destination, Account = account };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (listing.Success)
        {
            string artist = listing.Groups["artist"].Value;
            package.Name = FileNames.Safe(artist + " - " + Uri.UnescapeDataString(address.Segments.Last().Trim('/')));
            bool apiGallery = bearer != null && Regex.IsMatch(address.AbsolutePath, @"/gallery(?:/all)?/?\z", RegexOptions.IgnoreCase);
            if (apiGallery)
            {
                for (long offset = 0; offset <= 50000;)
                {
                    var data = await ReadDeviantApi("gallery/all?username=" + Uri.EscapeDataString(artist) + "&limit=24&offset=" + offset, bearer, token);
                    foreach (var item in ArdObjects(data, "results"))
                    {
                        if (!Guid.TryParse(Get(item, "deviationid"), out var id) || !ArdFlag(item, "is_downloadable") ||
                            !Uri.TryCreate(Get(item, "url"), UriKind.Absolute, out var art) || !IsDeviantArtwork(art)) continue;
                        if (seen.Contains(DeviantArtPath.Match(art.AbsolutePath).Groups["id"].Value)) continue;
                        var (file, name, size) = await ResolveDeviantDownload(art, id, session, bearer, token);
                        if (file != null) AddArtwork(art, name, size, id);
                    }
                    long? next = Number(data, "next_offset");
                    if (!ArdFlag(data, "has_more") || !next.HasValue || next.Value <= offset) break;
                    offset = next.Value;
                }
            }
            else
            {
                var visited = new HashSet<Uri>();
                var current = address;
                while (current != null && visited.Count < 500 && visited.Add(current))
                {
                    var (page, html) = await ReadScopedMemberPage(DeviantOrigin, current, session, token, siteName: "DeviantArt");
                    if (visited.Count == 1 && await AddCollectionFeed(page, html))
                        break;
                    current = null;
                    foreach (Match item in AlphaEpisodeAnchors.Matches(html))
                    {
                        string attributes = item.Groups["attributes"].Value;
                        string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
                        if (!Uri.TryCreate(page, href, out var link) || !IsPostVideoAddress(link, DeviantArt)) continue;
                        if (ReadHtmlAttribute(attributes, "rel").Split(' ').Contains("next") &&
                            string.Equals(link.AbsolutePath, address.AbsolutePath, StringComparison.OrdinalIgnoreCase))
                            current = new UriBuilder(link) { Scheme = "https", Host = DeviantOrigin.Host, Port = -1, Fragment = "" }.Uri;
                        if (!IsDeviantArtwork(link)) continue;
                        if (seen.Contains(DeviantArtPath.Match(link.AbsolutePath).Groups["id"].Value)) continue;
                        var art = new UriBuilder(link) { Scheme = "https", Host = DeviantOrigin.Host, Port = -1, Query = "", Fragment = "" }.Uri;
                        var (file, name, size) = await ResolveDeviantDownload(art, null, session, bearer, token);
                        if (file != null) AddArtwork(art, name, size, null);
                    }
                }
            }
        }
        else
        {
            var (file, name, size) = await ResolveDeviantDownload(address, null, session, bearer, token);
            if (file != null)
            {
                package.Name = name;
                AddArtwork(address, name, size, null);
            }
        }
        return package.Files.Count == 0 ? null : package;

        async Task<bool> AddCollectionFeed(Uri page, string html)
        {
            bool readListing = false;
            var examined = new HashSet<string>(StringComparer.Ordinal);
            for (long offset = 0; offset <= 50000;)
            {
                var data = await ReadDeviantCollection(page, html, listing, session, offset, token);
                if (data == null) break;
                var results = ArdObjects(data, "results").ToArray();
                if (results.Length == 0) break;
                readListing = true;
                foreach (var row in results)
                {
                    var item = Map(row, "deviation") ?? row;
                    if (!Uri.TryCreate(Get(item, "url"), UriKind.Absolute, out var art) || !IsDeviantArtwork(art) ||
                        !examined.Add(DeviantArtPath.Match(art.AbsolutePath).Groups["id"].Value)) continue;
                    art = new UriBuilder(art) { Scheme = "https", Host = DeviantOrigin.Host, Port = -1, Query = "", Fragment = "" }.Uri;
                    Guid? id = bearer != null && Guid.TryParse(Get(item, "deviationid"), out var parsed) ? parsed : null;
                    var (file, name, size) = await ResolveDeviantDownload(art, id, session, bearer, token);
                    if (file != null) AddArtwork(art, name, size, id);
                }
                long? next = Number(data, "nextOffset");
                if (!ArdFlag(data, "hasMore") || next is not long following || following <= offset) break;
                offset = following;
            }
            return readListing;
        }

        void AddArtwork(Uri art, string name, long? size, Guid? id)
        {
            if (!seen.Add(DeviantArtPath.Match(art.AbsolutePath).Groups["id"].Value)) return;
            package.Files.Add(new DownloadFile
            {
                Url = new UriBuilder(art) { Scheme = "https", Host = DeviantOrigin.Host, Port = -1, Query = "", Fragment = "" }.Uri,
                Name = name, Size = size, Category = FileNames.Category(name), RequiresAccount = account != null,
                DeviantArtFile = new DeviantArtDownload(id, account?.Name)
            });
        }
    }

    private async Task<HttpResponseMessage> OpenDeviantArtwork(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var artwork = file.DeviantArtFile;
        if (!IsDeviantArtwork(file.Url) || artwork.AccountName != null &&
            (account is not { Enabled: true, Provider: DeviantArt } || !string.Equals(account.Name, artwork.AccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the DeviantArt account used to add this artwork.");
        var session = DeviantCookies(artwork.AccountName == null ? null : account);
        var (address, _, _) = await ResolveDeviantDownload(file.Url, artwork.Id, session,
            artwork.AccountName == null ? null : DeviantBearer(account), token);
        if (address == null) throw new IOException("The artist has not made this file available for download.");
        return await SendDeviantArtwork(file, address, session, range, token);
    }

    private async Task<HttpResponseMessage> SendDeviantArtwork(DownloadFile file, Uri address, CookieContainer session,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsDeviantDelivery(target)) throw new InvalidDataException("DeviantArt redirected outside its download service.");
            if (IsTakefileOrigin(DeviantOrigin, target))
            {
                string cookie = session.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("DeviantArt returned a page instead of the file.");
        }
        return RequireSavedDeliverySize(response, file, "DeviantArt");
    }

    private async Task<DownloadFile> ResolveQueuedDeviantArt(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (file.Size is not > 0 || file.HasEstimatedSize || file.RequiresAccount && account == null ||
            account != null && account is not { Enabled: true, Provider: DeviantArt } ||
            file.DeviantArtFile?.AccountName is { } bound && !string.Equals(bound, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        bool savedPage = IsDeviantArtwork(file.Url) || IsDeviantShort(file.Url);
        var original = savedPage ? file.Url :
            IsDeviantDelivery(file.Url) && (IsDeviantArtwork(source) || IsDeviantShort(source)) ? source : null;
        if (original == null) return null;
        if (IsDeviantShort(original)) original = await ExpandDeviantShort(original, token);
        if (!IsDeviantArtwork(original)) return null;
        var page = new UriBuilder(original) { Scheme = "https", Host = DeviantOrigin.Host, Port = -1, Query = "", Fragment = "" }.Uri;
        var session = DeviantCookies(account);
        var (address, name, size) = await ResolveDeviantDownload(page, file.DeviantArtFile?.Id, session, DeviantBearer(account), token);
        if (address == null || !savedPage && file.Url.GetLeftPart(UriPartial.Path) != address.GetLeftPart(UriPartial.Path)) return null;
        var candidate = new DownloadFile
        {
            Name = name, Url = page, Size = size, Category = FileNames.Category(name),
            RequiresAccount = account != null, DeviantArtFile = new DeviantArtDownload(file.DeviantArtFile?.Id, account?.Name)
        };
        if (!size.HasValue)
        {
            using var probe = await SendDeviantArtwork(candidate, address, session, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token);
            if (probe.StatusCode != HttpStatusCode.PartialContent ||
                probe.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range) return null;
            candidate.Size = range.Length;
            var disposition = probe.Content.Headers.ContentDisposition;
            candidate.Name = FileNames.Safe(disposition?.FileNameStar ?? disposition?.FileName?.Trim('"') ?? name);
            candidate.Category = FileNames.Category(candidate.Name);
        }
        return string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase)
            ? RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file)) : null;
    }
}
