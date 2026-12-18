using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Wrzuta = "wrzuta.net";
    internal const string WuShare = "wushare.com";
    private static readonly Uri WrzutaHome = new("https://wrzuta.net/");
    private static readonly Uri WrzutaApi = new("https://api.wrzuta.net/apiJD2/");
    private static readonly Uri WuShareHome = new("https://wushare.com/");
    private static readonly Regex WrzutaFile = Route(@"/file/(?<value>[a-zA-Z0-9]{20})(?:/[^/]+)?");
    private static readonly Regex WrzutaFolder = Route(@"/folder/(?<value>[a-zA-Z0-9]{12})");
    private static readonly Regex WrzutaTable = new("""<tbody\b[^>]*class\s*=\s*["'][^"']*\btable-border-bottom-0\b[^"']*["'][^>]*>(?<rows>.*?)</tbody>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex WuShareFile = Route(@"/file/[a-zA-Z0-9]{1,80}");
    private static readonly Regex WuFileMetadata = new(
        """<span\b[^>]*class\s*=\s*["']fn["'][^>]*>(?<name>[^<]+)</span>\s*\(\s*<span\b[^>]*class\s*=\s*["']cb["'][^>]*>(?<size>[0-9]+)</span>\s*\)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WuShareStatus = new("""\bclass\s*=\s*["']logout["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WuPremium = new("""Account type:\s*</span>\s*<span\b[^>]*>\s*Premium\b""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WuDelivery = new("""<p\b[^>]*class\s*=\s*["']dl_link["'][^>]*>\s*(?<value>https://[^<\s]+)\s*</p>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsWrzutaSource(Uri source) => IsPostVideoAddress(source, Wrzuta) &&
        (WrzutaFile.IsMatch(source.AbsolutePath) || WrzutaFolder.IsMatch(source.AbsolutePath));

    internal static bool IsWuShare(Uri source) => IsPostVideoAddress(source, WuShare) && WuShareFile.IsMatch(source.AbsolutePath);

    private async Task<Dictionary<string, object>> RequestWrzutaAccount(SavedAccount account, Uri source, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Wrzuta }) throw new IOException("Select the saved Wrzuta account.");
        var fields = new Dictionary<string, string> { ["login"] = account.Name, ["password"] = account.Secret() };
        if (source != null) fields["link"] = source.AbsoluteUri;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(WrzutaApi, "jd2.php")) { Content = new FormUrlEncodedContent(fields) };
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"Wrzuta returned HTTP {(int)response.StatusCode}.");
        var result = ReadProviderJsonObject(await ReadText(response.Content, token));
        if (result == null || !result.TryGetValue("success", out object status) || status is not true)
            throw new IOException("Wrzuta did not confirm the saved sign-in or requested download.");
        return result;
    }

    private async Task CheckWrzutaAccount(SavedAccount account, CancellationToken token)
    {
        var info = await RequestWrzutaAccount(account, null, token);
        bool premium = DateTime.TryParseExact(Get(info, "premium_date_expire"), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var expiry) && expiry > TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "Central European Standard Time");
        account.EngineStatus = premium ? "Signed in (Premium)" : "Signed in";
        var quota = ParseDataHuSize(Get(info, "transfer_left")?.Replace(",", "") ?? "");
        account.EngineTraffic = quota;
    }

    private async Task<Package> DiscoverWrzuta(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsWrzutaSource(source) || account != null && account is not { Enabled: true, Provider: Wrzuta }) return null;
        if (account != null && string.IsNullOrEmpty(account.EngineStatus)) await CheckWrzutaAccount(account, token);
        var root = new Uri(WrzutaHome, source.AbsolutePath);
        var package = new Package { Source = root, Destination = destination, Account = account };
        if (WrzutaFile.IsMatch(root.AbsolutePath))
        {
            await AddWrzutaFile(package, root, null, token);
            package.Name = package.Files.FirstOrDefault()?.Name;
            return package.Files.Count == 0 ? null : package;
        }
        if (!expand) return null;
        var pending = new Queue<(Uri Page, string Relative)>();
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue((root, null));
        while (pending.Count > 0 && folders.Count < 100 && files.Count < 2000)
        {
            var (address, relative) = pending.Dequeue();
            if (!folders.Add(FilePageValue(WrzutaFolder, address.AbsolutePath))) continue;
            var (page, html) = await ReadPublicVideoPost(address, Wrzuta, token);
            if (html == null) continue;
            package.Name ??= EGalleryTitle(page, html);
            foreach (Match table in WrzutaTable.Matches(html))
            foreach (var link in SPageLinks(page, table.Groups["rows"].Value))
            {
                if (!IsWrzutaSource(link)) continue;
                if (WrzutaFolder.IsMatch(link.AbsolutePath))
                {
                    string directory = FilePageValue(WrzutaFolder, link.AbsolutePath);
                    pending.Enqueue((new Uri(WrzutaHome, link.AbsolutePath), relative == null ? directory : Path.Combine(relative, directory)));
                }
                else if (files.Count < 2000 && files.Add(FilePageValue(WrzutaFile, link.AbsolutePath)))
                    await AddWrzutaFile(package, new Uri(WrzutaHome, link.AbsolutePath), relative, token);
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task AddWrzutaFile(Package package, Uri address, string relative, CancellationToken token)
    {
        var info = await ReadSProviderJson(new Uri(WrzutaApi, "link.php?link=" + Uri.EscapeDataString(address.AbsoluteUri)), token)
            as Dictionary<string, object>;
        string name = Get(info, "FileName");
        if (!string.Equals(Get(info, "status"), "ok", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(name)) return;
        long? bytes = Number(info, "size") ?? ParseDataHuSize(Get(info, "size") ?? "");
        AddEGalleryFile(package, address, WebUtility.HtmlDecode(name).Trim(), bytes);
        var file = package.Files.Last();
        bool premium = package.Account?.EngineStatus == "Signed in (Premium)";
        file.RelativeFolder = relative;
        file.RequiresAccount = package.Account != null;
        file.HasEstimatedSize = bytes.HasValue && Number(info, "size") == null;
        file.HttpPolicy = new SavedHttpPolicy(true, premium, 0, MaximumChunks: premium ? 0 : 1);
        file.FFilePage = new PublishedFilePage(Wrzuta, address, package.Account?.Name, null);
    }

    private async Task<HttpResponseMessage> OpenWrzutaFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        if (file.RequiresAccount && (account is not { Enabled: true, Provider: Wrzuta } ||
            file.FFilePage?.AccountName is { } owner && !string.Equals(owner, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved Wrzuta account for this file.");
        if (file.RequiresAccount && string.IsNullOrEmpty(account.EngineStatus)) await CheckWrzutaAccount(account, token);
        Uri address = null;
        if (file.RequiresAccount && account.EngineStatus == "Signed in (Premium)")
        {
            var current = await RequestWrzutaAccount(account, file.Url, token);
            address = ReadMediaLink(file.Url, Get(current, "download_link"));
        }
        else if (allowBrowser && RequestBrowserLink != null)
            (address, _) = await RequestBrowserLink(file.Url, token);
        if (!IsPublishedFileDelivery(address) || IsWrzutaSource(address))
            throw new IOException("Open the Wrzuta page to complete the download verification and choose its file link.");
        return await OpenKFileDelivery(file, address, range, token, WrzutaHome);
    }

    private async Task<CookieContainer> OpenWuShareAccount(SavedAccount account, CancellationToken token)
    {
        var jar = SCookies(account, WuShareHome, WuShare);
        if (jar.Count == 0)
        {
            var (page, html) = await ReadScopedMemberPage(WuShareHome, new Uri(WuShareHome, "login"), jar, token, siteName: WuShare);
            var (action, fields) = ReadRegionalForm(WuShareHome, page, html, (address, body) =>
                address.AbsolutePath.TrimEnd('/') == "/login" && HasPublishedFormField(body, "username_or_email") && HasPublishedFormField(body, "password"));
            if (action == null) throw new IOException("WuShare did not publish a secure sign-in form.");
            fields["username_or_email"] = account.Name;
            fields["password"] = account.Secret();
            await ReadScopedMemberPage(WuShareHome, action, jar, token, fields, WuShare);
        }
        var (_, profile) = await ReadScopedMemberPage(WuShareHome, new Uri(WuShareHome, "account"), jar, token, siteName: WuShare);
        if (!WuShareStatus.IsMatch(profile) || !WuPremium.IsMatch(profile)) throw new IOException("WuShare did not confirm a premium session.");
        account.EngineStatus = "Signed in (Premium)";
        return jar;
    }

    private async Task<Package> DiscoverWuShare(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsWuShare(source) || account != null && account is not { Enabled: true, Provider: WuShare }) return null;
        var start = new Uri(WuShareHome, source.AbsolutePath);
        var jar = account == null ? new CookieContainer() : await OpenWuShareAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(WuShareHome, start, jar, token, siteName: WuShare);
        var match = WuFileMetadata.Match(html);
        if (!IsWuShare(page) || !match.Success) return null;
        string name = FileNames.Safe(WebUtility.HtmlDecode(match.Groups["name"].Value).Trim());
        long? size = long.TryParse(match.Groups["size"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long bytes) ? bytes : null;
        var package = new Package { Source = page, Destination = destination, Name = name, Account = account };
        AddEGalleryFile(package, page, name, size);
        var file = package.Files.Last();
        file.RequiresAccount = account != null;
        file.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: account == null ? 1 : 10, MaximumChunks: 1);
        file.FFilePage = new PublishedFilePage(WuShare, page, account?.Name, null);
        return package;
    }

    private async Task<HttpResponseMessage> OpenWuShareFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        Uri delivery = null;
        if (file.RequiresAccount)
        {
            if (account is not { Enabled: true, Provider: WuShare } ||
                file.FFilePage?.AccountName is { } owner && !string.Equals(owner, account.Name, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Select the saved WuShare account for this file.");
            var jar = await OpenWuShareAccount(account, token);
            var (page, html) = await ReadScopedMemberPage(WuShareHome, file.Url, jar, token, siteName: WuShare);
            var metadata = WuFileMetadata.Match(html);
            if (!metadata.Success || FileNames.Safe(WebUtility.HtmlDecode(metadata.Groups["name"].Value).Trim()) != file.Name)
                throw new IOException("WuShare did not return the matching file.");
            delivery = ReadMediaLink(page, FilePageValue(WuDelivery, html));
        }
        else if (allowBrowser && RequestBrowserLink != null)
            (delivery, _) = await RequestBrowserLink(file.Url, token);
        if (!IsPublishedFileDelivery(delivery) || IsWuShare(delivery))
            throw new IOException("Open the WuShare page to complete the download verification and choose its file link.");
        return await OpenKFileDelivery(file, delivery, range, token, WuShareHome);
    }

    private async Task<DownloadFile> ResolveQueuedWRegionalFile(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        string provider = file.EngineHost == "wrzutanetfolder" ? Wrzuta : file.EngineHost;
        if (file.HasSegmentedMedia || file.RequiresAccount && (account is not { Enabled: true } || account.Provider != provider) ||
            file.FFilePage?.AccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        bool IsPage(Uri address) => provider switch
        {
            WorldClips => IsWorldClip(address),
            Wrzuta => IsWrzutaSource(address) && WrzutaFile.IsMatch(address.AbsolutePath),
            _ => IsWuShare(address)
        };
        var page = IsPage(file.Url) ? file.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        var package = provider switch
        {
            WorldClips => await DiscoverWorldClip(page, destination, account, token),
            Wrzuta => await DiscoverWrzuta(page, destination, account, false, token),
            _ => await DiscoverWuShare(page, destination, account, token)
        };
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null) return null;
        candidate.RelativeFolder = file.RelativeFolder;
        if (page == file.Url && !candidate.HasEstimatedSize && string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
            RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file)) is { } restored) return restored;
        return await ProbeQueuedFile(file, candidate, (item, range, cancel) => provider switch
        {
            WorldClips => OpenWorldClip(item, account, range, cancel),
            Wrzuta => OpenWrzutaFile(item, account, range, cancel, allowBrowser: false),
            _ => OpenWuShareFile(item, account, range, cancel, allowBrowser: false)
        }, token, page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
    }
}
