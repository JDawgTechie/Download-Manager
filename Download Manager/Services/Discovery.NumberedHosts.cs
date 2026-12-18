using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Pan116 = "116pan.xyz";
    private const string EighteenVr = "18vr.com";
    private static readonly Uri Pan116Origin = new("https://www.116pan.xyz/");
    private static readonly Regex Pan116Path = Route(@"/f/[a-z0-9]{6,}");
    private static readonly Regex Pan116State = new(
        """\bdata-page\s*=\s*(?:"(?<double>[^"]+)"|'(?<single>[^']+)')""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Pan116LegacyFileName = new(
        """\bdata-(?:file-name|filename)\s*=\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex VrScene = Route(@"/(?:members/)?[\w-]+/[a-z0-9_-]+-(?<value>[0-9]{1,18})");

    private static bool IsPan116(Uri source) =>
        (IsPostVideoAddress(source, Pan116) || IsPostVideoAddress(source, "116pan.com")) && Pan116Path.IsMatch(source.AbsolutePath);

    private static Dictionary<string, object> ReadPan116State(string html)
    {
        var match = Pan116State.Match(html);
        var value = match.Groups["double"].Success ? match.Groups["double"].Value : match.Groups["single"].Value;
        return Map(ReadProviderJsonObject(WebUtility.HtmlDecode(value)), "props");
    }

    private async Task CheckPan116Account(SavedAccount account, CancellationToken token)
    {
        var jar = SCookies(account, Pan116Origin, Pan116);
        var (page, html) = await ReadScopedMemberPage(Pan116Origin, new Uri(Pan116Origin, "dashboard"), jar, token, siteName: Pan116);
        var user = Map(ReadPan116State(html), "user");
        if (page.AbsolutePath.TrimEnd('/') != "/dashboard" || user == null)
            throw new IOException("116Pan did not confirm the saved browser session.");
        account.EngineStatus = IsArchiveFlagSet(Get(user, "is_vip")) ? "Signed in (Premium)" : "Signed in";
    }

    private async Task<(Uri Page, string Name, long? Size, Uri Asset, bool Premium)> ReadPan116File(
        Uri source, SavedAccount account, CancellationToken token)
    {
        var address = new Uri(Pan116Origin, source.AbsolutePath.TrimStart('/'));
        var jar = account == null ? new CookieContainer() : SCookies(account, Pan116Origin, Pan116);
        var (page, html) = await ReadScopedMemberPage(Pan116Origin, address, jar, token, siteName: Pan116);
        if (html == null || !IsPan116(page) || page.AbsolutePath.TrimEnd('/') != address.AbsolutePath.TrimEnd('/')) return default;
        var state = ReadPan116State(html);
        var file = Map(state, "file");
        string name = Get(file, "file_name") ?? WebUtility.HtmlDecode(FilePageValue(Pan116LegacyFileName, html));
        if (string.IsNullOrWhiteSpace(name)) return default;
        string extension = Get(file, "file_extension")?.TrimStart('.');
        if (!string.IsNullOrEmpty(extension) && !name.EndsWith("." + extension, StringComparison.OrdinalIgnoreCase)) name += "." + extension;
        var asset = ReadMediaLink(page, Get(file, "download_url"));
        if (asset?.Scheme != "https" || IsPan116(asset)) asset = null;
        string vip = Get(Map(state, "user"), "is_vip");
        bool premium = account != null && (vip == null ? account.EngineStatus == "Signed in (Premium)" : IsArchiveFlagSet(vip));
        return (page, FileNames.Safe(name), Number(file, "file_size"), asset, premium);
    }

    private static SavedHttpPolicy Pan116DownloadPolicy(bool premium) =>
        new(premium, premium, 0, ProbeRanges: premium, MaximumChunks: premium ? 0 : 1);

    private async Task<Package> DiscoverPan116(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPan116(source) || account != null && account is not { Enabled: true, Provider: Pan116 }) return null;
        var (page, name, size, _, premium) = await ReadPan116File(source, account, token);
        if (page == null) return null;
        var package = new Package { Source = source, Name = name, Destination = destination, Account = account };
        AddEGalleryFile(package, page, name, size);
        var file = package.Files.Last();
        file.FFilePage = new PublishedFilePage(Pan116, page, account?.Name, null);
        BindFileToAccount(file, account);
        file.HttpPolicy = Pan116DownloadPolicy(premium);
        return package;
    }

    private async Task<HttpResponseMessage> OpenPan116(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowBrowser = true)
    {
        if (file.FileAccount?.Matches(account) == false ||
            file.RequiresAccount && (account is not { Enabled: true, Provider: Pan116 } ||
            !string.Equals(file.FFilePage?.AccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved 116Pan account for this file.");
        var (page, name, size, asset, premium) = await ReadPan116File(file.Url, file.RequiresAccount ? account : null, token);
        if (page == null || name != file.Name || size.HasValue && file.Size.HasValue && size != file.Size)
            throw new IOException("116Pan did not return the selected file.");
        if (asset == null && allowBrowser && RequestBrowserLink != null)
        {
            var (result, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(result) && result.Scheme == "https" && !IsPan116(result)) asset = result;
        }
        if (asset == null) throw new IOException("Complete the download on the 116Pan website.");
        file.HttpPolicy = Pan116DownloadPolicy(premium);
        var response = await OpenKFileDelivery(file, asset, premium ? range : null, token, page);
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentDisposition is { } && HasAnonymousAttachment(response))
        {
            var (_, actualName, _) = AnonymousAttachment(response);
            if (!string.Equals(actualName, file.Name, StringComparison.OrdinalIgnoreCase))
            {
                using (response) throw new IOException("116Pan returned a different file.");
            }
        }
        return RequireSavedDeliverySize(response, file, "116Pan");
    }

    private static bool IsEighteenVrScene(Uri address) => IsPostVideoAddress(address, EighteenVr) && VrScene.IsMatch(address.AbsolutePath);

    private async Task<(Uri Asset, string Name, long? Size)> ReadEighteenVr(Uri source, SavedAccount account, CancellationToken token,
        string expectedName = null, long? expectedSize = null, Uri expectedAsset = null, string expectedRendition = null)
    {
        string id = FilePageValue(VrScene, source.AbsolutePath);
        var (_, auth) = await AuthenticateHereSphere(account, token);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("https://18vr.com/heresphere/video/" + id));
        request.Content = new StringContent("");
        request.Headers.Add("auth-token", auth);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException("18VR did not return the selected video.");
        var scene = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (scene == null) return default;
        var formats = from media in AlfafileRows(scene, "media")
                      from quality in AlfafileRows(media, "sources")
                      let asset = ReadMediaLink(source, Get(quality, "url"))
                      let size = Number(quality, "size")
                      let resolution = Number(quality, "resolution")
                      where IsPublishedFileDelivery(asset) && asset.Scheme == "https" &&
                          FileNames.Extension(asset.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm"
                      orderby resolution descending, size descending
                      select (Asset: asset, Name: FileNames.Safe((Get(scene, "title") ?? id) + " - " +
                          (Get(media, "name") ?? "VR") + FileNames.Extension(asset.AbsolutePath)), Size: size);
        var matches = formats.Where(item =>
            (expectedName == null || string.Equals(item.Name, expectedName, StringComparison.OrdinalIgnoreCase)) &&
            (!expectedSize.HasValue || item.Size == expectedSize || !item.Size.HasValue) &&
            (expectedRendition == null || PublishedMediaIdentity(item.Asset) == expectedRendition) &&
            (expectedAsset == null || item.Asset.Host == expectedAsset.Host && item.Asset.AbsolutePath == expectedAsset.AbsolutePath));
        if (expectedName == null || expectedSize == null && expectedAsset == null && expectedRendition == null)
            return matches.FirstOrDefault();
        var exact = matches.GroupBy(item => (item.Asset.Host, item.Asset.AbsolutePath)).Select(group => group.First()).ToArray();
        if (expectedSize != null && exact.Any(item => item.Size == expectedSize))
            exact = exact.Where(item => item.Size == expectedSize).ToArray();
        return exact.Length == 1 ? exact[0] : default;
    }

    private static Uri EighteenVrRendition(Uri page, Uri asset) =>
        new UriBuilder(JPublicAddress(page)) { Fragment = "vr-" + PublishedMediaIdentity(asset) }.Uri;

    private static readonly Regex EighteenVrTrailerLink = new(
        """["'](?:trailerUrl|trailer_url|previewVideoUrl)["']\s*:\s*["'](?<value>[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<(Uri Page, Uri Asset, string Title)> ReadEighteenVrTrailer(Uri source, CancellationToken token)
    {
        if (!IsEighteenVrScene(source) || source.AbsolutePath.StartsWith("/members/", StringComparison.OrdinalIgnoreCase)) return default;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), EighteenVr, token);
        if (html == null || !IsEighteenVrScene(page) || page.AbsolutePath.StartsWith("/members/", StringComparison.OrdinalIgnoreCase) ||
            FilePageValue(VrScene, page.AbsolutePath) != FilePageValue(VrScene, source.AbsolutePath)) return default;
        var asset = EighteenVrTrailerLink.Matches(html).Cast<Match>()
            .Select(link => ReadMediaLink(page, WebUtility.HtmlDecode(link.Groups["value"].Value.Replace(@"\/", "/"))))
            .FirstOrDefault(address => IsPublishedFileDelivery(address) && address.Scheme == "https" &&
                FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".mp4" or ".webm");
        return (page, asset, EGalleryTitle(page, html));
    }

    private async Task<Package> DiscoverEighteenVr(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsEighteenVrScene(source)) return null;
        if (account == null)
        {
            var (page, trailer, title) = await ReadEighteenVrTrailer(source, token);
            if (trailer == null) return null;
            var preview = new Package { Source = source, Name = title, Destination = destination };
            var stable = new UriBuilder(page) { Fragment = "vr-trailer-" + PublishedMediaIdentity(trailer) }.Uri;
            AddEGalleryFile(preview, stable, title + " - Trailer" + FileNames.Extension(trailer.AbsolutePath));
            preview.Files[0].FFilePage = new PublishedFilePage(EighteenVr, stable, null, null);
            return preview;
        }
        if (account is not { Enabled: true, Provider: EighteenVr }) return null;
        var (asset, name, size) = await ReadEighteenVr(source, account, token);
        if (asset == null) return null;
        var package = new Package { Source = source, Name = name, Destination = destination, Account = account };
        AddEGalleryFile(package, EighteenVrRendition(source, asset), name, size);
        var file = package.Files.Last();
        file.FFilePage = new PublishedFilePage(EighteenVr, file.Url, account.Name, null);
        BindFileToAccount(file, account);
        return package;
    }

    private async Task<HttpResponseMessage> OpenEighteenVr(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (!file.RequiresAccount && file.Url.Fragment.StartsWith("#vr-trailer-", StringComparison.Ordinal))
        {
            var (page, trailer, _) = await ReadEighteenVrTrailer(file.Url, token);
            if (trailer == null || file.Url.Fragment != "#vr-trailer-" + PublishedMediaIdentity(trailer))
                throw new IOException("18VR did not renew the selected public trailer.");
            return RequireSavedDeliverySize(await OpenKFileDelivery(file, trailer, range, token, page), file, "18VR");
        }
        if (file.FileAccount?.Matches(account) == false || account is not { Enabled: true, Provider: EighteenVr } ||
            !string.Equals(file.FFilePage?.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved 18VR account for this file.");
        string rendition = file.Url.Fragment.StartsWith("#vr-", StringComparison.Ordinal) ? file.Url.Fragment.Substring(4) : null;
        var (asset, name, size) = await ReadEighteenVr(file.Url, account, token, file.Name, file.Size, expectedRendition: rendition);
        if (asset == null || name != file.Name || size.HasValue && file.Size.HasValue && size != file.Size)
            throw new IOException("18VR did not renew the selected media rendition.");
        return RequireSavedDeliverySize(await OpenKFileDelivery(file, asset, range, token, file.Url), file, "18VR");
    }

    private async Task<DownloadFile> ResolveQueuedNumberedFile(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        string provider = file.EngineHost switch
        {
            "onehundretsixteenpanxyz" => Pan116,
            "badoinkvrcom" => EighteenVr,
            _ => file.EngineHost
        };
        if (file.HasSegmentedMedia || file.FileAccount?.Matches(account) == false ||
            file.RequiresAccount && (account is not { Enabled: true } || account.Provider != provider) ||
            file.FFilePage?.AccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        bool IsPage(Uri address) => provider switch
        {
            Pan116 => IsPan116(address),
            EighteenVr => IsEighteenVrScene(address),
            TwoBay => IsTwoBay(address),
            SeventySevenFile => IsSeventySevenFile(address),
            _ => FourShareProvider(address) == provider
        };
        var page = IsPage(file.Url) ? file.Url : IsPage(source) ? source :
            (ReadQueuedStreamPages(file, source, IsPage) is { Length: 1 } originals ? originals[0] : null);
        string retainedRendition = null;
        if (provider is Pan116 or EighteenVr)
        {
            var retained = ReadQueuedStreamPages(file, source, IsPage)
                .Concat(ReadQueuedDescriptorPages(file, IsPage))
                .Concat(IsPage(file.FFilePage?.Page) ? new[] { file.FFilePage.Page } : Array.Empty<Uri>())
                .GroupBy(address => provider == Pan116 ? address.AbsolutePath.TrimEnd('/') :
                    FilePageValue(VrScene, address.AbsolutePath), StringComparer.Ordinal).Take(2).ToArray();
            if (retained.Length != 1) return null;
            page = retained[0].First();
            var selections = retained[0].Select(address => address.Fragment)
                .Where(fragment => fragment.StartsWith("#vr-", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal).Take(2).ToArray();
            if (selections.Length > 1) return null;
            retainedRendition = selections.SingleOrDefault();
        }
        if (page == null) return null;
        if (provider == EighteenVr)
        {
            var delivery = page != file.Url && IsPublishedFileDelivery(file.Url) && !IsEighteenVrScene(file.Url) ? file.Url : null;
            if (!file.RequiresAccount && account == null)
            {
                string expected = retainedRendition ?? (delivery == null ? null : "#vr-trailer-" + PublishedMediaIdentity(delivery));
                if (expected?.StartsWith("#vr-trailer-", StringComparison.Ordinal) != true) return null;
                var preview = (await DiscoverEighteenVr(page, destination, null, token))?.Files.SingleOrDefault();
                if (preview == null || preview.Url.Fragment != expected ||
                    !string.Equals(preview.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
                preview.RelativeFolder = file.RelativeFolder;
                preview.Size = file.HasEstimatedSize ? null : file.Size;
                preview.Checksum = ReadQueuedChecksum(file);
                return preview;
            }
            if (account is not { Enabled: true, Provider: EighteenVr }) return null;
            string rendition = retainedRendition?.Substring(4);
            var (asset, name, size) = await ReadEighteenVr(page, account, token, file.Name,
                file.HasEstimatedSize ? null : file.Size, delivery, rendition);
            if (asset == null) return null;
            var result = new Package { Source = page, Destination = destination, Account = account };
            AddEGalleryFile(result, EighteenVrRendition(page, asset), name, size);
            var variant = result.Files[0];
            variant.FFilePage = new PublishedFilePage(EighteenVr, variant.Url, account.Name, null);
            BindFileToAccount(variant, account);
            variant.RelativeFolder = file.RelativeFolder;
            if (size.HasValue) return RestoreIdentifiedQueuedFile(file, variant, ReadQueuedChecksum(file));
            return await ProbeQueuedFile(file, variant, (item, range, cancel) => OpenEighteenVr(item, account, range, cancel), token, delivery);
        }
        var package = provider switch
        {
            Pan116 => await DiscoverPan116(page, destination, account, token),
            TwoBay => await DiscoverLegacyFilePage(page, destination, token, account),
            SeventySevenFile => await DiscoverSeventySevenFile(page, destination, account, token),
            _ => await DiscoverFourShareFile(page, destination, account, token)
        };
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
        candidate.RelativeFolder = file.RelativeFolder;
        if (page == file.Url && (candidate.Size.HasValue || file.Size is not > 0 && ReadQueuedChecksum(file) == null))
            return RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file));
        return await ProbeQueuedFile(file, candidate, (item, range, cancel) => provider switch
        {
            Pan116 => OpenPan116(item, account, range, cancel, allowBrowser: false),
            TwoBay => OpenFFilePage(item, account, range, cancel, allowBrowser: false),
            SeventySevenFile => OpenSeventySevenFile(item, account, range, cancel, allowBrowser: false),
            _ => OpenFourShareFile(item, account, range, cancel, allowBrowser: false)
        }, token, page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
    }
}
