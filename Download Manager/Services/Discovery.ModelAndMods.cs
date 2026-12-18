using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string ModelKartei = "model-kartei.de";
    private const string ModsFire = "modsfire.com";
    private static readonly Uri ModelKarteiOrigin = new("https://www.model-kartei.de/");
    private static readonly Uri ModelKarteiLogin = new("https://login.model-kartei.de/");
    private static readonly Uri ModsFireOrigin = new("https://modsfire.com/");
    private static readonly Regex ModelKarteiItem = new(
        @"\A/(?:(?:fotos|photos)/(?:foto|photo)|videos?/video)/(?<id>[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex ModelKarteiGallery = new(
        @"\A/(?:(?:fotos|photos)/(?:gallery|galerie)/[0-9]+|sedcards/[\w-]+/[0-9]+/[\w-]+(?:/tagged)?)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex ModelKarteiImage = new(
        """<img\b(?<attrs>[^>]*\bid=["']gofullscreen["'][^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ModelKarteiDate = new(
        """/(?<value>[0-9]{8})/["']>\s*<span\b[^>]*class=["']date["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ModsFireRoute = new(@"\A/(?:(?:d|download)/)?(?<id>[a-z0-9]{4,80})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex ModsFireTitle = new(
        """<title>\s*Download file (?<value>[^<]+?)\s*-\s*First Step\s*-\s*ModsFire\.com""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ModsFireNameSize = new(
        """class=["']name-file["'][^>]*>\s*(?<name>[^<]+?)\s+-\s+(?<size>[0-9]+(?:\.[0-9]+)?\s+[A-Za-z]+)\s*<""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsModelKarteiItem(Uri source) => IsPostVideoAddress(source, ModelKartei) &&
        ModelKarteiItem.IsMatch(source.AbsolutePath);

    private static Match ModsFireSelection(Uri source)
    {
        if (!IsPostVideoAddress(source, ModsFire)) return null;
        var match = ModsFireRoute.Match(source.AbsolutePath);
        return match.Success && match.Groups["id"].Value.ToLowerInvariant() is not
            ("login" or "register" or "premium" or "terms" or "privacy" or "about" or "contact" or "upload" or "download") ? match : null;
    }

    private async Task<CookieContainer> OpenModelKartei(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        jar.Add(ModelKarteiOrigin, new Cookie("mk4_language", "2", "/") { Secure = true });
        if (account == null) return jar;
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, ModelKarteiOrigin, secret, ModelKartei);
        else
        {
            var (loginPage, html) = await ReadScopedMemberPage(ModelKarteiLogin, ModelKarteiLogin, jar, token, siteName: ModelKartei);
            var (address, fields) = ReadRegionalForm(ModelKarteiLogin, loginPage, html ?? "",
                (_, form) => HasPublishedFormField(form, "lID") && HasPublishedFormField(form, "lPW"));
            if (address == null) throw new IOException("Model Kartei did not publish its sign-in form.");
            fields["lID"] = account.Name;
            fields["lPW"] = secret;
            fields["stay"] = "1";
            fields["goto"] = "1";
            using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new FormUrlEncodedContent(fields) };
            using var response = await SendForHeaders(request, token);
            if (response.Headers.TryGetValues("Set-Cookie", out var updates))
                foreach (string update in updates)
                    try { jar.SetCookies(address, update); }
                    catch (CookieException) { }
        }
        var (_, home) = await ReadScopedMemberPage(ModelKarteiOrigin, ModelKarteiOrigin, jar, token, siteName: ModelKartei);
        if (!Regex.IsMatch(home ?? "", """class=["'][^"']*\blogout\b""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            throw new IOException("Model Kartei did not accept the saved account.");
        return jar;
    }

    private static Uri ModelKarteiPage(Uri address) => new(ModelKarteiOrigin, address.AbsolutePath + address.Query);

    private async Task<(Uri Page, Uri Media, string Name)> ReadModelKarteiItem(Uri source, CookieContainer jar, CancellationToken token)
    {
        var (page, html) = await ReadScopedMemberPage(ModelKarteiOrigin, ModelKarteiPage(source), jar, token, siteName: ModelKartei);
        if (html == null) return default;
        string id = ModelKarteiItem.Match(source.AbsolutePath).Groups["id"].Value;
        bool video = source.AbsolutePath.StartsWith("/video", StringComparison.OrdinalIgnoreCase);
        string attributes = ModelKarteiImage.Match(html).Groups["attrs"].Value;
        var media = video ? HPublishedVideo(page, html).FirstOrDefault() :
            ReadMediaLink(page, ReadHtmlAttribute(attributes, "src"));
        if (media == null || media.AbsolutePath.EndsWith("/assets/images/no.jpg", StringComparison.OrdinalIgnoreCase)) return default;
        string extension = FileNames.Extension(media.AbsolutePath);
        if (extension.Length == 0) extension = video ? ".mp4" : ".jpg";
        string date = FilePageValue(ModelKarteiDate, html);
        string name = (date.Length == 8 ? date.Substring(0, 4) + "-" + date.Substring(4, 2) + "-" + date.Substring(6, 2) + "_" : "") +
            id + "_" + EGalleryTitle(page, html) + extension;
        return (page, media, FileNames.Safe(name));
    }

    private async Task<Package> DiscoverModelKartei(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, ModelKartei) || account != null && account.Provider != ModelKartei ||
            !(ModelKarteiItem.IsMatch(source.AbsolutePath) || ModelKarteiGallery.IsMatch(source.AbsolutePath))) return null;
        var jar = await OpenModelKartei(account, token);
        if (IsModelKarteiItem(source))
        {
            var (item, media, name) = await ReadModelKarteiItem(source, jar, token);
            if (media == null) return null;
            var single = new Package { Source = source, Destination = destination, Name = Path.GetFileNameWithoutExtension(name), Account = account };
            AddEGalleryFile(single, item, name);
            BindFileToAccount(single.Files[0], account);
            return single;
        }

        var pending = new Queue<Uri>();
        var visited = new HashSet<Uri>();
        var package = new Package { Source = source, Destination = destination, Name = ModelKartei, Account = account };
        pending.Enqueue(ModelKarteiPage(source));
        while (pending.Count > 0)
        {
            var address = pending.Dequeue();
            if (!visited.Add(address)) continue;
            var (page, html) = await ReadScopedMemberPage(ModelKarteiOrigin, address, jar, token, siteName: ModelKartei);
            if (html == null) continue;
            if (address == ModelKarteiPage(source)) package.Name = EGalleryTitle(page, html);
            foreach (Match link in MirrorAnchors.Matches(html))
            {
                var next = ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attrs"].Value, "href"));
                if (!IsPostVideoAddress(next, ModelKartei)) continue;
                var canonical = ModelKarteiPage(next);
                if (ModelKarteiGallery.IsMatch(canonical.AbsolutePath) &&
                    address.AbsolutePath.StartsWith("/sedcards/", StringComparison.OrdinalIgnoreCase)) pending.Enqueue(canonical);
                if (!IsModelKarteiItem(next) || package.Files.Any(file => file.Url == canonical)) continue;
                var match = ModelKarteiItem.Match(canonical.AbsolutePath);
                AddEGalleryFile(package, canonical, match.Groups["id"].Value +
                    (canonical.AbsolutePath.StartsWith("/video", StringComparison.OrdinalIgnoreCase) ? ".mp4" : ".jpg"));
                BindFileToAccount(package.Files.Last(), account);
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenModelKarteiItem(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var jar = await OpenModelKartei(SelectBoundProviderAccount(file, account, ModelKartei), token);
        var (page, media, _) = await ReadModelKarteiItem(file.Url, jar, token);
        if (media == null) throw new IOException("Model Kartei did not publish this media for the selected session.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private async Task<CookieContainer> OpenModsFire(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account == null) return jar;
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, ModsFireOrigin, secret, ModsFire);
        else
        {
            var (page, html) = await ReadScopedMemberPage(ModsFireOrigin, new Uri(ModsFireOrigin, "login"), jar, token, siteName: ModsFire);
            var (address, fields) = ReadRegionalForm(ModsFireOrigin, page, html ?? "",
                (_, form) => HasPublishedFormField(form, "email") && HasPublishedFormField(form, "password"));
            if (address == null) throw new IOException("Complete the ModsFire sign-in in your browser and enter the session cookies.");
            fields["email"] = account.Name;
            fields["password"] = secret;
            fields["remember"] = "on";
            await ReadScopedMemberPage(ModsFireOrigin, address, jar, token, fields, ModsFire);
        }
        var (_, premium) = await ReadScopedMemberPage(ModsFireOrigin, new Uri(ModsFireOrigin, "premium"), jar, token, siteName: ModsFire);
        if (!Regex.IsMatch(premium ?? "", """(?:href|action)=["'][^"']*/logout\b""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            throw new IOException("ModsFire did not accept the saved account.");
        return jar;
    }

    private async Task<Package> DiscoverModsFire(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var selection = ModsFireSelection(source);
        if (selection == null || account != null && account.Provider != ModsFire) return null;
        string id = selection.Groups["id"].Value;
        var page = new Uri(ModsFireOrigin, id);
        var jar = await OpenModsFire(account, token);
        var (_, html) = await ReadScopedMemberPage(ModsFireOrigin, page, jar, token, siteName: ModsFire);
        if (html == null || html.IndexOf("/download/" + id, StringComparison.OrdinalIgnoreCase) < 0) return null;
        var metadata = ModsFireNameSize.Match(html);
        string title = FilePageValue(ModsFireTitle, html);
        if (title.Length == 0) title = WebUtility.HtmlDecode(metadata.Groups["name"].Value);
        if (title.Length == 0) title = id;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(title), Account = account };
        AddEGalleryFile(package, page, title, ParseDataHuSize(metadata.Groups["size"].Value));
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        BindFileToAccount(package.Files[0], account);
        return package;
    }

    private static void BindFileToAccount(DownloadFile file, SavedAccount account)
    {
        if (account == null) return;
        file.RequiresAccount = true;
        file.FileAccount = new DownloadAccount(account.Provider, account.Name);
    }

    private static SavedAccount SelectBoundProviderAccount(DownloadFile file, SavedAccount account, string provider)
    {
        if (account?.Provider != provider) account = null;
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account == null)
            throw new IOException($"Select the saved {provider} account for this file.");
        return account;
    }

    private async Task<DownloadFile> ResolveQueuedModelKartei(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != ModelKartei) return null;
        var url = IsModelKarteiItem(saved.Url) ? saved.Url : IsModelKarteiItem(source) ? source : null;
        if (url == null) return null;
        var package = await DiscoverModelKartei(url, destination, account, token);
        var current = package?.Files.SingleOrDefault();
        string galleryName = ModelKarteiItem.Match(url.AbsolutePath).Groups["id"].Value +
            (url.AbsolutePath.StartsWith("/video", StringComparison.OrdinalIgnoreCase) ? ".mp4" : ".jpg");
        if (current != null && string.Equals(galleryName, saved.Name, StringComparison.OrdinalIgnoreCase))
            current.Name = saved.Name;
        return await ProbeQueuedFile(saved, current, (file, range, cancellation) =>
            OpenModelKarteiItem(file, account, range, cancellation), token,
            !IsModelKarteiItem(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<DownloadFile> ResolveQueuedModsFire(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != ModsFire) return null;
        var url = ModsFireSelection(saved.Url) != null ? saved.Url : ModsFireSelection(source) != null ? source : null;
        if (url == null) return null;
        var package = await DiscoverModsFire(url, destination, account, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(), (file, range, cancellation) =>
            OpenModsFireFile(file, account, range, cancellation, allowBrowser: false), token,
            ModsFireSelection(saved.Url) == null && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenModsFireFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowBrowser = true)
    {
        string id = ModsFireSelection(file.Url).Groups["id"].Value;
        var jar = await OpenModsFire(SelectBoundProviderAccount(file, account, ModsFire), token);
        var step = new Uri(ModsFireOrigin, "download/" + id);
        var (page, html) = await ReadScopedMemberPage(ModsFireOrigin, step, jar, token, siteName: ModsFire);
        Uri delivery = null;
        if (html != null)
            delivery = MirrorAnchors.Matches(html).Cast<Match>()
                .Select(link => ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attrs"].Value, "href")))
                .FirstOrDefault(address => IsPostVideoAddress(address, ModsFire) && address.AbsolutePath == "/d/" + id);
        if (delivery == null && allowBrowser && RequestBrowserLink != null)
        {
            var browser = await RequestBrowserLink(step, token);
            if (IsPublishedFileDelivery(browser.Address) && (!IsPostVideoAddress(browser.Address, ModsFire) ||
                browser.Address.AbsolutePath == "/d/" + id)) delivery = browser.Address;
        }
        if (delivery == null) throw new IOException("Open the ModsFire download page to complete its download step.");
        var response = await GetFollowing(delivery, token, (request, address) =>
        {
            if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("ModsFire redirected to an invalid file address.");
            request.Headers.Referrer = step;
            range(request, address);
        }, cookies: jar);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("ModsFire returned a web page instead of the requested file.");
        }
        return response;
    }
}
