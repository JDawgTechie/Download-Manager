using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly HashSet<string> YetiFolderHosts = new(("truefile.cc devdrive.cloud fhscript.com bowfile.com shareplace.org hostmy.de 1cloudfile.com " +
        "cyberfile.me cyberfile.su filestank.com wrzucaj.pl rapidshare.io bippupload.com cyphershare.net udrop.com oydisk.com rapidu.vip iceyfile.net " +
        "iceyfile.com anonzip.com fileknot.io blazingshare.me iwara.zip megaup.net").Split(' '), StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> XfsFolderHosts = new(("up-4.net up-4ever.com up-4ever.net subyshare.com brupload.net powvideo.net youwatch.org salefiles.com " +
        "free-uploading.com rapidfileshare.net fireget.com mixshared.com novafile.com novafile.org qtyfiles.com downloadani.me clicknupload.org " +
        "isra.cloud world-files.com katfile.com filefox.cc cosmobox.org userupload.net tstorage.info fastfile.cc datanodes.to filestore.me ezvn.net filoz.net " +
        "rapidbytez.com fileup.org uploadboy.com uploadboy.me hotlink.cc ex-load.com imgbaron.com filespace.com spaceforfiles.com prefiles.com imagetwist.com " +
        "file.al send.cm sendit.cloud 10gb.vn").Split(' '), StringComparer.OrdinalIgnoreCase);
    private static readonly Regex YetiFolderPath = new(@"\A/(?:folder/(?:[a-f0-9]{32}|[0-9]+(?:/[^/]+)?)|shared/[a-z0-9_-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex YetiOldFolder = new(@"\A/folder/[0-9]+(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex YetiFolderNode = new("""\bloadImages\s*\(\s*["']folder["']\s*,\s*["'](?<value>[0-9]{1,18})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex YetiNextPage = new("""\bloadImages\s*\(\s*["'](?:folder|nonaccountshared)["']\s*,\s*["'][0-9]*["']\s*,\s*(?<value>[0-9]+)\s*,[^<>]+\)[^<>]*>\s*<span>\s*Next""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FolderTags = new("""<(?:div|tr|a)\b(?<attrs>[^>]+)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SharedFolderToken = new(@"\A/[a-z0-9_-]{2,64}(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex XfsSharedFolder = new(@"\A/(?:users/[a-z0-9_]+(?:/[^/]+)*|folder/[a-z0-9_-]+(?:/[^/]+)*|dir/[a-z0-9]+|ur-[^/]+|g/[a-z0-9]+|p/[^/]+/[0-9]+/[^/]+|public/[0-9]+/[^/]+|[sf]/[a-z0-9_-]+(?:/[^/]+)*|go/[a-z0-9_-]+/[0-9]+)/?\z", RegexOptions.IgnoreCase);

    private static string FolderDomain(Uri source) => source.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? source.Host.Substring(4) : source.Host;

    private static bool SharedFolderPage(Uri address, bool yeti) => yeti
        ? YetiFolderPath.IsMatch(address.AbsolutePath) : XfsSharedFolder.IsMatch(address.AbsolutePath);

    private async Task<Package> DiscoverGenericShareFolder(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!expand || !IsDebridPublicLink(source)) return null;
        string host = FolderDomain(source);
        bool yeti = YetiFolderHosts.Contains(host);
        if (!SharedFolderPage(source, yeti) || !yeti && !XfsFolderHosts.Contains(host) && !TakefileProviders.Contains(host)) return null;
        var origin = new UriBuilder(source) { Scheme = "https", Port = -1, Path = "/", Query = "", Fragment = "" }.Uri;
        var start = new Uri(origin, source.PathAndQuery);
        if (account != null && (!account.Enabled || !string.Equals(account.Provider, host, StringComparison.OrdinalIgnoreCase))) account = null;
        var jar = new CookieContainer();
        if (account != null)
        {
            string secret = account.Secret();
            if (IsAbbyWintersCookie(secret) || secret?.TrimStart().StartsWith("[", StringComparison.Ordinal) == true)
                ImportTakefileSession(jar, origin, secret, host);
            else if (IsShareSiteAccount(account))
                jar = await OpenShareSiteSession(account, token);
        }
        var package = new Package { Source = source, Destination = destination, Name = host, Account = account };
        var pending = new Queue<(Uri Address, string Relative)>();
        var visited = new HashSet<Uri>();
        var files = new HashSet<Uri>();
        pending.Enqueue((start, null));
        while (pending.Count > 0 && visited.Count < 300 && files.Count < 10000)
        {
            var folder = pending.Dequeue();
            if (!visited.Add(folder.Address)) continue;
            var (page, html) = await ReadScopedMemberPage(origin, folder.Address, jar, token, siteName: host);
            if (folder.Address == start) package.Name = EGalleryTitle(page, html);
            if (ShareChallenge.IsMatch(html)) continue;
            if (yeti && !YetiOldFolder.IsMatch(page.AbsolutePath))
            {
                await ReadYetiAjax(page, html, folder.Relative);
                continue;
            }
            CollectTargets(page, html, folder.Relative, !yeti || YetiOldFolder.IsMatch(page.AbsolutePath));
        }
        return package.Files.Count == 0 ? null : package;

        Uri ScopedLink(Uri page, string raw) => !string.IsNullOrWhiteSpace(raw) &&
            Uri.TryCreate(page, WebUtility.HtmlDecode(raw), out var address) && IsTakefileOrigin(origin, address) ?
            new UriBuilder(address) { Fragment = "" }.Uri : null;

        async Task ReadYetiAjax(Uri page, string html, string relative)
        {
            string node = FilePageValue(YetiFolderNode, html);
            bool shared = page.AbsolutePath.StartsWith("/shared/", StringComparison.Ordinal);
            if (node.Length == 0 && !shared)
            {
                CollectTargets(page, html, relative, false);
                return;
            }
            var endpoint = new Uri(origin, "/account/ajax/load_files");
            var fields = new Dictionary<string, string>
            {
                ["pageType"] = shared ? "nonaccountshared" : "folder", ["nodeId"] = node, ["perPage"] = "0",
                ["filterOrderBy"] = "", ["additionalParams[searchTerm]"] = "", ["additionalParams[filterUploadedDateRange]"] = ""
            };
            for (int index = 1; index <= 100; index++)
            {
                fields["pageStart"] = index.ToString(CultureInfo.InvariantCulture);
                string fragment = await RequestListing();
                if (fragment.IndexOf("folderPasswordForm", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var (action, passwordFields) = ReadRegionalForm(origin, page, fragment, (_, form) =>
                        form.IndexOf("folderPassword", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (action == null) break;
                    passwordFields["folderPassword"] = await ReadDropCollectionPassword(package.Name, token);
                    var (_, result) = await ReadScopedMemberPage(origin, action, jar, token, passwordFields, host);
                    if (!string.Equals(Get(Parse(result), "success"), "true", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("The folder password was rejected.");
                    fragment = await RequestListing();
                }
                foreach (Match tag in FolderTags.Matches(fragment))
                {
                    string attrs = tag.Groups["attrs"].Value;
                    var address = ScopedLink(page, ReadHtmlAttribute(attrs, "dtfullurl"));
                    if (address == null) continue;
                    long size;
                    AddFile(address, ReadHtmlAttribute(attrs, "dtfilename"), relative,
                        long.TryParse(ReadHtmlAttribute(attrs, "dtsizeraw"), out size) ? size : (long?)null);
                }
                CollectTargets(page, fragment, relative, false);
                if (!int.TryParse(FilePageValue(YetiNextPage, fragment), out int next) || next != index + 1) break;
            }

            async Task<string> RequestListing()
            {
                var (_, body) = await ReadScopedMemberPage(origin, endpoint, jar, token, fields, host, request =>
                {
                    request.Headers.Referrer = page;
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                });
                return Get(Parse(body), "html") ?? "";
            }
        }

        void CollectTargets(Uri page, string html, string relative, bool includeFiles)
        {
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = anchor.Groups["attributes"].Value;
                var address = ScopedLink(page, ReadHtmlAttribute(attrs, "href"));
                if (address == null || address == page) continue;
                string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim();
                if (address.AbsolutePath == page.AbsolutePath || HttpUtility.ParseQueryString(address.Query)["op"] == "user_public")
                {
                    if (int.TryParse(HttpUtility.ParseQueryString(address.Query)["page"], out _) &&
                        (address.AbsolutePath == page.AbsolutePath ||
                        HttpUtility.ParseQueryString(address.Query)["usr_login"] == HttpUtility.ParseQueryString(page.Query)["usr_login"]))
                        pending.Enqueue((address, relative));
                }
                else if (SharedFolderPage(address, yeti))
                {
                    if (label is "Parent Directory" or ".." or "Up one level" || page.AbsolutePath.StartsWith(address.AbsolutePath.TrimEnd('/') + "/", StringComparison.Ordinal))
                        continue;
                    string name = FileNames.Safe(label.Length == 0 ? Uri.UnescapeDataString(address.Segments.Last().Trim('/')) : label);
                    pending.Enqueue((address, relative == null ? name : Path.Combine(relative, name)));
                }
                else if (includeFiles && (yeti ? SharedFolderToken.IsMatch(address.AbsolutePath) && FileNames.Extension(label).Length > 0 :
                    XFileSharePath.IsMatch(address.AbsolutePath) || IsDebridPublicLink(address) && FileNames.Category(address.AbsolutePath) != FileCategory.Other))
                    AddFile(address, label, relative);
            }
        }

        void AddFile(Uri address, string name, string relative, long? size = null)
        {
            if (!files.Add(address)) return;
            if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(address.Segments.Last());
            AddEGalleryFile(package, address, WebUtility.HtmlDecode(name), size);
            var file = package.Files.Last();
            file.RelativeFolder = relative;
            if (AnonymousShareProvider(address) is { } provider)
            {
                file.AnonymousShare = true;
                var owner = IsShareSiteAccount(account) && account.Provider == provider ? account : null;
                file.RequiresAccount = owner != null;
                if (HasSharePolicy(provider)) file.HttpPolicy = SharePolicy(provider, owner);
                if (provider == Anonzip) file.AnonzipAccountName = owner?.Name;
            }
            else if (FileNames.Category(address.AbsolutePath) == FileCategory.Other)
                file.FFilePage = new PublishedFilePage(host, address, null, null);
        }
    }
}
