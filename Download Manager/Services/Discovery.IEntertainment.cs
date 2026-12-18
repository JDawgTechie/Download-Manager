using System.Collections;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Imgur = "imgur.com";
    private const string Imdb = "imdb.com";
    private const string Ign = "ign.com";
    private static readonly Uri ImgurApi = new("https://api.imgur.com/3/");
    private static readonly Regex ImgurPath = new(@"\A/(?:(?<collection>a|gallery)/|download/)?(?<value>[a-z0-9]{5,7})(?:\.[a-z0-9]{2,5})?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex ImgurCdn = new(@"\A/[a-z0-9]{5,7}\.(?:png|jpg|jpeg|gif|gifv|webp|mp4|webm)\z", RegexOptions.IgnoreCase);
    private static readonly Regex ImgurLegacyData = new("""["'](?<value>https://i\.imgur\.com/[a-z0-9]{5,7}\.(?:png|jpg|jpeg|gif|gifv|webp|mp4|webm))["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ImdbVideo = new(@"\A/(?:video|videoplayer)/(?:[a-z0-9_-]+/)?(?<id>vi[0-9]+)(?:/player)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex ImdbPhoto = new(@"\A/(?:[a-z]{2}/)?(?:name|title)/[a-z]{2}[0-9]+/mediaviewer/(?<id>rm[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex ImdbCollection = new(@"\A/(?:[a-z]{2}/)?(?:(?:name|title)/(?:nm|tt)[0-9]+(?:/(?:mediaindex|videogallery))?|media/index/rg[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex IgnPage = new(@"\A/(?:videos/[^/]+|videos/[0-9]{4}/[0-9]{2}/[0-9]{2}/[^/]+|articles/[^/]+|[^/]+/[0-9]+/video/embed)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex IncstflixPage = new(@"\A/watch/[a-z0-9_-]{1,200}/?\z", RegexOptions.IgnoreCase);

    private static bool IsImgurCdn(Uri address) => IsPublishedFileDelivery(address) && address.Host == "i.imgur.com" &&
        ImgurCdn.IsMatch(address.AbsolutePath);

    private async Task<AuthenticationHeaderValue> ImgurAuth(SavedAccount account, CancellationToken cancellation)
    {
        if (account is not { Enabled: true, Provider: Imgur }) return null;
        string credential = account?.Secret()?.Trim();
        if (string.IsNullOrEmpty(credential)) return null;
        if (credential.StartsWith("OAuth ", StringComparison.OrdinalIgnoreCase))
            return new AuthenticationHeaderValue("Bearer", await CloudShareToken(account, cancellation));
        int space = credential.IndexOf(' ');
        string scheme = space > 0 ? credential.Substring(0, space) : "Bearer";
        string token = space > 0 ? credential.Substring(space + 1).Trim() : credential;
        if (!ValidPortalToken(token) || !(scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            scheme.Equals("Client-ID", StringComparison.OrdinalIgnoreCase))) return null;
        return new AuthenticationHeaderValue(scheme, token);
    }

    private async Task CheckImgurAccount(SavedAccount account, CancellationToken token)
    {
        var auth = await ImgurAuth(account, token);
        if (auth == null || !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Enter an Imgur account access token or authorized OAuth refresh credentials.");
        var profile = Map(await ReadImgur("account/me", auth, token), "data");
        string name = Get(profile, "url");
        if (string.IsNullOrEmpty(name) && Number(profile, "id") == null)
            throw new IOException("Imgur did not confirm the account token.");
        if (!string.IsNullOrEmpty(name) && !string.Equals(name, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The Imgur access token belongs to a different account.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Dictionary<string, object>> ReadImgur(string resource, AuthenticationHeaderValue auth, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ImgurApi, resource));
        request.Headers.Authorization = auth;
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<DownloadFile> ResolveQueuedImgur(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || account != null && account is not { Enabled: true, Provider: Imgur } ||
            saved.RequiresAccount && account == null || saved.FileAccount?.Matches(account) == false) return null;
        bool IsSource(Uri address) => IsPostVideoAddress(address, Imgur) && ImgurPath.IsMatch(address.AbsolutePath);
        var pages = ReadQueuedStreamPages(saved, source, IsSource)
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        var page = IsImgurCdn(saved.Url) || IsSource(saved.Url) ? saved.Url : pages.Length == 1 ? pages[0].First() : null;
        if (page == null) return null;
        bool collection = ImgurPath.Match(page.AbsolutePath).Groups["collection"].Success;
        var package = await DiscoverImgur(page, destination, account, collection, token);
        var matches = package?.Files.Where(file => string.Equals(saved.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
            (!IsImgurCdn(saved.Url) || file.Url.AbsolutePath == saved.Url.AbsolutePath ||
                saved.Url.AbsolutePath.EndsWith(".gifv", StringComparison.OrdinalIgnoreCase) &&
                file.Url.AbsolutePath == Path.ChangeExtension(saved.Url.AbsolutePath, ".mp4"))).Take(2).ToArray();
        if (matches?.Length != 1 || collection && !IsImgurCdn(saved.Url) && ReadQueuedChecksum(saved) == null) return null;
        var current = matches[0];
        if (saved.RequiresAccount && (!IsImgurCdn(page) || current.Size != saved.Size))
        {
            var probe = await DiscoverHttpAttachment(page, current.Url, destination, token, IsImgurCdn,
                getOnUnsupportedHead: true, allowInline: true);
            current.Size = probe?.Files.SingleOrDefault()?.Size;
        }
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        if (saved.RequiresAccount) BindFileToAccount(current, account);
        if (saved.RequiresAccount || IsImgurCdn(page))
            return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        return await RestorePublicListedFile(saved, current, page, address => IsImgurCdn(address) && address == current.Url, token);
    }

    private async Task<Package> DiscoverImgur(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Imgur) || account != null && account.Provider != Imgur) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (IsImgurCdn(page))
        {
            if (page.AbsolutePath.EndsWith(".gifv", StringComparison.OrdinalIgnoreCase))
                page = new UriBuilder(page) { Path = Path.ChangeExtension(page.AbsolutePath, ".mp4") }.Uri;
            return await DiscoverHttpAttachment(source, page, destination, token, IsImgurCdn, getOnUnsupportedHead: true, allowInline: true);
        }
        var route = ImgurPath.Match(page.AbsolutePath);
        if (!route.Success) return null;
        bool collection = route.Groups["collection"].Success;
        if (collection && !expand) return null;
        string id = route.Groups["value"].Value;
        var package = new Package { Source = source, Destination = destination, Account = account, Name = id };
        var seen = new HashSet<Uri>();
        var auth = await ImgurAuth(account, token);
        if (auth != null)
        {
            string resource = collection ? (route.Groups["collection"].Value == "gallery" ? "gallery/" : "album/") : "image/";
            var json = await ReadImgur(resource + id, auth, token);
            var data = Map(json, "data");
            if (data != null)
            {
                package.Name = FileNames.Safe(Get(data, "title") ?? id);
                foreach (var image in ArdObjects(data, "images"))
                    Add(ReadMediaLink(page, Get(image, "mp4") ?? Get(image, "link")), Get(image, "title"), Number(image, "size"));
                if (!collection || package.Files.Count == 0)
                    Add(ReadMediaLink(page, Get(data, "mp4") ?? Get(data, "link")), Get(data, "title"), Number(data, "size"));
            }
        }
        if (package.Files.Count == 0)
        {
            var (view, html) = await ReadPublicVideoPost(page, Imgur, token);
            if (html == null) return null;
            package.Name = EGalleryTitle(view, html);
            if (collection)
            {
                var ajax = new Uri(view, "/ajaxalbums/getimages/" + id + "/hit.json?all=true");
                using var request = new HttpRequestMessage(HttpMethod.Get, ajax);
                request.Headers.Referrer = view;
                using var reply = await SendForHeaders(request, token);
                if (reply.IsSuccessStatusCode)
                {
                    var response = Parse(await ReadText(reply.Content, token));
                    var images = Map(response, "data");
                    foreach (var item in ArdObjects(images, "images"))
                    {
                        string hash = Get(item, "hash");
                        string ext = Get(item, "ext");
                        if (!ImgurCdn.IsMatch("/" + hash + ext)) continue;
                        Add(new Uri("https://i.imgur.com/" + hash + ext), Get(item, "title"), Number(item, "size"));
                    }
                }
            }
            if (package.Files.Count == 0)
            {
                foreach (Match match in ImgurLegacyData.Matches(html.Replace(@"\/", "/")))
                {
                    var media = ReadMediaLink(view, match.Groups["value"].Value);
                    if (!collection && media != null && !media.Segments.Last().StartsWith(id + ".", StringComparison.Ordinal)) continue;
                    Add(media, null, null);
                }
            }
        }
        return package.Files.Count == 0 ? null : package;

        void Add(Uri address, string name, long? size)
        {
            if (!IsImgurCdn(address)) return;
            if (address.AbsolutePath.EndsWith(".gifv", StringComparison.OrdinalIgnoreCase))
                address = new UriBuilder(address) { Path = Path.ChangeExtension(address.AbsolutePath, ".mp4") }.Uri;
            if (!seen.Add(address)) return;
            if (!string.IsNullOrWhiteSpace(name) && FileNames.Extension(name).Length == 0) name += FileNames.Extension(address.AbsolutePath);
            AddEGalleryFile(package, address, name, size);
        }
    }

    private static bool IsImdbLeaf(Uri source) => IsPostVideoAddress(source, Imdb) &&
        (ImdbVideo.IsMatch(source.AbsolutePath) || ImdbPhoto.IsMatch(source.AbsolutePath));

    private static bool IsImdbAsset(Uri source) => IsPublishedFileDelivery(source) &&
        (IsHost(source, Imdb) || IsHost(source, "media-amazon.com") || IsHost(source, "imdb-video.media-imdb.com") ||
         IsHost(source, "ssl-images-amazon.com"));

    private async Task<DownloadFile> ResolveQueuedIEntertainment(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool ign = saved.EngineHost is Ign or "igncom";
        bool incst = saved.EngineHost is "incstflixcom" or "incestflix.com" or "incestflix.org";
        bool IsLeaf(Uri address) => ign ? IsPostVideoAddress(address, Ign) && IgnPage.IsMatch(address.AbsolutePath) :
            incst ? (IsPostVideoAddress(address, "incestflix.com") || IsPostVideoAddress(address, "incestflix.org")) &&
                IncstflixPage.IsMatch(address.AbsolutePath) : IsImdbLeaf(address);
        if (saved.RequiresAccount) return null;
        var page = IsLeaf(saved.Url) ? saved.Url : IsLeaf(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverIEntertainment(page, destination, false, token, followMirrors: false);
        var matches = packages?.SelectMany(package => package.Files.Select(file => (Package: package, File: file)))
            .Where(item => string.Equals(item.File.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
                (item.File.Hls != null ? saved.Hls == null || saved.Hls.Variant == item.File.Hls.Variant :
                    saved.Url == null || IsLeaf(saved.Url) || saved.Url.Host == item.File.Url.Host &&
                        saved.Url.AbsolutePath == item.File.Url.AbsolutePath)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var match = matches[0];
        if (match.File.Hls != null) return MatchQueuedHlsVariant(saved, match.Package);
        return await RestorePublicListedFile(saved, match.File, page, address => address == match.File.Url, token);
    }

    private async Task<IReadOnlyList<Package>> DiscoverIEntertainment(Uri source, string destination, bool expand,
        CancellationToken token, bool followMirrors = true)
    {
        bool imdb = IsPostVideoAddress(source, Imdb);
        bool leaf = imdb && IsImdbLeaf(source);
        bool collection = imdb && expand && ImdbCollection.IsMatch(source.AbsolutePath);
        bool ign = IsPostVideoAddress(source, Ign) && IgnPage.IsMatch(source.AbsolutePath);
        bool incst = (IsPostVideoAddress(source, "incestflix.com") || IsPostVideoAddress(source, "incestflix.org")) && IncstflixPage.IsMatch(source.AbsolutePath);
        if (!leaf && !collection && !ign && !incst) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (leaf && ImdbVideo.Match(start.AbsolutePath) is { Success: true } video)
            start = new Uri("https://www.imdb.com/video/" + video.Groups["id"].Value + "/");
        if (collection && Regex.IsMatch(start.AbsolutePath, @"/(?:tt|nm)[0-9]+/?\z", RegexOptions.IgnoreCase))
            start = new UriBuilder(start) { Path = start.AbsolutePath.TrimEnd('/') + "/videogallery/" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, imdb ? Imdb : ign ? Ign : start.Host, token);
        if (html == null) return null;
        string title = EGalleryTitle(page, html);
        if (collection)
        {
            var targets = new HashSet<Uri>();
            var visited = new HashSet<Uri>();
            while (visited.Count < 50 && visited.Add(page))
            {
                Uri next = null;
                foreach (Match tag in AlphaEpisodeAnchors.Matches(html))
                {
                    string attrs = tag.Groups["attributes"].Value;
                    var link = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                    if (!IsPostVideoAddress(link, Imdb)) continue;
                    if (IsImdbLeaf(link)) targets.Add(new UriBuilder(link) { Query = "", Fragment = "" }.Uri);
                    else if (link.AbsolutePath == page.AbsolutePath &&
                        ReadHtmlAttribute(attrs, "rel").Equals("next", StringComparison.OrdinalIgnoreCase)) next = link;
                }
                if (next == null || visited.Contains(next)) break;
                (page, html) = await ReadPublicVideoPost(next, Imdb, token);
                if (html == null) break;
            }
            var results = await DiscoverBundleTargets(targets.Take(600), destination, token);
            foreach (var item in results) item.Name = title;
            return results;
        }

        var state = HuabanState.Match(html).Groups["value"].Value.Trim().TrimEnd(';');
        var data = state.Length == 0 ? null : Parse(state);
        var candidates = new List<(Uri Address, int Height)>();
        var mirrors = new HashSet<Uri>();
        if (imdb && ImdbPhoto.Match(start.AbsolutePath) is { Success: true } photo)
        {
            string id = photo.Groups["id"].Value;
            foreach (var item in IJsonObjects(data))
                if (Get(item, "id") == id && ReadMediaLink(page, Get(item, "url")) is { } address && IsImdbAsset(address))
                    candidates.Add((address, 0));
            if (candidates.Count == 0)
                foreach (Match tag in PostMediaTags.Matches(html))
                {
                    string attrs = tag.Groups["attributes"].Value;
                    if (ReadHtmlAttribute(attrs, "property") == "og:image" &&
                        ReadMediaLink(page, ReadHtmlAttribute(attrs, "content")) is { } address && IsImdbAsset(address))
                        candidates.Add((address, 0));
                }
        }
        else
        {
            foreach (var item in IJsonObjects(data))
            {
                var address = ReadMediaLink(page, Get(item, "url") ?? Get(item, "contentUrl") ?? Get(item, "m3uUrl"));
                if (address != null && (!imdb || IsImdbAsset(address)) &&
                    FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm" or ".m3u8")
                    candidates.Add((address, (int)Math.Min(10000, Number(item, "height") ?? EMediaQuality(address))));
            }
            foreach (var address in HPublishedVideo(page, html))
                if (!imdb || IsImdbAsset(address)) candidates.Add((address, EMediaQuality(address)));
            if (ign)
                foreach (Match tag in PostMediaTags.Matches(html))
                {
                    string attrs = tag.Groups["attributes"].Value;
                    var link = ReadMediaLink(page, ReadHtmlAttribute(attrs, "src"));
                    if (tag.Groups["tag"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase) &&
                        link != null && !IsHost(link, Ign)) mirrors.Add(link);
                }
        }

        var selected = ign ? candidates.OrderByDescending(item => item.Height).Select(item => item.Address).Distinct() :
            candidates.OrderByDescending(item => item.Height).Select(item => item.Address).Take(1);
        var package = new Package { Source = source, Destination = destination, Name = title };
        var outputs = new List<Package>();
        foreach (var address in selected)
        {
            string extension = FileNames.Extension(address.AbsolutePath).ToLowerInvariant();
            if (extension == ".m3u8")
            {
                if (await DiscoverHlsPackage(page, address, title, destination, token) is { } stream) outputs.Add(stream);
                continue;
            }
            string name = title + (ign && candidates.Count > 1 && EMediaQuality(address) is int height && height > 0 ? " " + height + "p" : "") + extension;
            AddEGalleryFile(package, address, name);
            package.Files.Last().ProtectedHttpHeaders = ProtectSavedHttpRequest(address,
                new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, null);
        }
        if (package.Files.Count > 0) outputs.Insert(0, package);
        if (followMirrors && outputs.Count == 0 && mirrors.Count > 0)
            outputs.AddRange(await DiscoverBundleTargets(mirrors.Take(12), destination, token));
        return outputs.Count == 0 ? null : outputs;
    }

    private static IEnumerable<Dictionary<string, object>> IJsonObjects(object root)
    {
        var nodes = new Stack<object>();
        nodes.Push(root);
        for (int index = 0; nodes.Count > 0 && index < 60000; index++)
        {
            var next = nodes.Pop();
            if (next is Dictionary<string, object> dictionary)
            {
                yield return dictionary;
                foreach (var child in dictionary.Values) if (child is IDictionary or IList) nodes.Push(child);
            }
            else if (next is IList list)
                foreach (var child in list) if (child is IDictionary or IList) nodes.Push(child);
        }
    }
}
