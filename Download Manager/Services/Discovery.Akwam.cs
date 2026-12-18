using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] AkwamDomains =
        { "ak.sv", "akwam.to", "akwam.org", "akwam.cx", "akwam.cc", "akwam.bond", "akwam.cz", "akwam.news", "akwam.im" };
    private static readonly Regex AkwamDownloadPath = new(
        @"\A/(?:old/)?download/(?<id>[a-z0-9]{1,64})/(?<slug>[^/]+)/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AkwamListingPath = new(
        @"\A/(?:(?:movie|series|show|episode|old)/[0-9]+(?:/[^/]+)?|link/[0-9]+)/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AkwamName = new(
        @"<h1\b[^>]*>\s*(?<name>[^<]+)</h1>|<title\b[^>]*>\s*(?<name>[^<]+)</title>",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AkwamAnchors = new(
        @"<a\b(?<attributes>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AkwamLoader = new(
        """<\w+\b[^>]*\bclass\s*=\s*(?:"[^"]*\bbtn-loader\b[^"]*"|'[^']*\bbtn-loader\b[^']*')[^>]*>\s*<a\b(?<attributes>[^>]*)>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AkwamEpisodeSection = new(
        """\bid\s*=\s*["'](?:series|show)-episodes["'][^>]*>(?<episodes>.*?)(?=\bwidget-4\b|\z)""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex AkwamEstimate = new(
        @"حجم الملف\s*(?<size>[0-9]+(?:\.[0-9]+)?\s*[KMGT])\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsAkwamAddress(Uri address) => address is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(address) && AkwamDomains.Any(domain => IsHost(address, domain));

    private static string AkwamDownloadId(Uri address) => IsAkwamAddress(address)
        ? AkwamDownloadPath.Match(address.AbsolutePath).Groups["id"].Value.ToLowerInvariant() : "";

    private static Uri SecureAkwamAddress(Uri address) =>
        new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri;

    private static Uri AkwamLink(Uri page, string attributes)
    {
        string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
        return !string.IsNullOrWhiteSpace(href) && Uri.TryCreate(page, href, out var address) && IsAkwamAddress(address)
            ? SecureAkwamAddress(address) : null;
    }

    private async Task<(Uri Page, string Html)> ReadAkwamPage(Uri address, CancellationToken token)
    {
        string id = AkwamDownloadId(address);
        using var response = await GetFollowing(address, token, (_, location) =>
        {
            if (!IsAkwamAddress(location) || location.Scheme != "https" ||
                id.Length > 0 && AkwamDownloadId(location) != id)
                throw new InvalidDataException("Akwam redirected outside the selected page.");
        });
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html")
            return default;
        return (response.RequestMessage.RequestUri, await ReadText(response.Content, token));
    }

    private static string AkwamTitle(string html, string fallback)
    {
        string title = WebUtility.HtmlDecode(AkwamName.Match(html).Groups["name"].Value)
            .Replace(" | اكوام", "").Replace(" - اكوام", "").Trim();
        return title.Length == 0 ? fallback : title;
    }

    private static (DownloadFile File, Uri Delivery) ReadAkwamFile(Uri page, string html)
    {
        var delivery = AkwamLoader.Matches(html).Cast<Match>()
            .Select(loader => AkwamLink(page, loader.Groups["attributes"].Value))
            .FirstOrDefault(IsAkwamFileAddress);
        if (delivery == null) return default;
        string name = FileNames.Safe(AkwamTitle(html, Uri.UnescapeDataString(delivery.Segments.Last())));
        return (new DownloadFile
        {
            Url = page, Name = name, Category = FileNames.Category(name),
            Size = AkwamEstimate.Match(html).Groups["size"].Value is { Length: > 0 } size ? ReadPublishedSize(size + "B") : null,
            HasEstimatedSize = true,
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: true, RequestIntervalMilliseconds: 0)
        }, delivery);
    }

    private static Uri ReadAkwamExternalLink(Uri page, string html)
    {
        foreach (Match loader in AkwamLoader.Matches(html))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(loader.Groups["attributes"].Value, "href"));
            if (!string.IsNullOrWhiteSpace(href) && Uri.TryCreate(page, href, out var address) &&
                IsWebDestination(address) && address.IsDefaultPort && !IsAkwamAddress(address))
                return address;
        }
        return null;
    }

    private static bool IsAkwamFileAddress(Uri address) => IsAkwamAddress(address) && address.Scheme == "https" &&
        address.AbsolutePath != "/" && AkwamDownloadId(address).Length == 0 && !AkwamListingPath.IsMatch(address.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverAkwam(Uri source, string destination, CancellationToken token,
        bool allowBrowserHandoff)
    {
        if (!IsAkwamAddress(source) || AkwamDownloadId(source).Length == 0 && !AkwamListingPath.IsMatch(source.AbsolutePath))
            return null;
        var package = new Package { Source = source, Destination = destination, Name = "Akwam" };
        var pending = new Queue<Uri>();
        Uri initial = SecureAkwamAddress(source);
        var seen = new HashSet<Uri> { initial };
        var files = new HashSet<string>(StringComparer.Ordinal);
        var forwarded = new List<Package>();
        pending.Enqueue(initial);
        while (pending.Count > 0)
        {
            var next = pending.Dequeue();
            var (page, html) = await ReadAkwamPage(next, token);
            if (html == null) continue;
            if (next == initial) package.Name = AkwamTitle(html, package.Name);
            string id = AkwamDownloadId(page);
            if (id.Length > 0)
            {
                if (!files.Contains(id) && ReadAkwamFile(page, html).File is { } file)
                {
                    files.Add(id);
                    package.Files.Add(file);
                }
                else if (allowBrowserHandoff && !files.Contains(id) && ReadAkwamExternalLink(page, html) is { } destinationLink)
                {
                    var entries = await DiscoverPackagesCore(destinationLink, destination, null, null, token, expandModSources: false);
                    if (entries.Count > 0)
                    {
                        files.Add(id);
                        forwarded.AddRange(entries);
                    }
                }
                else if (next == initial && allowBrowserHandoff && RequestBrowserLink != null)
                {
                    var (selection, selectedAccount) = await RequestBrowserLink(page, token);
                    token.ThrowIfCancellationRequested();
                    if (!IsWebDestination(selection)) throw new IOException("The Akwam browser step was canceled.");
                    if (!IsAkwamAddress(selection))
                        return await DiscoverPackagesCore(selection, destination, selectedAccount, selectedAccount?.ArchiveOptions,
                            token, expandModSources: false);
                    var target = SecureAkwamAddress(selection);
                    if (!IsAkwamFileAddress(target)) throw new IOException("The browser did not return an Akwam file link.");
                    var headers = new Dictionary<string, string> { ["Referer"] = page.GetLeftPart(UriPartial.Authority) + "/" };
                    var selected = await DiscoverHttpAttachment(page, target, destination, token, IsAkwamFileAddress,
                        getOnUnsupportedHead: true, savedHeaders: headers);
                    if (selected == null) throw new IOException("Akwam did not return a file for the browser link.");
                    foreach (var entry in selected.Files) entry.SavedHttpHeaders = headers;
                    return new[] { selected };
                }
                continue;
            }

            string episodes = AkwamEpisodeSection.Match(html).Groups["episodes"].Value;
            foreach (Match anchor in AkwamAnchors.Matches(episodes.Length > 0 ? episodes : html))
            {
                var address = AkwamLink(page, anchor.Groups["attributes"].Value);
                if (address == null || seen.Contains(address)) continue;
                bool linkedPage = AkwamDownloadId(address).Length > 0 || address.AbsolutePath.StartsWith("/link/", StringComparison.Ordinal) &&
                    AkwamListingPath.IsMatch(address.AbsolutePath) || episodes.Length > 0 &&
                    address.AbsolutePath.StartsWith("/episode/", StringComparison.Ordinal) && AkwamListingPath.IsMatch(address.AbsolutePath);
                if (linkedPage && seen.Add(address)) pending.Enqueue(address);
            }
            if (seen.Count > 5000)
                throw new InvalidDataException("The Akwam listing contains too many linked pages.");
        }
        if (package.Files.Count > 0) forwarded.Insert(0, package);
        return forwarded.Count > 0 ? forwarded : null;
    }

    private static Uri SavedAkwamReferrer(DownloadFile file) => IsAkwamFileAddress(file.Url) &&
        file.SavedHttpHeaders?.Count == 1 && file.ProtectedHttpHeaders == null && file.HttpPolicy?.UsePost != true &&
        file.SavedHttpHeaders?.TryGetValue("Referer", out string value) == true &&
        Uri.TryCreate(value, UriKind.Absolute, out var page) && IsAkwamAddress(page) && page.Scheme == "https" ? page : null;

    private async Task<HttpResponseMessage> OpenAkwam(DownloadFile file, Action<HttpRequestMessage, Uri> setRange,
        CancellationToken token)
    {
        var (page, html) = await ReadAkwamPage(SecureAkwamAddress(file.Url), token);
        if (html == null || ReadAkwamFile(page, html).Delivery is not { } delivery)
            throw new IOException("Akwam did not publish a download for this file.");
        return await OpenAkwamDelivery(file, page, delivery, setRange, token);
    }

    private async Task<HttpResponseMessage> OpenAkwamDelivery(DownloadFile file, Uri page, Uri delivery,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token, HttpMethod method = null)
    {
        var response = await GetFollowing(delivery, token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsAkwamAddress(target))
                throw new InvalidDataException("Akwam redirected outside its download service.");
            request.Headers.Referrer = new Uri(page.GetLeftPart(UriPartial.Authority) + "/");
            setRange?.Invoke(request, target);
        }, method);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Akwam returned a page instead of the requested file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedAkwam(DownloadFile file, CancellationToken token)
    {
        if (AkwamDownloadId(file.Url).Length == 0) return null;
        try
        {
            var (page, html) = await ReadAkwamPage(SecureAkwamAddress(file.Url), token);
            if (html == null) return null;
            var (candidate, delivery) = ReadAkwamFile(page, html);
            string checksum = ReadQueuedChecksum(file);
            bool knownSize = file.Size.HasValue && !file.HasEstimatedSize;
            if (candidate == null || (!string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) &&
                (!knownSize || checksum == null)))
                return null;
            if (knownSize)
            {
                using var head = await OpenAkwamDelivery(candidate, page, delivery, null, token, HttpMethod.Head);
                using var probe = head.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented
                    ? await OpenAkwamDelivery(candidate, page, delivery, (request, _) =>
                    {
                        request.Headers.Range = new RangeHeaderValue(0, 0);
                        request.Headers.AcceptEncoding.ParseAdd("identity");
                    }, token)
                    : null;
                var metadata = probe ?? head;
                var range = metadata.Content.Headers.ContentRange;
                long? length = metadata.StatusCode switch
                {
                    HttpStatusCode.OK => metadata.Content.Headers.ContentLength,
                    HttpStatusCode.PartialContent when range is { Unit: "bytes", From: 0, To: 0 } => range.Length,
                    _ => null
                };
                if (length != file.Size) return null;
                candidate.Size = file.Size;
                candidate.HasEstimatedSize = false;
            }
            candidate.Name = file.Name;
            candidate.Checksum = checksum;
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
