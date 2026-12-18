using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] LibGenDomains =
    {
        "libgen.li", "libgen.ee", "libgen.gs", "libgen.lc", "libgen.rocks", "libgen.org", "libgen.vg", "libgen.io",
        "gen.lib.rus.ec", "booksdl.org", "libgen.pm", "libgen.rs", "libgen.is", "libgen.st", "libgen.fun",
        "libgen.la", "libgen.bz", "libgen.gl", "llhlf.com"
    };

    private static readonly Regex LibGenMd5 = new(@"\A[a-f0-9]{32}\z", RegexOptions.IgnoreCase);
    private static readonly Regex LibGenOldAds = new(@"\A/ads(?<hash>[a-f0-9]{32})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LibGenDownloadSection = new(
        """\bid\s*=\s*["']download["'][^>]*>\s*<h2\b[^>]*>\s*<a\b[^>]*\bhref\s*=\s*["'](?<url>[^"']+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex LibGenExtension = new(@"\A[a-z0-9]{1,10}\z", RegexOptions.IgnoreCase);
    private static readonly Regex LibGenIdentifier = new(@"\A[0-9]{1,20}\z");

    private static string LibGenSite(Uri address) => LibGenDomains.FirstOrDefault(domain => IsPostVideoAddress(address, domain));

    private static string LibGenHash(Uri address)
    {
        string hash = HttpUtility.ParseQueryString(address.Query)["md5"];
        if (LibGenMd5.IsMatch(hash ?? "")) return hash.ToLowerInvariant();
        return LibGenOldAds.Match(address.AbsolutePath).Groups["hash"].Value.ToLowerInvariant();
    }

    private static bool IsLibGenDirect(Uri address) => address.AbsolutePath.Equals("/get.php", StringComparison.OrdinalIgnoreCase) ||
        address.AbsolutePath.StartsWith("/comics/", StringComparison.OrdinalIgnoreCase);

    private static bool IsLibGenFile(Uri address) => LibGenSite(address) != null &&
        (IsLibGenDirect(address) || LibGenHash(address).Length > 0 ||
            address.AbsolutePath.Equals("/file.php", StringComparison.OrdinalIgnoreCase) &&
            LibGenIdentifier.IsMatch(HttpUtility.ParseQueryString(address.Query)["id"] ?? ""));

    private async Task<Package> DiscoverLibGen(Uri source, string destination, CancellationToken token)
    {
        string site = LibGenSite(source);
        if (site == null || source.AbsolutePath == "/") return null;

        var page = JPublicAddress(source);
        string id = HttpUtility.ParseQueryString(page.Query)["id"];
        var package = new Package { Source = source, Destination = destination, Name = site };
        if (LibGenIdentifier.IsMatch(id ?? ""))
        {
            if (page.AbsolutePath.Equals("/series.php", StringComparison.OrdinalIgnoreCase))
            {
                var series = (await ReadLibGenRecords(page, "s", "ids", id, token)).FirstOrDefault();
                var editions = Map(series, "editions");
                if (editions == null) return null;
                package.Name = FileNames.Safe(Get(series, "title") ?? Get(series, "name") ?? site);
                var seen = new HashSet<Uri>();
                foreach (string editionId in editions.Keys.Where(value => LibGenIdentifier.IsMatch(value)))
                    await AddLibGenEdition(package, page, editionId, seen, token);
                return package.Files.Count == 0 ? null : package;
            }
            if (page.AbsolutePath.Equals("/edition.php", StringComparison.OrdinalIgnoreCase))
            {
                await AddLibGenEdition(package, page, id, new HashSet<Uri>(), token);
                return package.Files.Count == 0 ? null : package;
            }
        }
        if (IsLibGenDirect(page))
        {
            var direct = await DiscoverHttpAttachment(source, page, destination, token, IsPublishedFileDelivery, getOnUnsupportedHead: true);
            if (direct != null) direct.Files[0].Checksum = LibGenHash(page) is { Length: 32 } hash ? hash : null;
            return direct;
        }

        string checksum = LibGenHash(page);
        bool fileById = page.AbsolutePath.Equals("/file.php", StringComparison.OrdinalIgnoreCase) && LibGenIdentifier.IsMatch(id ?? "");
        if (checksum.Length > 0 || fileById)
        {
            var rows = await ReadLibGenRecords(page, "f", fileById ? "ids" : "md5", fileById ? id : checksum, token);
            var record = rows.FirstOrDefault(row => checksum.Length == 0 || string.Equals(LibGenValue(row, "md5"), checksum, StringComparison.OrdinalIgnoreCase));
            if (record != null) AddLibGenRecord(package, page, record, checksum);
            if (package.Files.Count == 0 && checksum.Length > 0)
            {
                var info = await ReadLibGenDelivery(page, token);
                if (info != null) AddLibGenRecord(package, page, null, checksum);
            }
            if (package.Files.Count > 0)
            {
                package.Name = Path.GetFileNameWithoutExtension(package.Files[0].Name);
                return package;
            }
            return null;
        }

        var (landing, html) = await ReadPublicVideoPost(page, site, token);
        if (html == null) return null;
        Uri published = ReadMediaLink(landing, LibGenDownloadSection.Match(html).Groups["url"].Value);
        if (published == null) return null;
        return await DiscoverHttpAttachment(source, published, destination, token, IsPublishedFileDelivery, getOnUnsupportedHead: true);
    }

    private async Task AddLibGenEdition(Package package, Uri page, string id, HashSet<Uri> seen, CancellationToken token)
    {
        var edition = (await ReadLibGenRecords(page, "e", "ids", id, token)).FirstOrDefault();
        if (Map(edition, "files") is not { } files) return;
        if (package.Files.Count == 0 && Get(edition, "title") is { Length: > 0 } title) package.Name = FileNames.Safe(title);
        foreach (var row in files.Values.OfType<Dictionary<string, object>>())
        {
            string hash = LibGenValue(row, "md5") ?? "";
            if (!LibGenMd5.IsMatch(hash) || !seen.Add(LibGenLanding(page, hash))) continue;
            AddLibGenRecord(package, page, row, hash);
        }
    }

    private static Uri LibGenLanding(Uri source, string hash) => new(source, "/ads.php?md5=" + hash.ToLowerInvariant());

    private static string LibGenValue(Dictionary<string, object> record, string field)
    {
        if (record == null) return null;
        foreach (string key in record.Keys)
            if (string.Equals(key, field, StringComparison.OrdinalIgnoreCase)) return Get(record, key);
        return null;
    }

    private static void AddLibGenRecord(Package package, Uri page, Dictionary<string, object> record, string fallbackHash)
    {
        string hash = LibGenValue(record, "md5") ?? fallbackHash;
        if (!LibGenMd5.IsMatch(hash)) return;
        string name = LibGenValue(record, "locator")?.Replace('\\', '/').Split('/').Last();
        string extension = LibGenValue(record, "extension") ?? "";
        if (string.IsNullOrWhiteSpace(name)) name = LibGenValue(record, "title") ?? hash;
        name = FileNames.Safe(name);
        if (LibGenExtension.IsMatch(extension) && !name.EndsWith("." + extension, StringComparison.OrdinalIgnoreCase))
            name += "." + extension;
        else if (Path.GetExtension(name).Length == 0 && extension.Length == 0) name += ".pdf";
        long? size = long.TryParse(LibGenValue(record, "filesize"), out long bytes) && bytes >= 0 ? bytes : null;
        AddEGalleryFile(package, LibGenLanding(page, hash), name, size);
        package.Files.Last().Checksum = hash.ToLowerInvariant();
    }

    private async Task<Dictionary<string, object>[]> ReadLibGenRecords(Uri page, string kind, string selector, string value, CancellationToken token)
    {
        var address = new Uri(page, "/json.php?object=" + kind + "&addkeys=*&" + selector + "=" + Uri.EscapeDataString(value));
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return Array.Empty<Dictionary<string, object>>();
        string text = (await ReadText(response.Content, token)).TrimStart();
        if (text.StartsWith("[", StringComparison.Ordinal)) return ArdObjects(Parse("{\"items\":" + text + "}"), "items");
        if (!text.StartsWith("{", StringComparison.Ordinal)) return Array.Empty<Dictionary<string, object>>();
        var payload = Parse(text);
        if (payload.TryGetValue(value, out var selected) && selected is Dictionary<string, object> record) return new[] { record };
        return payload.Values.OfType<Dictionary<string, object>>().ToArray();
    }

    private async Task<Uri> ReadLibGenDelivery(Uri source, CancellationToken token)
    {
        if (IsLibGenDirect(source)) return source;
        string site = LibGenSite(source);
        string checksum = LibGenHash(source);
        var start = checksum.Length > 0 ? LibGenLanding(source, checksum) : source;
        var (page, html) = await ReadPublicVideoPost(start, site, token);
        if (html == null) return null;
        return LCatalogLink.Matches(html).Cast<Match>()
            .Select(match => ReadMediaLink(page, match.Groups["url"].Value))
            .FirstOrDefault(address => address != null && LibGenSite(address) != null &&
                (IsLibGenDirect(address) && (checksum.Length == 0 || LibGenHash(address) == checksum) ||
                 address.Host.StartsWith("download.", StringComparison.OrdinalIgnoreCase)))
            ?? ReadMediaLink(page, LibGenDownloadSection.Match(html).Groups["url"].Value);
    }

    private async Task<HttpResponseMessage> OpenLibGen(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var delivery = await ReadLibGenDelivery(JPublicAddress(file.Url), token);
        if (delivery == null) throw new IOException("The library did not publish a download address for this file.");
        return await OpenKFileDelivery(file, delivery, range, token);
    }

    private async Task<DownloadFile> ResolveQueuedLibGen(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        Uri address = IsLibGenFile(file.Url) ? file.Url : source;
        if (!IsLibGenFile(address)) return null;
        var package = await DiscoverLibGen(address, destination, token);
        var candidate = package?.Files.SingleOrDefault();
        return RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file));
    }
}
