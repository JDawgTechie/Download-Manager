using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string SuperVideo = "supervideo.cc";
    internal const string SyncsOnline = "syncs.online";
    internal const string SxyPrn = "sxyprn.com";
    private static readonly Uri SxyPrnOrigin = new("https://sxyprn.com/");
    private static readonly Regex SuperVideoPath = Route(@"/(?:(?:[dev]/)?(?<value>[a-z0-9]{12})|embed-(?<value>[a-z0-9]{12})\.html)");
    private static readonly Regex SunPornoPage = Route(@"/(?:v/[0-9]+/[a-z0-9-]+|(?:videos|embed)/[0-9]+)");
    private static readonly Regex SuperPornPage = Route(@"/(?:(?:[a-z]{2}/)?video/[a-z0-9_-]+|embed/[0-9]+)");
    private static readonly Regex SwiftFile = Route(@"/(?<value>[a-z0-9]{1,80})/file");
    private static readonly Regex SwiftFolder = Route(@"/(?<value>[a-z0-9]{1,80})/folder");
    private static readonly Regex SwiftTitle = new("""
        <span\b[^>]*\bclass=["'][^"']*\btext-break\s+h3\b[^"']*["'][^>]*>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SwiftCaptchaConfig = new("""
        \b["']?captcha["']?\s*:\s*(?:1|true)\b
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SxyPrnPost = Route(@"/post/(?<value>[a-f0-9]{13})(?:\.html)?");
    private static readonly Regex SxyPrnListing = Route(@"/(?:blog/[a-f0-9]{13}/[0-9]+\.html|[a-z0-9-]+\.html)");
    private static readonly Regex SxyPrnLogout = new("""
        \bclass\s*=\s*["'][^"']*\blout_btn\b
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SxyPrnText = new("""
        <textarea\b[^>]*\bPostEditTA\b[^>]*>(?<value>[\s\S]*?)</textarea>
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly string[] SwiftSites = { "swiftuploads.com", "uploadzap.com", "akirabox.com", "akirabox.to", "filearn.top", "up4share.org" };

    private static bool IsSuperVideo(Uri source) =>
        (IsPostVideoAddress(source, SuperVideo) || IsPostVideoAddress(source, "supervideo.tv")) && SuperVideoPath.IsMatch(source.AbsolutePath);

    private static bool IsSwiftSite(Uri source) => SwiftSites.Any(host => IsPostVideoAddress(source, host));
    private static bool IsSwiftFile(Uri source) => IsSwiftSite(source) && SwiftFile.IsMatch(source.AbsolutePath);
    private static bool IsSxyPrnDomain(Uri source) => IsPostVideoAddress(source, SxyPrn) || IsPostVideoAddress(source, "sxyprn.net");
    internal static bool IsSxyPrn(Uri source) => IsSxyPrnDomain(source) &&
        (SxyPrnPost.IsMatch(source.AbsolutePath) || SxyPrnListing.IsMatch(source.AbsolutePath) || source.AbsolutePath == "/");

    private async Task<(Uri Address, string Name, CookieContainer Cookies)> ReadSwiftLink(Uri source, bool resolve,
        CancellationToken token)
    {
        Uri origin = new("https://" + source.Host + "/");
        string id = FilePageValue(SwiftFile, source.AbsolutePath);
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, JPublicAddress(source), jar, token, siteName: "SwiftUploads");
        string name = FilePageValue(SwiftTitle, html);
        if (name.Length == 0) name = EGalleryTitle(page, html);
        if (!resolve) return (null, name, jar);
        for (int stage = 0; stage < 3; stage++)
        {
            var direct = SPageLinks(page, html).FirstOrDefault(address => IsPublishedFileDelivery(address) &&
                !IsSwiftFile(address) && (!IsSwiftSite(address) || address.AbsolutePath.StartsWith("/download/", StringComparison.OrdinalIgnoreCase)) &&
                FDirectDocument(address));
            if (direct != null) return (direct, name, jar);
            if (ShareChallenge.IsMatch(html) || SwiftCaptchaConfig.IsMatch(html)) break;
            string csrf = SMediaTag.Matches(html).Cast<Match>().Where(tag => tag.Groups["kind"].Value.Equals("meta", StringComparison.OrdinalIgnoreCase))
                .Select(tag => tag.Groups["value"].Value).Where(attrs => ReadHtmlAttribute(attrs, "name") == "csrf-token")
                .Select(attrs => ReadHtmlAttribute(attrs, "content")).FirstOrDefault();
            if (stage > 0 && !string.IsNullOrWhiteSpace(csrf) &&
                !TakefileForms.Matches(html).Cast<Match>().Any(form => ReadHtmlAttribute(form.Groups["attributes"].Value, "id") == "down_2Form"))
            {
                jar.Add(origin, new Cookie("rqf", id, "/"));
                var (_, payload) = await ReadScopedMemberPage(origin, new Uri(origin, id + "/file/generate"), jar, token,
                    new Dictionary<string, string>(), "SwiftUploads", request =>
                    {
                        request.Headers.Referrer = page;
                        request.Headers.Accept.ParseAdd("application/json");
                        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                        request.Headers.TryAddWithoutValidation("X-Csrf-Token", csrf);
                    });
                Uri address = ReadMediaLink(page, Get(ReadProviderJsonObject(payload), "download_link"));
                if (IsPublishedFileDelivery(address)) return (address, name, jar);
                break;
            }
            var step = SwiftForm(origin, page, html, stage);
            if (step.Action == null) break;
            var referrer = page;
            (page, html) = await ReadScopedMemberPage(origin, step.Action, jar, token, step.Fields, "SwiftUploads",
                request => request.Headers.Referrer = referrer);
        }
        return (null, name, jar);
    }

    private static bool FDirectDocument(Uri address)
    {
        var extension = FileNames.Extension(address.AbsolutePath);
        return extension.Length > 0 && extension.ToLowerInvariant() is not (".html" or ".htm" or ".php" or ".css" or ".js" or ".ico" or ".svg");
    }

    private static (Uri Action, Dictionary<string, string> Fields) SwiftForm(Uri origin, Uri page, string html, int stage)
    {
        foreach (Match form in TakefileForms.Matches(html))
        {
            var attrs = form.Groups["attributes"].Value;
            if (!string.Equals(ReadHtmlAttribute(attrs, "method"), "post", StringComparison.OrdinalIgnoreCase)) continue;
            var action = ReadMediaLink(page, ReadHtmlAttribute(attrs, "action"));
            if (!IsTakefileOrigin(origin, action)) continue;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
            {
                var item = input.Groups["attributes"].Value;
                string name = ReadHtmlAttribute(item, "name");
                string type = ReadHtmlAttribute(item, "type");
                if (name.Length > 0 && (type.Equals("hidden", StringComparison.OrdinalIgnoreCase) || name == "method"))
                    fields[name] = HttpUtility.HtmlDecode(ReadHtmlAttribute(item, "value"));
            }
            if (stage == 0 && fields.ContainsKey("method") || stage == 1 && ReadHtmlAttribute(attrs, "id") == "down_2Form")
                return (action, fields);
        }
        return default;
    }

    private async Task<Package> DiscoverSwiftUpload(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsSwiftSite(source)) return null;
        var package = new Package { Source = source, Destination = destination };
        if (IsSwiftFile(source))
        {
            var (_, name, _) = await ReadSwiftLink(source, false, token);
            package.Name = FileNames.Safe(name);
            AddEGalleryFile(package, JPublicAddress(source), name);
        }
        else if (expand && SwiftFolder.IsMatch(source.AbsolutePath))
        {
            var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), FolderDomain(source), token);
            if (html == null) return null;
            package.Name = EGalleryTitle(page, html);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                var attrs = anchor.Groups["attributes"].Value;
                var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                if (!IsSwiftFile(address) || FolderDomain(address) != FolderDomain(page) || !seen.Add(address.AbsolutePath.TrimEnd('/'))) continue;
                string name = HttpUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim();
                AddEGalleryFile(package, JPublicAddress(address), name.Length == 0 ? FilePageValue(SwiftFile, address.AbsolutePath) : name);
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenSwiftFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowBrowser = true)
    {
        var (media, _, jar) = await ReadSwiftLink(file.Url, true, token);
        if (media == null && allowBrowser && RequestBrowserLink != null)
        {
            var (chosen, _) = await RequestBrowserLink(file.Url, token);
            if (IsPublishedFileDelivery(chosen) && chosen != file.Url) media = chosen;
        }
        if (!IsPublishedFileDelivery(media)) throw new IOException("Open the SwiftUploads file page to complete the download step.");
        return await OpenKFileDelivery(file, media, (request, target) =>
        {
            if (target.Host == file.Url.Host && jar.GetCookieHeader(target) is { Length: > 0 } header)
                request.Headers.TryAddWithoutValidation("Cookie", header);
            range(request, target);
        }, token, file.Url);
    }

    private async Task<DownloadFile> ResolveQueuedSwiftFile(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia) return null;
        var page = IsSwiftFile(saved.Url) ? saved.Url : IsSwiftFile(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverSwiftUpload(page, destination, false, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancel) => OpenSwiftFile(file, range, cancel, allowBrowser: false), token,
            !IsSwiftFile(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<CookieContainer> OpenSxyPrnSession(SavedAccount account, bool validate, CancellationToken token)
    {
        var jar = SCookies(account, SxyPrnOrigin, SxyPrn);
        if (jar.Count > 0 && !validate) return jar;
        var (page, html) = await ReadScopedMemberPage(SxyPrnOrigin, SxyPrnOrigin, jar, token, siteName: "SxyPrn");
        if (!SxyPrnLogout.IsMatch(html))
        {
            string secret = account?.Secret();
            if (jar.Count > 0 || string.IsNullOrWhiteSpace(secret) || ShareChallenge.IsMatch(html))
                throw new IOException("Enter an active SxyPrn browser session.");
            var (action, fields) = TakefileLoginForm(SxyPrnOrigin, page, html, account.Name, secret, exactLoginPath: "/php/login.php");
            if (action == null) throw new IOException("SxyPrn did not publish a supported sign-in form.");
            await ReadScopedMemberPage(SxyPrnOrigin, action, jar, token, fields, "SxyPrn", request => request.Headers.Referrer = page);
            (_, html) = await ReadScopedMemberPage(SxyPrnOrigin, SxyPrnOrigin, jar, token, siteName: "SxyPrn");
            if (!SxyPrnLogout.IsMatch(html)) throw new IOException("SxyPrn did not accept the saved account.");
        }
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<(Uri Page, string Html)> ReadSxyPrnPage(Uri source, CookieContainer jar, CancellationToken token)
    {
        if (jar == null) return await ReadPublicVideoPost(JPublicAddress(source), FolderDomain(source), token);
        return await ReadScopedMemberPage(SxyPrnOrigin, new Uri(SxyPrnOrigin, source.PathAndQuery),
            jar, token, siteName: "SxyPrn");
    }

    private static Uri SxyPrnMedia(Uri page, string html) =>
        SMediaCandidates(page, html, false, false).OrderByDescending(asset => asset.Height)
            .Select(asset => asset.Address).FirstOrDefault(address => !IsPlaylist(address));

    private async Task<IReadOnlyList<Package>> DiscoverSxyPrn(Uri source, string destination, SavedAccount account, bool expand,
        CancellationToken token)
    {
        if (!IsSxyPrn(source) || account != null && account.Provider != SxyPrn) return null;
        var jar = account == null ? null : await OpenSxyPrnSession(account, false, token);
        var queue = new Queue<Uri>();
        var seen = new HashSet<Uri>();
        var external = new HashSet<Uri>();
        var results = new List<Package>();
        queue.Enqueue(JPublicAddress(source));
        while (queue.Count > 0 && seen.Count < 500)
        {
            var next = queue.Dequeue();
            if (!seen.Add(next)) continue;
            var (page, html) = await ReadSxyPrnPage(next, jar, token);
            if (html == null || ShareChallenge.IsMatch(html)) continue;
            if (SxyPrnPost.IsMatch(next.AbsolutePath))
            {
                bool hasVideo = SxyPrnMedia(page, html) != null || html.IndexOf("data-vnfo", StringComparison.OrdinalIgnoreCase) >= 0;
                if (hasVideo)
                {
                    string title = EGalleryTitle(page, html);
                    var package = new Package { Source = page, Name = title, Destination = destination, Account = account };
                    AddEGalleryFile(package, JPublicAddress(page), title + ".mp4");
                    BindFileToAccount(package.Files[0], account);
                    results.Add(package);
                }
                if (expand)
                {
                    string body = FilePageValue(SxyPrnText, html);
                    foreach (var link in SPageLinks(page, body))
                        if (IsPublicRelayTarget(link, FolderDomain(page)) && !IsSxyPrnDomain(link)) external.Add(link);
                }
            }
            else if (expand)
            {
                foreach (var link in SPageLinks(page, html))
                {
                    if (!IsSxyPrnDomain(link)) continue;
                    if (SxyPrnPost.IsMatch(link.AbsolutePath) ||
                        next.AbsolutePath == link.AbsolutePath && System.Web.HttpUtility.ParseQueryString(link.Query)["page"] is { Length: > 0 })
                        queue.Enqueue(JPublicAddress(link));
                }
            }
        }
        if (external.Count > 0) results.AddRange(await DiscoverBundleTargets(external, destination, token));
        return results;
    }

    private async Task<HttpResponseMessage> OpenSxyPrnFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        account = SelectBoundProviderAccount(file, account, SxyPrn);
        var jar = account?.Provider == SxyPrn ? await OpenSxyPrnSession(account, false, token) : null;
        var (page, html) = await ReadSxyPrnPage(file.Url, jar, token);
        var media = html == null ? null : SxyPrnMedia(page, html);
        if (media == null && allowBrowser && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(file.Url, token);
            if (IsSMediaDelivery(selected, false, false) && selected != file.Url && !IsPlaylist(selected) &&
                string.Equals(FileNames.Extension(selected.AbsolutePath), FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
                media = selected;
        }
        if (!IsPublishedFileDelivery(media) || IsPlaylist(media))
            throw new IOException("Open the SxyPrn post in your browser and select its video link.");
        var response = await OpenKFileDelivery(file, media, (request, target) =>
        {
            if (jar != null && IsTakefileOrigin(SxyPrnOrigin, target) && jar.GetCookieHeader(target) is { Length: > 0 } cookie)
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            range?.Invoke(request, target);
        }, token, page ?? file.Url);
        return RequireSavedDeliverySize(response, file, "SxyPrn");
    }

    private async Task<DownloadFile> ResolveQueuedSxyPrn(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != SxyPrn ||
            saved.HasSegmentedMedia) return null;
        bool IsPost(Uri address) => IsSxyPrnDomain(address) && SxyPrnPost.IsMatch(address.AbsolutePath);
        var posts = ReadQueuedStreamPages(saved, source, IsPost)
            .GroupBy(address => FilePageValue(SxyPrnPost, address.AbsolutePath), StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        var page = IsPost(saved.Url) ? saved.Url : posts.Length == 1 ? posts[0].First() : null;
        if (page == null) return null;
        var packages = await DiscoverSxyPrn(page, destination, account, false, token);
        return await ProbeQueuedFile(saved, packages?.SingleOrDefault()?.Files.SingleOrDefault(),
            (file, range, cancel) => OpenSxyPrnFile(file, account, range, cancel, allowBrowser: false), token,
            !IsPost(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}

