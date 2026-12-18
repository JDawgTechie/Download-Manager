using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Issuu = "issuu.com";
    private const string IvPaste = "ivpaste.com";
    private const string InfiDrive = "infidrive.net";
    private static readonly Uri IssuuOrigin = new("https://issuu.com/");
    private static readonly Regex IssuuDoc = new(@"\A/(?<owner>[a-z0-9_.-]{1,120})/docs/(?<doc>[a-z0-9_-]{1,220})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex IssuuEmbed = new(@"\A#[0-9]{1,18}/(?<value>[0-9]{1,18})\z");
    private static readonly Regex IssuuOwner = new(@"\A[a-z0-9_.-]{1,120}\z", RegexOptions.IgnoreCase);
    private static readonly Regex IssuuDocName = new(@"\A[a-z0-9_-]{1,220}\z", RegexOptions.IgnoreCase);
    private static readonly Regex InfiDrivePage = new(@"\A/file/[0-9]{1,18}/?\z");
    private static readonly Regex InfiDriveAsset = new("""["']url["']\s*:\s*["'](?<value>https://[^"'<>\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex InfiDriveId = new("""["']file_id["']\s*:\s*["'](?<value>[a-z0-9_-]{6,180})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex IvPasteId = new(@"\A[a-z0-9]{1,120}\z", RegexOptions.IgnoreCase);
    private static readonly Regex IvPasteLinks = new(@"<pre\b[^>]*>(?<value>.*?)</pre>", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex In91Code = new(@"\A/(?:go/)?[a-z0-9]{1,120}/?\z", RegexOptions.IgnoreCase);

    private static bool IsIssuuDelivery(Uri address) => IsPublishedFileDelivery(address) &&
        (IsHost(address, Issuu) || IsHost(address, "isu.pub") || IsHost(address, "issuu-downloads.com") ||
         IsHost(address, "cloudfront.net") || IsHost(address, "amazonaws.com"));

    private static bool IsIssuuEmbedPage(Uri address) => IsPostVideoAddress(address, Issuu) &&
        address.Host == "e.issuu.com" && address.AbsolutePath == "/embed.html" && IssuuEmbed.IsMatch(address.Fragment);

    private async Task<Uri> ResolveIssuuEmbedPage(Uri source, CancellationToken token)
    {
        string id = FilePageValue(IssuuEmbed, source.Fragment);
        var embed = await ReadIssuuData(new Uri("https://e.issuu.com/config/" + id + ".json"), null, token);
        string owner = Get(embed, "ownerUsername");
        string doc = Get(embed, "documentURI");
        return IssuuOwner.IsMatch(owner ?? "") && IssuuDocName.IsMatch(doc ?? "") ? new Uri(IssuuOrigin, owner + "/docs/" + doc) : null;
    }

    private static string IssuuCookies(SavedAccount account)
    {
        if (account == null) return null;
        if (account is not { Enabled: true, Provider: Issuu }) throw new IOException("Select an enabled Issuu account.");
        return ReadSavedPublicationSession(account) ??
            throw new IOException("Sign in to Issuu in your browser and update this account with the session cookies.");
    }

    private async Task CheckIssuu(SavedAccount account, CancellationToken token)
    {
        using var response = await GetFollowing(new Uri(IssuuOrigin, "home/publisher"), token, (request, address) =>
        {
            if (!IsPostVideoAddress(address, Issuu) || address.Scheme != "https")
                throw new InvalidDataException("Issuu redirected outside its website.");
            if (address.Host == IssuuOrigin.Host) request.Headers.TryAddWithoutValidation("Cookie", IssuuCookies(account));
        });
        if (!response.IsSuccessStatusCode || !MemberLogoutLink.IsMatch(await ReadText(response.Content, token)))
            throw new IOException("Issuu did not confirm the saved browser session.");
        account.EngineStatus = "Member session";
    }

    private async Task<DownloadFile> ResolveQueuedIssuu(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        var pages = ReadQueuedStreamPages(saved, source, page => IsPostVideoAddress(page, Issuu) &&
            IssuuDoc.IsMatch(page.AbsolutePath)).Prepend(saved.FFilePage?.Page)
            .Where(page => IsPostVideoAddress(page, Issuu) && IssuuDoc.IsMatch(page.AbsolutePath)).ToArray();
        if (pages.Select(page => page.AbsolutePath.TrimEnd('/')).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any() ||
            saved.FileAccount?.Matches(account) == false) return null;
        if (pages.Length != 0) source = pages[0];
        else
        {
            var embeds = ReadQueuedStreamPages(saved, source, IsIssuuEmbedPage)
                .GroupBy(page => FilePageValue(IssuuEmbed, page.Fragment), StringComparer.Ordinal).Take(2).ToArray();
            if (embeds.Length != 1) return null;
            source = await ResolveIssuuEmbedPage(embeds[0].First(), token);
            if (source == null) return null;
        }
        if (FileNames.Extension(saved.Name).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            return await ResolveQueuedPublishedFile(saved, source, destination, account, token);
        if (saved.RequiresAccount || account != null && account.Provider != Issuu ||
            !IsIssuuDelivery(saved.Url) || !IsPostVideoAddress(source, Issuu) ||
            saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var publication = await DiscoverIssuu(source, destination, account, true, token);
        var current = publication?.Files.SingleOrDefault(file => file.FFilePage == null && file.Url == saved.Url);
        return await RestorePublicListedFile(saved, current, source, address => IsIssuuDelivery(address) && address == saved.Url, token);
    }

    private async Task<Package> DiscoverIssuu(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Issuu) || account != null && account.Provider != Issuu) return null;
        var route = IssuuDoc.Match(source.AbsolutePath);
        if (!route.Success)
        {
            if (!expand || !IsIssuuEmbedPage(source)) return null;
            var embeddedPage = await ResolveIssuuEmbedPage(source, token);
            if (embeddedPage == null) return null;
            route = IssuuDoc.Match(embeddedPage.AbsolutePath);
        }
        string owner = route.Groups["owner"].Value;
        string doc = route.Groups["doc"].Value;
        string cookie = IssuuCookies(account);
        var page = new Uri(IssuuOrigin, owner + "/docs/" + doc);
        string query = new JavaScriptSerializer().Serialize(new { json = new { type = "user", username = owner, documentName = doc } });
        var publication = await ReadIssuuData(new Uri(IssuuOrigin,
            "api/content-service/public.reader.dynamic?input=" + Uri.EscapeDataString(query)), cookie, token);
        var info = Map(Map(Map(Map(publication, "result"), "data"), "json"), "metadata");
        if (info == null) return null;
        string title = FileNames.Safe(Get(info, "title") ?? doc);
        var output = new Package { Source = source, Destination = destination, Name = title, Account = account };
        if (ArdFlag(info, "downloadable"))
        {
            AddEGalleryFile(output, page, title + ".pdf");
            var file = output.Files[0];
            file.FFilePage = new PublishedFilePage(Issuu, page, account?.Name, null);
            file.RequiresAccount = account != null;
            return output;
        }
        if (!expand) return null;
        var reader = await ReadIssuuData(new Uri("https://publication.issuu.com/" + owner + "/" + doc + "/reader4.json"), null, token);
        if (reader == null) reader = await ReadIssuuData(new Uri("https://reader3.isu.pub/" + owner + "/" + doc + "/reader3_4.json"), null, token);
        var pages = ArdObjects(Map(reader, "document"), "pages");
        for (int index = 0; index < pages.Length; index++)
        {
            var item = pages[index];
            if (ArdFlag(item, "isPagePaywalled")) continue;
            string path = Get(item, "imageUri");
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (!path.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !path.StartsWith("//", StringComparison.Ordinal))
                path = "https://" + path;
            var asset = ReadMediaLink(page, path);
            if (!IsIssuuDelivery(asset)) continue;
            AddEGalleryFile(output, asset, title + " " + (index + 1).ToString("D4") + ".jpg");
        }
        return output.Files.Count == 0 ? null : output;
    }

    private async Task<Uri> ResolveIssuu(Uri page, SavedAccount account, CancellationToken token)
    {
        var route = IssuuDoc.Match(page.AbsolutePath);
        if (!route.Success) return null;
        string cookie = IssuuCookies(account);
        var response = await ReadIssuuData(new Uri(IssuuOrigin, "call/document-page/document-download/" +
            route.Groups["owner"].Value + "/" + route.Groups["doc"].Value), cookie, token);
        var address = ReadMediaLink(page, Get(response, "url"));
        if (!IsIssuuDelivery(address))
            throw new IOException("Issuu did not provide a document download. Check the publisher’s download settings and account access.");
        return address;
    }

    private async Task<Dictionary<string, object>> ReadIssuuData(Uri address, string cookie, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        if (cookie != null && address.Host == IssuuOrigin.Host) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        return Parse(await ReadText(response.Content, token));
    }

    private static bool IsIn91ShortLink(Uri source) =>
        (IsPostVideoAddress(source, "in91vip.win") || IsPostVideoAddress(source, "lnk2.cc")) &&
        In91Code.IsMatch(source.AbsolutePath);

    private async Task<Uri> ReadIn91PublishedTarget(Uri source, CancellationToken token)
    {
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var seen = new HashSet<Uri>();
        var code = page.AbsolutePath.TrimEnd('/').Split('/').Last();
        var canonical = new Uri(page, "/" + code);
        while (seen.Count < 6 && seen.Add(page))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, page);
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is (301 or 302 or 303 or 307 or 308) && response.Headers.Location is { } location)
            {
                var address = ReadMediaLink(page, location.OriginalString);
                if (!IsPublishedFileDelivery(address)) return null;
                if (!IsHost(address, "in91vip.win") && !IsHost(address, "lnk2.cc")) return address;
                if (IsIn91ShortLink(address) && address.AbsolutePath.TrimEnd('/').Split('/').Last() == code)
                {
                    page = address;
                    continue;
                }
            }
            if (page.AbsolutePath.StartsWith("/go/", StringComparison.OrdinalIgnoreCase) &&
                (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound))
                page = canonical;
            else return null;
        }
        return null;
    }

    private async Task<DownloadFile> ResolveQueuedIn91(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.FileAccount != null || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var targets = new[] { saved.Url?.OriginalString, Get(descriptor, "URL"), Get(properties, "URL"),
            Get(descriptor, "directurl"), Get(properties, "directurl") }.Select(DirectHttpAddress)
            .Where(address => IsPublishedFileDelivery(address) && !IsIn91ShortLink(address))
            .GroupBy(address => address.GetLeftPart(UriPartial.Path), StringComparer.Ordinal).Take(2).ToArray();
        if (targets.Length != 1) return null;
        var target = targets[0].First();
        var pages = ReadQueuedStreamPages(saved, source, IsIn91ShortLink)
            .Concat(ReadQueuedDescriptorPages(saved, IsIn91ShortLink))
            .Append(DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink")))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")))
            .Where(IsIn91ShortLink).Distinct().ToArray();
        if (pages.Length == 0 || pages.Select(page => page.AbsolutePath.TrimEnd('/').Split('/').Last())
                .Distinct(StringComparer.Ordinal).Skip(1).Any()) return null;
        string checksum = ReadQueuedChecksum(saved);
        Uri published = null;
        foreach (var page in pages)
        {
            Uri candidate;
            try { candidate = await ReadIn91PublishedTarget(page, token); }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException) { continue; }
            if (candidate == target)
            {
                published = candidate;
                break;
            }
            if (candidate != null && checksum != null && candidate.GetLeftPart(UriPartial.Path) == target.GetLeftPart(UriPartial.Path))
                published ??= candidate;
        }
        if (published == null)
        {
            if (checksum == null) return null;
            foreach (var retained in targets[0].Distinct())
            {
                var package = await DiscoverHttpAttachment(pages[0], retained, destination, token,
                    address => IsPublishedFileDelivery(address) && address.GetLeftPart(UriPartial.Path) ==
                        retained.GetLeftPart(UriPartial.Path), getOnUnsupportedHead: true, allowInline: true);
                var file = package?.Files.SingleOrDefault();
                if (file?.Size != saved.Size || !string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) continue;
                file.RelativeFolder = saved.RelativeFolder;
                return RestoreIdentifiedQueuedFile(saved, file, checksum);
            }
            return null;
        }
        var packages = await DiscoverBundleTargets(new[] { published }, destination, token);
        var matches = packages.SelectMany(package => package.Files).Where(file => !file.RequiresAccount &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) && file.Size == saved.Size &&
            !file.HasEstimatedSize).Take(2).ToArray();
        if (matches.Length != 1) return null;
        matches[0].RelativeFolder = saved.RelativeFolder ?? matches[0].RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, matches[0], checksum);
    }

    private async Task<IReadOnlyList<Package>> DiscoverIRedirects(Uri source, string destination, CancellationToken token)
    {
        bool paste = IsPostVideoAddress(source, IvPaste);
        bool infiDrive = IsPostVideoAddress(source, InfiDrive) && InfiDrivePage.IsMatch(source.AbsolutePath);
        bool redirect = IsIn91ShortLink(source);
        string id = paste && source.AbsolutePath.StartsWith("/v/", StringComparison.OrdinalIgnoreCase) ? source.AbsolutePath.Substring(3).TrimEnd('/') :
            paste && source.AbsolutePath == "/view.php" ? HttpUtility.ParseQueryString(source.Query)["id"] : null;
        if (!(paste && IvPasteId.IsMatch(id ?? "")) && !infiDrive && !redirect) return null;
        var page = paste ? new Uri("https://ivpaste.com/p/" + id) :
            new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var targets = new HashSet<Uri>();
        if (paste || infiDrive)
        {
            var (_, html) = await ReadPublicVideoPost(page, paste ? IvPaste : InfiDrive, token);
            if (html != null && infiDrive)
            {
                html = WebUtility.HtmlDecode(html).Replace("\\\"", "\"").Replace(@"\/", "/");
                foreach (Match item in InfiDriveId.Matches(html))
                    targets.Add(new Uri("https://drive.google.com/file/d/" + item.Groups["value"].Value + "/view"));
                var asset = ReadMediaLink(page, FilePageValue(InfiDriveAsset, html));
                if (asset != null && asset != page) targets.Add(asset);
            }
            else if (html != null)
                foreach (Match link in AlphaEpisodeAnchors.Matches(IvPasteLinks.Match(html).Groups["value"].Value))
                {
                    var address = ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                    if (address != null && !IsHost(address, IvPaste)) targets.Add(address);
                }
        }
        if (redirect && await ReadIn91PublishedTarget(page, token) is { } published) targets.Add(published);
        if (targets.Count == 0 && RequestBrowserLink != null)
        {
            var (address, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(address) && address != page && !IsHost(address, source.Host) &&
                (!redirect || !IsHost(address, "in91vip.win") && !IsHost(address, "lnk2.cc"))) targets.Add(address);
        }
        return targets.Count == 0 ? null : await DiscoverBundleTargets(targets, destination, token);
    }
}
