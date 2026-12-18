using System.IO;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string NewLunarRepublic = "newlunarrepublic.fr";
    private const string Nfomation = "nfomation.net";
    private static readonly Regex LunarPage = new(@"\A/(?:episodes|films)/[^/].*\z", RegexOptions.IgnoreCase);
    private static readonly Regex LunarAssets = new(
        """["'](?<value>[^"'<>]+\.(?:webm|mkv|srt|vtt)(?:\?[^"'<>]*)?)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex NfomationPage = new(@"\A/info/(?<id>[0-9]+)\.[^/]+\.nfo/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NfomationFile = new(@"\A/download/(?<id>[0-9]+)/[^/]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NfilePage = new(@"\A/[a-z0-9]+(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex SceneReleasePage = new(@"\A/view/[0-9]+/?\z", RegexOptions.IgnoreCase);

    private static bool IsNfomation(Uri address) => IsPostVideoAddress(address, Nfomation) && NfomationPage.IsMatch(address.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedLunarMedia(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || !IsPostVideoAddress(source, NewLunarRepublic) || !LunarPage.IsMatch(source.AbsolutePath))
            return null;
        var package = await DiscoverNewLunarRepublic(source, destination, token);
        var file = package?.Files.SingleOrDefault(candidate => candidate.Url == saved.Url);
        return await RestorePublicListedFile(saved, file, source, address => address == saved.Url, token);
    }

    private async Task<DownloadFile> ResolveQueuedNfomation(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        var page = IsNfomation(saved.Url) ? saved.Url : IsNfomation(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverNfomation(page, destination, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), OpenNfomation, token,
            !IsNfomation(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<Package> DiscoverNewLunarRepublic(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, NewLunarRepublic) || !LunarPage.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), NewLunarRepublic, token);
        if (html == null) return null;
        var package = new Package { Source = source, Name = EGalleryTitle(page, html), Destination = destination };
        var assets = LunarAssets.Matches(html).Cast<Match>()
            .Select(match => ReadMediaLink(page, match.Groups["value"].Value)).Where(address => address != null).Distinct();
        foreach (var asset in assets)
        {
            string extension = FileNames.Extension(asset.AbsolutePath).ToLowerInvariant();
            if (extension is ".srt" or ".vtt" && !(IsPostVideoAddress(asset, NewLunarRepublic) &&
                asset.AbsolutePath.StartsWith("/files/", StringComparison.Ordinal))) continue;
            AddEGalleryFile(package, asset);
            package.Files.Last().SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<(Uri Page, Uri File)> ReadNfomation(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Nfomation, token);
        if (html == null || html.IndexOf("This NFO File was not found", StringComparison.OrdinalIgnoreCase) >= 0) return default;
        string id = NfomationPage.Match(source.AbsolutePath).Groups["id"].Value;
        var file = MirrorAnchors.Matches(html).Cast<Match>()
            .Select(link => ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attrs"].Value, "href")))
            .FirstOrDefault(address => IsPostVideoAddress(address, Nfomation) &&
                NfomationFile.Match(address.AbsolutePath).Groups["id"].Value == id);
        return (page, file);
    }

    private async Task<Package> DiscoverNfomation(Uri source, string destination, CancellationToken token)
    {
        if (!IsNfomation(source)) return null;
        var (page, file) = await ReadNfomation(source, token);
        if (file == null) return null;
        string title = Uri.UnescapeDataString(source.Segments.Last().Trim('/'));
        title = title.Substring(title.IndexOf('.') + 1);
        var package = new Package { Source = source, Destination = destination, Name = title };
        AddEGalleryFile(package, page, title);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        return package;
    }

    private async Task<System.Net.Http.HttpResponseMessage> OpenNfomation(DownloadFile file,
        Action<System.Net.Http.HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media) = await ReadNfomation(file.Url, token);
        if (media == null) throw new IOException("NFOmation did not publish the requested file.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private async Task<IReadOnlyList<Package>> DiscoverNFile(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "nfile.cc") || !NfilePage.IsMatch(source.AbsolutePath)) return null;
        var (_, redirect, _) = await ReadPublishedRelay(source, "nfile.cc", token);
        return redirect == null ? null : await DiscoverBundleTargets(new[] { redirect }, destination, token);
    }

    private static bool IsSceneRelease(Uri source) => (IsPostVideoAddress(source, "nfo.scene-rls.com") ||
        IsPostVideoAddress(source, "nfo.scene-rls.net")) && SceneReleasePage.IsMatch(source.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverSceneRelease(Uri source, string destination, CancellationToken token)
    {
        if (!IsSceneRelease(source)) return null;
        var origin = new Uri("https://" + source.Host + "/");
        var jar = new System.Net.CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, JPublicAddress(source), jar, token, siteName: "Scene Releases");
        if (html == null) return null;
        var (action, fields) = ReadRegionalForm(origin, page, html, (_, form) =>
            Regex.IsMatch(form, @"Click to Show Links|Download Links", RegexOptions.IgnoreCase));
        if (action != null)
            (page, html) = await ReadScopedMemberPage(origin, action, jar, token, fields, "Scene Releases");
        var links = MirrorAnchors.Matches(html ?? "").Cast<Match>()
            .Select(match => ReadMediaLink(page, ReadHtmlAttribute(match.Groups["attrs"].Value, "href")))
            .Where(address => address != null && address.Host != origin.Host && !IsSceneRelease(address));
        return await DiscoverBundleTargets(links, destination, token);
    }
}
