using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Erome = "erome.com";
    internal const string EroProfile = "eroprofile.com";
    private static readonly Uri EroProfileOrigin = new("https://www.eroprofile.com/");
    private static readonly Regex EromeAlbum = new(@"\A/a/[a-zA-Z0-9]{1,80}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex EroProfileUser = new(@"\A/[a-zA-Z0-9_-]{1,80}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex EroProfileMedia = new(@"\A/[mp]/(?<kind>videos|photos)/(?<mode>view|album|albums)/[a-zA-Z0-9_-]{1,128}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex EroPhotoContainer = new("""<div\b[^>]*\bclass\s*=\s*["'][^"']*\b(?:viewPhotoContainer|photo-container)\b[^"']*["'][^>]*>\s*<a\b(?<attrs>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<IReadOnlyList<Package>> DiscoverErome(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Erome) || !EromeAlbum.IsMatch(source.AbsolutePath) && !EroProfileUser.IsMatch(source.AbsolutePath)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var pages = new Queue<Uri>();
        var albums = new Queue<Uri>();
        var seen = new HashSet<Uri>();
        var result = new List<Package>();
        if (EromeAlbum.IsMatch(start.AbsolutePath)) albums.Enqueue(start);
        else pages.Enqueue(start);
        while (pages.Count > 0 && seen.Count < 100)
        {
            var current = pages.Dequeue();
            if (!seen.Add(current)) continue;
            var (page, html) = await ReadPublicVideoPost(current, Erome, token);
            if (html == null || html.IndexOf("?t=posts", StringComparison.Ordinal) < 0) continue;
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (!Uri.TryCreate(page, href, out var target) || !IsPostVideoAddress(target, Erome) || target.Scheme != "https") continue;
                if (EromeAlbum.IsMatch(target.AbsolutePath)) albums.Enqueue(new Uri(target.GetLeftPart(UriPartial.Path)));
                else if (target.AbsolutePath == page.AbsolutePath && int.TryParse(HttpUtility.ParseQueryString(target.Query)["page"], out int offset) && offset is > 0 and <= 100)
                    pages.Enqueue(target);
            }
        }
        while (albums.Count > 0 && result.Count < 300)
        {
            var album = albums.Dequeue();
            if (!seen.Add(album)) continue;
            var (page, html) = await ReadPublicVideoPost(album, Erome, token);
            if (html == null) continue;
            string id = album.Segments.Last().Trim('/');
            var package = new Package { Source = album, Destination = destination, Name = FileNames.Safe(id + " - " + EGalleryTitle(page, html)) };
            var files = new HashSet<Uri>();
            foreach (Match match in EhTags.Matches(html))
            {
                string attrs = match.Groups["attrs"].Value;
                if (!ReadHtmlAttribute(attrs, "class").Split(' ').Contains("img")) continue;
                string value = ReadHtmlAttribute(attrs, "data-src");
                if (value.Length == 0) value = ReadHtmlAttribute(attrs, "src");
                AddEromeAsset(value, FileCategory.Images);
            }
            foreach (Match match in PostMediaTags.Matches(html))
                if (match.Groups["tag"].Value.Equals("source", StringComparison.OrdinalIgnoreCase))
                    AddEromeAsset(ReadHtmlAttribute(match.Groups["attributes"].Value, "src"), FileCategory.Video);
            if (package.Files.Count > 0) result.Add(package);

            void AddEromeAsset(string raw, FileCategory category)
            {
                if (raw.Length == 0 || !Uri.TryCreate(page, WebUtility.HtmlDecode(raw), out var asset) || !IsEMediaAsset(asset, Erome) ||
                    FileNames.Category(asset.AbsolutePath) != category || !files.Add(asset)) return;
                AddEGalleryFile(package, asset);
                package.Files.Last().EromeReferrer = page;
                package.Files.Last().HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 2);
            }
        }
        return result.Count == 0 ? null : result;
    }

    private async Task<HttpResponseMessage> OpenEromeAsset(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (!IsEMediaAsset(file.EromeReferrer, Erome) || !EromeAlbum.IsMatch(file.EromeReferrer.AbsolutePath))
            throw new InvalidDataException("The saved Erome album is invalid.");
        Task<HttpResponseMessage> Send(Uri address) => GetFollowing(address, token, (request, target) =>
        {
            if (!IsEMediaAsset(target, Erome)) throw new InvalidDataException("Erome redirected outside its media service.");
            request.Headers.Referrer = file.EromeReferrer;
            range(request, target);
        });
        var response = await Send(file.Url);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            response.Dispose();
            var packages = await DiscoverErome(file.EromeReferrer, null, token);
            var candidates = packages?.SelectMany(package => package.Files).Where(item =>
                item.Url.GetLeftPart(UriPartial.Path) == file.Url.GetLeftPart(UriPartial.Path)).Take(2).ToArray();
            if (candidates?.Length != 1 || candidates[0].Url == file.Url)
                throw new IOException("Erome did not renew the saved album file.");
            Uri next = candidates[0].Url;
            response = RequireSavedDeliverySize(await Send(next), file, "Erome");
            if (response.IsSuccessStatusCode && !IsUnexpectedHtml(response, file)) file.Url = next;
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Erome returned a page instead of the album file.");
        }
        return RequireSavedDeliverySize(response, file, "Erome");
    }

    private async Task<DownloadFile> ResolveQueuedErome(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool IsAlbum(Uri address) => IsPostVideoAddress(address, Erome) && EromeAlbum.IsMatch(address.AbsolutePath);
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize || !IsEMediaAsset(saved.Url, Erome)) return null;
        var page = IsAlbum(saved.EromeReferrer) ? saved.EromeReferrer : IsAlbum(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverErome(page, destination, token);
        var matches = packages?.SelectMany(package => package.Files).Where(file =>
            file.Url.GetLeftPart(UriPartial.Path) == saved.Url.GetLeftPart(UriPartial.Path) &&
            string.Equals(saved.Name, file.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        using var response = await OpenEromeAsset(current, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        if (response.StatusCode != HttpStatusCode.PartialContent ||
            response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } identity) return null;
        current.Size = identity.Length;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<CookieContainer> OpenEroProfileAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: EroProfile }) throw new IOException("Select an enabled EroProfile account.");
        var jar = new CookieContainer();
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the EroProfile password or saved session cookies.");
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, EroProfileOrigin, secret, EroProfile);
        else
        {
            var (_, page) = await ReadScopedMemberPage(EroProfileOrigin, EroProfileOrigin, jar, token, siteName: "EroProfile");
            if (ShareChallenge.IsMatch(page)) throw new IOException("Complete sign-in on EroProfile and enter the browser session.");
            var fields = new Dictionary<string, string> { ["p"] = "profile", ["a"] = "login", ["username"] = account.Name, ["password"] = secret };
            var (_, body) = await ReadScopedMemberPage(EroProfileOrigin, new Uri(EroProfileOrigin, "ajax_v1.php"), jar, token, fields, "EroProfile");
            if (Number(Parse(body), "success") != 1) throw new IOException("EroProfile did not accept the sign-in.");
        }
        var (_, html) = await ReadScopedMemberPage(EroProfileOrigin, EroProfileOrigin, jar, token, siteName: "EroProfile");
        if (html.IndexOf("pageHead.logout()", StringComparison.Ordinal) < 0) throw new IOException("EroProfile did not confirm the saved session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverEroProfile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, EroProfile) || account != null && account is not { Enabled: true, Provider: EroProfile }) return null;
        if (!EroProfileMedia.IsMatch(source.AbsolutePath) && !EroProfileUser.IsMatch(source.AbsolutePath)) return null;
        var start = new Uri(EroProfileOrigin, source.PathAndQuery);
        var jar = account == null ? new CookieContainer() : await OpenEroProfileAccount(account, token);
        var queue = new Queue<Uri>();
        var seen = new HashSet<Uri>();
        var assets = new HashSet<Uri>();
        queue.Enqueue(start);
        var package = new Package { Source = source, Destination = destination, Account = account };
        while (queue.Count > 0 && seen.Count < 150)
        {
            var current = queue.Dequeue();
            if (!seen.Add(current)) continue;
            var (page, html) = await ReadScopedMemberPage(EroProfileOrigin, current, jar, token, siteName: "EroProfile");
            package.Name ??= EGalleryTitle(page, html);
            var match = EroProfileMedia.Match(page.AbsolutePath);
            if (match.Groups["mode"].Value == "view")
            {
                var asset = ReadEroProfileAsset(page, html, match.Groups["kind"].Value == "photos");
                if (asset == null && match.Groups["kind"].Value != "photos")
                {
                    var manifest = ReadPublishedEVideo(page, html, EroProfile).FirstOrDefault(media =>
                        media.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase));
                    if (manifest != null && assets.Add(manifest) &&
                        await DiscoverHlsPackage(page, manifest, EGalleryTitle(page, html), destination, token, page,
                            EroProfilePlaylistHeaders(jar)) is { } stream)
                    {
                        foreach (var item in stream.Files)
                        {
                            item.EroProfilePage = page;
                            item.EroProfileAccountName = account?.Name;
                            item.RequiresAccount = account != null;
                            package.Files.Add(item);
                        }
                    }
                    continue;
                }
                if (asset == null || !assets.Add(asset)) continue;
                AddEGalleryFile(package, asset, EGalleryTitle(page, html) + FileNames.Extension(asset.AbsolutePath));
                var file = package.Files.Last();
                file.EroProfilePage = page;
                file.EroProfileAccountName = account?.Name;
                file.RequiresAccount = account != null;
                continue;
            }
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (!Uri.TryCreate(page, href, out var target) || !IsTakefileOrigin(EroProfileOrigin, target)) continue;
                if (target.AbsolutePath == page.AbsolutePath && int.TryParse(HttpUtility.ParseQueryString(target.Query)["pnum"], out int number) && number is > 0 and <= 150)
                    queue.Enqueue(target);
                else if (EroProfileMedia.IsMatch(target.AbsolutePath)) queue.Enqueue(new Uri(target.GetLeftPart(UriPartial.Path)));
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static Uri ReadEroProfileAsset(Uri page, string html, bool photo)
    {
        if (!photo)
            return ReadPublishedEVideo(page, html, EroProfile).Where(media => !FileNames.Extension(media.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(EMediaQuality).FirstOrDefault();
        string href = ReadHtmlAttribute(EroPhotoContainer.Match(html).Groups["attrs"].Value, "href");
        if (href.Length == 0)
        {
            foreach (Match match in EhTags.Matches(html))
            {
                string attrs = match.Groups["attrs"].Value;
                if (!ReadHtmlAttribute(attrs, "class").Split(' ').Contains("photoPlayer")) continue;
                href = ReadHtmlAttribute(attrs, "src");
                break;
            }
        }
        return Uri.TryCreate(page, WebUtility.HtmlDecode(href), out var asset) && IsEMediaAsset(asset, EroProfile) &&
            FileNames.Category(asset.AbsolutePath) == FileCategory.Images ? asset : null;
    }

    private async Task<DownloadFile> ResolveQueuedEroProfile(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        bool IsMediaPage(Uri address) => IsPostVideoAddress(address, EroProfile) && EroProfileMedia.IsMatch(address.AbsolutePath);
        if (saved.RequiresAccount && account == null || saved.FileAccount?.Matches(account) == false ||
            saved.EroProfileAccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        bool savedPage = IsMediaPage(saved.Url);
        var pages = ReadQueuedStreamPages(saved, source, IsMediaPage)
            .Concat(ReadQueuedDescriptorPages(saved, IsMediaPage))
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        var page = IsMediaPage(saved.EroProfilePage) ? saved.EroProfilePage :
            savedPage ? saved.Url : pages.Length == 1 ? pages[0].First() : null;
        if (page == null) return null;
        var package = await DiscoverEroProfile(page, destination, account, token);
        if (TryRestoreRetainedHls(saved, package, out var stream)) return stream;
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var matches = package?.Files.Where(item => item.Hls == null && string.Equals(item.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (savedPage || item.Url.GetLeftPart(UriPartial.Path) == saved.Url?.GetLeftPart(UriPartial.Path))).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        using var response = await OpenEroProfileAsset(current, account, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        if (response.StatusCode != HttpStatusCode.PartialContent ||
            response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
            response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range) return null;
        current.Size = range.Length;
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private static Action<HttpRequestMessage, Uri> EroProfilePlaylistHeaders(CookieContainer jar) => (request, target) =>
    {
        if (!IsEMediaAsset(target, EroProfile)) throw new InvalidDataException("EroProfile redirected outside its media service.");
        if (!IsTakefileOrigin(EroProfileOrigin, target)) return;
        string cookie = jar.GetCookieHeader(target);
        if (!string.IsNullOrEmpty(cookie)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
    };

    private async Task<(Uri Playlist, Action<HttpRequestMessage, Uri> Configure)> RenewEroProfilePlaylist(
        DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (!IsTakefileOrigin(EroProfileOrigin, file.EroProfilePage) || file.RequiresAccount &&
            (account is not { Enabled: true, Provider: EroProfile } ||
                !string.Equals(account.Name, file.EroProfileAccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved EroProfile account for the playlist.");
        var jar = file.RequiresAccount ? await OpenEroProfileAccount(account, token) : new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(EroProfileOrigin, file.EroProfilePage, jar, token, siteName: "EroProfile");
        var playlists = ReadPublishedEVideo(page, html, EroProfile).Where(media =>
            media.GetLeftPart(UriPartial.Path) == file.Hls.Playlist.GetLeftPart(UriPartial.Path)).Take(2).ToArray();
        if (page.AbsolutePath.TrimEnd('/') != file.EroProfilePage.AbsolutePath.TrimEnd('/') || playlists.Length != 1)
            throw new IOException("EroProfile did not renew the saved playlist.");
        return (playlists[0], EroProfilePlaylistHeaders(jar));
    }

    private async Task<HttpResponseMessage> OpenEroProfileAsset(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (!IsTakefileOrigin(EroProfileOrigin, file.EroProfilePage) || file.RequiresAccount &&
            (account is not { Enabled: true, Provider: EroProfile } || !string.Equals(account.Name, file.EroProfileAccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved EroProfile account or media page is unavailable.");
        var jar = file.RequiresAccount ? await OpenEroProfileAccount(account, token) : new CookieContainer();
        Task<HttpResponseMessage> Send(Uri address) => GetFollowing(address, token, (request, target) =>
        {
            if (!IsEMediaAsset(target, EroProfile)) throw new InvalidDataException("EroProfile redirected outside its media service.");
            request.Headers.Referrer = target.Host == file.EroProfilePage.Host ? file.EroProfilePage : EroProfileOrigin;
            string cookie = target.Host == EroProfileOrigin.Host ? jar.GetCookieHeader(target) : null;
            if (!string.IsNullOrEmpty(cookie)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            range(request, target);
        });
        var response = await Send(file.Url);
        var selection = EroProfileMedia.Match(file.EroProfilePage.AbsolutePath);
        if (response.StatusCode is (HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone) &&
            selection.Groups["mode"].Value == "view")
        {
            response.Dispose();
            var (page, html) = await ReadScopedMemberPage(EroProfileOrigin, file.EroProfilePage, jar, token, siteName: "EroProfile");
            var current = ReadEroProfileAsset(page, html, selection.Groups["kind"].Value == "photos");
            if (current == null || current == file.Url ||
                page.AbsolutePath.TrimEnd('/') != file.EroProfilePage.AbsolutePath.TrimEnd('/') ||
                !FileNames.Extension(current.AbsolutePath).Equals(FileNames.Extension(file.Url.AbsolutePath), StringComparison.OrdinalIgnoreCase) ||
                EMediaQuality(current) != EMediaQuality(file.Url))
                throw new IOException("EroProfile did not renew the saved media.");
            response = RequireSavedDeliverySize(await Send(current), file, "EroProfile");
            if (response.IsSuccessStatusCode && !IsUnexpectedHtml(response, file)) file.Url = current;
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("EroProfile returned a page instead of its media.");
        }
        return RequireSavedDeliverySize(response, file, "EroProfile");
    }
}
