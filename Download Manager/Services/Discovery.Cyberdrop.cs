using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] CyberdropDomains =
        { "cyberdrop.cr", "cyberdrop.me", "cyberdrop.to", "cyberdrop.cc", "cyberdrop.ch" };
    private static readonly Regex CyberdropPage = new(
        @"\A/(?<kind>a|e|f|d|v)/(?<id>[a-zA-Z0-9]+)(?:/[^/]+)?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CyberdropJsonLink = new(
        """["']?downloadUrl["']?\s*:\s*(?<value>"(?:[^"\\]|\\.)+")""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string CyberdropDomain(Uri address) =>
        CyberdropDomains.FirstOrDefault(domain => IsPostVideoAddress(address, domain));

    private static Uri NormalizeCyberdrop(Uri address)
    {
        string domain = CyberdropDomain(address);
        var result = new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" };
        if (domain is "cyberdrop.me" or "cyberdrop.to")
            result.Host = address.Host.Substring(0, address.Host.Length - domain.Length) + "cyberdrop.cr";
        return result.Uri;
    }

    private static bool IsCyberdropDelivery(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (CyberdropDomain(address) != null || address.Host == "k1-cd.cdn.gigachad-cdn.ru");

    private static bool IsCyberdropPageFile(Uri address)
    {
        if (CyberdropDomain(address) == null) return false;
        var match = CyberdropPage.Match(address.AbsolutePath);
        return match.Success && match.Groups["kind"].Value is "f" or "e";
    }

    private static bool IsCyberdropDirect(Uri address) => IsCyberdropDelivery(address) &&
        (address.Host == "k1-cd.cdn.gigachad-cdn.ru" || address.Host.StartsWith("fs-", StringComparison.Ordinal) ||
            CyberdropPage.Match(address.AbsolutePath).Groups["kind"].Value is "d" or "v");

    private async Task<Dictionary<string, object>> ReadCyberdropApi(Uri address, Uri reference, CancellationToken token)
    {
        using var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsCyberdropDelivery(target) || CyberdropDomain(target) == null)
                throw new InvalidDataException("Cyberdrop redirected outside its API.");
            request.Headers.Referrer = reference;
            request.Headers.Accept.ParseAdd("application/json");
        });
        if (!response.IsSuccessStatusCode) return null;
        try { return Parse(await ReadText(response.Content, token)); }
        catch (ArgumentException) { return null; }
    }

    private static Uri CyberdropInfo(Uri page) => new("https://api." + CyberdropDomain(page) +
        "/api/file/info/" + CyberdropPage.Match(page.AbsolutePath).Groups["id"].Value);

    private async Task<Package> DiscoverCyberdrop(Uri source, string destination, CancellationToken token)
    {
        string domain = CyberdropDomain(source);
        if (domain == null && !IsCyberdropDirect(source)) return null;
        var page = NormalizeCyberdrop(source);
        var match = CyberdropPage.Match(page.AbsolutePath);
        if (IsCyberdropPageFile(page))
        {
            var metadata = await ReadCyberdropApi(CyberdropInfo(page), page, token);
            string name = Get(metadata, "name");
            if (string.IsNullOrWhiteSpace(name)) return null;
            var single = new Package { Source = source, Destination = destination };
            AddDirect(single, page, FileNames.Safe(name), Number(metadata, "size"));
            return single;
        }
        if (IsCyberdropDirect(page))
            return await DiscoverHttpAttachment(source, page, destination, token, IsCyberdropDelivery,
                getOnUnsupportedHead: true, allowInline: true);
        if (domain == null || match.Groups["kind"].Value != "a") return null;

        string albumId = match.Groups["id"].Value;
        var package = new Package { Source = page, Destination = destination };
        var links = new HashSet<Uri>();
        var visited = new HashSet<Uri>();
        for (var next = page; next != null && visited.Count < 200 && visited.Add(next);)
        {
            using var listing = await GetFollowing(next, token, (_, target) =>
            {
                if (target.Scheme != "https" || CyberdropAlbumId(target) != albumId)
                    throw new InvalidDataException("The Cyberdrop listing redirected outside the selected album.");
            });
            if (!listing.IsSuccessStatusCode || listing.Content.Headers.ContentType?.MediaType != "text/html") break;
            page = listing.RequestMessage.RequestUri;
            visited.Add(page);
            string html = await ReadText(listing.Content, token);
            string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
            package.Name ??= FileNames.Safe(title.Length == 0 ? albumId : title);
            next = null;
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = anchor.Groups["attributes"].Value;
                string href = ReadHtmlAttribute(attrs, "href");
                if (ReadHtmlAttribute(attrs, "rel").Equals("next", StringComparison.OrdinalIgnoreCase) &&
                    Uri.TryCreate(page, WebUtility.HtmlDecode(href), out var address) && CyberdropAlbumId(address) == albumId)
                    next = NormalizeCyberdrop(address);
                AddCyberdropAlbumEntry(package, page, href, ReadHtmlAttribute(attrs, "download"), links);
            }
            foreach (Match link in CyberdropJsonLink.Matches(html))
            {
                var parsed = Parse("{\"url\":" + link.Groups["value"].Value + "}");
                AddCyberdropAlbumEntry(package, page, Get(parsed, "url"), null, links);
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static string CyberdropAlbumId(Uri address) =>
        CyberdropDomain(address) != null && CyberdropPage.Match(address.AbsolutePath) is { Success: true } match &&
        match.Groups["kind"].Value == "a" ? match.Groups["id"].Value : null;

    private static void AddCyberdropAlbumEntry(Package package, Uri page, string href, string name, HashSet<Uri> seen)
    {
        if (string.IsNullOrWhiteSpace(href) || !Uri.TryCreate(page, WebUtility.HtmlDecode(href), out var address) ||
            !IsCyberdropPageFile(address) && !IsCyberdropDirect(address)) return;
        address = NormalizeCyberdrop(address);
        if (!seen.Add(address)) return;
        if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(address.Segments.Last().Trim('/'));
        name = FileNames.Safe(name);
        package.Files.Add(new DownloadFile { Url = address, Name = name, Category = FileNames.Category(name), CyberdropReferrer = page });
    }

    private async Task<HttpResponseMessage> OpenCyberdrop(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var address = NormalizeCyberdrop(file.Url);
        Uri referer = file.CyberdropReferrer == null ? address : NormalizeCyberdrop(file.CyberdropReferrer);
        if (IsCyberdropPageFile(address))
        {
            var metadata = await ReadCyberdropApi(CyberdropInfo(address), address, token);
            if (file.Size is long expected && Number(metadata, "size") is long actual && expected != actual)
                throw new IOException("Cyberdrop returned a different file size for the saved item.");
            if (!Uri.TryCreate(Get(metadata, "auth_url"), UriKind.Absolute, out var auth) || !IsCyberdropDelivery(auth) ||
                CyberdropDomain(auth) == null)
                throw new IOException("Cyberdrop did not issue a file download link.");
            var result = await ReadCyberdropApi(auth, address, token);
            if (!Uri.TryCreate(Get(result, "url"), UriKind.Absolute, out address) || !IsCyberdropDelivery(address))
                throw new IOException("Cyberdrop did not publish a downloadable file.");
        }
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsCyberdropDelivery(target)) throw new InvalidDataException("The file redirected outside Cyberdrop.");
            if (CyberdropDomain(referer) != null) request.Headers.Referrer = referer;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Cyberdrop returned a page instead of a file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedCyberdrop(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        if (!IsCyberdropPageFile(saved.Url) && !IsCyberdropDirect(saved.Url)) return null;
        var original = IsCyberdropPageFile(saved.Url) ? saved.Url : IsCyberdropPageFile(source) ? source : null;
        Uri referrer = saved.CyberdropReferrer;
        if (original == null && CyberdropAlbumId(source) != null)
        {
            var album = await DiscoverCyberdrop(source, destination, token);
            var candidates = album?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            if (candidates?.Length == 1)
            {
                original = candidates[0].Url;
                referrer = candidates[0].CyberdropReferrer;
            }
        }
        var package = await DiscoverCyberdrop(original ?? saved.Url, destination, token);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var replacement = RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
        if (replacement != null) replacement.CyberdropReferrer = referrer;
        return replacement;
    }
}
