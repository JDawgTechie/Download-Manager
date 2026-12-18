using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml;
using System.Xml.Linq;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex AllsyncShare = new(
        @"\A/(?:index\.php/)?s/(?<token>[A-Za-z0-9]{1,100})/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex AllsyncDavPath = new(
        @"\A/public\.php/(?:webdav|dav/files/[A-Za-z0-9]{1,100})(?:/|\z)", RegexOptions.CultureInvariant);
    private static readonly HttpMethod DavList = new("PROPFIND");
    private static readonly XNamespace Dav = "DAV:";
    private sealed record DavEntry(Uri Address, string Name, long? Size, bool Directory);
    internal Func<string, CancellationToken, Task<string>> RequestAllsyncPassword { get; set; }

    private static bool IsAllsync(Uri uri) => uri is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(uri) && IsHost(uri, "allsync.com");

    private static bool IsAllsyncResource(Uri root, Uri candidate)
    {
        if (!IsAllsync(root) || !IsAllsync(candidate) || root.Scheme != "https" || candidate.Scheme != "https" ||
            root.Host != candidate.Host || candidate.Query.Length != 0 || candidate.Fragment.Length != 0 ||
            !AllsyncDavPath.IsMatch(root.AbsolutePath))
            return false;
        string prefix = root.AbsolutePath.TrimEnd('/');
        string path = candidate.AbsolutePath.TrimEnd('/');
        return (path == prefix || path.StartsWith(prefix + "/", StringComparison.Ordinal)) &&
            !path.Split('/').Select(Uri.UnescapeDataString).Any(segment =>
                segment is ("." or "..") || segment.Contains('/') || segment.Contains('\\') || segment.Any(char.IsControl));
    }

    private static string DavBasic(string name, string password) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(name + ":" + (password ?? "")));

    private Task<(HttpStatusCode Status, DavEntry[] Entries)> ListAllsync(Uri root, Uri address,
        string basic, CancellationToken token) =>
        ReadDavListing(address, basic, "1", candidate => IsAllsyncResource(root, candidate), token, allsync: true);

    private async Task<(HttpStatusCode Status, DavEntry[] Entries)> ReadDavListing(Uri address, string basic, string depth,
        Predicate<Uri> isAllowed, CancellationToken token, bool allsync = false)
    {
        if (!isAllowed(address)) throw new InvalidDataException("The WebDAV path is outside the selected share.");
        void ConfigureListing(HttpRequestMessage request)
        {
            request.Headers.TryAddWithoutValidation("Depth", depth);
            if (basic != null) request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Content = new StringContent(
                """<d:propfind xmlns:d="DAV:"><d:prop><d:displayname/><d:resourcetype/><d:getcontentlength/></d:prop></d:propfind>""",
                Encoding.UTF8, "application/xml");
        }

        using var direct = allsync ? null : new HttpRequestMessage(DavList, address);
        if (direct != null) ConfigureListing(direct);
        using var response = allsync ? await GetFollowing(address, token, (request, target) =>
        {
            if (!isAllowed(target) || target.AbsolutePath.TrimEnd('/') != address.AbsolutePath.TrimEnd('/'))
                throw new InvalidDataException("Allsync redirected outside the selected WebDAV path.");
            ConfigureListing(request);
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        }, DavList) : await SendForHeaders(direct, token);
        if ((int)response.StatusCode != 207) return (response.StatusCode, Array.Empty<DavEntry>());
        Uri listingAddress = response.RequestMessage?.RequestUri ?? address;

        using var text = new StringReader(await ReadText(response.Content, token));
        using var reader = XmlReader.Create(text, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 64L * 1024 * 1024
        });
        var listing = XDocument.Load(reader).Root;
        if (listing?.Name != Dav + "multistatus")
            throw new InvalidDataException("The server did not return a WebDAV listing.");
        string directory = address.AbsolutePath.TrimEnd('/');
        var entries = new List<DavEntry>();
        foreach (var row in listing.Elements(Dav + "response"))
        {
            string href = (string)row.Element(Dav + "href");
            if (string.IsNullOrWhiteSpace(href) || !Uri.TryCreate(listingAddress, href, out var item) || !isAllowed(item))
                continue;
            string path = item.AbsolutePath.TrimEnd('/');
            bool self = path == directory;
            if (!self && (!path.StartsWith(directory + "/", StringComparison.Ordinal) ||
                path.Substring(directory.Length + 1).Contains('/')))
                continue;
            var properties = row.Elements(Dav + "propstat")
                .Where(stat => ((string)stat.Element(Dav + "status"))?.Split(' ').ElementAtOrDefault(1) == "200")
                .SelectMany(stat => stat.Elements(Dav + "prop")).SelectMany(prop => prop.Elements()).ToArray();
            if (properties.Length == 0) continue;
            bool collection = properties.Any(property => property.Name == Dav + "resourcetype" && property.Element(Dav + "collection") != null);
            string name = (string)properties.FirstOrDefault(property => property.Name == Dav + "displayname");
            if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(item.Segments.Last().TrimEnd('/'));
            string length = (string)properties.FirstOrDefault(property => property.Name == Dav + "getcontentlength");
            long? size = long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out long bytes) && bytes >= 0 ? bytes : null;
            entries.Add(new DavEntry(item, FileNames.Safe(name), size, collection));
        }
        return (response.StatusCode, entries.ToArray());
    }

    private async Task<Package> DiscoverAllsync(Uri source, string destination, CancellationToken token)
    {
        if (!IsAllsync(source)) return null;
        var share = AllsyncShare.Match(source.AbsolutePath);
        if (!share.Success) return null;
        string shareToken = share.Groups["token"].Value;
        string sharedPath = HttpUtility.ParseQueryString(source.Query)["path"] ?? "";
        var segments = sharedPath.Split('/').Where(segment => segment.Length > 0).ToArray();
        if (segments.Any(segment => segment is ("." or "..") || segment.Contains('\\') || segment.Any(char.IsControl)))
            throw new InvalidDataException("The Allsync share contains an invalid folder path.");
        string suffix = segments.Length == 0 ? "" : "/" + string.Join("/", segments.Select(Uri.EscapeDataString));
        var origin = new UriBuilder(source) { Scheme = "https", Port = -1, Path = "/", Query = "", Fragment = "" }.Uri;
        var root = new Uri(origin, "public.php/dav/files/" + shareToken);
        var selected = new Uri(root.AbsoluteUri + suffix);
        string basic = null;
        var (status, listing) = await ListAllsync(root, selected, basic, token);
        bool legacy = status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented;
        if (legacy)
        {
            root = new Uri(origin, "public.php/webdav");
            selected = new Uri(root.AbsoluteUri + suffix);
            basic = DavBasic(shareToken, null);
            (status, listing) = await ListAllsync(root, selected, basic, token);
        }
        if (status == HttpStatusCode.Unauthorized && RequestAllsyncPassword != null)
        {
            string password = await RequestAllsyncPassword(origin.Host, token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(password)) return null;
            basic = DavBasic(legacy ? shareToken : "anonymous", password);
            (status, listing) = await ListAllsync(root, selected, basic, token);
        }
        if (status == HttpStatusCode.Unauthorized) throw new IOException("Allsync requires a valid share password.");
        if ((int)status != 207) return null;

        var selectedEntry = listing.FirstOrDefault(entry => entry.Address.AbsolutePath.TrimEnd('/') == selected.AbsolutePath.TrimEnd('/'));
        if (selectedEntry == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = selectedEntry.Name, UseSubfolder = selectedEntry.Directory };
        var access = new AllsyncAccess(root, basic == null ? null : SavedAccount.ProtectValue(basic));
        if (!selectedEntry.Directory)
        {
            package.Files.Add(BuildAllsyncFile(selectedEntry, access, ""));
            return package;
        }

        var pending = new Queue<(Uri Address, string Folder)>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { selected.AbsolutePath.TrimEnd('/') };
        AddAllsyncEntries(package, selected, "", listing, access, pending, visited);
        while (pending.Count > 0)
        {
            var (directory, relative) = pending.Dequeue();
            (status, listing) = await ListAllsync(root, directory, basic, token);
            if ((int)status != 207) throw new IOException("Allsync did not return a shared subfolder.");
            AddAllsyncEntries(package, directory, relative, listing, access, pending, visited);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddAllsyncEntries(Package package, Uri address, string relative, DavEntry[] listing,
        AllsyncAccess access, Queue<(Uri Address, string Folder)> pending, HashSet<string> visited)
    {
        foreach (var entry in listing)
        {
            string path = entry.Address.AbsolutePath.TrimEnd('/');
            if (path == address.AbsolutePath.TrimEnd('/') || !visited.Add(path)) continue;
            if (entry.Directory) pending.Enqueue((entry.Address, Path.Combine(relative, entry.Name)));
            else package.Files.Add(BuildAllsyncFile(entry, access, relative));
        }
    }

    private static DownloadFile BuildAllsyncFile(DavEntry entry, AllsyncAccess access, string relative) => new()
    {
        Url = entry.Address, Name = entry.Name, Size = entry.Size, Category = FileNames.Category(entry.Name),
        RelativeFolder = relative, Allsync = access
    };

    private async Task<HttpResponseMessage> OpenAllsync(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        var access = file.Allsync;
        if (!IsAllsyncResource(access.Root, file.Url)) throw new InvalidDataException("The saved file is outside its Allsync share.");
        string basic = SavedAccount.ReadProtectedValue(access.ProtectedAuthorization);
        var response = await GetFollowing(file.Url, token, (request, target) =>
        {
            if (!IsAllsyncResource(access.Root, target) ||
                target.AbsolutePath.TrimEnd('/') != file.Url.AbsolutePath.TrimEnd('/'))
                throw new InvalidDataException("Allsync redirected outside the selected file.");
            if (basic.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            setRange(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Allsync returned a page instead of the requested file.");
        }
        return response;
    }
}
