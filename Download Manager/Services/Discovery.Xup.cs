using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Xup = "xup.in";
    private static readonly Regex XupFile = Route(@"/dl,(?<value>[0-9]{1,18})(?:/[^/]+)?");
    private static readonly Regex XupFolder = Route(@"/a,(?<value>[0-9]{1,18})(?:/[^/]+){0,2}");
    private static readonly Regex XupFileName = new("""<legend\b[^>]*>\s*(?:<[^>]+>\s*)*Download:\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex XupFileSize = new("""\bFile Size:\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string XupSite(Uri address) => IsPostVideoAddress(address, Xup) ? Xup :
        IsPostVideoAddress(address, "xup.to") ? "xup.to" : null;

    private static bool IsXupFile(Uri address) => XupSite(address) != null && XupFile.IsMatch(address.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverXupFolder(Uri source, string destination, CancellationToken token)
    {
        string site = XupSite(source);
        if (site == null || !XupFolder.IsMatch(source.AbsolutePath)) return null;
        string id = FilePageValue(XupFolder, source.AbsolutePath);
        string basePath = "/a," + id;
        if (source.AbsolutePath.StartsWith(basePath + "/", StringComparison.Ordinal) && source.Segments.Length > 2)
            basePath += "/" + source.Segments[2].Trim('/');
        if (!basePath.EndsWith("/list", StringComparison.OrdinalIgnoreCase))
            basePath = basePath.EndsWith("/mini", StringComparison.OrdinalIgnoreCase) ? basePath.Substring(0, basePath.Length - 4) + "list" : basePath + "/list";
        var listing = new UriBuilder(JPublicAddress(source)) { Path = basePath, Query = "", Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(listing, site, token);
        if (html == null) return null;
        var packages = await DiscoverBundleTargets(SPageLinks(page, html).Where(IsXupFile).Distinct().Take(700), destination, token);
        return packages.Count == 0 ? null : packages;
    }

    private async Task<Package> DiscoverXupFile(Uri source, string destination, CancellationToken token)
    {
        if (!IsXupFile(source)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), XupSite(source), token);
        if (html == null || !IsXupFile(page) || ShareChallenge.IsMatch(html)) return null;
        string name = FilePageValue(XupFileName, html);
        if (name.Length == 0 && page.Segments.Length == 3) name = Uri.UnescapeDataString(page.Segments.Last().Trim('/'));
        if (name.Length == 0) return null;
        long? size = ParseDataHuSize(FilePageValue(XupFileSize, html));
        var package = new Package { Source = source, Name = FileNames.Safe(name), Destination = destination };
        AddEGalleryFile(package, page, name, size);
        var file = package.Files.Last();
        file.HasEstimatedSize = size.HasValue;
        file.HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumActiveFiles: 1, ProbeRanges: false, MaximumChunks: 1);
        file.FFilePage = new PublishedFilePage(Xup, page, null, null);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedXup(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || file.HasSegmentedMedia) return null;
        var page = IsXupFile(file.Url) ? file.Url : IsXupFile(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverXupFile(page, destination, token);
        var candidate = package?.Files.SingleOrDefault();
        if (!string.Equals(candidate?.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
        string protectedPassword = file.FFilePage?.ProtectedPassword;
        if (string.IsNullOrEmpty(protectedPassword) && Get(ReadQueuedProperties(file), "pass") is { Length: > 0 } password)
            protectedPassword = SavedAccount.ProtectValue(password);
        candidate.FFilePage = candidate.FFilePage with { ProtectedPassword = protectedPassword };
        candidate.RelativeFolder = file.RelativeFolder;
        if (page == file.Url && (file.Size == null || file.HasEstimatedSize))
            return RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file));
        return await ProbeQueuedFile(file, candidate, (item, range, cancel) => OpenXupFile(item, range, cancel, allowPrompt: false), token,
            page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
    }

    private async Task<HttpResponseMessage> OpenXupFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowPrompt = true)
    {
        var jar = new CookieContainer();
        var origin = new Uri(file.Url.GetLeftPart(UriPartial.Authority));
        var (page, html) = await ReadScopedMemberPage(origin, file.Url, jar, token, siteName: Xup);
        string currentName = FilePageValue(XupFileName, html);
        if (currentName.Length > 0 && FileNames.Safe(currentName) != file.Name) throw new IOException("Xup did not return the matching file.");
        bool requiresBrowser = HasPublishedFormField(html, "vchep") || ShareChallenge.IsMatch(html);
        var (action, fields) = ReadRegionalForm(origin, page, html, (target, body) =>
            target.AbsolutePath == page.AbsolutePath || HasPublishedFormField(body, "vpass") || HasPublishedFormField(body, "vchep"));
        if (requiresBrowser || action == null)
        {
            if (!allowPrompt || RequestBrowserLink == null) throw new IOException("Open the Xup page to complete its download verification.");
            var (delivery, _) = await RequestBrowserLink(page, token);
            if (!IsPublishedFileDelivery(delivery) || IsXupFile(delivery)) throw new IOException("Xup did not return a download link.");
            return await OpenKFileDelivery(file, delivery, range, token, origin);
        }
        string password = null;
        if (HasPublishedFormField(html, "vpass"))
        {
            password = SavedAccount.ReadProtectedValue(file.FFilePage?.ProtectedPassword);
            if (password.Length == 0 && allowPrompt && RequestPastePassword != null) password = await RequestPastePassword(Xup, token);
            if (string.IsNullOrEmpty(password)) throw new IOException("The Xup file requires a password.");
            fields["vpass"] = password;
        }
        try
        {
            var response = await SendWDownloadForm(file, action, page, fields, jar, range, token);
            if (response.IsSuccessStatusCode && password != null && file.FFilePage != null)
                file.FFilePage = file.FFilePage with { ProtectedPassword = SavedAccount.ProtectValue(password) };
            return response;
        }
        catch (IOException) when (password != null && !token.IsCancellationRequested)
        {
            if (file.FFilePage != null) file.FFilePage = file.FFilePage with { ProtectedPassword = null };
            throw;
        }
    }
}
