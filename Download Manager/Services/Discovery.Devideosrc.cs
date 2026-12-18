using System.Text.RegularExpressions;
using System.Net;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Devideosrc = "devideosrc.co";
    private static readonly Regex DevideosrcMovie = new(
        @"\A/(?:movie|download|embed/download)/(?<id>(?:tt)?[0-9]{1,15})/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private async Task<IReadOnlyList<Package>> DiscoverDevideosrc(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Devideosrc)) return null;
        var selection = DevideosrcMovie.Match(source.AbsolutePath);
        if (!selection.Success) return null;
        var downloads = new Uri("https://devideosrc.co/embed/download/" + selection.Groups["id"].Value);
        var (page, html) = await ReadPublicVideoPost(downloads, Devideosrc, token);
        if (html == null) return null;
        var links = new HashSet<Uri>();
        var packages = new List<Package>();
        foreach (Match row in AlphaEpisodeAnchors.Matches(html))
        {
            string attributes = row.Groups["attributes"].Value;
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(row.Groups["label"].Value, "")).Trim();
            if (!label.StartsWith("Download", StringComparison.OrdinalIgnoreCase) &&
                !Regex.IsMatch(attributes, @"\sdownload(?:\s|=|\z)", RegexOptions.IgnoreCase)) continue;
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
            if (href.Length > 0 && Uri.TryCreate(page, href, out var address) && address != page &&
                address.Scheme == "https" && IsDebridPublicLink(address)) links.Add(address);
        }
        foreach (var attachment in links.Where(address => IsHost(address, Devideosrc) && !DevideosrcMovie.IsMatch(address.AbsolutePath)))
        {
            var package = await DiscoverHttpAttachment(downloads, attachment, destination, token,
                target => IsHost(target, Devideosrc) && !DevideosrcMovie.IsMatch(target.AbsolutePath), getOnUnsupportedHead: true);
            if (package != null) packages.Add(package);
        }
        var external = links.Where(address => !IsHost(address, Devideosrc)).ToList();
        if (packages.Count == 0 && external.Count == 0 && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            token.ThrowIfCancellationRequested();
            if (selected is { Scheme: "https" } && IsDebridPublicLink(selected))
            {
                if (!IsHost(selected, Devideosrc)) external.Add(selected);
                else if (!DevideosrcMovie.IsMatch(selected.AbsolutePath) &&
                    await DiscoverHttpAttachment(downloads, selected, destination, token,
                        target => IsHost(target, Devideosrc) && !DevideosrcMovie.IsMatch(target.AbsolutePath),
                        getOnUnsupportedHead: true) is { } attachment)
                    packages.Add(attachment);
            }
        }
        if (external.Count > 0) packages.AddRange(await DiscoverBundleTargets(external, destination, token));
        return packages.Count > 0 ? packages : null;
    }
}
