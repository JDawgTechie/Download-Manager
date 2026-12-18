using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static bool IsPrimePlusPage(Uri address) =>
        IsPostVideoAddress(address, "primeplus.pro") && PrimePlusPage.IsMatch(address.AbsolutePath);
    private static readonly Regex PrimePlusDownloadAnchor = new(
        """<a\b(?=[^>]*\sdownload(?:\s|=|>))(?<attributes>[^>]+)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsProviderBrowserRelay(Uri address) =>
        IsRoleplayPost(address) || IsPrimePlusPage(address) || RapidGatorFileId(address) != null;

    private static bool IsBrowserRelayDelivery(Uri page, Uri address) =>
        IsPublishedFileDelivery(address) && address != page && !IsProviderBrowserRelay(address) &&
        (RapidGatorFileId(page) == null || RapidGatorMirror(address)) &&
        (!IsRoleplayPost(page) || !IsPostVideoAddress(address, "pornroleplay.org"));

    private async Task<IReadOnlyList<Package>> DiscoverProviderBrowserRelay(Uri source, string destination, CancellationToken token)
    {
        var page = JPublicAddress(source);
        if (IsPrimePlusPage(page))
        {
            foreach (var target in await ReadPrimePlusPublishedDownloads(page, token))
            {
                var published = await DiscoverBrowserRelayTarget(page, target, destination, null, token);
                if (published?.Count > 0) return published;
            }
        }
        if (RequestBrowserLink == null) return null;
        var (selected, account) = await RequestBrowserLink(page, token);
        return await DiscoverBrowserRelayTarget(page, selected, destination, account, token);
    }

    private async Task<Uri[]> ReadPrimePlusPublishedDownloads(Uri page, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, page);
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
        {
            var target = ReadMediaLink(page, location.OriginalString);
            return IsBrowserRelayDelivery(page, target) ? new[] { target } : Array.Empty<Uri>();
        }
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html")
            return Array.Empty<Uri>();
        string html = await ReadText(response.Content, token);
        return PrimePlusDownloadAnchor.Matches(html).Cast<Match>()
            .Select(entry => ReadMediaLink(page, ReadHtmlAttribute(entry.Groups["attributes"].Value, "href")))
            .Where(address => IsBrowserRelayDelivery(page, address)).Distinct().Take(8).ToArray();
    }

    private async Task<IReadOnlyList<Package>> DiscoverBrowserRelayTarget(Uri page, Uri address, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (!IsBrowserRelayDelivery(page, address)) return null;
        var attachment = await ReadBrowserRelayAttachment(page, address, destination, token);
        if (attachment == null) return await DiscoverPackagesCore(address, destination, account, account?.ArchiveOptions,
            token, expandModSources: false);
        BindBrowserRelayAttachment(attachment.Files[0], page, address);
        attachment.Name = attachment.Files[0].Name;
        return new[] { attachment };
    }

    private Task<Package> ReadBrowserRelayAttachment(Uri page, Uri address, string destination, CancellationToken token) =>
        DiscoverHttpAttachment(page, address, destination, token, target => IsBrowserRelayDelivery(page, target),
            getOnUnsupportedHead: true, savedHeaders: new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri }, allowInline: true);

    private static void BindBrowserRelayAttachment(DownloadFile file, Uri page, Uri address)
    {
        file.Url = page;
        file.BrowserRelayFileName = file.Name;
        file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
        bool singleStream = IsPrimePlusPage(page) || RapidGatorFileId(page) != null;
        file.HttpPolicy = new SavedHttpPolicy(true, !singleStream, 0, MaximumChunks: singleStream ? 1 : 0);
    }

    private async Task<DownloadFile> ResolveQueuedBrowserRelay(DownloadFile saved, Uri source, string destination,
        Func<Uri, bool> isProviderPage, CancellationToken token)
    {
        bool exactSize = saved.Size is > 0 && !saved.HasEstimatedSize;
        string checksum = ReadQueuedChecksum(saved);
        if (saved.RequiresAccount || saved.HasSegmentedMedia || !exactSize && checksum == null) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var retained = ReadSavedCrawlerValues(descriptor, properties, "URL", "url", "mainlink", "URL_CONTENT",
            "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER").Select(DirectHttpAddress).Where(isProviderPage);
        var pages = ReadQueuedStreamPages(saved, source, isProviderPage).Concat(retained).ToArray();
        if (pages.Length == 0) return null;
        string identity = BrowserRelayIdentity(pages[0]);
        if (pages.Any(page => BrowserRelayIdentity(page) != identity)) return null;
        var original = JPublicAddress(pages[0]);
        var deliveries = ReadSavedCrawlerValues(descriptor, properties, "directurl", "directlink", "URL", "url")
            .Prepend(SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery)).Append(saved.Url?.OriginalString)
            .Select(DirectHttpAddress).Where(address => IsBrowserRelayDelivery(original, address)).Distinct();
        foreach (var address in deliveries)
        {
            var current = await Match(address);
            if (current != null) return current;
        }
        if (IsPrimePlusPage(original))
        {
            DownloadFile publishedMatch = null;
            foreach (var published in await ReadPrimePlusPublishedDownloads(original, token))
            {
                var current = await Match(published);
                if (current == null) continue;
                if (publishedMatch != null)
                {
                    publishedMatch = null;
                    break;
                }
                publishedMatch = current;
            }
            if (publishedMatch != null) return publishedMatch;
        }
        if (RequestBrowserLink == null) return null;
        var (selected, _) = await RequestBrowserLink(original, token);
        if (!IsBrowserRelayDelivery(original, selected)) return null;
        return await Match(selected) ?? throw new InvalidDataException("The browser download does not match the saved file name and size.");

        async Task<DownloadFile> Match(Uri address)
        {
            var package = await ReadBrowserRelayAttachment(original, address, destination, token);
            var file = package?.Files.SingleOrDefault();
            if (!MatchesBrowserRelayFile(saved, file, allowEstimatedSize: !exactSize)) return null;
            BindBrowserRelayAttachment(file, original, address);
            file.Name = saved.Name;
            file.RelativeFolder = saved.RelativeFolder;
            file.Checksum = checksum;
            return RestoreIdentifiedQueuedFile(saved, file, checksum);
        }
    }

    private static string BrowserRelayIdentity(Uri page) => RapidGatorFileId(page) ?? (IsPrimePlusPage(page) ? page.Segments[2].TrimEnd('/') :
        page.AbsolutePath.Substring(1, page.AbsolutePath.IndexOf('-') - 1));

    private static bool MatchesBrowserRelayFile(DownloadFile saved, DownloadFile candidate, bool allowEstimatedSize = false) =>
        candidate?.Size is > 0 && (!saved.Size.HasValue || allowEstimatedSize || candidate.Size == saved.Size) &&
        string.Equals(candidate.Name, saved.BrowserRelayFileName ?? FileNames.Safe(saved.Name), StringComparison.OrdinalIgnoreCase);

    private async Task<HttpResponseMessage> OpenProviderBrowserRelay(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var address = DirectHttpAddress(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery));
        if (IsBrowserRelayDelivery(file.Url, address))
        {
            var existing = await OpenBrowserRelayResponse(file, address, range, token);
            if (existing.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone) &&
                !(existing.IsSuccessStatusCode && IsUnexpectedHtml(existing, file)))
                return RequireSavedDeliverySize(existing, file, file.Url.Host);
            existing.Dispose();
        }
        if (IsPrimePlusPage(file.Url))
        {
            Uri match = null;
            foreach (var published in await ReadPrimePlusPublishedDownloads(file.Url, token))
            {
                if (!await MatchesAttachment(published)) continue;
                if (match != null)
                {
                    match = null;
                    break;
                }
                match = published;
            }
            if (match != null)
            {
                var fresh = await OpenMatchedAttachment(match);
                if (fresh?.IsSuccessStatusCode == true) return fresh;
                fresh?.Dispose();
            }
        }
        if (RequestBrowserLink == null) throw new IOException("The browser download link has expired.");
        var (selected, _) = await RequestBrowserLink(file.Url, token);
        if (!IsBrowserRelayDelivery(file.Url, selected)) throw new IOException("Paste the current file download link from your browser.");
        if (!await MatchesAttachment(selected))
            throw new InvalidDataException("The browser download does not match the selected file name and size.");
        return await OpenMatchedAttachment(selected) ?? throw new InvalidDataException("The browser download returned a web page.");

        async Task<bool> MatchesAttachment(Uri selectedAddress)
        {
            var package = await ReadBrowserRelayAttachment(file.Url, selectedAddress, null, token);
            return MatchesBrowserRelayFile(file, package?.Files.SingleOrDefault());
        }

        async Task<HttpResponseMessage> OpenMatchedAttachment(Uri selectedAddress)
        {
            var response = await OpenBrowserRelayResponse(file, selectedAddress, range, token);
            if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
            {
                response.Dispose();
                return null;
            }
            if (response.IsSuccessStatusCode)
            {
                RequireSavedDeliverySize(response, file, file.Url.Host);
                file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(selectedAddress.AbsoluteUri);
            }
            return response;
        }
    }

    private Task<HttpResponseMessage> OpenBrowserRelayResponse(DownloadFile file, Uri address, Action<HttpRequestMessage, Uri> range,
        CancellationToken token) => GetFollowing(address, token, (request, target) =>
    {
        if (!IsBrowserRelayDelivery(file.Url, target)) throw new InvalidDataException("The browser download redirected outside file delivery.");
        if (target.Host == address.Host) request.Headers.Referrer = file.Url;
        range?.Invoke(request, target);
    });
}
