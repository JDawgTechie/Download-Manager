using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string NaughtyAmerica = "naughtyamerica.com";
    private const string NaughtyMachinima = "naughtymachinima.com";
    private static readonly Uri NaughtyAmericaMembers = new("https://members.naughtyamerica.com/");
    private static readonly Uri NaughtyAmericaPublic = new("https://www.naughtyamerica.com/");
    private static readonly Uri NaughtyMachinimaOrigin = new("https://naughtymachinima.com/");
    private static readonly Regex NaughtyAmericaScene = new(@"\A/scene/(?<slug>[a-z0-9-]+-[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NaughtyAmericaScripts = new(
        """(?:playVideoStream\([^)]*?["']|(?:\bvideo_file\s*=|\bfile\s*:)\s*["'])(?<value>https?://[^"'<>]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex NaughtyAmericaPhotos = new(
        """["'](?<value>(?:https:)?//content\.naughtycdn\.com/photosets/[^"'<>]+/large_)1\.jpg["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex NaughtyAmericaGalleryCount = new(@"\bvar\s+galleryCount\s*=\s*(?<value>[0-9]+)", RegexOptions.IgnoreCase);
    private static readonly Regex NaughtyAmericaQuality = new(@"_(?<height>[0-9]{3,4})p?(?:_[a-z0-9]+)?\.[a-z0-9]+\z", RegexOptions.IgnoreCase);
    private static readonly Regex NaughtyMachinimaPath = new(@"\A/video/[0-9]+(?:/(?<slug>[\w-]+))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NaughtyMachinimaSources = new(
        """\bsrc\s*=\s*["'](?<value>[^"'<>]*/media/videos/[^"'<>]+\.mp4(?:\?[^"'<>]*)?)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsNaughtyAmerica(Uri address) => IsPostVideoAddress(address, NaughtyAmerica) &&
        NaughtyAmericaScene.IsMatch(address.AbsolutePath);
    private static bool IsNaughtyMachinima(Uri address) => IsPostVideoAddress(address, NaughtyMachinima) &&
        NaughtyMachinimaPath.IsMatch(address.AbsolutePath);

    private async Task<CookieContainer> OpenNaughtyVideoAccount(SavedAccount account, string provider, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account == null) return jar;
        if (account.Provider != provider) throw new IOException($"Select a saved {provider} account.");
        var origin = provider == NaughtyAmerica ? NaughtyAmericaMembers : NaughtyMachinimaOrigin;
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, origin, secret, provider);
        else
        {
            var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, "login"), jar, token, siteName: provider);
            var (address, fields) = ReadRegionalForm(origin, page, html ?? "", (_, form) =>
                HasPublishedFormField(form, "username") && HasPublishedFormField(form, "password"));
            if (address == null) throw new IOException($"Sign in to {provider} in your browser and enter the saved session cookies.");
            fields["username"] = account.Name;
            fields["password"] = secret;
            if (provider == NaughtyMachinima) fields["login_remember"] = "on";
            await ReadScopedMemberPage(origin, address, jar, token, fields, provider);
        }
        var (_, home) = await ReadScopedMemberPage(origin, origin, jar, token, siteName: provider);
        if (home == null || !MemberLogoutLink.IsMatch(home))
            throw new IOException($"{provider} did not accept the saved account.");
        return jar;
    }

    private static int NaughtyVideoHeight(Uri media)
    {
        if (int.TryParse(NaughtyAmericaQuality.Match(media.AbsolutePath).Groups["height"].Value, out int height)) return height;
        if (media.AbsolutePath.IndexOf("/hd/", StringComparison.OrdinalIgnoreCase) >= 0) return 720;
        return media.AbsolutePath.IndexOf("/iphone/", StringComparison.OrdinalIgnoreCase) >= 0 ? 360 : 0;
    }

    private static string NaughtyAmericaAssetKey(Uri media) => Uri.UnescapeDataString(media.Segments.Last());

    private async Task<(Uri Page, string Title, Uri[] Files)> ReadNaughtyAmerica(Uri source, CookieContainer jar, bool member,
        CancellationToken token)
    {
        var origin = member ? NaughtyAmericaMembers : NaughtyAmericaPublic;
        var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, source.AbsolutePath), jar, token, siteName: NaughtyAmerica);
        if (html == null) return default;
        var media = NaughtyAmericaScripts.Matches(html).Cast<Match>()
            .Select(match => ReadMediaLink(page, match.Groups["value"].Value)).Where(address => address != null)
            .Concat(HPublishedVideo(page, html)).Distinct();
        var files = media.Where(asset => !member || asset.AbsolutePath.IndexOf("/trailers/", StringComparison.OrdinalIgnoreCase) < 0)
            .OrderByDescending(NaughtyVideoHeight).ToList();
        if (member)
        {
            foreach (Match link in MirrorAnchors.Matches(html))
            {
                string attributes = link.Groups["attrs"].Value;
                if (!ReadHtmlAttribute(attributes, "class").Split(' ').Contains("download-zip")) continue;
                var zip = ReadMediaLink(page, ReadHtmlAttribute(attributes, "href"));
                if (zip != null) files.Add(zip);
            }
            string prefix = FilePageValue(NaughtyAmericaPhotos, html);
            if (prefix.Length > 0 && int.TryParse(FilePageValue(NaughtyAmericaGalleryCount, html), out int count) && count is > 0 and <= 10000)
                for (int number = 1; number <= count; number++)
                    if (ReadMediaLink(page, prefix + number + ".jpg") is { } photo) files.Add(photo);
        }
        string title = EGalleryTitle(page, html);
        return (page, title, files.GroupBy(NaughtyAmericaAssetKey, StringComparer.Ordinal).Select(group => group.First()).ToArray());
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadNaughtyMachinima(Uri source, CookieContainer jar, CancellationToken token)
    {
        var (page, html) = await ReadScopedMemberPage(NaughtyMachinimaOrigin, new Uri(NaughtyMachinimaOrigin, source.PathAndQuery), jar,
            token, siteName: NaughtyMachinima);
        if (html == null) return default;
        string slug = NaughtyMachinimaPath.Match(page.AbsolutePath).Groups["slug"].Value;
        string title = slug.Length > 0 ? FileNames.Safe(slug.Replace('-', ' ')) : EGalleryTitle(page, html);
        var media = NaughtyMachinimaSources.Matches(html).Cast<Match>()
            .Select(match => ReadMediaLink(page, match.Groups["value"].Value)).Where(address => address != null)
            .Concat(HPublishedVideo(page, html)).OrderByDescending(NaughtyVideoHeight).FirstOrDefault();
        return (page, media, title);
    }

    private async Task<Package> DiscoverNaughtyVideo(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        bool america = IsNaughtyAmerica(source);
        string provider = america ? NaughtyAmerica : IsNaughtyMachinima(source) ? NaughtyMachinima : null;
        if (provider == null || account != null && account.Provider != provider) return null;
        var jar = await OpenNaughtyVideoAccount(account, provider, token);
        if (!america)
        {
            var (page, media, title) = await ReadNaughtyMachinima(source, jar, token);
            if (media == null) return null;
            var result = new Package { Source = source, Name = title, Destination = destination, Account = account };
            AddEGalleryFile(result, page, title + ".mp4");
            BindFileToAccount(result.Files[0], account);
            return result;
        }

        var (scene, name, assets) = await ReadNaughtyAmerica(source, jar, account != null, token);
        if (scene == null || assets.Length == 0) return null;
        var package = new Package { Source = source, Name = name, Destination = destination, Account = account };
        if (account == null)
        {
            Uri trailer = assets[0];
            if (FileNames.Extension(trailer.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
                return await DiscoverHlsPackage(scene, trailer, name, destination, token, scene);
            AddEGalleryFile(package, scene, name + ".mp4");
        }
        else
        {
            foreach (var asset in assets)
            {
                string key = NaughtyAmericaAssetKey(asset);
                string extension = FileNames.Extension(key).ToLowerInvariant();
                if (extension is not (".jpg" or ".jpeg" or ".webp" or ".zip" or ".mp4" or ".wmv")) continue;
                AddEGalleryFile(package, scene, key);
                package.Files.Last().NaughtyAmericaAsset = key;
                BindFileToAccount(package.Files.Last(), account);
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<DownloadFile> ResolveQueuedNaughtyVideo(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        string provider = saved.EngineHost;
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != provider) return null;
        Func<Uri, bool> isPage = provider == NaughtyAmerica ? IsNaughtyAmerica : IsNaughtyMachinima;
        var page = isPage(saved.Url) ? saved.Url : isPage(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverNaughtyVideo(page, destination, account, token);
        if (package == null) return null;
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        var matches = package.Files.Where(file => (saved.NaughtyAmericaAsset == null || saved.NaughtyAmericaAsset == file.NaughtyAmericaAsset) &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1) return null;
        return await ProbeQueuedFile(saved, matches[0],
            (file, range, cancellation) => OpenNaughtyVideo(file, account, range, cancellation), token,
            !isPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenNaughtyVideo(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        bool america = IsNaughtyAmerica(file.Url);
        string provider = america ? NaughtyAmerica : NaughtyMachinima;
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account?.Provider != provider)
            throw new IOException($"Select the saved {provider} account.");
        var jar = await OpenNaughtyVideoAccount(file.RequiresAccount ? account : null, provider, token);
        Uri media;
        Uri page;
        if (america)
        {
            var (scene, _, assets) = await ReadNaughtyAmerica(file.Url, jar, file.RequiresAccount, token);
            page = scene;
            media = file.NaughtyAmericaAsset == null ? assets?.FirstOrDefault() :
                assets?.FirstOrDefault(asset => NaughtyAmericaAssetKey(asset) == file.NaughtyAmericaAsset);
        }
        else (page, media, _) = await ReadNaughtyMachinima(file.Url, jar, token);
        if (media == null) throw new IOException($"{provider} did not renew the selected media.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
