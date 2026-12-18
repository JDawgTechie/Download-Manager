using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex MicrosoftDetails = new(@"\A/(?:[a-z]{2}-[a-z]{2}/)?download/(?:details|confirmation)\.aspx\z", RegexOptions.IgnoreCase);
    private static readonly Regex MicrosoftCatalogState = new("""\bwindow\.__DLCDetails__\s*=\s*(?<json>\{.*?\})\s*;?\s*</script\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(2));
    private static readonly Regex MicrosoftTitle = new("""<h2\b[^>]*\bclass\s*=\s*["']title["'][^>]*>(?<value>[^<]+)""",
        RegexOptions.IgnoreCase);
    private static readonly Regex MicrosoftFileName = new("""\bclass\s*=\s*["']file-name-view1["'][^>]*>(?<value>[^<]+)""",
        RegexOptions.IgnoreCase);
    private static readonly Regex MicrosoftFileSize = new("""\bclass\s*=\s*["']file-size(?:-view1)?["'][^>]*>(?<value>[^<]+)""",
        RegexOptions.IgnoreCase);

    private static bool IsMicrosoftDownload(Uri source) => IsWebDestination(source) && source.IsDefaultPort &&
        (source.Host == "download.microsoft.com" && source.AbsolutePath.StartsWith("/download/", StringComparison.OrdinalIgnoreCase) ||
         source.Host is "download.windowsupdate.com" or "catalog.s.download.windowsupdate.com" && source.AbsolutePath.Length > 1);

    private async Task<DownloadFile> ResolveQueuedMicrosoftDownload(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool IsCatalog(Uri url) => IsPostVideoAddress(url, "microsoft.com") && MicrosoftDetails.IsMatch(url.AbsolutePath);
        bool IsShortLink(Uri url) => IsPostVideoAddress(url, "microsoft.com") && url.Host == "go.microsoft.com" && GetShortLinkRule(url) != null;
        var page = IsCatalog(saved.Url) || IsShortLink(saved.Url) ? saved.Url :
            IsCatalog(source) || IsShortLink(source) ? source : null;
        var direct = IsMicrosoftDownload(saved.Url) ? JPublicAddress(saved.Url) : null;
        if (page != null && IsShortLink(page))
        {
            page = await ResolveShortLinks(page, token);
            if (!IsCatalog(page) && !IsMicrosoftDownload(page)) return null;
        }
        page ??= direct;
        if (page == null) return null;
        var package = await DiscoverMicrosoftDownload(page, destination, token);
        var matches = package?.Files.Where(file => (direct == null || file.Url == direct) &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        return await RestorePublicListedFile(saved, matches[0], page, IsMicrosoftDownload, token);
    }

    private async Task<Package> DiscoverMicrosoftDownload(Uri source, string destination, CancellationToken token)
    {
        if (IsMicrosoftDownload(source))
        {
            var start = JPublicAddress(source);
            void Validate(HttpRequestMessage _, Uri target)
            {
                if (!IsMicrosoftDownload(target)) throw new InvalidDataException("The link redirected outside the Microsoft Download Center.");
            }

            using var head = await GetFollowing(start, token, Validate, HttpMethod.Head);
            using var fallback = head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented
                ? await GetFollowing(start, token, Validate) : null;
            var response = fallback ?? head;
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType is null or "text/html" or "application/xhtml+xml")
                return null;
            var (_, name, size) = AnonymousAttachment(response);
            var file = new Package { Source = source, Name = FileNames.Safe(name), Destination = destination };
            AddEGalleryFile(file, start, name, size);
            return file;
        }

        if (!IsPostVideoAddress(source, "microsoft.com") || !MicrosoftDetails.IsMatch(source.AbsolutePath)) return null;
        string id = HttpUtility.ParseQueryString(source.Query)["id"];
        if (!LNumericId.IsMatch(id ?? "")) return null;
        var origin = new Uri("https://www.microsoft.com/en-us/download/");
        var (page, html) = await ReadPublicVideoPost(new Uri(origin, "details.aspx?id=" + id), "microsoft.com", token);
        if (html == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        string json = MicrosoftCatalogState.Match(html).Groups["json"].Value;
        if (json.Length > 0)
        {
            var view = Map(Parse(json), "dlcDetailsView");
            string title = Get(view, "downloadTitle");
            if (!string.IsNullOrWhiteSpace(title)) package.Name = FileNames.Safe(WebUtility.HtmlDecode(title));
            foreach (var entry in ArdObjects(view, "downloadFile"))
                AddMicrosoftFile(page, Get(entry, "url"), Get(entry, "name"), Number(entry, "size"));
            if (package.Files.Count > 0) return package;
        }

        (page, html) = await ReadPublicVideoPost(new Uri(origin, "confirmation.aspx?id=" + id), "microsoft.com", token);
        if (html == null) return null;
        string confirmationName = FilePageValue(MicrosoftTitle, html);
        if (confirmationName.Length > 0) package.Name = FileNames.Safe(confirmationName);
        foreach (Match row in MegaDpRows.Matches(html))
        {
            string markup = row.Groups["row"].Value;
            foreach (Match link in LCatalogLink.Matches(markup))
                AddMicrosoftFile(page, link.Groups["url"].Value, FilePageValue(MicrosoftFileName, markup),
                    ParseDataHuSize(FilePageValue(MicrosoftFileSize, markup)));
        }
        if (package.Files.Count == 0)
            foreach (Match link in LCatalogLink.Matches(html))
                AddMicrosoftFile(page, link.Groups["url"].Value, null, ParseDataHuSize(FilePageValue(MicrosoftFileSize, html)));
        return package.Files.Count > 0 ? package : null;

        void AddMicrosoftFile(Uri referringPage, string raw, string name, long? size)
        {
            if (!Uri.TryCreate(referringPage, WebUtility.HtmlDecode(raw), out var address) || !IsMicrosoftDownload(address)) return;
            address = JPublicAddress(address);
            if (package.Files.Any(file => file.Url == address)) return;
            AddEGalleryFile(package, address, string.IsNullOrWhiteSpace(name) ? null : name, size);
        }
    }
}
