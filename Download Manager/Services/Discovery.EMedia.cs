using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Empflix = "empflix.com";
    internal const string EPorner = "eporner.com";
    private static readonly Uri EmpflixOrigin = new("https://www.empflix.com/");
    private static readonly Uri EPornerOrigin = new("https://www.eporner.com/");
    private static readonly Regex EmpflixPath = new(@"\A/(?:video/|[-a-z0-9]+/[-a-z0-9]+/video)(?<id>[0-9]{1,18})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex EPornerPath = new(@"\A/(?:(?<type>hd-porn|embed|photo|gallery)/[a-z0-9_]{1,128}(?:/[-a-z0-9_]+)?|(?:video-[a-z0-9_]{1,128})(?:/[-a-z0-9_]+)?|dload/[a-z0-9_]+/[0-9]+/[0-9]+-[0-9]+p(?:-av1)?\.mp4)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex EPornerCsrf = new("""\bEP\.user\.csrfToken\s*=\s*['"](?<value>[a-f0-9]{4,256})['"]""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex EMediaHeight = new(@"(?<height>[0-9]{2,4})p\b", RegexOptions.IgnoreCase);

    private static bool IsEMediaAsset(Uri address, string provider) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (IsHost(address, provider) || provider == EPorner && IsHost(address, "epornercdn.com"));

    private static bool IsEmpflixPage(Uri address) => IsPostVideoAddress(address, Empflix) && EmpflixPath.IsMatch(address.AbsolutePath);
    private static bool IsEPornerPage(Uri address) => IsPostVideoAddress(address, EPorner) && EPornerPath.IsMatch(address.AbsolutePath);

    private async Task<Package> DiscoverEmpflix(Uri source, string destination, CancellationToken token, DownloadFile saved = null)
    {
        if (!IsPostVideoAddress(source, Empflix)) return null;
        var match = EmpflixPath.Match(source.AbsolutePath);
        if (!match.Success) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(start, Empflix, token);
        if (html == null || ShareChallenge.IsMatch(html) ||
            EmpflixPath.Match(page.AbsolutePath).Groups["id"].Value != match.Groups["id"].Value) return null;
        string title = EGalleryTitle(page, html);
        var assets = ReadPublishedEVideo(page, html, Empflix).ToList();
        if (assets.Count == 0)
        {
            var player = new Uri(EmpflixOrigin, "ajax/video-player/" + match.Groups["id"].Value);
            using var request = new HttpRequestMessage(HttpMethod.Get, player);
            request.Headers.Referrer = page;
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) return null;
            var data = Parse(await ReadText(response.Content, token));
            assets.AddRange(ReadPublishedEVideo(player, Get(data, "html") ?? "", Empflix));
        }
        var package = new Package { Source = source, Destination = destination, Name = title };
        var previous = DirectHttpAddress(saved?.Url?.OriginalString);
        foreach (var asset in assets.Distinct().OrderByDescending(EMediaQuality))
        {
            if (FileNames.Extension(asset.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var hls = await DiscoverHlsPackage(page, asset, title, destination, token, page);
                if (saved == null) return hls;
                if (hls != null) package.Files.AddRange(hls.Files);
                continue;
            }
            if (IsEMediaAsset(previous, Empflix) && !IsEmpflixPage(previous) &&
                previous.GetLeftPart(UriPartial.Path) != asset.GetLeftPart(UriPartial.Path)) continue;
            AddEGalleryFile(package, asset, title + FileNames.Extension(asset.AbsolutePath));
            var current = package.Files.Last();
            current.FFilePage = new PublishedFilePage(Empflix, page, null, null);
            current.HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumChunks: 2);
            if (saved == null) return package;
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedEmpflix(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var pages = ReadQueuedStreamPages(saved, source, IsEmpflixPage)
            .Concat(ReadQueuedDescriptorPages(saved, IsEmpflixPage)).Prepend(saved.FFilePage?.Page).Where(IsEmpflixPage)
            .GroupBy(address => EmpflixPath.Match(address.AbsolutePath).Groups["id"].Value, StringComparer.Ordinal)
            .Take(2).ToArray();
        var page = pages.Length == 1 ? pages[0].First() : null;
        if (page == null) return null;
        var package = await DiscoverEmpflix(page, destination, token, saved);
        if (TryRestoreRetainedHls(saved, package, out var stream)) return stream;
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        return await MatchQueuedPublishedMedia(saved, package, address => IsEMediaAsset(address, Empflix), token, requireName: true);
    }

    private async Task<HttpResponseMessage> OpenEmpflix(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        Uri page = file.FFilePage.Page;
        if (!IsEmpflixPage(page) || !IsEMediaAsset(file.Url, Empflix)) throw new InvalidDataException("The saved Empflix file is invalid.");
        var response = await OpenAdditionalUFile(file, page, file.Url, target => IsEMediaAsset(target, Empflix), range, token);
        if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone))
            return RequireSavedDeliverySize(response, file, "Empflix");
        response.Dispose();
        var package = await DiscoverEmpflix(page, null, token, file);
        var matches = package?.Files.Where(candidate => candidate.Hls == null &&
            candidate.Url.GetLeftPart(UriPartial.Path) == file.Url.GetLeftPart(UriPartial.Path)).Take(2).ToArray();
        var current = matches?.Length == 1 ? matches[0] : null;
        if (current == null || current.Url == file.Url) throw new IOException("Empflix did not renew the saved video.");
        var renewed = RequireSavedDeliverySize(await OpenAdditionalUFile(file, page, current.Url,
            target => IsEMediaAsset(target, Empflix), range, token), file, "Empflix");
        if (renewed.IsSuccessStatusCode) file.Url = current.Url;
        return renewed;
    }

    private static int EMediaQuality(Uri media) => int.TryParse(EMediaHeight.Match(media.AbsolutePath).Groups["height"].Value, out int height) ? height : 0;

    private static IEnumerable<Uri> ReadPublishedEVideo(Uri page, string html, string provider, Func<Uri, bool> allows = null)
    {
        allows ??= address => IsEMediaAsset(address, provider);
        var assets = new HashSet<Uri>();
        string content = WebUtility.HtmlDecode(html).Replace(@"\/", "/").Replace(@"\u0026", "&");
        foreach (Match match in DMediaAddresses.Matches(content))
            if (Uri.TryCreate(match.Value, UriKind.Absolute, out var address) && allows(address)) assets.Add(address);
        foreach (Match tag in PostMediaTags.Matches(content))
        {
            string value = ReadHtmlAttribute(tag.Groups["attributes"].Value, "src");
            if (value.Length > 0 && Uri.TryCreate(page, value, out var asset) && allows(asset)) assets.Add(asset);
        }
        return assets.Where(asset => FileNames.Extension(asset.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm" or ".m3u8");
    }

    private async Task<CookieContainer> OpenEPornerAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: EPorner }) throw new IOException("Select an enabled EPorner account.");
        var jar = new CookieContainer();
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the EPorner password or saved session cookies.");
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, EPornerOrigin, secret, EPorner);
        else
        {
            var (_, login) = await ReadScopedMemberPage(EPornerOrigin, EPornerOrigin, jar, token, siteName: "EPorner");
            string csrf = EPornerCsrf.Match(login).Groups["value"].Value;
            if (csrf.Length == 0 || ShareChallenge.IsMatch(login)) throw new IOException("Sign in on EPorner and enter your session cookies.");
            var fields = new Dictionary<string, string> { ["xhr"] = "1", ["act"] = "login", ["login"] = account.Name,
                ["pass"] = secret, ["ref"] = "/", ["googleToken"] = "" };
            var (_, reply) = await ReadScopedMemberPage(EPornerOrigin, new Uri(EPornerOrigin, "xhr/login/"), jar, token,
                fields, "EPorner", request => request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrf));
            if (Number(Parse(reply), "user_id") is not > 0) throw new IOException("EPorner did not confirm the sign-in.");
        }
        var (_, profile) = await ReadScopedMemberPage(EPornerOrigin, EPornerOrigin, jar, token, siteName: "EPorner");
        if (profile.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("EPorner did not confirm the saved session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverEPorner(Uri source, string destination, SavedAccount account, CancellationToken token,
        Uri savedMedia = null, bool includePublishedPlaylists = false)
    {
        if (!IsPostVideoAddress(source, EPorner) || account != null && account is not { Enabled: true, Provider: EPorner }) return null;
        var selection = EPornerPath.Match(source.AbsolutePath);
        if (!selection.Success) return null;
        var start = new Uri(EPornerOrigin, source.PathAndQuery);
        var jar = account == null ? new CookieContainer() : await OpenEPornerAccount(account, token);
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (start.AbsolutePath.StartsWith("/dload/", StringComparison.Ordinal))
        {
            package.Name = FileNames.Safe(Uri.UnescapeDataString(start.Segments.Last()));
            AddEPornerFile(package, start, start, package.Name, account);
            return package;
        }
        var (page, html) = await ReadScopedMemberPage(EPornerOrigin, start, jar, token, siteName: "EPorner");
        package.Name = EGalleryTitle(page, html);
        string kind = selection.Groups["type"].Value;
        if (kind is "gallery" or "photo")
        {
            var photos = new HashSet<Uri>();
            if (kind == "photo") photos.Add(page);
            else
            {
                foreach (Match link in AlphaEpisodeAnchors.Matches(html))
                {
                    string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                    if (Uri.TryCreate(page, href, out var photo) && IsEMediaAsset(photo, EPorner) && IsHost(photo, EPorner) &&
                        EPornerPath.Match(photo.AbsolutePath).Groups["type"].Value == "photo")
                        photos.Add(new Uri(EPornerOrigin, photo.PathAndQuery));
                }
            }
            foreach (var photo in photos.Take(300))
            {
                string content = photo == page ? html : (await ReadScopedMemberPage(EPornerOrigin, photo, jar, token, siteName: "EPorner")).Html;
                var image = ReadEPornerPhoto(photo, content);
                if (image == null || package.Files.Any(file => file.Url == image)) continue;
                AddEPornerFile(package, photo, image, FileNames.Safe(Uri.UnescapeDataString(image.Segments.Last())), account);
            }
            return package.Files.Count > 0 ? package : null;
        }
        var videos = ReadPublishedEVideo(page, html, EPorner).ToList();
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
            if (Uri.TryCreate(page, href, out var download) && IsEMediaAsset(download, EPorner) && download.AbsolutePath.StartsWith("/dload/", StringComparison.Ordinal))
                videos.Add(download);
        }
        var candidates = videos.Distinct().OrderByDescending(EMediaQuality);
        if (includePublishedPlaylists)
        {
            foreach (var published in candidates.Where(candidate =>
                FileNames.Extension(candidate.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase)))
            {
                var stream = await DiscoverHlsPackage(page, published, package.Name, destination, token, page);
                if (stream == null) continue;
                foreach (var item in stream.Files)
                {
                    item.EPornerPage = page;
                    item.EPornerAccountName = account?.Name;
                    item.RequiresAccount = account != null;
                    package.Files.Add(item);
                }
            }
            return package.Files.Count > 0 ? package : null;
        }
        var asset = savedMedia == null ? candidates.FirstOrDefault() : candidates.FirstOrDefault(candidate =>
            candidate.GetLeftPart(UriPartial.Path) == savedMedia.GetLeftPart(UriPartial.Path));
        if (asset == null) return null;
        if (FileNames.Extension(asset.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var stream = await DiscoverHlsPackage(page, asset, package.Name, destination, token, page);
            if (stream == null) return null;
            stream.Account = account;
            foreach (var item in stream.Files)
            {
                item.EPornerPage = page;
                item.EPornerAccountName = account?.Name;
                item.RequiresAccount = account != null;
            }
            return stream;
        }
        AddEPornerFile(package, page, asset, package.Name + FileNames.Extension(asset.AbsolutePath), account);
        return package;
    }

    private static Uri ReadEPornerPhoto(Uri page, string html)
    {
        foreach (Match match in EasyuploadMeta.Matches(html))
        {
            string attrs = match.Groups["attrs"].Value;
            if (ReadHtmlAttribute(attrs, "property") != "og:image") continue;
            if (Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "content")), out var picture) &&
                IsEMediaAsset(picture, EPorner) && FileNames.Category(picture.AbsolutePath) == FileCategory.Images) return picture;
        }
        return null;
    }

    private static void AddEPornerFile(Package package, Uri page, Uri asset, string name, SavedAccount account)
    {
        AddEGalleryFile(package, asset, name);
        var file = package.Files.Last();
        file.EPornerPage = page;
        file.EPornerAccountName = account?.Name;
        file.RequiresAccount = account != null;
    }

    private async Task<DownloadFile> ResolveQueuedEPorner(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.RequiresAccount && account == null || saved.FileAccount?.Matches(account) == false ||
            saved.EPornerAccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        bool savedPage = IsEPornerPage(saved.Url);
        var pages = ReadQueuedStreamPages(saved, source, IsEPornerPage)
            .Concat(ReadQueuedDescriptorPages(saved, IsEPornerPage)).Prepend(saved.EPornerPage).Where(IsEPornerPage)
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        var page = IsEPornerPage(saved.EPornerPage) ? saved.EPornerPage :
            savedPage ? saved.Url : pages.Length == 1 ? pages[0].First() : null;
        if (page == null) return null;
        var previous = DirectHttpAddress(saved.Url?.OriginalString);
        var savedMedia = !savedPage && saved.Hls == null && IsEMediaAsset(previous, EPorner) &&
            FileNames.Extension(previous.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm" ? previous : null;
        bool wantsPlaylist = saved.Hls != null || ReadRetainedLegacyHls(saved).Length > 0;
        var package = await DiscoverEPorner(page, destination, account, token, savedMedia, includePublishedPlaylists: wantsPlaylist);
        if (TryRestoreRetainedHls(saved, package, out var stream)) return stream;
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var items = package?.Files.Where(file => file.Hls == null && string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (savedPage || previous == null || file.Url.GetLeftPart(UriPartial.Path) == previous.GetLeftPart(UriPartial.Path))).Take(2).ToArray();
        if (items?.Length != 1) return null;
        var current = items[0];
        using var response = await OpenEPornerFile(current, account, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        if (response.StatusCode != HttpStatusCode.PartialContent ||
            response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
            response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } identity)
            return null;
        current.Size = identity.Length;
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<Uri> RenewEPornPlaylist(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (file.RequiresAccount && (account is not { Enabled: true, Provider: EPorner } ||
            !string.Equals(account.Name, file.EPornerAccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved EPorner account for the playlist.");
        var package = await DiscoverEPorner(file.EPornerPage ?? file.Url, null, file.RequiresAccount ? account : null, token,
            includePublishedPlaylists: true);
        if (!TryRestoreRetainedHls(file, package, out var variant) || variant == null)
            throw new IOException("EPorner did not return the selected playlist.");
        return variant.Hls.Playlist;
    }

    private async Task<HttpResponseMessage> OpenEPornerFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (!IsTakefileOrigin(EPornerOrigin, file.EPornerPage) || !IsEMediaAsset(file.Url, EPorner) || file.RequiresAccount &&
            (account is not { Enabled: true, Provider: EPorner } || !string.Equals(account.Name, file.EPornerAccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved EPorner link or account is unavailable.");
        var jar = file.RequiresAccount ? await OpenEPornerAccount(account, token) : null;
        var response = await GetFollowing(file.Url, token, (request, target) =>
        {
            if (!IsEMediaAsset(target, EPorner)) throw new InvalidDataException("EPorner redirected outside its media service.");
            request.Headers.Referrer = target.Host == EPornerOrigin.Host ? file.EPornerPage : EPornerOrigin;
            string cookie = target.Host == EPornerOrigin.Host ? jar?.GetCookieHeader(target) : null;
            if (!string.IsNullOrEmpty(cookie)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("EPorner returned a page instead of a file.");
        }
        return RequireSavedDeliverySize(response, file, "EPorner");
    }
}
