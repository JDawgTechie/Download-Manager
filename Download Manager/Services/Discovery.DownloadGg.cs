using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string DownloadGg = "download.gg";
    private static readonly Uri DownloadGgOrigin = new("https://download.gg/");
    private static readonly Regex DownloadGgPath = new(
        @"\A/(?:analyz|file|iframe)-(?<id>[0-9]+_[a-f0-9]{16})/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DownloadGgName = new(
        """<div\b[^>]*class\s*=\s*["'][^"']*\bname\b[^"']*["'][^>]*>(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DownloadGgSize = new(
        """<[^>]*class\s*=\s*["'][^"']*\bfile-size\b[^"']*["'][^>]*>(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsDownloadGgFile(Uri source) =>
        IsPostVideoAddress(source, DownloadGg) && DownloadGgPath.IsMatch(source.AbsolutePath);

    internal static bool IsRestartableLegacySingleStream(DownloadFile saved, DownloadFile current)
    {
        if (current.HttpPolicy?.Resume != false || current.Size is not > 0 || current.HasEstimatedSize ||
            !string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase)) return false;
        if (saved.EngineHost == Nutstore)
            return (saved.Size is not > 0 || saved.HasEstimatedSize || current.Size == saved.Size) &&
                IsRestartableLegacyNutstore(saved, current);
        if (saved.Size is not > 0 || saved.HasEstimatedSize || current.Size != saved.Size) return false;
        if (saved.EngineHost == EpubBooks) return IsRestartableLegacyEpubBook(saved, current);
        if (saved.EngineHost is "downloadgg" or DownloadGg && IsDownloadGgFile(current.Url))
            return !IsDownloadGgFile(saved.Url) || string.Equals(
                DownloadGgPath.Match(saved.Url.AbsolutePath).Groups["id"].Value,
                DownloadGgPath.Match(current.Url.AbsolutePath).Groups["id"].Value, StringComparison.OrdinalIgnoreCase);
        if (!Dz4upDomains.Contains(saved.EngineHost, StringComparer.OrdinalIgnoreCase) || !IsDz4upShare(current.Url) ||
            current.Url.AbsolutePath.StartsWith("/files/", StringComparison.OrdinalIgnoreCase)) return false;
        return !IsDz4upShare(saved.Url) || saved.Url.AbsolutePath.StartsWith("/files/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(saved.Url.Segments[1].TrimEnd('/'), current.Url.Segments[1].TrimEnd('/'), StringComparison.Ordinal);
    }

    private async Task<Package> DiscoverDownloadGg(Uri source, string destination, CancellationToken token)
    {
        if (!IsDownloadGgFile(source)) return null;
        string id = DownloadGgPath.Match(source.AbsolutePath).Groups["id"].Value;
        var address = new Uri(DownloadGgOrigin, "file-" + id);
        var (_, html) = await ReadPublicVideoPost(address, DownloadGg, token);
        if (html == null || ShareChallenge.IsMatch(html)) return null;
        string name = WebUtility.HtmlDecode(DownloadGgName.Match(html).Groups["value"].Value).Trim();
        if (name.Length == 0) name = id;
        string value = DownloadGgSize.Match(html).Groups["value"].Value.ToUpperInvariant().Replace('O', 'B');
        var package = new Package { Source = address, Destination = destination };
        AddDirect(package, address, FileNames.Safe(name), ParseDataHuSize(value));
        package.Files[0].HasEstimatedSize = package.Files[0].Size.HasValue &&
            (value.IndexOfAny(new[] { '.', ',' }) >= 0 || DataHuSize.Match(value).Groups["unit"].Length > 1);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumActiveFiles: 1);
        return package;
    }

    private static bool IsDownloadGgDelivery(Uri address) => address is { Scheme: "https" } && IsPostVideoAddress(address, DownloadGg) &&
        address.AbsolutePath.StartsWith("/download/", StringComparison.OrdinalIgnoreCase);

    private async Task<DownloadFile> ResolveQueuedDownloadGg(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var pages = ReadQueuedStreamPages(saved, source, IsDownloadGgFile)
            .GroupBy(address => address.PathAndQuery, StringComparer.Ordinal).Take(2).ToArray();
        if (pages.Length != 1) return null;
        var page = pages[0].First();
        var package = await DiscoverDownloadGg(page, destination, token);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        if (current.HasEstimatedSize || !current.Size.HasValue)
        {
            using var delivery = await OpenDownloadGg(current, token);
            if (delivery.StatusCode != HttpStatusCode.OK ||
                delivery.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return null;
            current.Size = delivery.Content.Headers.ContentLength;
            current.HasEstimatedSize = false;
        }
        current.RelativeFolder = saved.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenDownloadGg(DownloadFile file, CancellationToken token)
    {
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(DownloadGgOrigin, file.Url, jar, token, siteName: "Download.gg");
        if (ShareChallenge.IsMatch(html)) throw new IOException("Complete the download step on the Download.gg website.");
        foreach (Match form in TakefileForms.Matches(html))
        {
            string attrs = form.Groups["attributes"].Value;
            if (!Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "action")), out var address) ||
                !IsDownloadGgDelivery(address) || !IsTakefileOrigin(DownloadGgOrigin, address)) continue;
            string method = ReadHtmlAttribute(attrs, "method");
            if (!string.Equals(method, "post", StringComparison.OrdinalIgnoreCase)) continue;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
            {
                string attributes = input.Groups["attributes"].Value;
                string name = ReadHtmlAttribute(attributes, "name");
                string kind = ReadHtmlAttribute(attributes, "type");
                if (name.Length == 0 || kind is "button" or "file" or "password" ||
                    kind is "checkbox" or "radio" && !Regex.IsMatch(attributes, @"\bchecked\b", RegexOptions.IgnoreCase)) continue;
                fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "value"));
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, address);
            AddDownloadGgHeaders(request, address);
            request.Content = new FormUrlEncodedContent(fields);
            var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is 301 or 302 or 303 && response.Headers.Location != null)
            {
                var next = new Uri(address, response.Headers.Location);
                response.Dispose();
                if (!IsDownloadGgDelivery(next)) throw new InvalidDataException("Download.gg redirected outside its download service.");
                response = await GetFollowing(next, token, AddDownloadGgHeaders);
            }
            if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
            {
                using (response) throw new IOException("Download.gg returned a page instead of the file.");
            }
            return RequireSavedDeliverySize(response, file, "Download.gg");
        }
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
            if (!Uri.TryCreate(page, href, out var address) || !IsDownloadGgDelivery(address)) continue;
            var response = await GetFollowing(address, token, AddDownloadGgHeaders);
            if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
            {
                using (response) throw new IOException("Download.gg returned a page instead of the file.");
            }
            return RequireSavedDeliverySize(response, file, "Download.gg");
        }
        throw new IOException("Download.gg did not publish a download for this file.");

        void AddDownloadGgHeaders(HttpRequestMessage request, Uri target)
        {
            if (!IsDownloadGgDelivery(target)) throw new InvalidDataException("Download.gg redirected outside its download service.");
            request.Headers.Referrer = page;
            if (!IsTakefileOrigin(DownloadGgOrigin, target)) return;
            string cookie = jar.GetCookieHeader(target);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }
    }
}
