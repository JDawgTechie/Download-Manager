using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string CzechAv = "czechav.com";
    private static readonly Uri CzechOrigin = new("https://czechav.com/");
    private static readonly Regex CzechGalleryPath = new(
        @"\A/members/gallery/[a-zA-Z0-9-]+/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CzechOptions = new(
        @"<option\b(?<attrs>[^>]*)>\s*(?<label>[^<]*)</option>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex CzechQuality = new(@"(?:\b(?<height>[0-9]{3,4})p\b|x(?<height>[0-9]{3,4})\b)",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<CookieContainer> OpenCzechSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Provider: CzechAv, Enabled: true }) throw new IOException("Select the saved CzechAV account.");
        string secret = account.Secret();
        var jar = new CookieContainer();
        string header = ReadSiteCookieHeader(secret, CzechAv, CzechOrigin.Host);
        if (header != null) jar.SetCookies(CzechOrigin, header.Replace("; ", ", "));
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(secret))
                throw new IOException("Enter the CzechAV login or browser session.");
            const string path = "/members/login/";
            var (page, html) = await ReadScopedMemberPage(CzechOrigin, new Uri(CzechOrigin, path), jar, token, siteName: CzechAv);
            if (ShareChallenge.IsMatch(html)) throw new IOException("Complete CzechAV sign-in in your browser and enter its session cookies.");
            var (action, fields) = TakefileLoginForm(CzechOrigin, page, html, account.Name, secret, exactLoginPath: path);
            if (action == null) throw new IOException("CzechAV did not publish a supported sign-in form.");
            await ReadScopedMemberPage(CzechOrigin, action, jar, token, fields, CzechAv);
        }
        return jar;
    }

    private async Task CheckCzechAccount(SavedAccount account, CancellationToken token)
    {
        var jar = await OpenCzechSession(account, token);
        var (_, html) = await ReadScopedMemberPage(CzechOrigin, new Uri(CzechOrigin, "members/profile/"), jar, token, siteName: CzechAv);
        if (!MemberLogoutLink.IsMatch(html)) throw new IOException("CzechAV did not accept the saved login.");
        account.EngineStatus = "Signed in";
    }

    private static bool IsCzechGallery(Uri address) => IsPostVideoAddress(address, CzechAv) && CzechGalleryPath.IsMatch(address.AbsolutePath);

    private async Task<Package> DiscoverCzechGallery(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsCzechGallery(source)) return null;
        if (account == null) throw new IOException("Add a CzechAV account to open this member gallery.");
        var jar = await OpenCzechSession(account, token);
        return await ReadCzechGallery(source, destination, account, jar, token);
    }

    private async Task<Package> ReadCzechGallery(Uri source, string destination, SavedAccount account,
        CookieContainer jar, CancellationToken token)
    {
        var origin = new Uri(CzechOrigin, source.PathAndQuery);
        var (page, html) = await ReadScopedMemberPage(CzechOrigin, origin, jar, token, siteName: CzechAv);
        if (!IsCzechGallery(page) || !MemberLogoutLink.IsMatch(html))
            throw new IOException("CzechAV did not return an authorized member gallery.");
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        var package = new Package { Source = origin, Destination = destination, Account = account,
            Name = FileNames.Safe(title.Length == 0 ? page.Segments.Last().Trim('/') : title) };
        var seen = new HashSet<Uri>();
        var qualities = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Match item in CzechOptions.Matches(html))
        {
            var address = CzechResource(page, ReadHtmlAttribute(item.Groups["attrs"].Value, "value"));
            if (address == null || !address.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || !seen.Add(address)) continue;
            string height = CzechQuality.Match(item.Groups["label"].Value + " " + address.AbsolutePath).Groups["height"].Value;
            qualities.TryGetValue(height, out int index);
            qualities[height] = index + 1;
            AddCzechEntry(package, address, "video:" + height + ":" + index, FileCategory.Video, account);
        }
        int position = 0;
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = anchor.Groups["attributes"].Value;
            if (!ReadHtmlAttribute(attrs, "class").Split(' ').Contains("open")) continue;
            var address = CzechResource(page, ReadHtmlAttribute(attrs, "href"));
            if (address == null || FileNames.Category(address.AbsolutePath) != FileCategory.Images || !seen.Add(address)) continue;
            AddCzechEntry(package, address, "image:" + position++, FileCategory.Images, account);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static Uri CzechResource(Uri page, string value) =>
        !string.IsNullOrWhiteSpace(value) && Uri.TryCreate(page, WebUtility.HtmlDecode(value), out var result) &&
        result.Scheme == "https" && IsDebridPublicLink(result) ? result : null;

    private static void AddCzechEntry(Package package, Uri address, string marker, FileCategory category, SavedAccount account)
    {
        package.Files.Add(new DownloadFile
        {
            Url = address, Name = FileNames.Safe(Uri.UnescapeDataString(address.Segments.Last())), Category = category,
            CzechMedia = new CzechMediaDownload(package.Source, marker, account.Name), RequiresAccount = true
        });
    }

    private async Task<HttpResponseMessage> OpenCzechMedia(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var item = file.CzechMedia;
        if (!IsCzechGallery(item.Gallery) || !string.Equals(account?.Name, item.AccountName, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved CzechAV account for this download.");
        var jar = await OpenCzechSession(account, token);
        var gallery = await ReadCzechGallery(item.Gallery, null, account, jar, token);
        var media = gallery?.Files.FirstOrDefault(entry => entry.CzechMedia.Marker == item.Marker);
        if (media == null || !string.Equals(media.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
            (media.Url.Host != file.Url.Host || media.Url.AbsolutePath != file.Url.AbsolutePath))
            throw new IOException("CzechAV did not return the saved media.");
        var response = await ReadCzechMedia(media.Url, item.Gallery, jar, token, range);
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            file.Size is long expected && (response.Content.Headers.ContentRange?.Length ?? response.Content.Headers.ContentLength) is long size &&
                size != expected))
        {
            using (response) throw new IOException("CzechAV did not return a file matching the saved media.");
        }
        return response;
    }

    private Task<HttpResponseMessage> ReadCzechMedia(Uri media, Uri gallery, CookieContainer jar, CancellationToken token,
        Action<HttpRequestMessage, Uri> range = null, HttpMethod method = null) =>
        GetFollowing(media, token, (request, address) =>
        {
            if (address.Scheme != "https" || !IsDebridPublicLink(address))
                throw new InvalidDataException("CzechAV redirected to an unsupported address.");
            if (IsTakefileOrigin(CzechOrigin, address))
            {
                string cookie = jar.GetCookieHeader(address);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            if (IsHost(address, CzechAv)) request.Headers.Referrer = gallery;
            range?.Invoke(request, address);
        }, method);

    private async Task<DownloadFile> ResolveQueuedCzechMedia(DownloadFile saved, Uri source, SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: CzechAv } || saved.Size is not > 0 || saved.HasEstimatedSize ||
            saved.FileAccount?.Matches(account) == false || saved.CzechMedia != null &&
                !string.Equals(saved.CzechMedia.AccountName, account.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var properties = ReadQueuedProperties(saved);
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var galleryPage = saved.CzechMedia?.Gallery;
        var originals = ReadQueuedStreamPages(saved, source, IsCzechGallery)
            .Concat(ReadQueuedDescriptorPages(saved, IsCzechGallery))
            .Concat(IsCzechGallery(galleryPage) ? new[] { galleryPage } : Array.Empty<Uri>())
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.Ordinal).Take(2).ToArray();
        if (originals.Length != 1) return null;
        var original = originals[0].First();
        var jar = await OpenCzechSession(account, token);
        var gallery = await ReadCzechGallery(original, null, account, jar, token);
        if (gallery == null) return null;
        var position = Number(properties, "image_position") ?? Number(descriptor, "image_position");
        var height = Number(properties, "video_height") ?? Number(descriptor, "video_height");
        string marker = saved.CzechMedia?.Marker ?? (position.HasValue ? $"image:{position.Value}" : null);
        string heightPrefix = marker == null && height is > 0 ? $"video:{height.Value}:" : null;
        var direct = DirectHttpAddress(saved.Url?.OriginalString);
        var candidates = gallery.Files.Where(file => file.Category == FileNames.Category(saved.Name) &&
            FileNames.Extension(file.Name).Equals(FileNames.Extension(saved.Name), StringComparison.OrdinalIgnoreCase));
        if (marker != null) candidates = candidates.Where(file => file.CzechMedia.Marker == marker);
        else if (heightPrefix != null) candidates = candidates.Where(file => file.CzechMedia.Marker.StartsWith(heightPrefix, StringComparison.Ordinal));
        else candidates = candidates.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) ||
            direct != null && direct.Host == file.Url.Host && direct.AbsolutePath == file.Url.AbsolutePath);
        DownloadFile selected = null;
        foreach (var candidate in candidates)
        {
            using var head = await ReadCzechMedia(candidate.Url, original, jar, token, method: HttpMethod.Head);
            bool matches = head.IsSuccessStatusCode && head.Content.Headers.ContentLength == saved.Size &&
                !IsUnexpectedHtml(head, candidate) && head.Content.Headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase));
            if (!matches && (head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ||
                head.IsSuccessStatusCode && !head.Content.Headers.ContentLength.HasValue))
            {
                using var probe = await ReadCzechMedia(candidate.Url, original, jar, token, (request, _) =>
                {
                    request.Headers.Range = new RangeHeaderValue(0, 0);
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                });
                matches = probe.StatusCode == HttpStatusCode.PartialContent &&
                    probe.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range && range.Length == saved.Size &&
                    !IsUnexpectedHtml(probe, candidate) && probe.Content.Headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase));
            }
            if (!matches) continue;
            if (selected != null) return null;
            selected = candidate;
        }
        if (selected == null) return null;
        selected.Name = saved.Name;
        selected.Size = saved.Size;
        selected.RelativeFolder = saved.RelativeFolder;
        selected.Checksum = ReadQueuedChecksum(saved);
        BindFileToAccount(selected, account);
        return selected;
    }
}
