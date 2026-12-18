using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Filebin = "filebin.net";
    private static readonly Uri FilebinOrigin = new("https://filebin.net/");

    private static bool IsFilebinSite(Uri address) =>
        IsWeb(address) && address.Host is (Filebin or "www.filebin.net") &&
        address.IsDefaultPort && address.UserInfo.Length == 0;

    private static (string Bin, string Name, string Archive)? FilebinLink(Uri address)
    {
        if (!IsFilebinSite(address)) return null;
        string[] path = address.AbsolutePath.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        string bin;
        string name = null;
        string archive = null;
        if (path.Length == 3 && path[0] == "archive" && path[2] is ("zip" or "tar"))
        {
            bin = path[1];
            archive = path[2];
        }
        else if (path.Length == 2 && path[0] == "qr")
        {
            bin = path[1];
            archive = "zip";
        }
        else if (path.Length == 1)
        {
            bin = path[0];
            archive = "zip";
        }
        else if (path.Length == 2 && IsFilebinName(path[1]))
        {
            bin = path[0];
            name = path[1];
        }
        else return null;
        if (!Regex.IsMatch(bin, @"\A[a-zA-Z0-9_-]{3,128}\z", RegexOptions.CultureInvariant) ||
            bin is "archive" or "sha256" or "sha1" or "md5" or "api" or "static" or "assets")
            return null;
        return (bin, name, archive);
    }

    private static bool IsFilebinName(string value) =>
        !string.IsNullOrWhiteSpace(value) && value is not ("." or "..") &&
        !value.Contains('/') && !value.Contains('\\') && !value.Any(char.IsControl);

    private static bool IsFilebinDownload(Uri address) =>
        address.Scheme == Uri.UriSchemeHttps && FilebinLink(address).HasValue &&
        address.AbsolutePath.Trim('/').Split('/') is { Length: >= 2 } path && path[0] != "qr";

    internal static bool IsFilebinZip(Uri address) =>
        IsFilebinDownload(address) && FilebinLink(address)?.Archive == "zip";

    private async Task<Package> DiscoverFilebin(Uri source, string destination, CancellationToken token, string savedChecksum = null)
    {
        if (FilebinLink(source) is not { } link) return null;
        var address = new Uri(FilebinOrigin, link.Bin);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new InvalidDataException("This Filebin share has expired or is unavailable.");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidDataException("Filebin did not return share metadata.");
        var listing = Parse(await ReadText(response.Content, token));
        var bin = Map(listing, "bin");
        if (Get(bin, "id") != link.Bin || Number(bin, "files") is not > 0)
            throw new InvalidDataException("Filebin returned an empty or mismatched share.");

        var package = new Package { Source = source, Destination = destination, Name = link.Bin };
        if (link.Archive != null)
        {
            package.Files.Add(new DownloadFile
            {
                Name = link.Bin + "." + link.Archive,
                Url = new Uri(FilebinOrigin, $"archive/{link.Bin}/{link.Archive}"),
                Category = FileCategory.Archives
            });
            return package;
        }

        var entry = listing.TryGetValue("files", out object entries) && entries is IList files
            ? files.OfType<Dictionary<string, object>>().Where(item => Get(item, "filename") == link.Name).Take(2).ToArray()
            : Array.Empty<Dictionary<string, object>>();
        if (entry.Length != 1 || Number(entry[0], "bytes") is not long size)
            throw new InvalidDataException("The requested file is missing from this Filebin share.");
        string checksum = PreferredQueuedDigest(savedChecksum, ReadHexDigest(entry[0], "sha256", 64),
            ReadHexDigest(entry[0], "sha1", 40), ReadHexDigest(entry[0], "md5", 32));
        package.Files.Add(new DownloadFile
        {
            Name = link.Name, Category = FileNames.Category(link.Name), Size = size, Checksum = checksum,
            Url = new Uri(address.AbsoluteUri + "/" + Uri.EscapeDataString(link.Name))
        });
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedFilebinFile(DownloadFile file, string destination, CancellationToken token)
    {
        string checksum = ReadQueuedChecksum(file);
        var package = await DiscoverFilebin(file.Url, destination, token, checksum);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        return RestoreIdentifiedQueuedFile(file, candidate, checksum);
    }

    private async Task<HttpResponseMessage> OpenFilebin(Uri address, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        var cookies = new CookieContainer();
        void Headers(HttpRequestMessage request, Uri uri)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0)
                throw new InvalidDataException("Filebin returned an insecure download redirect.");
            setRange(request, uri);
            if (uri.Host == address.Host && uri.IsDefaultPort)
            {
                string cookie = cookies.GetCookieHeader(uri);
                if (cookie.Length != 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
        }

        var response = await GetFollowing(address, token, Headers);
        if (!IsFilebinVerificationPage(response, address)) return response;
        using (response)
        {
            if (!response.Headers.TryGetValues("Set-Cookie", out var values))
                throw new InvalidDataException("Filebin returned a verification page without a download cookie.");
            try
            {
                foreach (string value in values) cookies.SetCookies(response.RequestMessage.RequestUri, value);
            }
            catch (CookieException ex) { throw new InvalidDataException("Filebin returned an invalid download cookie.", ex); }
            if (cookies.GetCookies(address).Count == 0)
                throw new InvalidDataException("Filebin returned a download cookie for a different address.");
        }
        response = await GetFollowing(address, token, Headers);
        if (!IsFilebinVerificationPage(response, address)) return response;
        using (response) throw new InvalidDataException("Filebin did not authorize the download.");
    }

    private static bool IsFilebinVerificationPage(HttpResponseMessage response, Uri origin) =>
        response.StatusCode == HttpStatusCode.OK && response.RequestMessage.RequestUri.Host == origin.Host &&
        response.Content.Headers.ContentType?.MediaType == "text/html" && response.Content.Headers.ContentDisposition == null;
}
