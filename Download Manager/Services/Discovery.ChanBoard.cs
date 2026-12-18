using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri ChanApi = new("https://a.4cdn.org/");
    private static readonly Uri ChanMedia = new("https://i.4cdn.org/");
    private static readonly Regex ChanBoardPath = new(
        @"\A/(?<board>[a-z0-9]{1,12})(?:/thread/(?<thread>[0-9]{1,18})(?:/[^/]+)?)?/?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex ChanExtension = new(@"\A\.[a-zA-Z0-9]{1,8}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ChanAttachment = new(@"\A/(?<board>[a-z0-9]{1,12})/(?:src/)?(?<file>[0-9]{1,18}\.[a-zA-Z0-9]{1,8})\z",
        RegexOptions.CultureInvariant);
    private static readonly SavedHttpPolicy ChanApiPolicy = new(Resume: true, Parallel: false, RequestIntervalMilliseconds: 1050,
        ProbeRanges: false);
    private readonly ConcurrentDictionary<Uri, (DateTimeOffset Checked, DateTimeOffset? Modified, string Json)> chanCache = new();

    private async Task<string> ReadChanApi(string path, CancellationToken token)
    {
        var endpoint = new Uri(ChanApi, path);
        chanCache.TryGetValue(endpoint, out var cached);
        if (cached.Json != null && DateTimeOffset.UtcNow - cached.Checked < TimeSpan.FromSeconds(10)) return cached.Json;
        RegisterHttpSpacing(endpoint, ChanApiPolicy);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.IfModifiedSince = cached.Modified;
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode == HttpStatusCode.NotModified && cached.Json != null)
        {
            chanCache[endpoint] = (DateTimeOffset.UtcNow, cached.Modified, cached.Json);
            return cached.Json;
        }
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        string json = await ReadText(response.Content, token);
        if (chanCache.Count >= 64) chanCache.Clear();
        chanCache[endpoint] = (DateTimeOffset.UtcNow, response.Content.Headers.LastModified, json);
        return json;
    }

    private async Task<IReadOnlyList<Package>> DiscoverChanBoard(Uri source, string destination, CancellationToken token)
    {
        if (source is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } || !IsWeb(source) ||
            source.Host is not ("boards.4chan.org" or "boards.4channel.org")) return null;
        var match = ChanBoardPath.Match(source.AbsolutePath);
        if (!match.Success) return null;
        string board = match.Groups["board"].Value;
        string thread = match.Groups["thread"].Value;
        var origin = new Uri("https://" + source.Host + "/");
        if (thread.Length > 0)
        {
            var package = await ReadChanThread(origin, destination, board, thread, token);
            return package == null ? null : new[] { package };
        }

        string index = await ReadChanApi(board + "/threads.json", token);
        if (index == null || new JavaScriptSerializer().DeserializeObject(index) is not IList pages) return null;
        var packages = new List<Package>();
        var visited = new HashSet<long>();
        foreach (var page in pages.OfType<Dictionary<string, object>>())
        foreach (var entry in ArdObjects(page, "threads"))
        {
            token.ThrowIfCancellationRequested();
            if (Number(entry, "no") is not long number || number <= 0 || !visited.Add(number)) continue;
            if (await ReadChanThread(origin, destination, board, number.ToString(CultureInfo.InvariantCulture), token) is { } package)
                packages.Add(package);
        }
        return packages.Count > 0 ? packages : null;
    }

    private async Task<Package> ReadChanThread(Uri origin, string destination, string board, string thread, CancellationToken token)
    {
        string path = $"{board}/thread/{thread}";
        string json = await ReadChanApi(path + ".json", token);
        if (json == null) return null;
        var package = new Package
        {
            Source = new Uri(origin, path), Destination = destination, Name = $"4chan - {board} - {thread}"
        };
        var seen = new HashSet<long>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var post in ArdObjects(Parse(json), "posts"))
        {
            if (Number(post, "tim") is not long timestamp || timestamp <= 0 || Number(post, "filedeleted") == 1 ||
                Get(post, "ext") is not { } extension || !ChanExtension.IsMatch(extension) || !seen.Add(timestamp)) continue;
            string key = timestamp.ToString(CultureInfo.InvariantCulture);
            string basename = FileNames.Safe(WebUtility.HtmlDecode(Get(post, "filename") ?? key));
            string name = basename + extension;
            for (int index = 2; !names.Add(name); index++) name = $"{basename} ({index}){extension}";
            string checksum = null;
            if (Get(post, "md5") is { Length: 24 } digest)
            {
                try
                {
                    byte[] decoded = Convert.FromBase64String(digest);
                    if (decoded.Length == 16) checksum = Hex(decoded);
                }
                catch (FormatException) { }
            }
            package.Files.Add(new DownloadFile
            {
                Url = new Uri(ChanMedia, $"{board}/{key}{extension}"), Name = name, Category = FileNames.Category(name),
                Size = Number(post, "fsize"), Checksum = checksum
            });
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static Uri CurrentChanFile(Uri oldAddress)
    {
        if (oldAddress is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } || !IsWeb(oldAddress) ||
            oldAddress.Host is not ("i.4cdn.org" or "images.4chan.org" or "images.4channel.org")) return null;
        var match = ChanAttachment.Match(oldAddress.AbsolutePath);
        return match.Success ? new Uri(ChanMedia, match.Groups["board"].Value + "/" + match.Groups["file"].Value) : null;
    }

    private async Task<DownloadFile> ResolveQueuedChanFile(DownloadFile saved, string destination, CancellationToken token,
        bool retiredAddressOnly = false)
    {
        var source = DirectHttpAddress(saved.Url?.OriginalString);
        var address = CurrentChanFile(source);
        if (address == null || retiredAddressOnly && source.Host == address.Host || saved.Size is not > 0 || saved.HasEstimatedSize)
            return null;
        var package = await DiscoverHttpAttachment(source, address, destination, token, target => target == address,
            getOnUnsupportedHead: true, allowInline: true);
        var replacement = RestoreIdentifiedQueuedFile(saved, package?.Files.SingleOrDefault(), ReadQueuedChecksum(saved));
        if (replacement != null) replacement.Name = saved.Name;
        return replacement;
    }
}
