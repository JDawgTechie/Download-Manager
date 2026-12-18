using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Iwara = "iwara.tv";
    private static readonly Uri IwaraApi = new("https://apiq.iwara.tv/");
    private static readonly Uri IwaraFiles = new("https://filesq.iwara.tv/");
    private static readonly Regex IwaraRoute = new(@"\A/(?<kind>video|image|profile|users|playlist)/(?<id>[a-z0-9_-]{1,160})(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex IwaraId = new(@"\A[a-z0-9_-]{1,160}\z", RegexOptions.IgnoreCase);
    private static readonly Regex IwaraHeight = new(@"\A(?<value>[0-9]{2,5})p?\z", RegexOptions.IgnoreCase);

    internal static bool IsIwara(Uri source) =>
        (IsPostVideoAddress(source, Iwara) || IsPostVideoAddress(source, "iwara.ai") || IsPostVideoAddress(source, "trollvids.com")) &&
        IwaraRoute.IsMatch(source.AbsolutePath);

    private static bool IsIwaraDelivery(Uri source) => IsPublishedFileDelivery(source) &&
        (IsHost(source, Iwara) || IsHost(source, "iwara.ai") || IsHost(source, "trollvids.com"));

    private static Uri IwaraPage(Uri source) => new Uri("https://www." +
        (IsHost(source, "iwara.ai") ? "iwara.ai" : Iwara) + source.AbsolutePath);

    private async Task<string> LoginIwara(SavedAccount account, Uri site, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Iwara } || string.IsNullOrWhiteSpace(account.Name))
            throw new IOException("Select an enabled Iwara account.");
        string password = account.Secret();
        if (string.IsNullOrWhiteSpace(password)) throw new IOException("Enter the Iwara password or a Bearer access token.");
        if (password.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && ValidPortalToken(password.Substring(7).Trim()))
            return password.Substring(7).Trim();
        var login = await ReadIwaraApi("user/login", site, null, new { email = account.Name, password }, token);
        string ticket = Get(login, "token");
        if (!ValidPortalToken(ticket)) throw new IOException("Iwara did not accept the saved credentials.");
        var session = await ReadIwaraApi("user/token", site, ticket, new Dictionary<string, string>(), token);
        string access = Get(session, "accessToken");
        if (!ValidPortalToken(access)) throw new IOException("Iwara did not confirm the account session.");
        return access;
    }

    private async Task CheckIwara(SavedAccount account, CancellationToken token)
    {
        var page = new Uri("https://www.iwara.tv/");
        string access = await LoginIwara(account, page, token);
        var user = Map(await ReadIwaraApi("user", page, access, null, token), "user");
        if (string.IsNullOrWhiteSpace(Get(user, "id"))) throw new IOException("Iwara did not confirm the account.");
        account.EngineStatus = ArdFlag(user, "premium") ? "Signed in (Premium)" : "Signed in";
        account.EngineUnlimitedTraffic = true;
    }

    private async Task<Dictionary<string, object>> ReadIwaraApi(string route, Uri page, string access, object body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, new Uri(IwaraApi, route));
        request.Headers.Referrer = new Uri(page.GetLeftPart(UriPartial.Authority) + "/");
        request.Headers.Accept.ParseAdd("application/json");
        if (page.Host == "www.iwara.ai") request.Headers.TryAddWithoutValidation("x-site", page.Host);
        if (access != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        if (body != null) request.Content = new StringContent(new JavaScriptSerializer().Serialize(body), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new IOException("Iwara did not authorize the request.");
        if (response.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException("The Iwara item is unavailable.");
        response.EnsureSuccessStatusCode();
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<IReadOnlyList<Package>> DiscoverIwara(Uri source, string destination, SavedAccount account, bool expand,
        CancellationToken token, bool followMirrors = true)
    {
        if (!IsIwara(source) || account != null && account.Provider != Iwara) return null;
        var page = IwaraPage(source);
        var route = IwaraRoute.Match(page.AbsolutePath);
        string kind = route.Groups["kind"].Value.ToLowerInvariant();
        string id = route.Groups["id"].Value;
        if (!expand && kind is "profile" or "users" or "playlist") return null;
        string access = account == null ? null : await LoginIwara(account, page, token);
        var package = new Package { Source = source, Destination = destination, Account = account, Name = id };
        var embeds = new HashSet<Uri>();
        if (kind is "video" or "image")
        {
            var item = await ReadIwaraApi(kind + "/" + id, page, access, null, token);
            package.Name = FileNames.Safe(Get(item, "title") ?? id);
            AddItem(item, kind, id);
        }
        else
        {
            string catalog;
            if (kind == "playlist") catalog = "playlist/" + id + "?";
            else
            {
                var profile = Map(await ReadIwaraApi("profile/" + id, page, access, null, token), "user");
                string user = Get(profile, "id");
                if (!IwaraId.IsMatch(user ?? "")) return null;
                package.Name = FileNames.Safe(Get(profile, "name") ?? id);
                catalog = "videos?sort=date&user=" + Uri.EscapeDataString(user) + "&";
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int offset = 0; offset < 150; offset++)
            {
                var data = await ReadIwaraApi(catalog + "page=" + offset, page, access, null, token);
                if (kind == "playlist") package.Name = FileNames.Safe(Get(Map(data, "playlist"), "title") ?? package.Name);
                var entries = ArdObjects(data, "results");
                int before = seen.Count;
                foreach (var value in entries)
                {
                    var item = Map(value, "video") ?? value;
                    string entryId = Get(item, "id");
                    if (!IwaraId.IsMatch(entryId ?? "") || !seen.Add(entryId)) continue;
                    AddItem(item, "video", entryId);
                }
                if (entries.Length == 0 || seen.Count == before || Number(data, "count") is long count && seen.Count >= count) break;
            }
        }
        var results = new List<Package>();
        if (package.Files.Count > 0) results.Add(package);
        if (followMirrors && embeds.Count != 0) results.AddRange(await DiscoverBundleTargets(embeds, destination, token));
        return results.Count == 0 ? null : results;

        void AddItem(Dictionary<string, object> item, string type, string mediaId)
        {
            string message = Get(item, "message");
            if (message == "errors.privateVideo") throw new IOException("The Iwara item is private. Select an account with access.");
            if (ReadMediaLink(page, Get(item, "embedUrl")) is { } mirror && !IsIwara(mirror))
            {
                embeds.Add(mirror);
                return;
            }
            string title = FileNames.Safe(Get(item, "title") ?? mediaId);
            var address = new Uri(page, "/" + type + "/" + mediaId);
            if (type == "image")
            {
                var images = ArdObjects(item, "files");
                for (int index = 0; index < images.Length; index++)
                {
                    var image = IwaraImage(images[index]);
                    if (image == null) continue;
                    string name = title + (images.Length > 1 ? " " + (index + 1).ToString("D2") : "") + FileNames.Extension(image.AbsolutePath);
                    AddFile(new UriBuilder(address) { Fragment = "item=" + Get(images[index], "id") }.Uri, name, Number(images[index], "size"));
                }
            }
            else AddFile(address, title + ".mp4", Number(Map(item, "file"), "size"));
        }

        void AddFile(Uri address, string name, long? size)
        {
            AddEGalleryFile(package, address, name, size);
            var file = package.Files.Last();
            file.RequiresAccount = account != null;
            file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
            file.FFilePage = new PublishedFilePage(Iwara, address, account?.Name, null);
        }
    }

    private static Uri IwaraImage(Dictionary<string, object> metadata)
    {
        string id = Get(metadata, "id");
        string name = Get(metadata, "name");
        if (!IwaraId.IsMatch(id ?? "") || string.IsNullOrWhiteSpace(name)) return null;
        return new Uri(IwaraFiles, "image/large/" + id + "/" + Uri.EscapeDataString(name));
    }

    private async Task<Uri> ResolveIwara(Uri source, SavedAccount account, CancellationToken token)
    {
        if (!IsIwara(source)) return null;
        var page = IwaraPage(source);
        var route = IwaraRoute.Match(page.AbsolutePath);
        string kind = route.Groups["kind"].Value.ToLowerInvariant();
        if (kind is not ("video" or "image")) return null;
        string access = account == null ? null : await LoginIwara(account, page, token);
        var entry = await ReadIwaraApi(kind + "/" + route.Groups["id"].Value, page, access, null, token);
        if (kind == "image")
        {
            string imageId = HttpUtility.ParseQueryString(source.Fragment.TrimStart('#'))["item"];
            var image = ArdObjects(entry, "files").FirstOrDefault(item => Get(item, "id") == imageId);
            return IwaraImage(image);
        }
        var qualityList = ReadMediaLink(page, Get(entry, "fileUrl"));
        if (!IsIwaraDelivery(qualityList)) return null;
        string expires = HttpUtility.ParseQueryString(qualityList.Query)["expires"];
        if (!long.TryParse(expires, out _)) throw new InvalidDataException("Iwara returned a malformed rendition URL.");
        string basis = qualityList.Segments.Last() + "_" + expires + "_mSvL05GfEmeEmsEYfGCnVpEjYgTJraJN";
        using var sha = SHA1.Create();
        string version = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(basis))).Replace("-", "").ToLowerInvariant();
        using var request = new HttpRequestMessage(HttpMethod.Get, qualityList);
        request.Headers.Referrer = new Uri(page.GetLeftPart(UriPartial.Authority) + "/");
        request.Headers.TryAddWithoutValidation("Origin", page.GetLeftPart(UriPartial.Authority));
        request.Headers.TryAddWithoutValidation("X-Version", version);
        using var response = await SendForHeaders(request, token);
        response.EnsureSuccessStatusCode();
        var choices = new JavaScriptSerializer().Deserialize<Dictionary<string, object>[]>(await ReadText(response.Content, token));
        return choices.Select(item =>
            (Address: ReadMediaLink(qualityList, Get(Map(item, "src"), "view") ?? Get(Map(item, "src"), "download")),
             Quality: Get(item, "name") == "Source" ? int.MaxValue :
                 int.TryParse(FilePageValue(IwaraHeight, Get(item, "name") ?? ""), out int height) ? height : 0))
            .Where(item => IsIwaraDelivery(item.Address)).OrderByDescending(item => item.Quality)
            .Select(item => item.Address).FirstOrDefault();
    }
}
