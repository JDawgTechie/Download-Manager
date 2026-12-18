using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri HoerbuchOrigin = new("https://hoerbuch.us/");
    private static readonly Regex HoerbuchPath = Route(
        @"/(?:protection/(?:folder_[0-9]+|[a-z0-9]+/[a-z0-9]+)\.html|wp/goto/Download/[0-9]+)");
    private static readonly Regex HoerbuchFolder = Route(@"/protection/folder_[0-9]+\.html");

    private static bool IsHoerbuch(Uri address) =>
        (IsPostVideoAddress(address, "hoerbuch.in") || IsPostVideoAddress(address, "hoerbuch.us")) &&
        HoerbuchPath.IsMatch(address.AbsolutePath);

    private async Task<IReadOnlyList<Package>> DiscoverHoerbuch(Uri source, string destination, CancellationToken token, bool allowBrowser = true)
    {
        if (!IsHoerbuch(source)) return null;
        var page = new Uri(HoerbuchOrigin, source.PathAndQuery);
        var jar = new CookieContainer();
        if (!HoerbuchFolder.IsMatch(page.AbsolutePath))
        {
            var redirect = await ReadPRelayLocation(page, token);
            if (IsPublishedFileDelivery(redirect) && !IsHoerbuch(redirect))
                return await DiscoverBundleTargets(new[] { redirect }, destination, token);
            if (IsHoerbuch(redirect)) page = new Uri(HoerbuchOrigin, redirect.PathAndQuery);
        }
        if (HoerbuchFolder.IsMatch(page.AbsolutePath))
        {
            var (address, html) = await ReadScopedMemberPage(HoerbuchOrigin, page, jar, token, siteName: "Hörbuch");
            var links = new HashSet<Uri>();
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = anchor.Groups["attributes"].Value;
                var target = ReadMediaLink(address, ReadHtmlAttribute(attrs, "href"));
                if (IsHoerbuch(target) && !HoerbuchFolder.IsMatch(target.AbsolutePath)) target = await ReadPRelayLocation(target, token);
                else if (!FileNames.Extension(target?.AbsolutePath ?? "").Equals(".zip", StringComparison.OrdinalIgnoreCase) &&
                    !AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "").Contains("Download")) continue;
                if (IsPublishedFileDelivery(target) && !IsPostVideoAddress(target, "hoerbuch.us") && !IsPostVideoAddress(target, "hoerbuch.in"))
                    links.Add(target);
            }
            if (links.Count > 0) return await DiscoverBundleTargets(links, destination, token);
        }
        if (!allowBrowser || RequestBrowserLink == null) return null;
        var (selected, account) = await RequestBrowserLink(page, token);
        return IsPublishedFileDelivery(selected) && !IsHoerbuch(selected)
            ? await DiscoverPackagesCore(selected, destination, account, null, token, expandModSources: false) : null;
    }
}
