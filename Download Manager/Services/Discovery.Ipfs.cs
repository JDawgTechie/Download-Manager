using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly string[] IpfsGateways = { "ipfs.io", "gateway.ipfs.io", "cloudflare-ipfs.com", "ipfs.video" };
    private static readonly Regex IpfsPath = new(@"\A/(?<cid>Qm[1-9A-HJ-NP-Za-km-z]{44}|b[a-z2-7]{12,140})(?<path>/[^?#]*)?\z");
    private static readonly HashSet<string> InvidiousHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "invidious.snopyta.org", "invidious.kavin.rocks", "invidious.zapashcanon.fr", "invidious.fdn.fr", "yewtu.be",
        "invidious.tube", "invidious.xyz", "invidiou.site", "invidious.site", "invidious.mservice.ru.com",
        "tube.connect.cafe", "vid.mint.lgbt"
    };
    private static readonly Regex IYoutubeId = new(@"\A[a-zA-Z0-9_-]{1,64}\z");

    internal static bool IsIpfsInput(Uri source) => source is { IsAbsoluteUri: true, Scheme: "ipfs" } &&
        source.OriginalString.StartsWith("ipfs://", StringComparison.OrdinalIgnoreCase) &&
        IpfsPath.IsMatch("/" + source.OriginalString.Substring("ipfs://".Length).Split('?', '#')[0]);

    private static Uri InvidiousVideo(Uri address)
    {
        if (!IsWebDestination(address) || !address.IsDefaultPort || address.AbsolutePath != "/watch") return null;
        string host = address.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? address.Host.Substring(4) : address.Host;
        if (!InvidiousHosts.Contains(host)) return null;
        string video = HttpUtility.ParseQueryString(address.Query)["v"];
        return IYoutubeId.IsMatch(video ?? "") ? new Uri("https://www.youtube.com/watch?v=" + video) : null;
    }

    private static bool IsIpfsGateway(Uri address) => IsPublishedFileDelivery(address) &&
        (IpfsGateways.Contains(address.Host, StringComparer.OrdinalIgnoreCase) ||
         IpfsGateways.Any(gateway => address.Host.EndsWith(".ipfs." + gateway, StringComparison.OrdinalIgnoreCase)));

    private async Task<DownloadFile> ResolveQueuedIpfs(DownloadFile saved, Uri source, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize ||
            string.IsNullOrWhiteSpace(saved.Name)) return null;
        var address = IsIpfsInput(saved.Url)
            ? new Uri("https://ipfs.io/ipfs/" + saved.Url.OriginalString.Substring("ipfs://".Length)) : saved.Url;
        string identity = ResourcePath(address);
        if (identity == null || identity.EndsWith("/", StringComparison.Ordinal)) return null;
        if (address.Host == "ipfs.video") address = new UriBuilder(address) { Host = "ipfs.io" }.Uri;
        var file = new DownloadFile { Url = address, Name = saved.Name, Category = FileNames.Category(saved.Name) };
        var referrer = ResourcePath(source) != null ? source : address;
        return await RestorePublicListedFile(saved, file, referrer, target => ResourcePath(target) == identity, token);

        string ResourcePath(Uri target)
        {
            if (!IsIpfsGateway(target)) return null;
            string path = target.AbsolutePath.StartsWith("/ipfs/", StringComparison.Ordinal) ? target.AbsolutePath.Substring(5) : null;
            if (path == null)
            {
                int separator = target.Host.IndexOf(".ipfs.", StringComparison.Ordinal);
                if (separator > 0) path = "/" + target.Host.Substring(0, separator) + target.AbsolutePath;
            }
            return path != null && IpfsPath.IsMatch(path) ? path : null;
        }
    }

    private async Task<Package> DiscoverIpfs(Uri source, string destination, bool expand, CancellationToken token)
    {
        string path;
        string gateway;
        if (IsIpfsInput(source))
        {
            path = "/" + source.OriginalString.Substring("ipfs://".Length).Split('?', '#')[0];
            gateway = "ipfs.io";
        }
        else
        {
            if (!IsWebDestination(source) || !source.IsDefaultPort || !IpfsGateways.Contains(source.Host, StringComparer.OrdinalIgnoreCase) ||
                !source.AbsolutePath.StartsWith("/ipfs/", StringComparison.Ordinal)) return null;
            path = source.AbsolutePath.Substring(5);
            gateway = source.Host == "ipfs.video" ? "ipfs.io" : source.Host;
        }
        var item = IpfsPath.Match(path);
        if (!item.Success) return null;
        string filename = HttpUtility.ParseQueryString(source.Query)["filename"];
        var start = new UriBuilder("https", gateway) { Path = "/ipfs" + path }.Uri;
        using var response = await GetFollowing(start, token, (_, target) =>
        {
            if (!IsIpfsGateway(target)) throw new InvalidDataException("The IPFS link redirected outside its gateway.");
        });
        if (response.StatusCode is HttpStatusCode.Gone or HttpStatusCode.NotFound)
            throw new FileNotFoundException("The IPFS resource is unavailable.");
        if (!response.IsSuccessStatusCode) return null;
        var page = response.RequestMessage.RequestUri;
        if (response.Content.Headers.ContentType?.MediaType != "text/html" || HasAnonymousAttachment(response))
        {
            var (address, name, size) = AnonymousAttachment(response);
            if (!string.IsNullOrWhiteSpace(filename)) name = FileNames.Safe(filename);
            var package = new Package { Source = source, Destination = destination, Name = name };
            AddEGalleryFile(package, address, name, size);
            return package;
        }
        if (!expand) return null;
        string html = await ReadText(response.Content, token);
        string root = "/ipfs/" + item.Groups["cid"].Value + "/";
        var output = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        var pending = new Queue<(Uri Page, string Html, string Folder)>();
        var seen = new HashSet<Uri>();
        pending.Enqueue((page, html, null));
        while (pending.Count > 0 && seen.Count < 500)
        {
            var node = pending.Dequeue();
            if (!seen.Add(node.Page)) continue;
            foreach (Match tag in AlphaEpisodeAnchors.Matches(node.Html))
            {
                string attrs = tag.Groups["attributes"].Value;
                var link = ReadMediaLink(node.Page, ReadHtmlAttribute(attrs, "href"));
                if (!IsIpfsGateway(link) || link == node.Page) continue;
                string labelled = HttpUtility.ParseQueryString(link.Query)["filename"];
                bool within = link.AbsolutePath.StartsWith(root, StringComparison.Ordinal) ||
                    link.Host.Contains(".ipfs.") && link.Host == page.Host &&
                    link.AbsolutePath.StartsWith(node.Page.AbsolutePath.TrimEnd('/') + "/", StringComparison.Ordinal);
                if (!within && (labelled == null || !link.AbsolutePath.StartsWith("/ipfs/", StringComparison.Ordinal) ||
                    !IpfsPath.IsMatch(link.AbsolutePath.Substring(5)))) continue;
                string name = FileNames.Safe(labelled ?? Uri.UnescapeDataString(link.Segments.Last().Trim('/')));
                if (within && link.AbsolutePath.EndsWith("/", StringComparison.Ordinal) && labelled == null)
                {
                    if (seen.Contains(link) || link.AbsolutePath.Length <= node.Page.AbsolutePath.Length) continue;
                    using var folder = await GetFollowing(link, token, (_, target) =>
                    {
                        if (!IsIpfsGateway(target)) throw new InvalidDataException("The IPFS folder redirected outside its gateway.");
                    });
                    if (folder.IsSuccessStatusCode && folder.Content.Headers.ContentType?.MediaType == "text/html")
                        pending.Enqueue((folder.RequestMessage.RequestUri, await ReadText(folder.Content, token), Path.Combine(node.Folder ?? "", name)));
                    continue;
                }
                if (filename != null && !filename.Equals(name, StringComparison.Ordinal)) continue;
                if (!seen.Add(link)) continue;
                AddEGalleryFile(output, link, name);
                output.Files.Last().RelativeFolder = node.Folder;
            }
        }
        return output.Files.Count == 0 ? null : output;
    }
}
