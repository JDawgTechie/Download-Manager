using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Chip = "chip.de";
    private static readonly Regex ChipPage = new(
        @"\A/(?<kind>download|downloads|video|bildergalerie)/.+\.html\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ChipData = new(
        """\bdata-cpx-submit\s*=\s*["'](?<data>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ChipEncodedUrl = new(@"\baHR0[a-zA-Z0-9+/_=-]{25,8192}", RegexOptions.CultureInvariant);
    private static readonly Regex ChipDownloadValue = new(
        """"downloadUrl"\s*:\s*"(?<url>[^"]+)"""", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string ChipKind(Uri address) => IsPostVideoAddress(address, Chip) ?
        ChipPage.Match(address.AbsolutePath).Groups["kind"].Value.ToLowerInvariant() : "";

    private static bool IsChipDelivery(Uri address) => address is { Scheme: "https" } && IsPostVideoAddress(address, Chip);

    private static Uri ChipManualLink(Uri page, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(page, WebUtility.HtmlDecode(value), out var address) ||
            !IsChipDelivery(address)) return null;
        var query = HttpUtility.ParseQueryString(address.Query);
        if (address.AbsolutePath.TrimEnd('/') == "/intern/dl")
        {
            string source = query["a017"];
            if (source != null && !source.Equals("chip", StringComparison.OrdinalIgnoreCase)) return null;
            if (!Uri.TryCreate(query["url"], UriKind.Absolute, out address) || !IsChipDelivery(address)) return null;
            query = HttpUtility.ParseQueryString(address.Query);
        }
        return address.AbsolutePath.StartsWith("/downloads/getfile/", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(query["deliver"], "web", StringComparison.OrdinalIgnoreCase) ? address : null;
    }

    private static Uri FindChipManualLink(Uri page, string html)
    {
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            if (ChipManualLink(page, ReadHtmlAttribute(link.Groups["attributes"].Value, "href")) is { } manual)
                return manual;
        foreach (Match data in ChipData.Matches(html))
        {
            string markup = Uri.UnescapeDataString(WebUtility.HtmlDecode(data.Groups["data"].Value)).Replace("\\/", "/");
            foreach (Match encoded in ChipEncodedUrl.Matches(markup))
            {
                string base64 = encoded.Value.Replace('-', '+').Replace('_', '/');
                base64 = base64.PadRight((base64.Length + 3) / 4 * 4, '=');
                try
                {
                    string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
                    if (!decoded.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) decoded = Uri.UnescapeDataString(decoded);
                    if (ChipManualLink(page, decoded) is { } manual) return manual;
                }
                catch (FormatException) { }
            }
        }
        return null;
    }

    private async Task<Uri> ResolveChipManualLink(Uri page, string html, CancellationToken token)
    {
        var manual = FindChipManualLink(page, html);
        if (manual == null) return null;
        using var response = await GetFollowing(manual, token, (request, target) =>
        {
            if (!IsChipDelivery(target)) throw new InvalidDataException("The manual download redirected outside CHIP.");
            request.Headers.Referrer = page;
        });
        if (!response.IsSuccessStatusCode) return null;
        if (HasAnonymousAttachment(response)) return response.RequestMessage.RequestUri;
        if (response.Content.Headers.ContentType?.MediaType != "text/html") return null;
        string publish = WebUtility.HtmlDecode(await ReadText(response.Content, token));
        string value = ChipDownloadValue.Match(publish).Groups["url"].Value.Replace("\\/", "/");
        return Uri.TryCreate(value, UriKind.Absolute, out var file) && IsChipDelivery(file) &&
            file.AbsolutePath.StartsWith("/securedl/", StringComparison.OrdinalIgnoreCase) ? file : null;
    }

    private async Task<Package> DiscoverChip(Uri source, string destination, CancellationToken token)
    {
        string kind = ChipKind(source);
        if (kind.Length == 0) return null;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, Chip, token);
        if (html == null) return null;
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(title.Length == 0 ? page.Segments.Last() : title) };
        var seen = new HashSet<Uri>();
        if (kind == "video")
            await AddPublicPostMedia(package, page, html, Chip, seen, token);
        else if (kind == "bildergalerie")
        {
            foreach (Match block in PublishedAudioJson.Matches(html))
            {
                Dictionary<string, object> article;
                try { article = Parse(WebUtility.HtmlDecode(block.Groups["json"].Value)); }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException) { continue; }
                if (Get(article, "@type") != "NewsArticle" || !article.TryGetValue("image", out var images)) continue;
                string heading = Get(article, "headline");
                if (!string.IsNullOrWhiteSpace(heading)) package.Name = FileNames.Safe(WebUtility.HtmlDecode(heading));
                var entries = images is IList list ? list.Cast<object>() : new[] { images };
                foreach (var image in entries)
                {
                    string value = image is Dictionary<string, object> row ? Get(row, "url") : image as string;
                    if (!Uri.TryCreate(value, UriKind.Absolute, out var asset) || !IsChipDelivery(asset) ||
                        !seen.Add(new Uri(asset.GetLeftPart(UriPartial.Path)))) continue;
                    string extension = FileNames.Extension(asset.AbsolutePath);
                    string suffix = (package.Files.Count + 1).ToString("D3", CultureInfo.InvariantCulture);
                    AddDirect(package, asset, package.Name + "_" + suffix + (extension.Length == 0 ? ".jpg" : extension), null);
                }
            }
        }
        else if (await ResolveChipManualLink(page, html, token) is { } delivery)
        {
            var file = await DiscoverHttpAttachment(page, delivery, destination, token, IsChipDelivery, getOnUnsupportedHead: true, allowInline: true);
            if (file != null) file.Files[0].Url = address;
            return file;
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<HttpResponseMessage> OpenChip(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(file.Url, Chip, token);
        var delivery = html == null ? null : await ResolveChipManualLink(page, html, token);
        if (delivery == null) throw new IOException("CHIP did not publish a manual download for the saved file.");
        var response = await GetFollowing(delivery, token, (request, target) =>
        {
            if (!IsChipDelivery(target)) throw new InvalidDataException("The manual download redirected outside CHIP.");
            request.Headers.Referrer = page;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            file.Size is long expected && (response.Content.Headers.ContentRange?.Length ??
                response.Content.Headers.ContentLength) is long size && size != expected))
        {
            using (response) throw new IOException("CHIP did not return the saved file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedChip(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        var page = ChipKind(saved.Url).Length > 0 ? saved.Url :
            IsChipDelivery(saved.Url) && ChipKind(source).Length > 0 ? source : null;
        if (page == null || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var package = await DiscoverChip(page, destination, token);
        if (ChipKind(page) is "video" or "bildergalerie")
            return await MatchQueuedPublishedMedia(saved, package, IsChipDelivery, token,
                requireName: ChipKind(page) == "bildergalerie");

        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }
}
