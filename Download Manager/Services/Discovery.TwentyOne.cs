using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string TwentyOneMembers = "21members.com";
    private static readonly Uri TwentyOneOrigin = new("https://members.21members.com/");
    private static readonly Regex TwentyOneScene = Route(@"/[a-z]{2}/video/(?:[^/?#]*/)*(?:[^/?#]*?)(?<value>[0-9]+)");
    private static readonly Regex TwentyOneVideoFile = Route(@"/movieaction/download/[0-9]+/(?<value>[0-9]+p)/mp4");
    private static readonly Regex TwentyOneLegacyFile = Route(@"/dummy/file/(?<value>[0-9]+)");
    private static readonly Regex TwentyOneTitle = new("""
        ["']sceneTitle["']\s*:\s*"(?<value>(?:[^"\\]|\\.)+)"
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TwentyOnePhotoBlock = new("""
        <!--\s*download\s*-->(?<value>[\s\S]{0,65536}?)<!--\s*end download\s*-->
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TwentyOnePurchase = new(@"\b(?:buy|purchase)\s+it\s+first\b",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsTwentyOneScene(Uri source) =>
        IsPostVideoAddress(source, TwentyOneMembers) && source.Host == TwentyOneOrigin.Host && TwentyOneScene.IsMatch(source.AbsolutePath);

    private static bool IsTwentyOneAsset(Uri source) =>
        IsTakefileOrigin(TwentyOneOrigin, source) && (TwentyOneVideoFile.IsMatch(source.AbsolutePath) ||
            FileNames.Extension(source.AbsolutePath).Equals(".zip", StringComparison.OrdinalIgnoreCase));

    private async Task<Package> DiscoverTwentyOneScene(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsTwentyOneScene(source) || account is not { Enabled: true, Provider: TwentyOneMembers }) return null;
        var jar = SCookies(account, TwentyOneOrigin, TwentyOneMembers);
        if (jar.Count == 0) return null;
        var (page, html) = await ReadScopedMemberPage(TwentyOneOrigin, JPublicAddress(source), jar, token, siteName: TwentyOneMembers);
        if (!IsTwentyOneScene(page) || !MemberLogoutLink.IsMatch(html) || TwentyOnePurchase.IsMatch(html) || ShareChallenge.IsMatch(html))
            return null;

        string id = FilePageValue(TwentyOneScene, page.AbsolutePath);
        string title = EGalleryTitle(page, html);
        string named = FilePageValue(TwentyOneTitle, html);
        if (named.Length > 0) title = FileNames.Safe(named);
        var package = new Package { Source = source, Destination = destination, Account = account, Name = title };
        var seen = new HashSet<Uri>();
        foreach (var address in SPageLinks(page, html).Where(link => IsTwentyOneAsset(link) && TwentyOneVideoFile.IsMatch(link.AbsolutePath)))
        {
            if (!seen.Add(address)) continue;
            AddEGalleryFile(package, address, title + "-" + FilePageValue(TwentyOneVideoFile, address.AbsolutePath) + ".mp4");
            package.Files[package.Files.Count - 1].RequiresAccount = true;
        }

        var photos = new Uri(TwentyOneOrigin, "members/scene/photos/" + id + "/");
        using var response = await ReadMemberMediaResponse(photos, TwentyOneMembers, MemberMediaCookie(account), HttpMethod.Get, token);
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html")
        {
            string markup = await ReadText(response.Content, token);
            string links = TwentyOnePhotoBlock.Match(markup).Groups["value"].Value;
            if (!TwentyOnePurchase.IsMatch(markup))
                foreach (var address in SPageLinks(photos, links).Where(IsTwentyOneAsset))
                {
                    if (!seen.Add(address)) continue;
                    AddEGalleryFile(package, address, title + "-" + Uri.UnescapeDataString(address.Segments.Last()));
                    package.Files[package.Files.Count - 1].RequiresAccount = true;
                }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<DownloadFile> ResolveQueuedTwentyOne(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false ||
            file.FFilePage?.AccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        if (!IsTwentyOneScene(source))
        {
            if (IsTwentyOneScene(file.Url)) source = file.Url;
            else
            {
                if (!IsPostVideoAddress(file.Url, TwentyOneMembers)) return null;
                string id = FilePageValue(TwentyOneLegacyFile, file.Url.AbsolutePath);
                if (id.Length == 0) return null;
                source = new Uri(TwentyOneOrigin, "en/video/" + id);
            }
        }
        try
        {
            var package = await DiscoverTwentyOneScene(source, destination, account, token);
            var matches = package?.Files.Where(candidate => string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToList();
            if (matches?.Count != 1) return null;
            var result = matches[0];
            if (file.Size.HasValue)
            {
                using var response = await ReadMemberMediaResponse(result.Url, TwentyOneMembers, MemberMediaCookie(account), HttpMethod.Head, token);
                if (!response.IsSuccessStatusCode || IsUnexpectedHtml(response, result)) return null;
                result.Size = response.Content.Headers.ContentLength;
            }
            if (!MatchesQueuedMetadata(file, result, null)) return null;
            result.Checksum = QueuedChecksum(file, ReadQueuedProperties(file));
            result.RelativeFolder = file.RelativeFolder;
            return result;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }
}
