using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string NovaFile = "novafile.org";
    private const string NovelCool = "novelcool.com";
    private static readonly Uri NovaOrigin = new("https://novafile.org/");
    private readonly SavedHttpSpacing novaDownloadStarts = new();
    private static readonly Regex NovaPath = new(@"\A/(?:embed-|file/)?(?<id>[a-z0-9]{8,64})(?:\.html|/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NovaFileName = new("""(?:Filename|File name)\s*:\s*(?:</[^>]+>\s*<[^>]+>\s*)?(?<value>[^<>]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex NovelSeries = new(@"\A/novel/[\w-]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex NovelChapter = new(@"\A/chapter/(?<slug>[a-z0-9-]+)/(?<chapter>[0-9]+)(?:-(?<page>[0-9]+)\.html|\.jdeatme)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NovelOption = new("""<option\b(?<attrs>[^>]*)>\s*[0-9]+\s*/\s*[0-9]+\s*</option>""", RegexOptions.IgnoreCase);
    private static readonly Regex NovelCover = new("""\bBOOK_COVER\s*=\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex NovelTitle = new("""\bBOOK_NAME\s*=\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase);

    private static string NovaId(Uri address) => IsPostVideoAddress(address, NovaFile) || IsPostVideoAddress(address, "novafile.com")
        ? NovaPath.Match(address.AbsolutePath).Groups["id"].Value : "";

    internal static bool IsNovaFileShare(Uri address) => NovaId(address).Length > 0;

    private static Match NovelSelection(Uri address) => IsPostVideoAddress(address, NovelCool) ? NovelChapter.Match(address.AbsolutePath) : null;
    private static Uri NovelPublicAddress(Uri address) => address.AbsolutePath.EndsWith(".jdeatme", StringComparison.OrdinalIgnoreCase)
        ? new UriBuilder(JPublicAddress(address)) { Path = address.AbsolutePath.Substring(0, address.AbsolutePath.Length - 8) + "/" }.Uri
        : JPublicAddress(address);

    private async Task<Dictionary<string, object>> CallNovaApi(string operation, CancellationToken token, Dictionary<string, string> fields)
    {
        var query = HttpUtility.ParseQueryString("");
        query["op"] = operation;
        foreach (var field in fields) query[field.Key] = field.Value;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(NovaOrigin, "napi?" + query));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("NovaFile is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) return null;
        string body = (await ReadText(response.Content, token)).TrimStart();
        var result = body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
        return string.IsNullOrEmpty(Get(result, "error")) ? result : null;
    }

    private async Task<(string Session, CookieContainer Cookies)> ReadNovaAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: NovaFile }) throw new IOException("Select an enabled NovaFile account.");
        string secret = account.Secret() ?? "";
        var jar = new CookieContainer();
        bool savedCookies = IsTakefileCookieHeader(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal);
        string session;
        if (savedCookies)
        {
            ImportTakefileSession(jar, NovaOrigin, secret, NovaFile);
            session = jar.GetCookies(NovaOrigin)["xfss"]?.Value;
        }
        else
        {
            if (string.IsNullOrEmpty(account.Name) || secret.Length == 0)
                throw new IOException("Enter a NovaFile login or saved browser session.");
            var login = await CallNovaApi("login", token, new() { ["login"] = account.Name, ["pass"] = secret });
            session = Get(login, "session");
            if (session is { Length: > 0 and <= 512 } && session.All(character => char.IsLetterOrDigit(character) || character is '-' or '_'))
                jar.Add(NovaOrigin, new Cookie("xfss", session));
        }
        if (string.IsNullOrEmpty(session)) throw new IOException("NovaFile did not accept the saved sign-in.");
        var profile = await CallNovaApi("my_account", token, new() { ["session"] = session });
        if (profile == null) throw new IOException("NovaFile did not accept the account session.");
        bool premium = DateTime.TryParseExact(Get(profile, "usr_premium_expire"), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var expiration) &&
            expiration > (DateTime.TryParseExact(Get(profile, "server_time"), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var serverNow) ? serverNow : DateTime.UtcNow);
        account.EngineStatus = premium ? "Premium account" : "Free account";
        account.EngineTraffic = Number(profile, "traffic_left");
        return (session, jar);
    }

    private async Task<Package> DiscoverNovaFile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string id = NovaId(source);
        if (id.Length == 0 || account != null && account.Provider != NovaFile) return null;
        var page = new Uri(NovaOrigin, id);
        var (resolved, html) = await ReadPublicVideoPost(page, NovaFile, token);
        if (html == null || !string.Equals(NovaId(resolved), id, StringComparison.OrdinalIgnoreCase)) return null;
        string name = FilePageValue(NovaFileName, html);
        if (name.Length == 0 && source.Segments.Length > 2) name = Uri.UnescapeDataString(source.Segments.Last().Trim('/'));
        if (name.Length == 0) name = EGalleryTitle(page, html);
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(name), Account = account };
        AddEGalleryFile(package, page, package.Name);
        BindFileToAccount(package.Files[0], account);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(account?.EngineStatus == "Premium account", false, 0,
            MaximumActiveFiles: account == null ? 1 : 0, MaximumChunks: 1);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedNovaFile(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != NovaFile ||
            saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = IsNovaFileShare(saved.Url) ? saved.Url : IsNovaFileShare(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverNovaFile(page, destination, account, token);
        var result = await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), (file, range, cancellation) =>
            OpenNovaFile(file, account, range, cancellation, allowInteractive: false), token,
            !IsNovaFileShare(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
        if (result != null && account?.EngineStatus == "Premium account")
            result.HttpPolicy = result.HttpPolicy with { Resume = true };
        return result;
    }

    private Task<HttpResponseMessage> OpenNovaFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowInteractive = true)
    {
        novaDownloadStarts.IncreaseInterval(10000);
        return novaDownloadStarts.Send(() => RequestNovaFile(file, account, range, token, allowInteractive), token);
    }

    private async Task<HttpResponseMessage> RequestNovaFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowInteractive = true)
    {
        account = SelectBoundProviderAccount(file, account, NovaFile);
        string id = NovaId(file.Url);
        var page = new Uri(NovaOrigin, id);
        var jar = new CookieContainer();
        Uri delivery = null;
        if (account?.Provider == NovaFile)
        {
            var session = await ReadNovaAccount(account, token);
            jar = session.Cookies;
            if (account.EngineStatus == "Premium account")
            {
                var fields = new Dictionary<string, string> { ["session"] = session.Session, ["file_code"] = id };
                var first = await CallNovaApi("download1", token, fields);
                string download = Get(first, "download_id");
                if (download is { Length: > 0 })
                {
                    long countdown = Number(first, "countdown") ?? 0;
                    if (countdown > 0 && !allowInteractive)
                        throw new IOException("NovaFile requires its download countdown.");
                    if (countdown > 600) throw new IOException("NovaFile requires a longer wait before this download can start.");
                    if (countdown > 0) await Task.Delay(TimeSpan.FromSeconds(countdown), token);
                    fields["download_id"] = download;
                    var second = await CallNovaApi("download2", token, fields);
                    delivery = ReadMediaLink(NovaOrigin, Get(second, "direct_link"));
                }
            }
        }
        if (delivery == null)
        {
            (delivery, _, _) = await ReadAnonymousShare(page, NovaFile, jar, token);
            if (delivery == null && allowInteractive) (delivery, _, _) = await FollowPublishedShareForms(page, NovaFile, jar, token);
            if (delivery == null && allowInteractive && RequestBrowserLink != null)
            {
                var (selected, _) = await RequestBrowserLink(page, token);
                if (IsAnonymousDelivery(selected, NovaFile) && selected != page) delivery = selected;
            }
        }
        if (delivery == null) throw new IOException("Complete the NovaFile download step in your browser.");
        if (IsAnonymousDelivery(delivery, NovaFile))
        {
            var response = await OpenAnonymousShareResponse(delivery, NovaFile, jar, HttpMethod.Get, range, token);
            if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
            {
                using (response) throw new IOException("NovaFile returned a page instead of the file.");
            }
            return response;
        }
        return await OpenKFileDelivery(file, delivery, range, token, page);
    }

    private static bool IsNovelImage(Uri address) => IsPublishedFileDelivery(address) &&
        FileNames.Category(address.AbsolutePath) == FileCategory.Images;

    private static Uri NovelImage(Uri page, string html)
    {
        foreach (Match img in NhentaiImageTag.Matches(html))
        {
            string attributes = img.Groups["attrs"].Value;
            if (ReadHtmlAttribute(attributes, "id") != "manga_picid_1") continue;
            var media = ReadMediaLink(page, ReadHtmlAttribute(attributes, "data-src"));
            if (!IsNovelImage(media)) media = ReadMediaLink(page, ReadHtmlAttribute(attributes, "src"));
            if (IsNovelImage(media)) return media;
        }
        return null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverNovelCool(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, NovelCool)) return null;
        bool series = NovelSeries.IsMatch(source.AbsolutePath);
        var selection = NovelSelection(source);
        if (!series && selection?.Success != true) return null;
        var (page, html) = await ReadPublicVideoPost(NovelPublicAddress(source), NovelCool, token);
        if (html == null) return null;
        string title = FilePageValue(NovelTitle, html);
        if (title.Length == 0) title = EGalleryTitle(page, html);
        if (!series)
        {
            var chapter = BuildNovelChapter(page, html, title, destination);
            return chapter == null ? null : new[] { chapter };
        }
        var packages = new List<Package>();
        var cover = ReadMediaLink(page, FilePageValue(NovelCover, html));
        if (IsNovelImage(cover))
        {
            var book = new Package { Source = page, Destination = destination, Name = FileNames.Safe(title) };
            AddEGalleryFile(book, cover, book.Name + FileNames.Extension(cover.AbsolutePath));
            book.Files[0].SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
            packages.Add(book);
        }
        var chapters = MirrorAnchors.Matches(html).Cast<Match>()
            .Select(link => ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attrs"].Value, "href")))
            .Where(link => NovelSelection(link) is { Success: true } match && match.Groups["page"].Length == 0).Distinct();
        foreach (var chapterUrl in chapters)
        {
            var (chapterPage, chapterHtml) = await ReadPublicVideoPost(chapterUrl, NovelCool, token);
            if (chapterHtml != null && BuildNovelChapter(chapterPage, chapterHtml, title, destination) is { } chapter)
                packages.Add(chapter);
        }
        return packages.Count == 0 ? null : packages;
    }

    private static Package BuildNovelChapter(Uri page, string html, string title, string destination)
    {
        var selection = NovelSelection(page);
        if (selection?.Success != true) return null;
        string chapter = selection.Groups["chapter"].Value;
        var package = new Package { Name = FileNames.Safe(title + " - " + chapter), Source = page, Destination = destination };
        if (selection.Groups["page"].Length > 0)
        {
            var media = NovelImage(page, html);
            if (media == null) return null;
            AddEGalleryFile(package, page, package.Name + " - " + selection.Groups["page"].Value.PadLeft(3, '0') +
                FileNames.Extension(media.AbsolutePath));
        }
        else
        {
            var images = NovelOption.Matches(html).Cast<Match>()
                .Select(link => ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attrs"].Value, "value")))
                .Where(link => NovelSelection(link) is { Success: true } selected &&
                    selected.Groups["page"].Length > 0 && selected.Groups["chapter"].Value == chapter).Distinct();
            foreach (var image in images)
                AddEGalleryFile(package, image, package.Name + " - " + NovelSelection(image).Groups["page"].Value.PadLeft(3, '0') + ".webp");
            if (package.Files.Count == 0 && html.IndexOf("chapter-start-mark", StringComparison.OrdinalIgnoreCase) >= 0)
                AddEGalleryFile(package, page, FileNames.Safe(selection.Groups["slug"].Value.Replace('-', ' ')) + ".html", Encoding.UTF8.GetByteCount(html));
        }
        foreach (var file in package.Files)
            file.HttpPolicy = new SavedHttpPolicy(FileNames.Extension(file.Name) != ".html", false, 0, MaximumChunks: 1);
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedNovelCool(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool IsSelection(Uri address) => NovelSelection(address)?.Success == true;
        bool IsSeries(Uri address) => IsPostVideoAddress(address, NovelCool) && NovelSeries.IsMatch(address.AbsolutePath);
        var page = IsSelection(saved.Url) ? saved.Url : IsSelection(source) || IsSeries(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverNovelCool(page, destination, token);
        var files = packages?.SelectMany(package => package.Files).Where(file =>
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (!IsSelection(saved.Url) || NovelPublicAddress(file.Url) == NovelPublicAddress(saved.Url))).Take(2).ToArray();
        if (files?.Length != 1) return null;
        var candidate = files[0];
        if (IsSelection(candidate.Url))
        {
            if (FileNames.Extension(candidate.Name).Equals(".html", StringComparison.OrdinalIgnoreCase))
                return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
            return await ProbeQueuedFile(saved, candidate, OpenNovelCool, token,
                !IsSelection(saved.Url) && IsNovelImage(saved.Url) ? saved.Url : null);
        }
        return candidate.Url == saved.Url
            ? await RestorePublicListedFile(saved, candidate, page, address => address == saved.Url, token) : null;
    }

    private async Task<HttpResponseMessage> OpenNovelCool(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(NovelPublicAddress(file.Url), NovelCool, token);
        if (html == null) throw new IOException("NovelCool did not publish this chapter.");
        if (FileNames.Extension(file.Name).Equals(".html", StringComparison.OrdinalIgnoreCase) &&
            html.IndexOf("chapter-start-mark", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(html)) };
            result.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html") { CharSet = "utf-8" };
            return result;
        }
        var media = NovelImage(page, html);
        if (media == null) throw new IOException("NovelCool did not publish the selected image.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
