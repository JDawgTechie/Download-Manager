using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string XArt = "x-art.com";
    private static readonly Uri XArtOrigin = new("https://www.x-art.com/");
    private static readonly Regex XArtPage = Route(@"/(?:members/)?(?:videos|galleries)/[a-z0-9_-]+");
    private static readonly Regex XArtCatalog = Route(@"/(?:members/)?(?:models?|performers?|videos|galleries)(?:/[a-z0-9_-]+)?");
    private static readonly Regex XArtSignOut = new("""(?:>\s*Logout\s*</a>|\bhref=["'][^"']*/logout/?["'])""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsXArtPage(Uri source) => IsPostVideoAddress(source, XArt) && XArtPage.IsMatch(source.AbsolutePath);
    private static bool IsXArtFile(Uri source) => IsPublishedFileDelivery(source) && IsPostVideoAddress(source, XArt) &&
        FileNames.Extension(source.AbsolutePath).ToLowerInvariant() is ".mov" or ".mp4" or ".wmv" or ".zip" or ".jpg" or ".jpeg" or ".png" or ".webp";

    private static bool IsXArtMember(Uri address) => IsTakefileOrigin(XArtOrigin, address) &&
        address.AbsolutePath.StartsWith("/members/", StringComparison.OrdinalIgnoreCase);

    private async Task<(string Cookies, AuthenticationHeaderValue Basic)> OpenXArtAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: XArt }) throw new IOException("Select a saved X-Art account.");
        var member = new Uri(XArtOrigin, "members/");
        string cookie = ReadSiteCookieHeader(account.Secret(), XArt, XArtOrigin.Host);
        if (cookie != null)
        {
            using var signedIn = await RequestXArt(member, cookie, null, null, token);
            if (signedIn.IsSuccessStatusCode && XArtSignOut.IsMatch(await ReadText(signedIn.Content, token)))
            {
                account.EngineStatus = "Member session";
                return (cookie, null);
            }
            throw new IOException("X-Art did not confirm the saved member session.");
        }

        using var challenge = await RequestXArt(member, null, null, null, token);
        if (challenge.StatusCode != System.Net.HttpStatusCode.Unauthorized ||
            !challenge.Headers.WwwAuthenticate.Any(method => method.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)) ||
            string.IsNullOrWhiteSpace(account.Name) || account.Name.Contains(':'))
            throw new IOException("Sign in to X-Art in your browser and provide the saved session cookies.");
        var basic = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(account.Name + ":" + account.Secret())));
        using var signed = await RequestXArt(member, null, basic, null, token);
        if (!signed.IsSuccessStatusCode || !XArtSignOut.IsMatch(await ReadText(signed.Content, token)))
            throw new IOException("X-Art did not confirm the saved member sign-in.");
        account.EngineStatus = "Member session";
        return (null, basic);
    }

    private Task<HttpResponseMessage> RequestXArt(Uri address, string cookie, AuthenticationHeaderValue basic,
        Action<HttpRequestMessage, Uri> range, CancellationToken token) => GetFollowing(address, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target) || !IsPostVideoAddress(target, XArt))
                throw new InvalidDataException("X-Art redirected outside its media service.");
            if (IsXArtMember(target))
            {
                if (cookie != null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
                request.Headers.Authorization = basic;
            }
            range?.Invoke(request, target);
        });

    private async Task<(Uri Page, string Title, Uri[] Assets)> ReadXArtPage(Uri source, SavedAccount account, CancellationToken token)
    {
        var canonical = new Uri(XArtOrigin, source.PathAndQuery);
        var (cookie, basic) = IsXArtMember(canonical) ? await OpenXArtAccount(account, token) : default;
        using var response = await RequestXArt(canonical, cookie, basic, null, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return default;
        var page = response.RequestMessage.RequestUri;
        string html = await ReadText(response.Content, token);
        var published = SPageLinks(page, html).Concat(SMediaCandidates(page, html, true, false).Select(item => item.Address))
            .Where(IsXArtFile).Where(link => IsXArtMember(page) || !IsXArtMember(link)).Distinct().Take(150).ToArray();
        return (page, EGalleryTitle(page, html), published);
    }

    private async Task<IReadOnlyList<Package>> DiscoverXArt(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, XArt) || account != null && account is not { Enabled: true, Provider: XArt }) return null;
        var canonical = new Uri(XArtOrigin, source.PathAndQuery);
        bool member = IsXArtMember(canonical);
        if (member && account == null) return null;
        if (IsXArtFile(JPublicAddress(source)))
        {
            var direct = new Package { Name = FileNames.Safe(Uri.UnescapeDataString(source.Segments.Last())), Source = source,
                Destination = destination, Account = member ? account : null };
            AddXArtFile(direct, source, JPublicAddress(source));
            return new[] { direct };
        }
        if (IsXArtPage(source))
        {
            var (page, title, assets) = await ReadXArtPage(source, account, token);
            if (assets is not { Length: > 0 }) return null;
            var package = new Package { Name = FileNames.Safe(title), Source = source, Destination = destination, Account = member ? account : null };
            foreach (var asset in assets.GroupBy(link => FileNames.Safe(Uri.UnescapeDataString(link.Segments.Last())), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First()))
                AddXArtFile(package, page, asset);
            return new[] { package };
        }
        if (!expand || !XArtCatalog.IsMatch(source.AbsolutePath)) return null;
        var (cookie, basic) = member ? await OpenXArtAccount(account, token) : default;
        using var listing = await RequestXArt(canonical, cookie, basic, null, token);
        if (!listing.IsSuccessStatusCode || listing.Content.Headers.ContentType?.MediaType != "text/html") return null;
        string markup = await ReadText(listing.Content, token);
        var packages = new List<Package>();
        foreach (var linked in SPageLinks(listing.RequestMessage.RequestUri, markup).Where(IsXArtPage)
            .Where(link => member || !link.AbsolutePath.StartsWith("/members/", StringComparison.OrdinalIgnoreCase)).Take(150))
        {
            var child = await DiscoverXArt(linked, destination, account, false, token);
            if (child != null) packages.AddRange(child);
        }
        return packages.Count == 0 ? null : packages;
    }

    private static void AddXArtFile(Package package, Uri page, Uri asset)
    {
        AddEGalleryFile(package, asset, Uri.UnescapeDataString(asset.Segments.Last()));
        var file = package.Files.Last();
        file.RequiresAccount = package.Account != null;
        file.FFilePage = new PublishedFilePage(XArt, page, package.Account?.Name, null);
    }

    private async Task<DownloadFile> ResolveQueuedXArt(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (file.HasSegmentedMedia || file.RequiresAccount && account is not { Enabled: true, Provider: XArt } ||
            file.FFilePage?.AccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var page = IsXArtPage(file.FFilePage?.Page) ? file.FFilePage.Page : IsXArtPage(source) ? source :
            IsXArtFile(file.Url) || IsXArtPage(file.Url) ? file.Url : null;
        if (page == null) return null;
        var packages = await DiscoverXArt(page, destination, account, false, token);
        var candidates = packages?.SelectMany(package => package.Files).Where(item =>
            string.Equals(item.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
            (!IsXArtFile(file.Url) || file.Url.Host == item.Url.Host && file.Url.AbsolutePath == item.Url.AbsolutePath) &&
            (!file.RequiresAccount || item.RequiresAccount)).Take(2).ToArray();
        if (candidates?.Length != 1) return null;
        return await ProbeQueuedFile(file, candidates[0], (item, range, cancel) => OpenXArtFile(item, account, range, cancel), token,
            IsXArtFile(file.Url) ? file.Url : null);
    }

    private async Task<HttpResponseMessage> OpenXArtFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var saved = file.FFilePage;
        if (file.RequiresAccount && (account is not { Enabled: true, Provider: XArt } ||
            !string.Equals(saved.AccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved X-Art account for this file.");
        Uri delivery = file.Url;
        if (IsXArtPage(saved.Page))
        {
            var (_, _, assets) = await ReadXArtPage(saved.Page, file.RequiresAccount ? account : null, token);
            delivery = assets?.FirstOrDefault(address => address.AbsolutePath == file.Url.AbsolutePath &&
                FileNames.Safe(Uri.UnescapeDataString(address.Segments.Last())) == file.Name);
        }
        if (!IsXArtFile(delivery)) throw new IOException("X-Art did not renew the requested file.");
        var (cookie, basic) = file.RequiresAccount && IsXArtMember(delivery) ? await OpenXArtAccount(account, token) : default;
        var response = await RequestXArt(delivery, cookie, basic, range, token);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
            using (response) throw new IOException("X-Art returned a page instead of the requested file.");
        return response;
    }
}
