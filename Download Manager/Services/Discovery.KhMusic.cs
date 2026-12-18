using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string KhInsider = "khinsider.com";
    private static readonly Uri KhOrigin = new("https://downloads.khinsider.com/");
    private static readonly Regex KhAlbum = new(
        @"\A/[^/]+/album/(?<album>[^/]+)(?:/(?<track>[^/]+))?/?\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KhArchive = new(@"\A/cp/add_album(?:_TODO_FIXME_)?/[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex KhTrackSizes = new(@"\((?<size>[0-9]+(?:\.[0-9]+)?\s+(?:KB|MB|GB))\)",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KhAlbumTitle = new(@"<h2\b[^>]*>\s*(?<title>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsKhArchive(Uri address) => IsTakefileOrigin(KhOrigin, address) && KhArchive.IsMatch(address.AbsolutePath);

    private static bool IsKhAsset(Uri address) => address is { Scheme: "https" } &&
        (IsPostVideoAddress(address, "khinsider.com") || IsPostVideoAddress(address, "vgmsite.com"));

    private async Task<DownloadFile> ResolveQueuedKhMusic(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || account != null && account.Provider != KhInsider ||
            saved.RequiresAccount && account == null || saved.FileAccount?.Matches(account) == false) return null;
        var address = saved.Url;
        var archive = IsKhArchive(address) ? address : IsKhArchive(source) ? source : null;
        if (archive != null)
        {
            if (account == null) return null;
            var package = await DiscoverKhMusic(archive, destination, account, false, token);
            var current = package?.Files.SingleOrDefault();
            if (current == null || !string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase)) return null;
            current.FileAccount = new DownloadAccount(account.Provider, account.Name);
            return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
        }
        if (saved.RequiresAccount) return null;

        bool IsTrackPage(Uri url) => IsTakefileOrigin(KhOrigin, url) && KhAlbum.Match(url.AbsolutePath).Groups["track"].Success;
        var track = IsTrackPage(address) ? address : IsTrackPage(source) ? source : null;
        if (track != null)
        {
            var package = await DiscoverKhMusic(track, destination, account, false, token);
            var matches = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
                (address == null || IsTrackPage(address) || file.Url == address)).Take(2).ToArray();
            if (matches?.Length != 1) return null;
            var current = matches[0];
            return await RestorePublicListedFile(saved, current, track, target => target == current.Url, token);
        }

        if (!IsKhAsset(address) || FileNames.Category(address.AbsolutePath) != FileCategory.Audio ||
            !string.Equals(FileNames.Safe(Uri.UnescapeDataString(address.Segments.Last())), saved.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var asset = new DownloadFile { Url = address, Name = saved.Name, Category = FileCategory.Audio };
        var referrer = IsTakefileOrigin(KhOrigin, source) && KhAlbum.IsMatch(source.AbsolutePath) ? source : KhOrigin;
        return await RestorePublicListedFile(saved, asset, referrer, target => target == address, token);
    }

    private async Task<CookieContainer> OpenKhSession(SavedAccount account, CancellationToken token)
    {
        if (account == null) return null;
        if (!account.Enabled || account.Provider != KhInsider) throw new IOException("Select an enabled KHInsider account.");
        var jar = ReadJBrowserSession(account, KhOrigin);
        if (jar.GetCookies(KhOrigin).Count == 0)
        {
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(account.Secret()))
                throw new IOException("Enter KHInsider credentials or an authorized browser session.");
            var (page, html) = await ReadScopedMemberPage(KhOrigin, new Uri(KhOrigin, "forums/login"), jar, token, siteName: KhInsider);
            var (action, fields) = ReadRegionalForm(KhOrigin, page, html, (endpoint, _) =>
                endpoint.AbsolutePath.TrimEnd('/').EndsWith("/login/login", StringComparison.OrdinalIgnoreCase));
            if (action == null) throw new IOException("Complete KHInsider sign-in in the browser and save the resulting session.");
            fields["login"] = account.Name;
            fields["password"] = account.Secret();
            fields["remember"] = "1";
            await ReadScopedMemberPage(KhOrigin, action, jar, token, fields, KhInsider);
        }
        var (_, profile) = await ReadScopedMemberPage(KhOrigin, KhOrigin, jar, token, siteName: KhInsider);
        if (profile.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) < 0 &&
            profile.IndexOf("/forums/index.php?account/", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("KHInsider did not accept the saved account.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverKhMusic(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, KhInsider) || source.Host != KhOrigin.Host ||
            account != null && account.Provider != KhInsider) return null;
        var start = JPublicAddress(source);
        var path = KhAlbum.Match(start.AbsolutePath);
        bool archive = IsKhArchive(start);
        if (!path.Success && !archive || archive && account == null) return null;
        var jar = await OpenKhSession(account, token);
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (archive)
        {
            using var response = await GetFollowing(start, token, (request, address) =>
            {
                if (!IsKhAsset(address)) throw new InvalidDataException("The album redirected outside its file service.");
                if (IsTakefileOrigin(KhOrigin, address)) request.Headers.TryAddWithoutValidation("Cookie", jar.GetCookieHeader(address));
            }, HttpMethod.Head);
            if (!HasAnonymousAttachment(response)) return null;
            string name = response.Content.Headers.ContentDisposition.FileNameStar ??
                response.Content.Headers.ContentDisposition.FileName?.Trim('"') ?? start.Segments.Last().Trim('/') + ".zip";
            package.Name = FileNames.Safe(Path.GetFileNameWithoutExtension(name));
            AddEGalleryFile(package, start, name, response.Content.Headers.ContentLength);
            package.Files[0].RequiresAccount = true;
            return package;
        }
        var (page, html) = await ReadKhPage(start, jar, token);
        if (html == null) return null;
        string heading = WebUtility.HtmlDecode(KhAlbumTitle.Match(html).Groups["title"].Value).Trim();
        package.Name = heading.Length > 0 ? FileNames.Safe(heading) : EGalleryTitle(page, html);
        var known = new HashSet<Uri>();
        if (path.Groups["track"].Success)
        {
            AddKhTracks(package, page, html, known);
        }
        else if (expand)
        {
            var tracks = new HashSet<Uri>();
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                var link = ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
                if (link == null || link == page) continue;
                if (IsTakefileOrigin(KhOrigin, link) && KhAlbum.Match(link.AbsolutePath) is { Success: true } found &&
                    found.Groups["album"].Value == path.Groups["album"].Value && found.Groups["track"].Success)
                    tracks.Add(link);
                else if (IsKhAsset(link) && Path.GetFileNameWithoutExtension(link.AbsolutePath).Equals("folder", StringComparison.OrdinalIgnoreCase) && known.Add(link))
                    AddEGalleryFile(package, link);
            }
            foreach (Uri track in tracks)
            {
                var (trackPage, trackHtml) = await ReadKhPage(track, jar, token);
                if (trackHtml != null) AddKhTracks(package, trackPage, trackHtml, known);
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<(Uri Page, string Html)> ReadKhPage(Uri start, CookieContainer jar, CancellationToken token) => jar == null
        ? await ReadPublicVideoPost(start, KhInsider, token)
        : await ReadScopedMemberPage(KhOrigin, start, jar, token, siteName: KhInsider);

    private static void AddKhTracks(Package package, Uri page, string html, HashSet<Uri> known)
    {
        var tracks = AlphaEpisodeAnchors.Matches(html).Cast<Match>().Where(anchor =>
            anchor.Groups["label"].Value.IndexOf("songDownloadLink", StringComparison.OrdinalIgnoreCase) >= 0)
            .Select(anchor => ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href")))
            .Where(address => IsPublishedFileDelivery(address) && FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp3" or ".flac" or ".ogg")
            .ToArray();
        var sizes = KhTrackSizes.Matches(html);
        for (int index = 0; index < tracks.Length; index++)
        {
            var address = tracks[index];
            if (!known.Add(address)) continue;
            AddEGalleryFile(package, address, size: sizes.Count == tracks.Length ? ParseDataHuSize(sizes[index].Groups["size"].Value) : null);
            package.Files.Last().SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
        }
    }

    private async Task<HttpResponseMessage> OpenKhArchive(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false)
            throw new IOException("Select the saved KHInsider account for this archive.");
        var jar = await OpenKhSession(account, token);
        if (jar == null) throw new IOException("Select the authorized KHInsider membership for this archive.");
        var response = await GetFollowing(file.Url, token, (request, address) =>
        {
            if (!IsKhAsset(address)) throw new InvalidDataException("The album redirected outside its file service.");
            if (IsTakefileOrigin(KhOrigin, address)) request.Headers.TryAddWithoutValidation("Cookie", jar.GetCookieHeader(address));
            range(request, address);
        });
        if (!HasAnonymousAttachment(response))
        {
            using (response) throw new IOException("KHInsider did not offer an album archive to this account.");
        }
        return response;
    }
}
