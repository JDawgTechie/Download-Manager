using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex UnixFtpEntry = new(
        @"\A-\S{9}[+@.]?\s+\d+\s+\S+\s+\S+\s+(?<size>[0-9]+)\s+\S+\s+\d+\s+\S+\s(?<name>.+)\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex DosFtpEntry = new(
        @"\A\s*[0-9]{1,2}[-/][0-9]{1,2}[-/][0-9]{2,4}\s+[0-9]{1,2}:[0-9]{2}(?:\s*[AP]M)?\s+(?<size>[0-9]+)\s+(?<name>.+)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static DownloadFile ResolveQueuedFtpFile(DownloadFile file)
    {
        Dictionary<string, object> descriptor;
        try { descriptor = Parse(file.EngineLink); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return null; }
        var properties = Map(descriptor, "properties");
        if (properties?.ContainsKey("MAX_FTP_CONNECTIONS") == true) return null;

        var address = ReadQueuedFtpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"));
        var queued = ReadQueuedFtpAddress(file.Url?.OriginalString);
        if (address == null || queued == null || address.AbsoluteUri != queued.AbsoluteUri) return null;
        return new DownloadFile
        {
            Url = address, Name = file.Name, Category = file.Category, Size = file.Size,
            HasEstimatedSize = file.HasEstimatedSize, Checksum = QueuedChecksum(file, properties), FtpUseTls = true
        };
    }

    private static Uri ReadQueuedFtpAddress(string address)
    {
        const string wrapper = "ftpviajd://";
        if (address?.StartsWith(wrapper, StringComparison.OrdinalIgnoreCase) == true)
            address = "ftp://" + address.Substring(wrapper.Length);
        return Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeFtp &&
            !uri.AbsolutePath.EndsWith("/", StringComparison.Ordinal) && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri : null;
    }

    private async Task DiscoverFtp(Package package, Uri address, CancellationToken token)
    {
        if (address.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
        {
            await DiscoverFtpDirectory(package, address, token);
            return;
        }

        long? size = null;
        bool tryDirectory = false;
        var request = Ftp(address, WebRequestMethods.Ftp.GetFileSize);
        using (token.Register(request.Abort))
        {
            try
            {
                using var response = (FtpWebResponse)await request.GetResponseAsync();
                size = Length(response.ContentLength);
            }
            catch (WebException ex) when (!token.IsCancellationRequested)
            {
                using var failed = ex.Response as FtpWebResponse;
                tryDirectory = failed?.StatusCode == FtpStatusCode.ActionNotTakenFileUnavailable;
            }
        }

        token.ThrowIfCancellationRequested();
        if (tryDirectory)
        {
            var directory = new UriBuilder(address) { Path = address.AbsolutePath + "/" }.Uri;
            try
            {
                await DiscoverFtpDirectory(package, directory, token);
                return;
            }
            catch (WebException ex) when (!token.IsCancellationRequested && ex.Response is FtpWebResponse failed &&
                failed.StatusCode == FtpStatusCode.ActionNotTakenFileUnavailable)
            {
                ex.Response.Dispose();
            }
        }
        AddDirect(package, address, Uri.UnescapeDataString(address.Segments.Last()), size);
    }

    private static async Task DiscoverFtpDirectory(Package package, Uri directory, CancellationToken token)
    {
        var request = Ftp(directory, WebRequestMethods.Ftp.ListDirectoryDetails);
        using var cancel = token.Register(request.Abort);
        using var response = (FtpWebResponse)await request.GetResponseAsync();
        using var listing = new StreamReader(response.GetResponseStream());
        var files = await ReadFtpDirectory(directory, listing, token);
        package.Name = Uri.UnescapeDataString(directory.Segments.Last().TrimEnd('/'));
        if (package.Name.Length == 0) package.Name = directory.Host;
        foreach (var file in files) package.Files.Add(file);
    }

    private static async Task<List<DownloadFile>> ReadFtpDirectory(Uri directory, StreamReader listing, CancellationToken token)
    {
        const int maximumEntries = 100000;
        var files = new List<DownloadFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int row = 0; ; row++)
        {
            token.ThrowIfCancellationRequested();
            string line = await listing.ReadLineAsync();
            if (line == null) return files;
            if (row >= maximumEntries || line.Length > 32768)
                throw new InvalidDataException("The FTP directory listing exceeded the supported size.");

            var match = UnixFtpEntry.Match(line);
            if (!match.Success) match = DosFtpEntry.Match(line);
            if (!match.Success) continue;

            string name = match.Groups["name"].Value;
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\') ||
                name.Any(char.IsControl) || !seen.Add(name) ||
                !long.TryParse(match.Groups["size"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long size))
                continue;

            files.Add(new DownloadFile
            {
                Name = name, Url = new Uri(directory, Uri.EscapeDataString(name)), Size = size,
                Category = FileNames.Category(name)
            });
        }
    }
}
