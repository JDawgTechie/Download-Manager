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
    internal const string Pixiv = "pixiv.net";
    private static readonly Uri PixivOrigin = new("https://www.pixiv.net/");
    private static readonly Uri PixivSketchOrigin = new("https://sketch.pixiv.net/");
    private static readonly Regex PixivWork = Route(@"/(?:[a-z]{2}/)?artworks/(?<value>[0-9]{1,18})");
    private static readonly Regex PixivUser = Route(@"/(?:[a-z]{2}/)?users/(?<value>[0-9]{1,18})(?<kind>/(?:artworks|illustrations|manga|bookmarks/artworks))?");
    private static readonly Regex PixivMeta = Route(@"/ajax/illust/(?<value>[0-9]{1,18})/ugoira_meta");
    private static readonly Regex PixivSketch = Route(@"/@(?<value>[a-z0-9_.-]+)");
    private static readonly Regex PixivId = new(@"\A[0-9]{1,18}\z");
    private static readonly Regex PixivLoggedIn = new("""["']?login["']?\s*:\s*["']yes["']|["']pixivId["']\s*:\s*["']?[1-9][0-9]*""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PixivSavedAsset = new(@"\A#pixiv=(?<value>[0-9]{1,5}|ugoira)\z", RegexOptions.IgnoreCase);

    internal static bool IsPixivSource(Uri address)
    {
        if (!IsPostVideoAddress(address, Pixiv)) return false;
        return PixivWork.IsMatch(address.AbsolutePath) || PixivUser.IsMatch(address.AbsolutePath) ||
            PixivMeta.IsMatch(address.AbsolutePath) || PixivLegacyId(address) != null;
    }

    private static string PixivLegacyId(Uri address)
    {
        string field = address.AbsolutePath is "/novel/show.php" ? "id" :
            address.AbsolutePath is "/member_illust.php" or "/en/member_illust.php" ? "illust_id" : null;
        if (field == null) return null;
        string id = HttpUtility.ParseQueryString(address.Query)[field];
        return PixivId.IsMatch(id ?? "") ? id : null;
    }

    private static CookieContainer PixivJar(SavedAccount account)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true, Provider: Pixiv }) return jar;
        string secret = account.Secret() ?? "";
        if (!IsAbbyWintersCookie(secret) && !secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            throw new IOException("Save the browser session from a signed-in Pixiv account.");
        ImportTakefileSession(jar, PixivOrigin, secret, Pixiv);
        return jar;
    }

    private async Task CheckPixiv(SavedAccount account, CancellationToken token)
    {
        var (_, html) = await ReadScopedMemberPage(PixivOrigin, new Uri(PixivOrigin, "en/"), PixivJar(account), token, siteName: "Pixiv");
        if (!PixivLoggedIn.IsMatch(html)) throw new IOException("Pixiv did not accept the saved browser session.");
        account.EngineStatus = "Signed in";
    }

    private static Uri PixivArtwork(string id) => new(PixivOrigin, "en/artworks/" + id);
    private static Uri PixivAnimation(string id) => new(PixivOrigin, "ajax/illust/" + id + "/ugoira_meta?lang=en");
    private static bool IsPixivDelivery(Uri address) => IsPublishedFileDelivery(address) && IsHost(address, "pximg.net");

    private async Task<(Dictionary<string, object> Root, string Raw)> ReadPixivJson(Uri address, Uri referrer,
        CookieContainer jar, CancellationToken token)
    {
        var (_, raw) = await ReadScopedMemberPage(PixivOrigin, address, jar, token, siteName: "Pixiv",
            headers: request => request.Headers.Referrer = referrer);
        var data = ReadProviderJsonObject(raw);
        if (data == null || string.Equals(Get(data, "error"), "true", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Pixiv did not provide the selected artwork or text.");
        return (data, raw);
    }

    private async Task<(string Title, Uri[] Images, bool Animated)> ReadPixivArtwork(string id, CookieContainer jar, CancellationToken token)
    {
        var source = PixivArtwork(id);
        var (root, _) = await ReadPixivJson(new Uri(PixivOrigin, "ajax/illust/" + id), source, jar, token);
        var data = Map(root, "body");
        if (data == null) throw new IOException("Pixiv did not publish this artwork.");
        string title = Get(data, "title") ?? id;
        var original = ReadMediaLink(source, Get(Map(data, "urls"), "original"));
        var images = IsPixivDelivery(original) ? new[] { original } : Array.Empty<Uri>();
        if (Number(data, "pageCount") is > 1)
        {
            var (pages, _) = await ReadPixivJson(new Uri(PixivOrigin, "ajax/illust/" + id + "/pages?lang=en"), source, jar, token);
            images = AlfafileRows(pages, "body").Select(item => ReadMediaLink(source, Get(Map(item, "urls"), "original"))).ToArray();
        }
        return (FileNames.Safe(id + " " + title), images, Number(data, "illustType") == 2);
    }

    private async Task<(string Name, string Text)> ReadPixivNovel(Uri source, CookieContainer jar, CancellationToken token)
    {
        string id = PixivLegacyId(source);
        var (root, _) = await ReadPixivJson(new Uri(PixivOrigin, "ajax/novel/" + id + "?lang=en"), source, jar, token);
        var data = Map(root, "body");
        string text = Get(data, "content");
        if (text == null) throw new IOException("Pixiv did not provide the novel text.");
        return (FileNames.Safe(Get(data, "title") ?? id), text);
    }

    private async Task<Package> DiscoverPixiv(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPixivSource(source) || account != null && account.Provider != Pixiv) return null;
        var jar = PixivJar(account);
        var page = new Uri(PixivOrigin, source.PathAndQuery);
        var package = new Package { Source = source, Destination = destination, Account = account, Name = "Pixiv" };
        if (source.AbsolutePath == "/novel/show.php")
        {
            var (name, body) = await ReadPixivNovel(page, jar, token);
            package.Name = name;
            AddPixivItem(page, name + ".txt", null, Encoding.UTF8.GetByteCount(body), false);
            return package;
        }
        if (PixivMeta.IsMatch(source.AbsolutePath))
        {
            string id = FilePageValue(PixivMeta, source.AbsolutePath);
            var (_, raw) = await ReadPixivJson(PixivAnimation(id), PixivArtwork(id), jar, token);
            AddPixivItem(PixivAnimation(id), id + ".json", null, Encoding.UTF8.GetByteCount(raw), false);
            return package;
        }
        var work = PixivWork.Match(source.AbsolutePath);
        string single = work.Success ? work.Groups["value"].Value : PixivLegacyId(source);
        if (single != null)
            await AddArtwork(single, true);
        else if (expand)
        {
            var user = PixivUser.Match(source.AbsolutePath);
            string id = user.Groups["value"].Value;
            var works = new HashSet<string>();
            bool bookmarks = user.Groups["kind"].Value == "/bookmarks/artworks";
            if (bookmarks)
            {
                for (int offset = 0; offset < 10000; offset += 48)
                {
                    var (data, _) = await ReadPixivJson(new Uri(PixivOrigin,
                        $"ajax/user/{id}/illusts/bookmarks?tag=&offset={offset}&limit=48&rest=show"), page, jar, token);
                    var body = Map(data, "body");
                    if (body == null) break;
                    var ids = AlfafileRows(body, "works").Select(row => Get(row, "id")).Where(value => PixivId.IsMatch(value ?? "")).ToArray();
                    if (ids.Count(works.Add) == 0 || ids.Length < 48) break;
                }
            }
            else
            {
                var (data, _) = await ReadPixivJson(new Uri(PixivOrigin, "ajax/user/" + id + "/profile/all?lang=en"), page, jar, token);
                var body = Map(data, "body");
                foreach (string field in user.Groups["kind"].Value switch
                    { "/manga" => new[] { "manga" }, "/illustrations" => new[] { "illusts" }, _ => new[] { "illusts", "manga" } })
                    if (Map(body, field) is { } items) works.UnionWith(items.Keys.Where(key => PixivId.IsMatch(key)));
            }
            foreach (string idValue in works.Take(10000))
            {
                token.ThrowIfCancellationRequested();
                try { await AddArtwork(idValue, false); }
                catch (IOException) { }
            }
        }
        return package.Files.Count == 0 ? null : package;

        async Task AddArtwork(string idValue, bool primary)
        {
            var (title, images, animated) = await ReadPixivArtwork(idValue, jar, token);
            if (primary) package.Name = title;
            for (int index = 0; index < images.Length; index++)
            {
                var image = images[index];
                if (!IsPixivDelivery(image)) continue;
                string ext = FileNames.Extension(image.AbsolutePath);
                string name = title + (images.Length > 1 ? " - " + (index + 1) : "") + ext;
                AddPixivItem(new UriBuilder(PixivArtwork(idValue)) { Fragment = "pixiv=" + index }.Uri, name, primary ? null : title, null, true);
            }
            if (!animated) return;
            var metadata = PixivAnimation(idValue);
            var (info, raw) = await ReadPixivJson(metadata, PixivArtwork(idValue), jar, token);
            var animation = ReadMediaLink(metadata, Get(Map(info, "body"), "originalSrc"));
            AddPixivItem(metadata, title + ".json", primary ? null : title, Encoding.UTF8.GetByteCount(raw), false);
            if (IsPixivDelivery(animation))
                AddPixivItem(new UriBuilder(PixivArtwork(idValue)) { Fragment = "pixiv=ugoira" }.Uri, title + ".zip", primary ? null : title, null, true);
        }

        void AddPixivItem(Uri address, string name, string folder, long? length, bool resume)
        {
            AddEGalleryFile(package, address, name, length);
            var file = package.Files.Last();
            file.RelativeFolder = folder;
            BindFileToAccount(file, account);
            file.HttpPolicy = new SavedHttpPolicy(resume, false, 0, MaximumChunks: 1, ProbeRanges: resume);
        }
    }

    private async Task<DownloadFile> ResolveQueuedPixiv(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != Pixiv) return null;
        if (saved.EngineHost == "pixivnetsketch")
        {
            if (account != null || !IsPixivDelivery(saved.Url) || !IsPostVideoAddress(source, PixivSketchOrigin.Host) ||
                !PixivSketch.IsMatch(source.AbsolutePath)) return null;
            var direct = await DiscoverHttpAttachment(source, JPublicAddress(saved.Url), destination, token, IsPixivDelivery,
                getOnUnsupportedHead: true, allowInline: true);
            var currentSketch = direct?.Files.SingleOrDefault();
            return currentSketch == null || !string.Equals(currentSketch.Name, saved.Name, StringComparison.OrdinalIgnoreCase) ||
                saved.Size is not > 0 || saved.HasEstimatedSize ? null : RestoreIdentifiedQueuedFile(saved, currentSketch, ReadQueuedChecksum(saved));
        }

        bool IsItem(Uri address) => IsPixivSource(address) && !PixivUser.IsMatch(address.AbsolutePath);
        var page = IsItem(saved.Url) ? saved.Url : IsItem(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverPixiv(page, destination, account, false, token);
        var matches = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (!PixivSavedAsset.IsMatch(page.Fragment) || file.Url.Fragment == page.Fragment)).Take(2).ToArray();
        if (matches?.Length != 1 || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var current = matches[0];
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (current.Size.HasValue) return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        return await ProbeQueuedFile(saved, current,
            (file, range, cancellation) => OpenPixiv(file, account, range, cancellation), token,
            IsPixivDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenPixiv(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, Pixiv);
        var jar = PixivJar(account);
        if (file.Url.AbsolutePath == "/novel/show.php")
        {
            var (_, text) = await ReadPixivNovel(file.Url, jar, token);
            return PixivText(text, "text/plain");
        }
        if (PixivMeta.IsMatch(file.Url.AbsolutePath))
        {
            string id = FilePageValue(PixivMeta, file.Url.AbsolutePath);
            var (_, raw) = await ReadPixivJson(PixivAnimation(id), PixivArtwork(id), jar, token);
            return PixivText(raw, "application/json");
        }
        string work = FilePageValue(PixivWork, file.Url.AbsolutePath);
        string choice = FilePageValue(PixivSavedAsset, file.Url.Fragment);
        Uri referrer = PixivArtwork(work);
        Uri media = null;
        if (choice == "ugoira")
        {
            var (data, _) = await ReadPixivJson(PixivAnimation(work), referrer, jar, token);
            media = ReadMediaLink(referrer, Get(Map(data, "body"), "originalSrc"));
        }
        else if (int.TryParse(choice, out int index))
        {
            var (_, images, _) = await ReadPixivArtwork(work, jar, token);
            if (index < images.Length) media = images[index];
        }
        if (!IsPixivDelivery(media)) throw new IOException("Pixiv no longer publishes the selected file.");
        return await OpenKFileDelivery(file, media, range, token, referrer);
    }

    private static HttpResponseMessage PixivText(string body, string mediaType)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType) { CharSet = "utf-8" };
        return response;
    }

    private async Task<Package> DiscoverPixivSketch(Uri source, string destination, CancellationToken token)
    {
        if (!IsTakefileOrigin(PixivSketchOrigin, JPublicAddress(source)) || !PixivSketch.IsMatch(source.AbsolutePath)) return null;
        string user = FilePageValue(PixivSketch, source.AbsolutePath);
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(user) };
        var address = new Uri(PixivSketchOrigin, "api/walls/@" + Uri.EscapeDataString(user) + "/posts/public.json?count=20");
        var visited = new HashSet<Uri>();
        var files = new HashSet<Uri>();
        var jar = new CookieContainer();
        while (IsTakefileOrigin(PixivSketchOrigin, address) && visited.Count < 100 && visited.Add(address))
        {
            var (_, json) = await ReadScopedMemberPage(PixivSketchOrigin, address, jar, token, siteName: "Pixiv Sketch",
                headers: request => request.Headers.Referrer = source);
            var root = ReadProviderJsonObject(json);
            var data = Map(root, "data");
            if (data == null) break;
            foreach (var item in AlfafileRows(data, "items"))
            foreach (var entry in AlfafileRows(item, "media"))
            {
                var media = ReadMediaLink(source, Get(Map(Map(entry, "photo"), "original"), "url"));
                if (!IsPixivDelivery(media) || !files.Add(media)) continue;
                AddEGalleryFile(package, media, FileNames.Safe(Uri.UnescapeDataString(media.Segments.Last())), null);
            }
            address = ReadMediaLink(address, Get(Map(Map(root, "_links"), "next"), "href"));
        }
        return package.Files.Count > 0 ? package : null;
    }
}
