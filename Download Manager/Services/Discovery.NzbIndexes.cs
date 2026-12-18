using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string NzbIndex = "nzbindex.com";
    private const string NzbKing = "nzbking.com";
    private static readonly Uri NzbIndexOrigin = new("https://nzbindex.com/");
    private static readonly Regex NzbCollection = new(@"\A/collection/(?<path>[0-9]+/[^/]+\.nzb)\z", RegexOptions.IgnoreCase);
    private static readonly Regex NzbKingDetails = new(@"\A/details(?::|%3a)[a-f0-9]{24}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NzbKingTitle = new("""<div\b[^>]*class=["']post-detail-subject["'][^>]*>(?<value>[^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex NzbSearchFilename = new(@"[^a-z0-9.\-\s]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsNzbSearch(Uri address) => IsPostVideoAddress(address, NzbIndex) &&
        address.AbsolutePath.TrimEnd('/') is "" or "/search" &&
        !string.IsNullOrWhiteSpace(HttpUtility.ParseQueryString(address.Query)["q"]);

    private static bool IsNzbKingDetails(Uri address) => IsPostVideoAddress(address, NzbKing) && NzbKingDetails.IsMatch(address.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedNzbIndexEntry(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (!IsNativeUsenetAccount(account) || saved.FileAccount?.Matches(account) == false || string.IsNullOrWhiteSpace(saved.Name))
            return null;
        bool IsIndexManifest(Uri address) => IsPostVideoAddress(address, NzbIndex) && IsDirectNzb(address);
        var page = IsIndexManifest(saved.Url) || IsNzbKingDetails(saved.Url) ? saved.Url :
            IsIndexManifest(source) || IsNzbKingDetails(source) ? source : null;
        if (page == null) return null;
        if (NzbCollection.Match(page.AbsolutePath) is { Success: true } collection)
            page = new Uri(NzbIndexOrigin, "download/" + collection.Groups["path"].Value);
        var package = IsNzbKingDetails(page)
            ? await DiscoverNzbKing(page, destination, account, token, saved.Name)
            : await OpenNzbManifest(page, destination, account, token, saved.Name);
        var file = package.Files.SingleOrDefault();
        if (file == null) return null;
        file.Size = saved.Size ?? file.Size;
        file.HasEstimatedSize = saved.Size.HasValue ? saved.HasEstimatedSize : file.HasEstimatedSize;
        file.RelativeFolder = saved.RelativeFolder ?? file.RelativeFolder;
        file.Checksum = ReadQueuedChecksum(saved);
        return file;
    }

    private async Task<IReadOnlyList<Package>> DiscoverNzbSearch(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var query = HttpUtility.ParseQueryString(source.Query);
        if (!int.TryParse(query["p"], out int page) || page < 0) query["p"] = "0";
        var address = new Uri(NzbIndexOrigin, "search/json?" + query);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"NZBIndex returned HTTP {(int)response.StatusCode}.");
        string body = (await ReadText(response.Content, token)).TrimStart();
        if (!body.StartsWith("{", StringComparison.Ordinal)) throw new IOException("NZBIndex did not return search results.");
        var results = ArdObjects(Parse(body), "results");
        var packages = new List<Package>();
        var seen = new HashSet<long>();
        foreach (var item in results)
        {
            if (string.Equals(Get(item, "complete"), "false", StringComparison.OrdinalIgnoreCase) ||
                Number(item, "id") is not long id || id <= 0 || !seen.Add(id)) continue;
            string name = NzbSearchFilename.Replace(Get(item, "name") ?? "", "");
            name = Regex.Replace(name, "yenc", "", RegexOptions.IgnoreCase).Trim();
            name = Regex.Replace(name, @"\s+", "-");
            if (name.Length == 0) name = "release";
            var manifest = new Uri(NzbIndexOrigin, $"download/{id}/{Uri.EscapeDataString(name)}.nzb");
            try { packages.AddRange(await DiscoverNzb(manifest, destination, account, token)); }
            catch (HttpRequestException) when (!token.IsCancellationRequested) { }
            catch (InvalidDataException) when (!token.IsCancellationRequested) { }
        }
        if (packages.Count == 0) throw new IOException("NZBIndex returned no complete, downloadable results on this page.");
        return packages;
    }

    private async Task<Package> DiscoverNzbKing(Uri source, string destination, SavedAccount account, CancellationToken token,
        string savedName = null)
    {
        source = JPublicAddress(source);
        var origin = new Uri(source.GetLeftPart(UriPartial.Authority));
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, source, jar, token, siteName: "NZBKing");
        var (action, fields) = ReadRegionalForm(origin, page, html, (target, _) =>
            target.AbsolutePath.TrimEnd('/') == "/nzb");
        if (action == null) throw new IOException("NZBKing did not publish the manifest download form.");

        using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Referrer = page;
        string cookies = jar.GetCookieHeader(action);
        if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
        using var response = await SendForHeaders(request, token);
        string title = FilePageValue(NzbKingTitle, html);
        if (title.Length == 0)
        {
            var disposition = response.Content.Headers.ContentDisposition;
            title = Path.GetFileNameWithoutExtension(disposition?.FileNameStar ?? disposition?.FileName?.Trim('"'));
        }
        return await ReadNzbResponse(response, source, destination, account, token, title, savedName);
    }
}
