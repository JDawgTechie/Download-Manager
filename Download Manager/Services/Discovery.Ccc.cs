using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string CccDomain = "media.ccc.de";
    private const RegexOptions CccHtml = RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant;

    private static bool IsCccEvent(Uri uri) =>
        uri is { IsAbsoluteUri: true } && IsWeb(uri) && uri.Host == CccDomain &&
        uri.AbsolutePath.StartsWith("/v/", StringComparison.Ordinal) && uri.AbsolutePath.Length > 3;

    private async Task<DownloadFile> ResolveQueuedCcc(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || !IsCccEvent(source) || !IsPublishedFileDelivery(saved.Url)) return null;
        var package = new Package { Source = source, Name = source.Host, Destination = destination };
        await DiscoverCccEvent(package, token);
        var file = package.Files.SingleOrDefault(candidate => candidate.Url == saved.Url);
        return await ProbeQueuedFile(saved, file,
            (item, range, cancellation) => OpenKFileDelivery(item, item.Url, range, cancellation, source), token, saved.Url);
    }

    private async Task<IReadOnlyList<Package>> DiscoverCccConference(Uri source, string destination, CancellationToken token)
    {
        using var response = await GetFollowing(source, token);
        response.EnsureSuccessStatusCode();
        string html = await ReadText(response.Content, token);
        var events = new HashSet<Uri>();
        var packages = new List<Package>();
        foreach (Match link in Regex.Matches(html, @"<a\b[^>]*\bhref\s*=\s*['""](/v/[^'""]+)['""]", CccHtml))
        {
            token.ThrowIfCancellationRequested();
            if (!Uri.TryCreate(source, WebUtility.HtmlDecode(link.Groups[1].Value), out Uri url) || !IsCccEvent(url))
                continue;

            url = new UriBuilder(url) { Fragment = "", Query = "" }.Uri;
            if (!events.Add(url)) continue;

            var package = new Package { Source = url, Name = url.Host, Destination = destination };
            try { await DiscoverCccEvent(package, token); }
            catch (FileNotFoundException) { continue; }
            if (package.Files.Count > 0) packages.Add(package);
        }
        if (packages.Count == 0) throw new InvalidDataException("No downloadable files were found.");
        return packages;
    }

    private async Task DiscoverCccEvent(Package package, CancellationToken token)
    {
        using var response = await GetFollowing(package.Source, token);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException("Event not found.");
        response.EnsureSuccessStatusCode();
        string html = await ReadText(response.Content, token);
        var title = Regex.Match(html,
            @"<meta\b(?=[^>]*\bproperty\s*=\s*['""]og:title['""])[^>]*\bcontent\s*=\s*(?<quote>['""])(?<title>.*?)\k<quote>",
            CccHtml);
        if (title.Success) package.Name = WebUtility.HtmlDecode(title.Groups["title"].Value).Trim();

        var downloads = new HashSet<Uri>();
        foreach (Match link in Regex.Matches(html,
            @"<a\b(?=[^>]*\bclass\s*=\s*['""][^'""]*\bdownload\b)[^>]*\bhref\s*=\s*['""](?<url>https?://[^'""]+)['""][^>]*>(?<body>.*?)</a\s*>",
            CccHtml))
        {
            if (!Uri.TryCreate(WebUtility.HtmlDecode(link.Groups["url"].Value), UriKind.Absolute, out Uri url) ||
                !IsWeb(url) || !downloads.Add(url)) continue;

            string name = Uri.UnescapeDataString(url.Segments.Last().Trim('/'));
            if (name.Length == 0) continue;
            var sizeLabel = Regex.Match(link.Groups["body"].Value, @"<(?:div|span)\b[^>]*\bclass=['""]size['""][^>]*>([^<]+)", CccHtml);
            long? size = ReadPublishedSize(WebUtility.HtmlDecode(sizeLabel.Groups[1].Value));
            package.Files.Add(new DownloadFile
            {
                Name = name, Url = url, Size = size, HasEstimatedSize = size.HasValue, Category = FileNames.Category(name)
            });
        }
    }

    private static long? ReadPublishedSize(string label)
    {
        string[] parts = label.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !double.TryParse(parts[0], NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out double value)) return null;

        long factor = parts[1].ToUpperInvariant() switch
        {
            "B" or "BYTES" => 1,
            "KB" or "KIB" => 1L << 10,
            "MB" or "MIB" => 1L << 20,
            "GB" or "GIB" => 1L << 30,
            "TB" or "TIB" => 1L << 40,
            _ => 0
        };
        double bytes = value * factor;
        return factor > 0 && bytes < long.MaxValue ? (long)bytes : null;
    }
}
