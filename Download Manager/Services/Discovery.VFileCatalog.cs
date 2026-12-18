using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Vikingfile = "vikingfile.com";
    private const string Vimm = "vimm.net";
    private static readonly Uri VikingOrigin = new("https://vikingfile.com/");
    private static readonly Uri VimmOrigin = new("https://vimm.net/");
    private static readonly string[] VikingDomains = { Vikingfile, "vik1ngf1le.online", "vikingf1le.us.to", "vik1ngfile.site" };
    private static readonly Regex VikingPath = Route(@"/f/[a-zA-Z0-9]{10}");
    private static readonly Regex VimmPath = Route(@"/vault/(?<value>[0-9]{1,12})");
    private static readonly Regex VimmId = new(@"\A[0-9]{1,12}\z", RegexOptions.CultureInvariant);
    private static readonly Regex VikingName = new("""\bid=["']filename["'][^>]*>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VikingSize = new("""\bid=["']size["'][^>]*>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VimmListing = new("""\b(?:const|var|let)\s+(?:allMedia|media)\s*=\s*(?<value>\[[\s\S]*?\])\s*;""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VimmDownloadRoot = new("""["'](?<value>https://(?:download|dl)[0-9]+\.vimm\.net/[^"'<>]*)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VimmOption = new("""<option\b[^>]*value=["'](?<id>[0-9]+)["'][^>]*>\s*(?<label>[^<]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VimmFormatSelect = new("""<select\b[^>]*id=["']dl_format["'][^>]*>(?<value>[\s\S]*?)</select>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static bool IsVikingSource(Uri source) => VikingDomains.Any(host => IsPostVideoAddress(source, host)) &&
        VikingPath.IsMatch(source.AbsolutePath);

    private static bool IsVikingDelivery(Uri asset) => IsPublishedFileDelivery(asset) && !IsVikingSource(asset) &&
        VikingDomains.Any(host => IsHost(asset, host));

    private async Task<CookieContainer> OpenVikingAccount(SavedAccount account, CancellationToken token)
    {
        var session = SCookies(account, VikingOrigin, Vikingfile);
        if (session.Count == 0) throw new IOException("Sign in to Vikingfile in your browser and enter the session cookies.");
        var (_, profile) = await ReadScopedMemberPage(VikingOrigin, new Uri(VikingOrigin, "account"), session, token, siteName: Vikingfile);
        if (!VideoMemberSignOut.IsMatch(profile) || ShareChallenge.IsMatch(profile))
            throw new IOException("Vikingfile did not confirm the saved browser session.");
        account.EngineStatus = "Signed in";
        return session;
    }

    private async Task<(Uri Page, Uri Asset, string Name, long? Size)> ReadVikingFile(Uri source, SavedAccount account, CancellationToken token)
    {
        if (!IsVikingSource(source) || account != null && account is not { Enabled: true, Provider: Vikingfile }) return default;
        var session = account == null ? new CookieContainer() : await OpenVikingAccount(account, token);
        var url = new Uri(VikingOrigin, source.AbsolutePath);
        var (page, html) = await ReadScopedMemberPage(VikingOrigin, url, session, token, siteName: Vikingfile);
        string name = FilePageValue(VikingName, html);
        if (name.Length == 0 || !IsVikingSource(page)) return default;
        var direct = ShareChallenge.IsMatch(html) ? null :
            PublishedVideoDownloadLinks(page, html).Select(link => link.Address).FirstOrDefault(IsVikingDelivery);
        return (page, direct, name, ReadPublishedSize(FilePageValue(VikingSize, html)));
    }

    private async Task<Package> DiscoverVikingFile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var (page, _, name, size) = await ReadVikingFile(source, account, token);
        if (page == null) return null;
        var package = new Package { Source = page, Name = FileNames.Safe(name), Destination = destination, Account = account };
        AddEGalleryFile(package, page, name, size);
        BindFileToAccount(package.Files[0], account);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, true, 0);
        return package;
    }

    private async Task<HttpResponseMessage> OpenVikingFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        if (file.FileAccount?.Matches(account) == false ||
            file.RequiresAccount && account is not { Enabled: true, Provider: Vikingfile })
            throw new IOException("Select the saved Vikingfile account for this file.");
        var (page, asset, name, size) = await ReadVikingFile(file.Url, file.RequiresAccount ? account : null, token);
        if (page == null || FileNames.Safe(name) != file.Name || file.Size.HasValue && size.HasValue && file.Size != size)
            throw new IOException("Vikingfile no longer lists the matching file.");
        if (asset == null && allowBrowser && RequestBrowserLink != null) (asset, _) = await RequestBrowserLink(page, token);
        if (!IsVikingDelivery(asset)) throw new IOException("Complete Vikingfile's download steps and provide its file link.");
        return await OpenAdditionalUFile(file, page, asset, IsVikingDelivery, range, token);
    }

    private static Uri VimmCanonical(Uri source)
    {
        if (!IsPostVideoAddress(source, Vimm)) return null;
        string id = FilePageValue(VimmPath, source.AbsolutePath);
        if (source.AbsolutePath.TrimEnd('/') == "/vault")
        {
            var query = HttpUtility.ParseQueryString(source.Query);
            if (query["p"] == "play") id = query["id"];
        }
        return VimmId.IsMatch(id ?? "") ? new Uri(VimmOrigin, "vault/" + id) : null;
    }

    private static string VimmTitle(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        try
        {
            string decoded = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(text));
            if (decoded.Any(char.IsControl)) return text;
            return decoded;
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException) { return text; }
    }

    private sealed record VimmMedia(string Id, string Name, long? Size, string Format, bool Alternate);

    private static long? VimmArchivedLength(Dictionary<string, object> row, string field)
    {
        long? kib = Number(row, field);
        return kib is > 0 and <= long.MaxValue / 1024 ? kib * 1024 : null;
    }

    private static bool IsVimmDelivery(Uri address) => IsPublishedFileDelivery(address) && IsHost(address, Vimm) &&
        (address.Host.StartsWith("dl", StringComparison.Ordinal) || address.Host.StartsWith("download", StringComparison.Ordinal));

    private async Task<(Uri Page, Uri Server, string Title, List<VimmMedia> Media)> ReadVimmMedia(Uri source, CancellationToken token)
    {
        var canonical = VimmCanonical(source);
        if (canonical == null) return default;
        var (page, html) = await ReadPublicVideoPost(canonical, Vimm, token);
        if (html == null || ShareChallenge.IsMatch(html) ||
            html.IndexOf(">Download unavailable", StringComparison.OrdinalIgnoreCase) >= 0) return default;
        string data = VimmListing.Match(html).Groups["value"].Value;
        if (data.Length == 0) return default;
        var serializer = new JavaScriptSerializer { MaxJsonLength = Math.Max(data.Length, 2097152) };
        var rows = (serializer.DeserializeObject(data) as object[])?.OfType<Dictionary<string, object>>().ToArray();
        if (rows == null || rows.Length == 0) return default;
        string formats = VimmFormatSelect.Match(html).Groups["value"].Value;
        var labels = VimmOption.Matches(formats).Cast<Match>().Take(2).Select(option =>
            FileNames.Safe(WebUtility.HtmlDecode(option.Groups["label"].Value.Trim()))).ToArray();
        var media = new List<VimmMedia>();
        foreach (var item in rows)
        {
            string id = Get(item, "ID");
            string title = VimmTitle(Get(item, "GoodTitle"));
            if (!VimmId.IsMatch(id ?? "") || title.Length == 0) continue;
            long? alternateSize = VimmArchivedLength(item, "AltZipped");
            bool alternate = rows.Length == 1 && labels.Length == 2 && alternateSize.HasValue;
            media.Add(new VimmMedia(id, title, VimmArchivedLength(item, "Zipped"), alternate ? labels[0] : "", false));
            if (alternate) media.Add(new VimmMedia(id, title, alternateSize, labels[1], true));
        }
        var server = ReadMediaLink(page, FilePageValue(VimmDownloadRoot, html));
        return (page, IsVimmDelivery(server) ? server : null, EGalleryTitle(page, html), media);
    }

    private async Task<Package> DiscoverVimm(Uri source, string destination, CancellationToken token)
    {
        var (page, server, title, media) = await ReadVimmMedia(source, token);
        if (server == null || media.Count == 0) return null;
        var package = new Package { Source = page, Name = title, Destination = destination };
        foreach (var item in media.GroupBy(row => (row.Id, row.Alternate)).Select(group => group.First()))
        {
            string name = item.Format.Length == 0 ? item.Name : $"{item.Name} ({item.Format})";
            var address = new UriBuilder(page) { Fragment = "media=" + item.Id + (item.Alternate ? "&alt=1" : "") }.Uri;
            AddEGalleryFile(package, address, name + ".zip", item.Size);
            package.Files.Last().HasEstimatedSize = item.Size.HasValue;
            package.Files.Last().HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumActiveFiles: 1, ProbeRanges: false, MaximumChunks: 1);
        }
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedVFileCatalog(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (file.HasSegmentedMedia || file.FileAccount?.Matches(account) == false ||
            file.RequiresAccount && account is not { Enabled: true }) return null;
        try
        {
            var properties = ReadQueuedProperties(file);
            bool IsPage(Uri address) => VimeoCanonical(address) != null || IsVikingSource(address) ||
                IsVipissySource(address) || VimmCanonical(address) != null;
            var original = DirectHttpAddress(Get(properties, "originalurl"));
            var page = IsPage(file.Url) ? file.Url : IsPage(original) ? original : source;
            if (IsVimeoPro(page) && IsPublishedFileDelivery(file.Url) && file.Size is > 0 && !file.HasEstimatedSize)
            {
                var portfolio = await DiscoverVimeoPortfolio(page, destination, account, token);
                var files = portfolio?.SelectMany(entry => entry.Files).Where(item =>
                    string.Equals(item.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
                    (!item.Size.HasValue || item.Size == file.Size)).Take(2).ToArray();
                return files?.Length == 1 ? await ProbeQueuedFile(file, files[0],
                    (item, range, cancel) => OpenVimeoVideo(item, account, range, cancel), token, file.Url) : null;
            }
            if (!IsPage(page)) return null;
            Package package;
            if (VimeoCanonical(page) != null) package = await DiscoverVimeoVideo(page, destination, account, token);
            else if (IsVikingSource(page)) package = await DiscoverVikingFile(page, destination, account, token);
            else if (IsVipissySource(page)) package = await DiscoverVipissy(page, destination, account, token);
            else package = account == null ? await DiscoverVimm(page, destination, token) : null;
            if (package == null) return null;

            string media = Get(properties, "media_id");
            bool vimm = VimmCanonical(page) != null;
            var matches = package.Files.Where(item =>
            {
                if (vimm && VimmId.IsMatch(media ?? ""))
                {
                    var selection = HttpUtility.ParseQueryString(item.Url.Fragment.TrimStart('#'));
                    return selection["media"] == media &&
                        (selection["alt"] == "1") == (int.TryParse(Get(properties, "format_id"), out int format) && format != 0);
                }
                return string.Equals(item.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
                    (page != file.Url || file.Url.Fragment.Length == 0 || file.Url.Fragment == item.Url.Fragment);
            }).Take(2).ToArray();
            if (matches.Length != 1) return null;
            var current = matches[0];
            current.RelativeFolder = file.RelativeFolder;
            if (vimm && VimmId.IsMatch(media ?? "")) current.Name = file.Name;
            if ((page == file.Url || vimm && VimmId.IsMatch(media ?? "")) &&
                RestoreIdentifiedQueuedFile(file, current, QueuedChecksum(file, properties)) is { } restored) return restored;
            if (vimm) return null;
            return await ProbeQueuedFile(file, current, (item, range, cancel) =>
                IsVikingSource(page) ? OpenVikingFile(item, account, range, cancel, allowBrowser: false) :
                IsVipissySource(page) ? OpenVipissy(item, account, range, cancel) : OpenVimeoVideo(item, account, range, cancel),
                token, page != file.Url && !IsPage(file.Url) && IsPublishedFileDelivery(file.Url) ? file.Url : null);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or TimeoutException or HttpRequestException or ArgumentException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> OpenVimm(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, server, _, media) = await ReadVimmMedia(file.Url, token);
        var selection = HttpUtility.ParseQueryString(file.Url.Fragment.TrimStart('#'));
        var item = media?.FirstOrDefault(row => row.Id == selection["media"] && row.Alternate == (selection["alt"] == "1"));
        if (server == null || item == null || file.HasEstimatedSize && file.Size.HasValue && file.Size != item.Size)
            throw new IOException("Vimm's Lair no longer offers the matching file.");
        var download = new UriBuilder(server);
        var query = HttpUtility.ParseQueryString(download.Query);
        query["mediaId"] = item.Id;
        if (item.Alternate) query["alt"] = "1";
        download.Query = query.ToString();
        return await OpenAdditionalUFile(file, page, download.Uri, IsVimmDelivery, range, token);
    }
}
