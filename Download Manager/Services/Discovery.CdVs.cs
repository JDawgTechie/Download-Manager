using System.Collections;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string CdVs = "cd-vs.com";
    private static readonly Uri CdVsApi = new("https://emb.cd-vs.com/");
    private static readonly Regex CdVsPath = new(@"\A/embed/(?<id>[a-fA-F0-9-]{1,80})/?\z", RegexOptions.CultureInvariant);

    private static bool IsCdVsEmbed(Uri address) =>
        IsPostVideoAddress(address, CdVs) && CdVsPath.IsMatch(address.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverCdVs(Uri source, string destination, CancellationToken token,
        bool expandDestinations = true)
    {
        if (!IsPostVideoAddress(source, CdVs)) return null;
        string id = CdVsPath.Match(source.AbsolutePath).Groups["id"].Value;
        if (id.Length == 0) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var endpoint = new Uri(CdVsApi, "api/get-video?id=" + id + "&counter=0&prev_id=");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        var metadata = Parse(await ReadText(response.Content, token));
        if (metadata == null) return null;
        var links = metadata.TryGetValue("urls", out var items) && items is IList list ? list.OfType<string>() : Enumerable.Empty<string>();
        var packages = new List<Package>();
        var published = new Package { Source = page, Name = FileNames.Safe(Get(metadata, "title") ?? id), Destination = destination };
        var seen = new HashSet<Uri>();
        foreach (string link in links.Append(Get(metadata, "url")))
        {
            if (!Uri.TryCreate(page, link, out var address) || address.Scheme != "https" || !IsDebridPublicLink(address) ||
                IsHost(address, CdVs) && CdVsPath.IsMatch(address.AbsolutePath) || seen.Contains(address)) continue;
            try
            {
                string extension = FileNames.Extension(address.AbsolutePath).ToLowerInvariant();
                if (extension is ".mp4" or ".webm" or ".m3u8")
                {
                    int firstFile = published.Files.Count;
                    await AddPostVideoResource(published, address, seen, token, referrer: page);
                    foreach (var file in published.Files.Skip(firstFile).Where(file => file.Hls == null))
                        file.SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
                }
                else if (expandDestinations && seen.Add(address))
                    packages.AddRange(await DiscoverPackagesCore(address, destination, null, null, token, expandModSources: false));
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or TimeoutException or InvalidDataException) { }
        }
        if (published.Files.Count > 0) packages.Insert(0, published);
        return packages.Count > 0 ? packages : null;
    }

    private async Task<DownloadFile> ResolveQueuedCdVs(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var embed = IsCdVsEmbed(saved.Url) ? saved.Url : IsCdVsEmbed(source) ? source : null;
        if (embed == null) return null;
        var packages = await DiscoverCdVs(embed, destination, token, expandDestinations: false);
        return await MatchQueuedPublishedMedia(saved, packages?.SingleOrDefault(), address =>
            IsCdVsEmbed(saved.Url) ? IsPostVideoAddress(address, CdVs) : address.Host == saved.Url?.Host, token);
    }
}
