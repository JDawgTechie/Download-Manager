using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string BentBox = "bentbox.co";
    private static readonly Uri BentBoxOrigin = new("https://bentbox.co/");
    private static readonly Regex BentBoxId = new(@"\A\?(?<id>[a-zA-Z0-9]{1,80})\z", RegexOptions.CultureInvariant);
    private static readonly Regex BentBoxSession = new(
        @"(?:^|;\s*)userId=[^;\s]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BentBoxAccessToken = new(
        @"(?:^|;\s*)accessToken=[^;\s]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BentBoxAssetTag = new(
        @"<(?:a|button|span|div)\b(?<attrs>[^>]+)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex BentBoxListing = new(
        @"\A/(?:openBoxes|collection/[a-z0-9_-]+|[a-z0-9_-]{2,80})/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BentBoxOldName = new(@"\A[0-9]{3,}_(?<kind>download|web|transcoded)_",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string BentBoxCookie(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: BentBox }) return null;
        foreach (string credential in new[] { SavedAccount.ReadProtectedValue(account.ProtectedPortalSession), account.Secret() })
        {
            string cookie = ReadSiteCookieHeader(credential, BentBox, BentBoxOrigin.Host);
            if (cookie != null && BentBoxSession.IsMatch(cookie) && BentBoxAccessToken.IsMatch(cookie)) return cookie;
        }
        return null;
    }

    private async Task CheckBentBoxAccount(SavedAccount account, CancellationToken token)
    {
        string cookie = await OpenBentBoxSession(account, token);
        using var response = await GetFollowing(new Uri(BentBoxOrigin, "openBoxes"), token, (request, address) =>
        {
            if (!IsBentBoxDelivery(address) || address.Host != BentBoxOrigin.Host)
                throw new InvalidDataException("BentBox redirected the account check outside the sign-in service.");
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        });
        if (!response.IsSuccessStatusCode || response.RequestMessage.RequestUri.AbsolutePath.StartsWith("/signin", StringComparison.OrdinalIgnoreCase))
            throw new IOException("BentBox did not accept the browser session.");
        account.EngineStatus = "Signed in";
    }

    private async Task<string> OpenBentBoxSession(SavedAccount account, CancellationToken token)
    {
        if (BentBoxCookie(account) is { } saved) return saved;
        if (account is not { Enabled: true, Provider: BentBox } || string.IsNullOrWhiteSpace(account.Name) ||
            !account.Name.Contains('@') || string.IsNullOrWhiteSpace(account.Secret()))
            throw new IOException("Enter the BentBox email address and password or a saved browser session.");

        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(BentBoxOrigin, new Uri(BentBoxOrigin, "signin"), jar, token, siteName: BentBox);
        var (action, fields) = ReadRegionalForm(BentBoxOrigin, page, html, (target, body) =>
        {
            if (!target.AbsolutePath.StartsWith("/signin_check", StringComparison.OrdinalIgnoreCase) ||
                body.IndexOf("robot_check", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            var names = TakefileInputs.Matches(body).Cast<Match>()
                .Select(input => ReadHtmlAttribute(input.Groups["attributes"].Value, "name")).ToArray();
            return names.Contains("email_address") && names.Contains("password");
        });
        if (action == null || ConexaoChallenge.IsMatch(html))
            throw new IOException("Complete BentBox sign-in in your browser and save the resulting session.");
        fields["email_address"] = account.Name;
        fields["password"] = account.Secret();
        await ReadScopedMemberPage(BentBoxOrigin, action, jar, token, fields, BentBox, request => request.Headers.Referrer = page);
        string cookie = jar.GetCookieHeader(BentBoxOrigin);
        if (!BentBoxSession.IsMatch(cookie) || !BentBoxAccessToken.IsMatch(cookie))
            throw new IOException("BentBox did not accept the saved sign-in. Complete any verification in your browser.");
        return cookie;
    }

    private static bool IsBentBoxDelivery(Uri uri) => uri is { Scheme: "https" } && IsPostVideoAddress(uri, BentBox);

    private static string GetBentBoxId(Uri source) => IsPostVideoAddress(source, BentBox) &&
        source.AbsolutePath is "/box" or "/box_view" ? BentBoxId.Match(source.Query).Groups["id"].Value : "";

    private sealed record BentBoxAsset(string Identity, string Name, Uri Delivery, string Kind);

    private async Task<BentBoxAsset[]> ReadBentBox(string id, string cookie, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BentBoxOrigin, "load_box_view.php"));
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.TryAddWithoutValidation("Origin", BentBoxOrigin.GetLeftPart(UriPartial.Authority));
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.Referrer = new Uri(BentBoxOrigin, "box?" + id);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["boxId"] = id });
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return Array.Empty<BentBoxAsset>();
        string body = await ReadText(response.Content, token);
        if (!body.TrimStart().StartsWith("{", StringComparison.Ordinal)) return Array.Empty<BentBoxAsset>();
        string html = Get(Parse(body), "html");
        if (string.IsNullOrWhiteSpace(html)) return Array.Empty<BentBoxAsset>();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var assets = new List<BentBoxAsset>();
        foreach (Match tag in BentBoxAssetTag.Matches(html))
        {
            string attrs = tag.Groups["attrs"].Value;
            string intendedFile = ReadHtmlAttribute(attrs, "data-fileurl");
            bool download = intendedFile.Length > 0 &&
                ReadHtmlAttribute(attrs, "onclick").StartsWith("downloadFile", StringComparison.Ordinal);
            string reference = download ? intendedFile : ReadHtmlAttribute(attrs, "data-transcodedvideourl");
            string kind = download ? "download" : reference.Length > 0 ? "transcoded" : "web";
            if (reference.Length == 0 && ReadHtmlAttribute(attrs, "class").Split(' ').Contains("swipebox"))
                reference = ReadHtmlAttribute(attrs, "href");
            if (reference.Length == 0 || !Uri.TryCreate(BentBoxOrigin, WebUtility.HtmlDecode(reference), out var asset) ||
                !IsPostVideoAddress(asset, BentBox)) continue;
            if (asset.Scheme == "http") asset = new UriBuilder(asset) { Scheme = "https", Port = -1 }.Uri;
            string idKey = (download ? "download:" : "view:") + asset.GetLeftPart(UriPartial.Path);
            if (!seen.Add(idKey)) continue;
            string title = ReadHtmlAttribute(attrs, download ? "data-filename" : "title");
            string extension = FileNames.Extension(asset.AbsolutePath);
            if (title.Length == 0) title = Uri.UnescapeDataString(asset.Segments.Last().Trim('/'));
            title = FileNames.Safe(WebUtility.HtmlDecode(title));
            if (FileNames.Extension(title).Length == 0) title += extension;
            if (FileNames.Category(title) is not (FileCategory.Images or FileCategory.Video or FileCategory.Audio or FileCategory.Archives))
                continue;
            var delivery = download ? new Uri(BentBoxOrigin,
                "downloadFile_fromBox.php?path=" + Uri.EscapeDataString(asset.AbsoluteUri) + "&boxId=" + id) : asset;
            assets.Add(new BentBoxAsset(idKey, title, delivery, kind));
        }
        return assets.ToArray();
    }

    private async Task<Package> DiscoverBentBox(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: BentBox } || !IsPostVideoAddress(source, BentBox)) return null;
        string id = GetBentBoxId(source);
        if (id.Length == 0 && (!BentBoxListing.IsMatch(source.AbsolutePath) ||
            source.AbsolutePath.Trim('/').ToLowerInvariant() is "signin" or "signup" or "faq" or "terms" or "privacy"))
            return null;
        string cookie = await OpenBentBoxSession(account, token);
        var address = new UriBuilder(source) { Scheme = "https", Host = BentBoxOrigin.Host, Port = -1, Fragment = "" }.Uri;
        var package = new Package { Source = address, Destination = destination, Name = "BentBox", Account = account };
        if (id.Length > 0)
        {
            package.Name = "BentBox " + id;
            AddBentBoxAssets(package, address, account, await ReadBentBox(id, cookie, token));
        }
        else
        {
            var jar = new CookieContainer();
            ImportTakefileSession(jar, BentBoxOrigin, cookie, BentBox);
            var (page, html) = await ReadScopedMemberPage(BentBoxOrigin, address, jar, token, siteName: BentBox);
            if (page.AbsolutePath.StartsWith("/signin", StringComparison.OrdinalIgnoreCase))
                throw new IOException("BentBox did not accept the saved membership session.");
            package.Name = EGalleryTitle(page, html);
            var boxes = new HashSet<string>(StringComparer.Ordinal);
            var links = AlphaEpisodeAnchors.Matches(html).Cast<Match>()
                .Select(anchor => ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"))
                .Concat(BentBoxAssetTag.Matches(html).Cast<Match>()
                    .Select(tag => ReadHtmlAttribute(tag.Groups["attrs"].Value, "data-box-url")));
            foreach (var value in links)
            {
                string href = WebUtility.HtmlDecode(value);
                if (!Uri.TryCreate(page, href, out var link)) continue;
                string boxId = GetBentBoxId(link);
                if (boxId.Length != 0 && boxes.Add(boxId))
                    AddBentBoxAssets(package, new Uri(BentBoxOrigin, "box?" + boxId), account,
                        await ReadBentBox(boxId, cookie, token));
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddBentBoxAssets(Package package, Uri box, SavedAccount account, BentBoxAsset[] assets)
    {
        for (int index = 0; index < assets.Length; index++)
        {
            var asset = assets[index];
            package.Files.Add(new DownloadFile
            {
                Url = box, Name = $"{package.Files.Count + 1:000} {asset.Name}", Category = FileNames.Category(asset.Name),
                RequiresAccount = true, BentBoxFile = new BentBoxFile(account.Name, asset.Identity)
            });
        }
    }

    private async Task<HttpResponseMessage> OpenBentBox(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string id = GetBentBoxId(file.Url);
        if (id.Length == 0 || account is not { Enabled: true, Provider: BentBox } ||
            !string.Equals(file.BentBoxFile.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved BentBox browser session for this download.");
        string cookie = await OpenBentBoxSession(account, token);
        var assets = await ReadBentBox(id, cookie, token);
        var asset = assets.SingleOrDefault(candidate => candidate.Identity == file.BentBoxFile.AssetIdentity);
        if (asset == null) throw new IOException("BentBox did not publish the selected file for this account.");
        var response = await OpenBentBoxAsset(asset.Delivery, id, cookie, range, token);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("BentBox returned a page instead of the selected file.");
        }
        return RequireSavedDeliverySize(response, file, "BentBox");
    }

    private Task<HttpResponseMessage> OpenBentBoxAsset(Uri delivery, string id, string cookie,
        Action<HttpRequestMessage, Uri> range, CancellationToken token) =>
        GetFollowing(delivery, token, (request, uri) =>
        {
            if (!IsBentBoxDelivery(uri)) throw new InvalidDataException("The file redirected outside BentBox.");
            if (uri.Host == BentBoxOrigin.Host) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            request.Headers.Referrer = new Uri(BentBoxOrigin, "box?" + id);
            range(request, uri);
        });

    private async Task<DownloadFile> ResolveQueuedBentBox(DownloadFile file, Uri source, SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: BentBox } || file.Size is not > 0 || file.HasEstimatedSize ||
            file.FileAccount?.Matches(account) == false ||
            file.BentBoxFile is { } saved && !string.Equals(saved.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        bool HasBox(Uri candidate) => GetBentBoxId(candidate).Length != 0;
        var ids = ReadQueuedStreamPages(file, source, HasBox).Concat(ReadQueuedDescriptorPages(file, HasBox))
            .Select(GetBentBoxId).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (ids.Length > 1) return null;
        string id = ids.SingleOrDefault() ?? "";
        var deliveries = new[] { DirectHttpAddress(file.Url?.OriginalString) ?? file.Url,
                DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")) }
            .Where(candidate => IsPostVideoAddress(candidate, BentBox) && !HasBox(candidate))
            .Select(candidate => new UriBuilder(candidate) { Scheme = "https", Port = -1, Fragment = "" }.Uri)
            .Distinct().Take(2).ToArray();
        if (deliveries.Length > 1) return null;
        var address = deliveries.SingleOrDefault();
        string identity = file.BentBoxFile?.AssetIdentity;
        if (identity == null && address != null)
        {
            if (address.Host == BentBoxOrigin.Host && address.AbsolutePath == "/downloadFile_fromBox.php")
            {
                var fields = HttpUtility.ParseQueryString(address.Query);
                string box = fields["boxId"];
                if (id.Length != 0 && id != box || !Uri.TryCreate(BentBoxOrigin, fields["path"], out var asset) ||
                    !IsPostVideoAddress(asset, BentBox))
                    return null;
                if (asset.Scheme == "http") asset = new UriBuilder(asset) { Scheme = "https", Port = -1 }.Uri;
                id = GetBentBoxId(new Uri(BentBoxOrigin, "box?" + Uri.EscapeDataString(box ?? "")));
                identity = "download:" + asset.GetLeftPart(UriPartial.Path);
            }
            else identity = "view:" + address.GetLeftPart(UriPartial.Path);
        }
        if (id.Length == 0) return null;

        try
        {
            string cookie = await OpenBentBoxSession(account, token);
            var assets = await ReadBentBox(id, cookie, token);
            var selected = assets.SingleOrDefault(asset => identity != null && asset.Identity == identity);
            if (selected == null)
            {
                if (file.BentBoxFile != null) return null;
                string name = BentBoxOldName.Replace(file.Name ?? "", "");
                string kind = BentBoxOldName.Match(file.Name ?? "").Groups["kind"].Value;
                var matches = assets.Where(asset => string.Equals(asset.Name, name, StringComparison.OrdinalIgnoreCase) &&
                    (kind.Length == 0 || asset.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase)) &&
                    (identity == null || identity.StartsWith("download:", StringComparison.Ordinal) ==
                        asset.Identity.StartsWith("download:", StringComparison.Ordinal))).Take(2).ToArray();
                if (matches.Length != 1) return null;
                selected = matches[0];
            }
            using var probe = await OpenBentBoxAsset(selected.Delivery, id, cookie, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token);
            if (probe.StatusCode != HttpStatusCode.PartialContent || IsUnexpectedHtml(probe, file) ||
                probe.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range || range.Length != file.Size ||
                probe.Content.Headers.ContentLength is not (null or 1) ||
                probe.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return null;
            return new DownloadFile
            {
                Url = new Uri(BentBoxOrigin, "box?" + id), Name = file.Name, Size = file.Size, RequiresAccount = true,
                Category = file.Category, Checksum = ReadQueuedChecksum(file), BentBoxFile = new BentBoxFile(account.Name, selected.Identity),
                FileAccount = new DownloadAccount(account.Provider, account.Name), RelativeFolder = file.RelativeFolder
            };
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
