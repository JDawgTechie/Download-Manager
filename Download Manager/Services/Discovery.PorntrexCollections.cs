using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex TrexPlaylistItem = new(
        """\bdata-playlist-item\s*=\s*["'](?<value>[^"']+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<IReadOnlyList<Package>> DiscoverPorntrexCollection(Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Porntrex) || !PorntrexCollection.IsMatch(source.AbsolutePath) ||
            account != null && account.Provider != Porntrex) return null;
        var origin = account == null ? new Uri(JPublicAddress(source).GetLeftPart(UriPartial.Authority)) : MemberMediaOrigin(Porntrex);
        var page = new Uri(origin, source.AbsolutePath);
        var jar = new CookieContainer();
        if (account != null)
        {
            string cookie = await OpenKvsWebsiteSession(account, token);
            if (cookie == null) throw new IOException("Porntrex did not accept the saved account.");
            ImportTakefileSession(jar, origin, cookie, Porntrex);
        }
        string title = Uri.UnescapeDataString(page.Segments.Last().Trim('/')).Replace('-', ' ');
        var package = new Package { Source = page, Name = title, Destination = destination, Account = account };
        var seen = new HashSet<Uri>();
        if (page.AbsolutePath.StartsWith("/albums/", StringComparison.OrdinalIgnoreCase))
        {
            var (_, html) = await ReadScopedMemberPage(origin, page, jar, token, siteName: Porntrex);
            foreach (Match tag in AlphaEpisodeAnchors.Matches(html))
            {
                string attributes = tag.Groups["attributes"].Value;
                if (!ReadHtmlAttribute(attributes, "rel").Equals("images", StringComparison.OrdinalIgnoreCase)) continue;
                var target = ReadMediaLink(page, ReadHtmlAttribute(attributes, "href"));
                if (!IsPublishedFileDelivery(target) || !seen.Add(target)) continue;
                string name = Uri.UnescapeDataString(target.Segments.Last().Trim('/'));
                AddEGalleryFile(package, target, FileNames.Category(name) == FileCategory.Images ? name : name + ".jpg");
            }
        }
        else
        {
            for (int number = 1; number <= 100; number++)
            {
                string offset = number.ToString(CultureInfo.InvariantCulture);
                var endpoint = new UriBuilder(page)
                {
                    Query = "mode=async&function=get_block&block_id=playlist_view_playlist_view_dev&sort_by=added2fav_date&from1=" + offset
                }.Uri;
                var (_, html) = await ReadScopedMemberPage(origin, endpoint, jar, token, siteName: Porntrex);
                int before = package.Files.Count;
                foreach (Match item in TrexPlaylistItem.Matches(html))
                {
                    var target = ReadMediaLink(page, item.Groups["value"].Value);
                    if (!IsPostVideoAddress(target, Porntrex) || PublicKvsRoute(target) == null || !seen.Add(target)) continue;
                    string name = Uri.UnescapeDataString(target.Segments.Last().Trim('/')).Replace('-', ' ');
                    AddEGalleryFile(package, target, name + ".mp4");
                    package.Files.Last().RequiresAccount = account != null;
                }
                if (package.Files.Count == before || !Regex.IsMatch(html, @"\bfrom1\s*:\s*0*" +
                    (number + 1).ToString(CultureInfo.InvariantCulture) + @"\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))) break;
            }
        }
        return package.Files.Count > 0 ? new[] { package } : null;
    }
}
