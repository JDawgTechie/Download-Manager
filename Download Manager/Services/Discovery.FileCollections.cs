using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] FileCryptDomains = { "filecrypt.cc", "filecrypt.co", "filecrypt.to" };
    private static readonly Regex FileCryptContainer = new(@"\A/Container/(?<id>[a-z0-9]{10,16})(?:\.html)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FileCryptRelay = new(@"\A/Link/[a-z0-9]{1,160}\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex FileCryptFrame = new("""<(?:iframe|frame)\b(?<attrs>[^>]+)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly string[] FileDitchDomains =
    {
        "fileditchfiles.st", "fileditchfiles.me", "fileditchvids.st", "fileditch.com",
        "theditch.st", "embedditch.st", "lumitakesomega3daily.xyz", "itsfileditchfiles.st"
    };
    private const string FileDitchAlbum = "fileditchalbums.st";
    private const string FileDitch = "fileditch.com";
    private static readonly Regex FileDitchPath = new(@"\A(?:/[a-z0-9]{8}|/[^/]+/[a-f0-9]+/[^/]+|/file\.php\?f=/[a-z0-9]{3,}/[^/&]+)\z", RegexOptions.IgnoreCase);
    private static readonly Regex FileDitchAlbumPath = new(@"\A/[a-z0-9]{10}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FileDitchCards = new("""<article\b[^>]*>(?<body>.*?)</article>""", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex FileDitchSize = new("""<span\b[^>]*class\s*=\s*["']size["'][^>]*>(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileDitchFragments = new("""\bvar\s+u\s*=\s*\[(?<parts>[^]]{1,8192})\]\s*\.join\(\s*["']["']\s*\)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileDitchString = new("""\G\s*(?<quote>["'])(?<value>[^"'\r\n]*)\k<quote>\s*(?:,|$)""", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsFileCryptSource(Uri source) => FileCryptDomains.Any(domain => IsPostVideoAddress(source, domain)) &&
        (FileCryptContainer.IsMatch(source.AbsolutePath) || FileCryptRelay.IsMatch(source.AbsolutePath));

    private async Task<IReadOnlyList<Package>> DiscoverFileCrypt(Uri source, string destination, CancellationToken token,
        bool allowPrompt = true, string savedPassword = null)
    {
        if (!IsFileCryptSource(source)) return null;
        string id = FileCryptContainer.Match(source.AbsolutePath).Groups["id"].Value;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var pending = new Queue<Uri>();
        var mirrors = new HashSet<Uri>();
        var relays = new HashSet<Uri>();
        if (id.Length > 0) pending.Enqueue(start);
        else relays.Add(start);
        var targets = new HashSet<Uri>();
        var containers = new HashSet<Uri>();
        var cookies = new CookieContainer();
        bool requiresBrowser = false;
        while (pending.Count != 0 && mirrors.Count < 24)
        {
            Uri requested = pending.Dequeue();
            if (!mirrors.Add(requested)) continue;
            Uri page;
            string html;
            try { (page, html) = await ReadScopedMemberPage(start, requested, cookies, token, siteName: "FileCrypt"); }
            catch (IOException) when (!token.IsCancellationRequested)
            {
                requiresBrowser = true;
                continue;
            }
            foreach (Match form in TakefileForms.Matches(html))
            {
                string body = form.Groups["body"].Value;
                if (!ShareChallenge.IsMatch(body))
                {
                    var passwordFields = TakefileInputs.Matches(body).Cast<Match>().Select(input => input.Groups["attributes"].Value).ToArray();
                    string passwordField = passwordFields.Where(attrs => ReadHtmlAttribute(attrs, "type").Equals("password", StringComparison.OrdinalIgnoreCase))
                        .Select(attrs => ReadHtmlAttribute(attrs, "name")).FirstOrDefault(name => name.Length > 0);
                    if (passwordField != null && Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(form.Groups["attributes"].Value, "action")), out var action) &&
                        IsTakefileOrigin(start, action) && FileCryptContainer.Match(action.AbsolutePath).Groups["id"].Value.Equals(id, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!allowPrompt && savedPassword == null) return null;
                        var fields = new Dictionary<string, string>();
                        foreach (string attrs in passwordFields)
                        {
                            string key = ReadHtmlAttribute(attrs, "name");
                            if (key.Length > 0 && ReadHtmlAttribute(attrs, "type").Equals("hidden", StringComparison.OrdinalIgnoreCase))
                                fields[key] = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"));
                        }
                        fields[passwordField] = savedPassword ?? await ReadDropCollectionPassword(id, token);
                        (page, html) = await ReadScopedMemberPage(start, action, cookies, token, fields, "FileCrypt");
                        break;
                    }
                }
            }
            foreach (Match form in TakefileForms.Matches(html))
            {
                var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
                {
                    string attrs = input.Groups["attributes"].Value;
                    string name = ReadHtmlAttribute(attrs, "name");
                    if (name is "crypted" or "jk" or "k") values[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"));
                }
                values.TryGetValue("crypted", out string encrypted);
                values.TryGetValue("k", out string key);
                values.TryGetValue("jk", out string function);
                foreach (Uri link in DecodeCnlLinks(encrypted, key, function))
                    if (!FileCryptDomains.Any(domain => IsHost(link, domain))) targets.Add(link);
            }
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                if (!Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href")), out var address) ||
                    !IsTakefileOrigin(start, address)) continue;
                if (FileCryptRelay.IsMatch(address.AbsolutePath)) relays.Add(address);
                else if (address.Query.IndexOf("mirror=", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    FileCryptContainer.Match(address.AbsolutePath).Groups["id"].Value.Equals(id, StringComparison.OrdinalIgnoreCase))
                    pending.Enqueue(address);
                else if (address.AbsolutePath.EndsWith(".dlc", StringComparison.OrdinalIgnoreCase))
                    containers.Add(address);
            }
            requiresBrowser |= ShareChallenge.IsMatch(html);
        }
        foreach (Uri relay in relays.Take(200))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, relay);
            request.Headers.Referrer = start;
            string cookie = cookies.GetCookieHeader(relay);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                if (Uri.TryCreate(relay, location, out var direct)) AddTarget(direct);
            }
            else if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html")
            {
                foreach (Match frame in FileCryptFrame.Matches(await ReadText(response.Content, token)))
                    if (Uri.TryCreate(relay, WebUtility.HtmlDecode(ReadHtmlAttribute(frame.Groups["attrs"].Value, "src")), out var embedded))
                        AddTarget(embedded);
            }
        }
        if (allowPrompt && targets.Count == 0 && !requiresBrowser && containers.Count == 1 && RequestDlcContentKey != null)
        {
            var container = containers.Single();
            using var response = await GetFollowing(container, token, (request, target) =>
            {
                if (!IsTakefileOrigin(start, target)) throw new InvalidDataException("The FileCrypt container redirected outside its site.");
                request.Headers.Referrer = start;
            }, cookies: cookies);
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is not ("text/html" or "application/json"))
            {
                using var input = await response.Content.ReadAsStreamAsync();
                byte[] bytes = await ReadContainerBytes(input, 8 * 1024 * 1024, token);
                return await DiscoverDlc(bytes, start, Uri.UnescapeDataString(container.Segments.Last()), destination, token);
            }
        }
        requiresBrowser |= containers.Count > 0 && targets.Count == 0;
        if (allowPrompt && (targets.Count == 0 || requiresBrowser) && RequestBrowserLink != null)
        {
            var (chosen, _) = await RequestBrowserLink(start, token);
            AddTarget(chosen);
        }
        if (allowPrompt && targets.Count == 0 && requiresBrowser)
            throw new IOException("Open the FileCrypt container in your browser and copy a published file link or export its link list.");
        return targets.Count == 0 ? null : await DiscoverBundleTargets(targets, destination, token);

        void AddTarget(Uri address)
        {
            if (IsDebridPublicLink(address) && !FileCryptDomains.Any(domain => IsHost(address, domain))) targets.Add(address);
        }
    }

    private async Task<DownloadFile> ResolveQueuedFileCrypt(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize || !IsDebridPublicLink(saved.Url) ||
            FileCryptDomains.Any(domain => IsHost(saved.Url, domain))) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var containers = ReadQueuedStreamPages(saved, source, IsFileCryptSource)
            .Concat(ReadQueuedDescriptorPages(saved, IsFileCryptSource))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"))).Where(IsFileCryptSource)
            .GroupBy(address => address.AbsolutePath.TrimEnd('/'), StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        var container = containers.Length == 1 ? containers[0].First() : null;
        if (container == null) return null;
        string password = Get(properties, "downloadPassword") ?? Get(descriptor, "downloadPassword");
        if (password is not { Length: > 0 and <= 1024 }) password = null;
        var packages = await DiscoverFileCrypt(container, destination, token, allowPrompt: false, savedPassword: password);
        string checksum = ReadQueuedChecksum(saved);
        var matches = packages?.SelectMany(package => package.Files).Where(file => !file.RequiresAccount &&
            (file.Url == saved.Url || checksum != null && file.Url?.GetLeftPart(UriPartial.Path) == saved.Url.GetLeftPart(UriPartial.Path) &&
                string.Equals(file.Checksum, checksum, StringComparison.OrdinalIgnoreCase)) &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        matches[0].RelativeFolder = saved.RelativeFolder ?? matches[0].RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, matches[0], checksum);
    }

    private static bool IsFileDitchHost(Uri address) => FileDitchDomains.Any(host => IsPostVideoAddress(address, host));

    private static bool IsFileDitchLink(Uri address) => IsFileDitchHost(address) &&
        FileDitchPath.IsMatch(address.AbsolutePath == "/file.php" ? address.PathAndQuery : address.AbsolutePath);

    private static DownloadFile MakeFileDitchItem(Uri page, string name, string size) =>
        new()
        {
            Url = page, Name = FileNames.Safe(name), Size = ParseDataHuSize(size), HasEstimatedSize = IsFFileSizeEstimate(size),
            Category = FileNames.Category(name),
            FFilePage = new PublishedFilePage(FileDitch, page, null, null), HttpPolicy = new SavedHttpPolicy(true, true, 0)
        };

    private async Task<Package> DiscoverFileDitch(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (IsFileDitchLink(source))
        {
            var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            var (effective, html) = await ReadPublicVideoPost(page, page.Host, token);
            if (html == null || html.IndexOf("File unreachable", StringComparison.OrdinalIgnoreCase) >= 0) return null;
            string name = Uri.UnescapeDataString(effective.AbsolutePath == "/file.php" ?
                System.Web.HttpUtility.ParseQueryString(effective.Query)["f"]?.Split('/').Last() ?? effective.AbsolutePath :
                effective.Segments.Last().Trim('/'));
            if (effective.Segments.Length == 2 && FileNames.Extension(name).Length == 0)
            {
                var link = ReadFileDitchAddress(effective, html);
                if (link != null) name = Uri.UnescapeDataString(link.Segments.Last().Trim('/'));
            }
            var direct = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
            direct.Files.Add(MakeFileDitchItem(effective, name, FilePageValue(FileDitchSize, html)));
            return direct;
        }

        if (!expand || !IsPostVideoAddress(source, FileDitchAlbum) || !FileDitchAlbumPath.IsMatch(source.AbsolutePath)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var package = new Package { Source = source, Destination = destination };
        var seen = new HashSet<Uri>();
        for (int number = 1; number <= 100; number++)
        {
            Uri page = number == 1 ? start : new UriBuilder(start) { Query = "p=" + number }.Uri;
            var (effective, html) = await ReadPublicVideoPost(page, FileDitchAlbum, token);
            if (html == null) break;
            if (number == 1) package.Name = EGalleryTitle(effective, html);
            int before = seen.Count;
            foreach (Match card in FileDitchCards.Matches(html))
            {
                string body = card.Groups["body"].Value;
                foreach (Match link in AlphaEpisodeAnchors.Matches(body))
                {
                    if (!Uri.TryCreate(effective, WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href")), out var address) ||
                        !IsFileDitchLink(address)) continue;
                    address = new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
                    if (!seen.Add(address)) continue;
                    string name = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
                    if (name.Length == 0) name = Uri.UnescapeDataString(address.Segments.Last().Trim('/'));
                    package.Files.Add(MakeFileDitchItem(address, name, FilePageValue(FileDitchSize, body)));
                }
            }
            if (seen.Count == before || html.IndexOf("?p=" + (number + 1), StringComparison.OrdinalIgnoreCase) < 0) break;
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static Uri ReadFileDitchAddress(Uri page, string html)
    {
        string fragments = FileDitchFragments.Match(html).Groups["parts"].Value;
        var values = FileDitchString.Matches(fragments).Cast<Match>().ToArray();
        if (values.Length > 0 && values.Sum(part => part.Length) == fragments.Length &&
            Uri.TryCreate(page, string.Concat(values.Select(part => part.Groups["value"].Value.Replace(@"\/", "/"))), out var direct) &&
            direct != page && IsPublishedFileDelivery(direct)) return direct;
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string attributes = link.Groups["attributes"].Value;
            if (ReadHtmlAttribute(attributes, "download").Length == 0 &&
                !AlphaMarkupTags.Replace(link.Groups["label"].Value, "").Trim().Equals("Download", StringComparison.OrdinalIgnoreCase)) continue;
            if (Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href")), out var address) && address != page &&
                IsPublishedFileDelivery(address)) return address;
        }
        return null;
    }

    private async Task<Uri> ResolveFileDitch(Uri page, CancellationToken token)
    {
        if (!IsFileDitchLink(page)) throw new InvalidDataException("The saved FileDitch link is invalid.");
        try
        {
            var (effective, html) = await ReadPublicVideoPost(page, page.Host, token);
            return html == null ? null : ReadFileDitchAddress(effective, html);
        }
        catch (InvalidDataException) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }
}
