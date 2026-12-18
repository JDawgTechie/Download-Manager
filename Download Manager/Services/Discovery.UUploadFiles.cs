using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Text;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Upload18 = "upload18.to";
    private const string UploadCafe = "uploadcafe.com";
    private const string UploadCity = "upload.city";
    private const string UpFileVn = "upfile.vn";
    private static readonly string[] Upload18Domains =
        { Upload18, "upload18.com", "upload18.org", "playrandom.click", "playfree.cyou", "playfree.sbs" };
    private static readonly Regex Upload18Path = Route(@"/play/index/[a-z0-9]{12}");
    private static readonly Regex Upload18PlayerConfig = new("""
        \bwindow\s*\.\s*PLAYER_CONFIG\s*=\s*(?<start>\{)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Upload18CompactHeader = new(@"\A#U18C1 B=(?<base>\S*) E=(?<expiry>\S*) Q=(?<query>[^\r\n]*)\r?\n",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex UploadCafePath = Route(@"/(?:download/)?(?<value>[a-z0-9]{2,128})");
    private static readonly Regex UploadCafeId = new(@"\bconst\s+fileId\s*=\s*[0-9]+;", RegexOptions.IgnoreCase);
    private static readonly Regex UploadCafeName = new("""
        \bFile Name</div>\s*<div\b[^>]*\btitle\s*=\s*["'](?<value>[^"']+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UploadCafeSize = new("""
        \bSize</div>\s*<div\b[^>]*>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UploadCityPath = Route(@"/(?<value>[a-z0-9]{10,128})/(?:file|preview)");
    private static readonly Regex UploadCityName = new("""
        <span\b[^>]*\bclass\s*=\s*["'][^"']*\btext-break\b[^"']*\bh3\b[^"']*["'][^>]*>\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UploadCitySize = new("""
        <span\b[^>]*>\s*\((?<value>[0-9][^<]+)\)\s*</span>
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UpFileVnPath = Route(@"/(?!(?:faq|register|login|terms|report_file)(?:/|$))[a-z0-9~]+(?:/[^/]+\.html)?");
    private static readonly Regex UpFileVnTitle = new("""
        <h1\b[^>]*>\s*(?<value>[^<]+?)\s+\([0-9.,]+\s*(?:KB|MB|GB)\)\s*</h1>
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UpFileVnSize = new("""
        <h1\b[^>]*>\s*[^<]+?\s+\((?<value>[0-9.,]+\s*(?:KB|MB|GB))\)\s*</h1>
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsUpload18Host(Uri source) => Upload18Domains.Any(host => IsPostVideoAddress(source, host));

    private static bool IsUpload18Source(Uri source) => IsUpload18Host(source) && Upload18Path.IsMatch(source.AbsolutePath);

    private async Task<(Uri Player, Uri Media, string Title)> ReadUpload18(Uri source, CancellationToken token)
    {
        var page = JPublicAddress(source);
        var (publication, html) = await ReadPublicVideoPost(page, Upload18Domains.First(host => IsPostVideoAddress(page, host)), token);
        if (html == null || !IsUpload18Source(publication) ||
            publication.AbsolutePath.TrimEnd('/') != page.AbsolutePath.TrimEnd('/') || ShareChallenge.IsMatch(html))
            return default;
        page = publication;
        var frame = SMediaTag.Matches(html).Cast<Match>()
            .Where(tag => tag.Groups["kind"].Value.Equals("iframe", StringComparison.OrdinalIgnoreCase))
            .Select(tag => tag.Groups["value"].Value)
            .Where(attrs => ReadHtmlAttribute(attrs, "id") == "u18f")
            .Select(attrs => ReadMediaLink(page, ReadHtmlAttribute(attrs, "src")))
            .FirstOrDefault(link => IsPublishedFileDelivery(link) && IsUpload18Host(link));
        if (frame == null) return default;

        var (player, markup) = await ReadUVideoEmbed(frame, page, token);
        if (markup == null || ShareChallenge.IsMatch(markup)) return default;
        var config = ReadScriptObject(markup, Upload18PlayerConfig);
        var playlist = ReadMediaLink(player, Get(config, "m3u8"));
        if (!IsPublishedFileDelivery(playlist) || !IsPlaylist(playlist)) return default;
        var parameters = HttpUtility.ParseQueryString(playlist.Query);
        if (CanReadUpload18Envelope(parameters["k"], parameters["s"]) && parameters["tm"] == null)
        {
            string query = playlist.Query;
            playlist = new UriBuilder(playlist) { Query = query.Substring(1) + "&tm=1" }.Uri;
        }
        return (player, playlist, EGalleryTitle(player, markup));
    }

    private static Action<HttpRequestMessage, Uri> Upload18PlaylistHeaders(Uri player, Uri playlist)
    {
        var origin = new Uri(player.GetLeftPart(UriPartial.Authority));
        return (request, target) =>
        {
            if (target.Scheme != "https") throw new InvalidDataException("Upload18 redirected outside HTTPS delivery.");
            if (target.Host != playlist.Host) return;
            request.Headers.Referrer = origin;
            request.Headers.TryAddWithoutValidation("Origin", origin.GetLeftPart(UriPartial.Authority));
        };
    }

    private static bool CanReadUpload18Envelope(string key, string session) => key is { Length: > 0 and <= 512 } &&
        session is { Length: > 0 and <= 512 } && !key.Any(char.IsControl) && !session.Any(char.IsControl);

    private static async Task<string> ReadUpload18Playlist(HttpContent content, Uri playlist, CancellationToken token)
    {
        const int maximum = 4 * 1024 * 1024;
        using var stream = await content.ReadAsStreamAsync();
        using var data = new MemoryStream();
        var buffer = new byte[16384];
        int count;
        while ((count = await stream.ReadAsync(buffer, 0, buffer.Length, token)) != 0)
        {
            if (data.Length + count > maximum) throw new InvalidDataException("The Upload18 playlist is too large.");
            data.Write(buffer, 0, count);
        }
        byte[] bytes = data.ToArray();
        if (bytes.Length < 4 || bytes[0] != 'U' || bytes[1] != '1' || bytes[2] != '8' || bytes[3] != 'E')
            return Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        var parameters = HttpUtility.ParseQueryString(playlist.Query);
        string key = parameters["k"];
        string session = parameters["s"];
        if (bytes.Length < 8 || bytes[4] != 1 || bytes[5] > 1 || !CanReadUpload18Envelope(key, session))
            throw new InvalidDataException("The Upload18 response uses an unsupported playlist format.");

        uint state = 2166136261;
        var codes = Enumerable.Range(0, 256).Select(value => (byte)value).ToArray();
        unchecked
        {
            foreach (byte value in Encoding.UTF8.GetBytes($"u18e1|{key}|{session}")) state = (state ^ value) * 16777619;
            for (int end = codes.Length; end > 1;)
            {
                state += 0x6D2B79F5;
                uint mixed = (state ^ (state >> 15)) * (state | 1);
                mixed ^= mixed + (mixed ^ (mixed >> 7)) * (mixed | 61);
                int position = (int)((mixed ^ (mixed >> 14)) % (uint)end);
                end--;
                (codes[position], codes[end]) = (codes[end], codes[position]);
            }
        }
        var decoded = new byte[codes.Length];
        for (int value = 0; value < codes.Length; value++) decoded[codes[value]] = (byte)value;
        for (int index = 8; index < bytes.Length; index++) bytes[index] = decoded[bytes[index]];
        string text = Encoding.UTF8.GetString(bytes, 8, bytes.Length - 8);
        if (bytes[5] == 0) return text;

        var header = Upload18CompactHeader.Match(text);
        if (!header.Success || header.Length > 8192) throw new InvalidDataException("The Upload18 compact playlist header is invalid.");
        string[] fields = { header.Groups["base"].Value, "?e=" + header.Groups["expiry"].Value + "&h=", "&" + header.Groups["query"].Value };
        var expanded = new StringBuilder(text.Length);
        for (int index = header.Length; index < text.Length; index++)
        {
            char symbol = text[index];
            if (symbol is >= '\u0001' and <= '\u0003') expanded.Append(fields[symbol - 1]);
            else expanded.Append(symbol);
            if (expanded.Length > maximum) throw new InvalidDataException("The Upload18 playlist is too large.");
        }
        return expanded.ToString();
    }

    private static string UUploadFileSite(Uri source)
    {
        if (IsPostVideoAddress(source, UploadCafe) && UploadCafePath.IsMatch(source.AbsolutePath) &&
            source.AbsolutePath.Trim('/') is not ("upload" or "contact" or "register" or "login")) return UploadCafe;
        if (IsPostVideoAddress(source, UploadCity) && UploadCityPath.IsMatch(source.AbsolutePath)) return UploadCity;
        if (IsPostVideoAddress(source, UpFileVn) && UpFileVnPath.IsMatch(source.AbsolutePath)) return UpFileVn;
        return null;
    }

    private static Uri UUploadFileAddress(Uri source, string site)
    {
        var page = JPublicAddress(source);
        return site == UploadCity ? new Uri(page, "/" + FilePageValue(UploadCityPath, page.AbsolutePath) + "/file") : page;
    }

    private async Task<(Uri Page, Uri Delivery, string Name, long? Size)> ReadUUploadFile(Uri source, string site, CancellationToken token)
    {
        var (page, markup) = await ReadPublicVideoPost(UUploadFileAddress(source, site), site, token);
        if (markup == null || UUploadFileSite(page) != site) return default;
        var (name, size) = site switch
        {
            UploadCafe => (FilePageValue(UploadCafeName, markup), FilePageValue(UploadCafeSize, markup)),
            UploadCity => (FilePageValue(UploadCityName, markup), FilePageValue(UploadCitySize, markup)),
            _ => (FilePageValue(UpFileVnTitle, markup), FilePageValue(UpFileVnSize, markup))
        };
        if (site == UploadCafe && !UploadCafeId.IsMatch(markup) ||
            site == UpFileVn && (name.Length == 0 || markup.IndexOf("downloadPageTable", StringComparison.OrdinalIgnoreCase) < 0 &&
                markup.IndexOf("class='Download'", StringComparison.OrdinalIgnoreCase) < 0) ||
            site == UploadCity && name.Length == 0) return default;
        var delivery = UpFilesDownload(page, markup);
        if (name.Length == 0) name = EGalleryTitle(page, markup);
        return (page, delivery, name, ReadPublishedSize(size));
    }

    private async Task<Package> DiscoverUUploadFile(Uri source, string destination, CancellationToken token)
    {
        string site = UUploadFileSite(source);
        if (site == null) return null;
        var (page, _, name, size) = await ReadUUploadFile(source, site, token);
        if (page == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        AddEGalleryFile(package, page, name, size);
        if (site != UploadCafe)
            package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedUUploadFile(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia) return null;
        string site = saved.EngineHost switch
        {
            "upfilevn" or UpFileVn => UpFileVn,
            "uploadcafecom" or UploadCafe => UploadCafe,
            _ => UploadCity
        };
        var page = UUploadFileSite(saved.Url) == site ? saved.Url : UUploadFileSite(source) == site ? source : null;
        if (page == null) return null;
        var package = await DiscoverUUploadFile(page, destination, token);
        var candidate = package?.Files.SingleOrDefault();
        string checksum = ReadQueuedChecksum(saved);
        if (string.Equals(candidate?.Name, saved.Name, StringComparison.OrdinalIgnoreCase) && page == saved.Url &&
            RestoreIdentifiedQueuedFile(saved, candidate, checksum) is { } restored)
        {
            restored.RelativeFolder = saved.RelativeFolder;
            return restored;
        }
        return await ProbeQueuedFile(saved, candidate,
            (file, range, cancel) => OpenUUploadFile(file, range, cancel, allowBrowser: false), token,
            page != saved.Url && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenUUploadFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowBrowser = true)
    {
        string site = UUploadFileSite(file.Url);
        var (page, address, _, size) = await ReadUUploadFile(file.Url, site, token);
        if (page == null || size.HasValue && file.Size.HasValue && size != file.Size)
            throw new IOException("The upload service did not renew the matching file.");
        if (address == null && allowBrowser && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(selected) && selected != page && UUploadFileSite(selected) == null)
                address = selected;
        }
        if (!IsPublishedFileDelivery(address))
            throw new IOException("Open the file in your browser to finish the download step.");
        return await OpenKFileDelivery(file, address, range, token, page);
    }
}
