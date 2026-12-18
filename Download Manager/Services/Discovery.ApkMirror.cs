using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex ApkMirrorVariantPath = new(
        @"\A/apk/[^/]+/[^/]+/[^/]+/[^/]+-download/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ApkMirrorByteCount = new(
        @"\(([0-9,]+)\s+bytes\)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ApkMirrorFileHashes = new(
        @"APK(?: bundle)? file hashes\s*<[^>]+>(?<hashes>(?:(?!<h[1-6]\b).){0,4096})",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex ApkMirrorSha256 = new(
        @"SHA-256:\s*<[^>]+>\s*([a-f0-9]{64})\s*<", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ApkMirrorSha1 = new(
        @"SHA-1:\s*<[^>]+>\s*([a-f0-9]{40})\s*<", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ApkMirrorMd5 = new(
        @"MD5:\s*<[^>]+>\s*([a-f0-9]{32})\s*<", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsApkMirrorPage(Uri uri) =>
        uri is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0, Host: "apkmirror.com" or "www.apkmirror.com" } &&
        IsWeb(uri) && ApkMirrorVariantPath.IsMatch(uri.AbsolutePath);

    private static bool IsApkMirrorAddress(Uri uri) =>
        uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } && IsHost(uri, "apkmirror.com");

    private static Uri FindApkMirrorLink(Uri page, string html, Func<Uri, bool> matches)
    {
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (Uri.TryCreate(page, href, out var link) && IsApkMirrorAddress(link) && matches(link)) return link;
        }
        return null;
    }

    private sealed record ApkMirrorVariant(Uri Page, Uri DownloadPage, string Name, long? Size, string Checksum, string Sha1, string Md5)
    {
        internal bool MatchesChecksum(string checksum) => !string.IsNullOrEmpty(checksum) &&
            string.Equals(checksum, checksum.Length switch
            {
                32 => Md5,
                40 => Sha1,
                64 => Checksum,
                _ => null
            }, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<ApkMirrorVariant> ReadApkMirrorVariant(Uri source, CancellationToken token)
    {
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, "apkmirror.com", token);
        if (html == null || !IsApkMirrorPage(page)) return null;

        var downloadPage = FindApkMirrorLink(page, html, link =>
            link.AbsolutePath.TrimEnd('/') == page.AbsolutePath.TrimEnd('/') + "/download" &&
            Regex.IsMatch(link.Query, @"(?:^\?|&)key=[a-f0-9]+(?:&|$)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)));
        if (downloadPage == null) return null;
        long? size = long.TryParse(ApkMirrorByteCount.Match(html).Groups[1].Value,
            NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out long bytes) && bytes > 0 ? bytes : null;
        string fileHashes = ApkMirrorFileHashes.Match(html).Groups["hashes"].Value;
        string slug = Uri.UnescapeDataString(page.Segments.Last().Trim('/'));
        string extension = Regex.IsMatch(html, @"\b(?:Download\s+APK\s+Bundle|APK bundle file hashes)\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))
            ? ".apkm" : ".apk";
        string name = FileNames.Safe(Regex.Replace(slug, @"-(?:android-)?(?:apk-)?download\z", "", RegexOptions.IgnoreCase)) + extension;
        string ReadHash(Regex pattern) => pattern.Match(fileHashes) is { Success: true } match ? match.Groups[1].Value : null;
        return new ApkMirrorVariant(page, downloadPage, name, size, ReadHash(ApkMirrorSha256), ReadHash(ApkMirrorSha1), ReadHash(ApkMirrorMd5));
    }

    private async Task<Package> DiscoverApkMirror(Uri source, string destination, CancellationToken token)
    {
        if (!IsApkMirrorPage(source) || await ReadApkMirrorVariant(source, token) is not { } variant) return null;
        var package = new Package { Source = variant.Page, Destination = destination, Name = variant.Name };
        package.Files.Add(ApkMirrorFile(variant));
        return package;
    }

    private static DownloadFile ApkMirrorFile(ApkMirrorVariant variant) => new()
    {
        Url = variant.Page, Name = variant.Name, Size = variant.Size, Checksum = variant.Checksum,
        Category = FileNames.Category(variant.Name),
        HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
    };

    private async Task<DownloadFile> ResolveQueuedApkMirror(DownloadFile file, Uri source, CancellationToken token)
    {
        Uri address = IsApkMirrorPage(file.Url) ? file.Url : source;
        if (!IsApkMirrorPage(address)) return null;
        try
        {
            string checksum = ReadQueuedChecksum(file);
            var variant = await ReadApkMirrorVariant(address, token);
            if (variant == null || !variant.MatchesChecksum(checksum)) return null;
            var candidate = ApkMirrorFile(variant);
            if (!MatchesQueuedMetadata(file, candidate, null) ||
                !FileNames.Extension(file.Name).Equals(FileNames.Extension(candidate.Name), StringComparison.OrdinalIgnoreCase))
                return null;
            candidate.Name = file.Name;
            candidate.Checksum ??= checksum;
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> OpenApkMirror(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var variant = await ReadApkMirrorVariant(file.Url, token);
        if (variant == null || file.Size.HasValue && file.Size != variant.Size ||
            !string.IsNullOrEmpty(file.Checksum) && !variant.MatchesChecksum(file.Checksum))
            throw new IOException("APKMirror did not return the same downloadable variant.");

        var (page, html) = await ReadPublicVideoPost(variant.DownloadPage, "apkmirror.com", token);
        var delivery = html == null ? null : FindApkMirrorLink(page, html, link =>
            link.AbsolutePath.Equals("/wp-content/themes/APKMirror/download.php", StringComparison.OrdinalIgnoreCase) &&
            Regex.IsMatch(link.Query, @"(?:^\?|&)id=[0-9]+(?:&|$)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));
        if (delivery == null) throw new IOException("APKMirror did not publish the file link. Open the variant in your browser.");

        var response = await GetFollowing(delivery, token, (request, target) =>
        {
            if (!IsApkMirrorAddress(target)) throw new IOException("APKMirror redirected outside its file servers.");
            request.Headers.Referrer = page;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            !HasAnonymousAttachment(response) &&
            response.Content.Headers.ContentType?.MediaType is not ("application/vnd.android.package-archive" or "application/octet-stream")))
        {
            using (response) throw new IOException("APKMirror returned a page instead of the package.");
        }
        return response;
    }
}
