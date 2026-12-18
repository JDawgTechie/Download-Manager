using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string NitroFlare = "nitroflare.com";
    private const string NonkTube = "nonktube.com";
    private static readonly Uri NitroOrigin = new("https://nitroflare.com/");
    private static readonly Regex NitroFilePath = new(@"\A/(?:view|watch)/(?<id>[a-z0-9]{1,64})(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NitroFolderPath = new(@"\A/folder/(?<user>[0-9]+)/(?<folder>[a-z0-9=]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NonkWatch = new(@"\A/video/[a-z0-9-]+/?\z", RegexOptions.IgnoreCase);
    private static readonly string[] RedirectPathDomains = { "2ch.io", "anon.click", "relinker.org" };
    private static readonly string[] RedirectQueryDomains =
        { "anonym.to", "hiderefer.com", "blankrefer.com", "lolinez.com", "nullrefer.com", "redirect.am", "href.li" };

    private static bool IsNitroHost(Uri address) => IsPostVideoAddress(address, NitroFlare) ||
        IsPostVideoAddress(address, "nitroflare.net") || IsPostVideoAddress(address, "nitro.download");

    private static string NitroId(Uri address) => IsNitroHost(address) ? NitroFilePath.Match(address.AbsolutePath).Groups["id"].Value : "";
    private static bool IsNonkWatch(Uri address) => IsPostVideoAddress(address, NonkTube) && NonkWatch.IsMatch(address.AbsolutePath);

    private async Task<Dictionary<string, object>> ReadNitroApi(string action, string query, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(NitroOrigin, "api/v2/" + action + "?" + query));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("NitroFlare is limiting requests. Try again later.");
        if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
            throw new IOException("NitroFlare rejected the API request.");
        if (!response.IsSuccessStatusCode) return null;
        string body = (await ReadText(response.Content, token)).TrimStart();
        if (!body.StartsWith("{", StringComparison.Ordinal)) return null;
        var payload = Parse(body);
        if (string.Equals(Get(payload, "type"), "error", StringComparison.OrdinalIgnoreCase)) return null;
        return Map(payload, "result");
    }

    private static string NitroAccountQuery(SavedAccount account)
    {
        string login = account.Name?.Trim().ToLowerInvariant() ?? "";
        string password = account.Secret() ?? "";
        if (login.Length == 0 || password.Length == 0)
            throw new IOException("Enter the NitroFlare account email and password or account key.");
        return "user=" + Uri.EscapeDataString(login) + "&premiumKey=" + Uri.EscapeDataString(password);
    }

    private async Task CheckNitroAccount(SavedAccount account, CancellationToken token)
    {
        var info = await ReadNitroApi("getKeyInfo", NitroAccountQuery(account), token);
        string state = Get(info, "status");
        if (string.IsNullOrEmpty(state)) throw new IOException("NitroFlare did not accept the saved account.");
        account.EngineStatus = state.Equals("active", StringComparison.OrdinalIgnoreCase) ? "Premium account" : "Free account";
        account.EngineTraffic = Number(info, "trafficLeft");
    }

    private static void AddNitroFile(Package package, Uri address, Dictionary<string, object> item)
    {
        string id = NitroId(address);
        string name = Get(item, "name") ?? (address.Segments.Length > 3 ? Uri.UnescapeDataString(address.Segments.Last().Trim('/')) : id);
        long? size = Number(item, "size") ?? ParseDataHuSize(Get(item, "size"));
        AddEGalleryFile(package, address, FileNames.Safe(name), size);
        string md5 = Get(item, "md5");
        var file = package.Files.Last();
        if (md5 is { Length: 32 } && md5.All(Uri.IsHexDigit)) file.Checksum = md5;
        BindFileToAccount(file, package.Account);
        bool memberOnly = string.Equals(Get(item, "premiumOnly"), "true", StringComparison.OrdinalIgnoreCase);
        file.RequiresAccount = memberOnly || package.Account != null;
        file.HttpPolicy = file.RequiresAccount
            ? new SavedHttpPolicy(true, true, 0)
            : new SavedHttpPolicy(false, false, 0, MaximumChunks: 1, MaximumActiveFiles: 1);
    }

    private async Task<Package> DiscoverNitroFlare(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsNitroHost(source) || account != null && account.Provider != NitroFlare) return null;
        string id = NitroId(source);
        var folder = NitroFolderPath.Match(source.AbsolutePath);
        if (id.Length == 0 && !folder.Success) return null;
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (id.Length > 0)
        {
            var data = await ReadNitroApi("getFileInfo", "files=" + Uri.EscapeDataString(id), token);
            var item = Map(Map(data, "files"), id);
            if (!string.Equals(Get(item, "status"), "online", StringComparison.OrdinalIgnoreCase)) return null;
            AddNitroFile(package, new Uri(NitroOrigin, "view/" + id), item);
            package.Name = package.Files[0].Name;
            return package;
        }

        string folderId = folder.Groups["folder"].Value;
        package.Name = FileNames.Safe(folderId);
        var jar = new CookieContainer();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var endpoint = new Uri(NitroOrigin, "ajax/folder.php");
        for (int page = 1; page <= 1000; page++)
        {
            var fields = new Dictionary<string, string>
            {
                ["userId"] = folder.Groups["user"].Value, ["folder"] = folderId,
                ["perPage"] = "100", ["page"] = page.ToString(CultureInfo.InvariantCulture)
            };
            var (_, body) = await ReadScopedMemberPage(NitroOrigin, endpoint, jar, token, fields, "NitroFlare");
            if (body == null || !body.TrimStart().StartsWith("{", StringComparison.Ordinal)) break;
            var listing = Parse(body);
            if (page == 1) package.Name = FileNames.Safe(Get(listing, "name") ?? folderId);
            var files = ArdObjects(listing, "files");
            int previousCount = seen.Count;
            foreach (var entry in files)
            {
                var address = ReadMediaLink(NitroOrigin, Get(entry, "url"));
                string fileId = NitroId(address);
                if (fileId.Length == 0 || !seen.Add(fileId)) continue;
                AddNitroFile(package, address, entry);
            }
            if (files.Length == 0 || seen.Count == previousCount ||
                Number(listing, "total") is long total && page * 100L >= total ||
                Number(listing, "total") == null && files.Length < 100) break;
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<HttpResponseMessage> OpenNitroFlare(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, NitroFlare);
        string id = NitroId(file.Url);
        string query = "file=" + Uri.EscapeDataString(id);
        if (account?.Provider == NitroFlare) query += "&" + NitroAccountQuery(account);
        var ticket = await ReadNitroApi("getDownloadLink", query, token);
        var delivery = ReadMediaLink(NitroOrigin, Get(ticket, "url"));
        if (delivery == null && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(new Uri(NitroOrigin, "view/" + id), token);
            if (IsPublishedFileDelivery(selected) && IsNitroHost(selected) && NitroId(selected).Length == 0)
                delivery = selected;
        }
        if (delivery == null) throw new IOException("Complete the NitroFlare download step in your browser and supply the direct link.");
        return await OpenKFileDelivery(file, delivery, range, token, file.Url);
    }

    private async Task<DownloadFile> ResolveQueuedNitroFlare(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account?.Provider != NitroFlare) return null;
        var page = NitroId(file.Url).Length > 0 ? file.Url : IsNitroHost(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverNitroFlare(page, destination, account, token);
        bool folder = NitroFolderPath.IsMatch(page.AbsolutePath);
        var matches = package?.Files.Where(item => (!folder || file.Size is > 0 && !file.HasEstimatedSize &&
            string.Equals(file.Name, item.Name, StringComparison.OrdinalIgnoreCase)) && (file.Size is not > 0 || file.Size == item.Size))
            .Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var replacement = matches[0];
        string checksum = QueuedChecksum(file, ReadQueuedProperties(file));
        if (checksum != null && replacement.Checksum != null &&
            !checksum.Equals(replacement.Checksum, StringComparison.OrdinalIgnoreCase)) return null;
        replacement.Checksum ??= checksum;
        replacement.RelativeFolder = file.RelativeFolder ?? replacement.RelativeFolder;
        return replacement;
    }

    private static Uri ReadRedirectLink(Uri source)
    {
        if (!IsNnmRelay(source)) return null;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var current = source;
        while (visited.Count < 8 && visited.Add(current.AbsoluteUri))
        {
            var next = ReadNnmTarget(current);
            if (next == null || !IsNnmRelay(next)) return next;
            current = next;
        }
        return null;
    }

    private static bool IsNnmRelay(Uri address) =>
        RedirectQueryDomains.Any(site => IsPostVideoAddress(address, site)) ||
        RedirectPathDomains.Any(site => IsPostVideoAddress(address, site));

    private static Uri ReadNnmTarget(Uri source)
    {
        bool query = RedirectQueryDomains.Any(site => IsPostVideoAddress(source, site)) &&
            (!IsPostVideoAddress(source, "redirect.am") || source.Query.Length > 1);
        string segment = query ? source.Query : source.PathAndQuery;
        if (segment.Length <= 1) return null;
        string value = segment.Substring(1);
        if (value.IndexOf("://", StringComparison.Ordinal) < 0) value = Uri.UnescapeDataString(value);
        if (value.Length == 0 || value.Any(char.IsControl) || value.Contains('\\')) return null;
        if (value.IndexOf("://", StringComparison.Ordinal) < 0) value = source.Scheme + "://" + value.TrimStart('/');
        if (!Uri.TryCreate(value + source.Fragment, UriKind.Absolute, out var target) || !IsPublicBundleTarget(target)) return null;
        return target;
    }

    private async Task<DownloadFile> ResolveQueuedNnm(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        bool exactSize = saved.Size is > 0 && !saved.HasEstimatedSize;
        string checksum = ReadQueuedChecksum(saved);
        if (saved.RequiresAccount || !exactSize && checksum == null) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var retained = ReadSavedCrawlerValues(descriptor, properties, "URL", "url", "mainlink", "URL_CONTENT",
            "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER").Select(DirectHttpAddress).Where(IsNnmRelay);
        var relays = ReadQueuedStreamPages(saved, source, IsNnmRelay).Concat(retained)
            .GroupBy(address => address.AbsoluteUri, StringComparer.Ordinal).Select(group => group.First())
            .Select(relay => (Relay: relay, Target: ReadRedirectLink(relay))).ToArray();
        if (relays.Any(item => !IsPublishedFileDelivery(item.Target))) return null;
        var targets = relays.GroupBy(item => item.Target.AbsoluteUri, StringComparer.Ordinal).Take(2).ToArray();
        if (targets.Length != 1) return null;
        var (relay, target) = targets[0].First();
        var deliveryAddresses = ReadSavedCrawlerValues(descriptor, properties, "URL", "url").Select(DirectHttpAddress)
            .Prepend(DirectHttpAddress(saved.Url?.OriginalString))
            .Where(address => IsPublishedFileDelivery(address) && !IsNnmRelay(address))
            .GroupBy(address => address.AbsoluteUri, StringComparer.Ordinal).Select(group => group.First()).Take(2).ToArray();
        if (deliveryAddresses.Length > 1) return null;
        var oldDelivery = deliveryAddresses.SingleOrDefault() ?? DirectHttpAddress(saved.Url?.OriginalString);
        bool savedRelay = IsNnmRelay(oldDelivery) && ReadRedirectLink(oldDelivery)?.AbsoluteUri == target.AbsoluteUri;
        bool MatchesDelivery(Uri address) => oldDelivery == null || savedRelay
            ? exactSize && savedRelay || checksum != null && address.AbsoluteUri == target.AbsoluteUri
            : IsSameRelayTarget(address, oldDelivery, allowRefreshedTarget: checksum != null);
        var packages = await DiscoverPackagesCore(target, destination, null, null, token, expandModSources: false);
        var matches = packages.SelectMany(package => package.Files).Where(file =>
            !file.RequiresAccount && IsPublishedFileDelivery(file.Url) && MatchesDelivery(file.Url) &&
            string.Equals(saved.Name, file.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1) return null;
        matches[0].RelativeFolder = saved.RelativeFolder ?? matches[0].RelativeFolder;
        if (exactSize && matches[0].Size == saved.Size && !matches[0].HasEstimatedSize)
            return RestoreIdentifiedQueuedFile(saved, matches[0], checksum);
        if (matches[0].Url.AbsoluteUri != target.AbsoluteUri || matches[0].Hls != null || matches[0].Dash != null) return null;
        return await RestorePublicListedFile(saved, matches[0], relay, address => address?.AbsoluteUri == target.AbsoluteUri, token,
            allowUnknownSize: checksum != null);
    }

    private async Task<(Uri Page, string Title, Uri Media)> ReadNonkTube(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), NonkTube, token);
        if (html == null || !IsNonkWatch(page)) return default;
        var media = HPublishedVideo(page, html).FirstOrDefault();
        return (page, EGalleryTitle(page, html), media);
    }

    private async Task<Package> DiscoverNonkTube(Uri source, string destination, CancellationToken token)
    {
        if (!IsNonkWatch(source)) return null;
        var (page, title, media) = await ReadNonkTube(source, token);
        if (media == null) return null;
        string extension = FileNames.Extension(media.AbsolutePath);
        if (extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            return await DiscoverHlsPackage(source, media, title, destination, token, page);
        var package = new Package { Source = source, Name = title, Destination = destination };
        AddEGalleryFile(package, page, title + extension);
        return package;
    }

    private async Task<HttpResponseMessage> OpenNonkTube(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, _, media) = await ReadNonkTube(file.Url, token);
        if (media == null) throw new IOException("NonkTube did not publish the selected video.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
