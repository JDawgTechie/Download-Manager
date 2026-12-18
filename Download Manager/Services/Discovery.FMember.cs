using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Fakku = "fakku.net";
    internal const string FantasyMassage = "fantasymassage.com";
    private static readonly Uri FakkuAccountPage = new("https://www.fakku.net/account/subscription");
    private static readonly Uri FantasyOrigin = new("https://members.fantasymassage.com/");
    private static readonly Regex FakkuReaderPath = new(@"\A/[-_a-z0-9]+/[-_a-z0-9]+/read/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FantasyPath = new(@"\A/[a-z]{2}/(?<kind>video|picture|pornstar)/{1,2}[-_a-zA-Z0-9]+/[-_a-zA-Z0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FantasyQuality = new(@"/(?<quality>[0-9]{2,4}p)/mp4/?\z", RegexOptions.IgnoreCase);

    private static string FMemberCookie(SavedAccount account, Uri address) => account is { Enabled: true, Provider: Fakku or FantasyMassage } &&
        (account.Provider == Fakku ? address.Host is "www.fakku.net" or "books.fakku.net" : address.Host == FantasyOrigin.Host)
        ? ReadSiteCookieHeader(account.Secret(), account.Provider, address.Host) : null;

    private static bool IsFMemberDelivery(Uri target, string provider) => target is { Scheme: "https" } && IsDebridPublicLink(target) &&
        (provider == Fakku ? IsHost(target, Fakku) && target.AbsolutePath.StartsWith("/images/", StringComparison.Ordinal) :
            IsHost(target, FantasyMassage));

    private Task<HttpResponseMessage> RequestFMemberPage(Uri address, string provider, SavedAccount account, CancellationToken token) =>
        GetFollowing(address, token, (request, target) =>
        {
            if (!IsPostVideoAddress(target, provider) || target.Scheme != "https") throw new InvalidDataException("The member page redirected outside its site.");
            if (FMemberCookie(account, target) is { } cookie) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        });

    private async Task CheckFMemberAccount(SavedAccount account, CancellationToken token)
    {
        bool fakku = account.Provider == Fakku;
        var page = fakku ? FakkuAccountPage : FantasyOrigin;
        string cookie = FMemberCookie(account, page) ?? throw new IOException($"Sign in on {account.Provider} and enter your browser session cookies.");
        using var response = await RequestFMemberPage(page, account.Provider, account, token);
        string html = response.IsSuccessStatusCode ? await ReadText(response.Content, token) : "";
        var actual = response.RequestMessage.RequestUri;
        bool verified = !actual.AbsolutePath.StartsWith("/login", StringComparison.OrdinalIgnoreCase) && (fakku ?
            actual.AbsolutePath.TrimEnd('/') == "/account/subscription" && Regex.IsMatch(cookie, @"(?:\A|;\s*)fakku_sid=[^;]+") &&
            (MemberLogoutLink.IsMatch(html) || html.IndexOf("Subscription", StringComparison.OrdinalIgnoreCase) >= 0) :
            MemberLogoutLink.IsMatch(html) || html.IndexOf("collectionPlaylist", StringComparison.Ordinal) >= 0);
        if (!verified) throw new IOException($"{account.Provider} did not confirm the saved session.");
        account.EngineStatus = "Member session";
    }

    private async Task<Package> DiscoverFakku(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Fakku) || account != null && account is not { Enabled: true, Provider: Fakku }) return null;
        bool direct = source.Host == "books.fakku.net" && source.AbsolutePath.StartsWith("/images/manga/", StringComparison.Ordinal);
        if (!direct && !FakkuReaderPath.IsMatch(source.AbsolutePath)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (direct)
        {
            string fileName = FileNames.Safe(Uri.UnescapeDataString(start.Segments.Last()));
            package.Name = fileName;
            AddFMemberAsset(package, start, start, fileName, Fakku, account);
            return package;
        }
        using var response = await RequestFMemberPage(start, Fakku, account, token);
        if (!response.IsSuccessStatusCode) return null;
        string html = await ReadText(response.Content, token);
        Uri page = response.RequestMessage.RequestUri;
        package.Name = EGalleryTitle(page, html);
        var assets = new List<Uri>();
        if (response.Content.Headers.ContentType?.MediaType == "application/json") ReadFakkuReader(Parse(html), page, assets, package);
        else
        {
            foreach (Match tag in EhTags.Matches(html))
            {
                string attrs = tag.Groups["attrs"].Value;
                string value = ReadHtmlAttribute(attrs, "data-src");
                if (value.Length == 0) value = ReadHtmlAttribute(attrs, "src");
                if (Uri.TryCreate(page, WebUtility.HtmlDecode(value), out var image) && IsFMemberDelivery(image, Fakku) &&
                    image.AbsolutePath.IndexOf("/images/", 8, StringComparison.Ordinal) >= 0 && FileNames.Category(image.AbsolutePath) == FileCategory.Images)
                    assets.Add(image);
            }
            if (assets.Count == 0 && account != null)
            {
                var reader = new Uri("https://books.fakku.net" + start.PathAndQuery);
                using var details = await RequestFMemberPage(reader, Fakku, account, token);
                if (details.IsSuccessStatusCode && details.Content.Headers.ContentType?.MediaType == "application/json")
                    ReadFakkuReader(Parse(await ReadText(details.Content, token)), details.RequestMessage.RequestUri, assets, package);
            }
        }
        foreach (var image in assets.Distinct())
        {
            string extension = FileNames.Extension(image.AbsolutePath);
            AddFMemberAsset(package, page, image, package.Name + $" - {package.Files.Count + 1:D3}" + (extension.Length == 0 ? ".jpg" : extension), Fakku, account);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static void ReadFakkuReader(Dictionary<string, object> reader, Uri page, List<Uri> images, Package package)
    {
        var content = Map(reader, "content");
        string title = Get(content, "content_name");
        if (!string.IsNullOrWhiteSpace(title)) package.Name = FileNames.Safe(title);
        var pages = Map(reader, "pages");
        if (pages == null) return;
        foreach (var item in pages.OrderBy(item => int.TryParse(item.Key, out int number) ? number : int.MaxValue))
            if (item.Value is Dictionary<string, object> data && Uri.TryCreate(page, Get(data, "image"), out var image) &&
                IsFMemberDelivery(image, Fakku) && FileNames.Category(image.AbsolutePath) == FileCategory.Images) images.Add(image);
    }

    private async Task<Package> DiscoverFantasyMassage(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, FantasyMassage) || source.Host != FantasyOrigin.Host || !FantasyPath.IsMatch(source.AbsolutePath)) return null;
        if (FMemberCookie(account, FantasyOrigin) == null) throw new IOException("Select an authorized FantasyMassage member session.");
        var queue = new Queue<Uri>();
        queue.Enqueue(new Uri(FantasyOrigin, source.PathAndQuery));
        var seen = new HashSet<Uri>();
        var assets = new HashSet<Uri>();
        var package = new Package { Source = source, Destination = destination, Account = account };
        while (queue.Count > 0 && seen.Count < 100)
        {
            var address = queue.Dequeue();
            if (!seen.Add(address)) continue;
            using var response = await RequestFMemberPage(address, FantasyMassage, account, token);
            if (!response.IsSuccessStatusCode) continue;
            string html = await ReadText(response.Content, token);
            Uri page = response.RequestMessage.RequestUri;
            string title = EGalleryTitle(page, html);
            package.Name ??= title;
            bool performer = FantasyPath.Match(address.AbsolutePath).Groups["kind"].Value == "pornstar";
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string value = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (value.Length == 0 || !Uri.TryCreate(page, value, out var target) || !IsFMemberDelivery(target, FantasyMassage)) continue;
                if (performer && target.Host == FantasyOrigin.Host && FantasyPath.IsMatch(target.AbsolutePath) &&
                    FantasyPath.Match(target.AbsolutePath).Groups["kind"].Value != "pornstar")
                {
                    queue.Enqueue(target);
                    continue;
                }
                string extension = FileNames.Extension(target.AbsolutePath).ToLowerInvariant();
                var quality = FantasyQuality.Match(target.AbsolutePath);
                if (!(quality.Success || extension is ".mp4" or ".zip") || !assets.Add(target)) continue;
                string suffix = quality.Success ? " - " + quality.Groups["quality"].Value : "";
                AddFMemberAsset(package, page, target, title + suffix + (quality.Success ? ".mp4" : extension), FantasyMassage, account);
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddFMemberAsset(Package package, Uri page, Uri address, string name, string provider, SavedAccount account)
    {
        AddEGalleryFile(package, address, name);
        var file = package.Files.Last();
        file.FMemberPage = page;
        file.FMemberProvider = provider;
        file.FMemberAccountName = account?.Name;
        file.RequiresAccount = account != null;
        file.HttpPolicy = new SavedHttpPolicy(true, provider == FantasyMassage, 0, MaximumActiveFiles: provider == FantasyMassage ? 20 : 2);
    }

    private async Task<DownloadFile> ResolveQueuedFMember(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        string provider = file.EngineHost;
        if (file.Size is not > 0 || file.HasEstimatedSize || file.RequiresAccount && account == null ||
            account != null && (account.Provider != provider || !account.Enabled) ||
            file.FMemberAccountName != null && !string.Equals(file.FMemberAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        bool IsPage(Uri address) => IsPostVideoAddress(address, provider) &&
            (provider == Fakku ? FakkuReaderPath.IsMatch(address.AbsolutePath) :
                address.Host == FantasyOrigin.Host && FantasyPath.IsMatch(address.AbsolutePath));
        var page = IsPage(file.FMemberPage) ? file.FMemberPage : IsPage(file.Url) ? file.Url : IsPage(source) ? source : null;
        if (page == null && (provider != Fakku || file.Url?.Host != "books.fakku.net" || !IsFMemberDelivery(file.Url, Fakku))) return null;
        var package = provider == Fakku ? await DiscoverFakku(page ?? file.Url, destination, account, token) :
            await DiscoverFantasyMassage(page, destination, account, token);
        var current = MatchFMemberAsset(file, package, provider);
        if (current == null) return null;
        using var response = await RequestFMemberAsset(current, account, (request, _) =>
        {
            request.Headers.Range = new RangeHeaderValue(0, 0);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }, token);
        if (response.StatusCode != HttpStatusCode.PartialContent || IsUnexpectedHtml(response, current) ||
            response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range || range.Length != file.Size ||
            response.Content.Headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return null;
        current.Size = range.Length;
        return RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file));
    }

    private static DownloadFile MatchFMemberAsset(DownloadFile file, Package package, string provider)
    {
        bool savedAsset = IsFMemberDelivery(file.Url, provider) &&
            (provider == Fakku || !FantasyPath.IsMatch(file.Url.AbsolutePath));
        var matches = package?.Files.Where(candidate => savedAsset
            ? candidate.Url.AbsolutePath == file.Url.AbsolutePath
            : string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches?.Length == 1 ? matches[0] : null;
    }

    private async Task<HttpResponseMessage> OpenFMemberAsset(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        string provider = file.FMemberProvider;
        if (provider is not (Fakku or FantasyMassage) || !IsPostVideoAddress(file.FMemberPage, provider) || file.RequiresAccount &&
            (account is not { Enabled: true } || account.Provider != provider || !string.Equals(account.Name, file.FMemberAccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved member link or account is unavailable.");
        var response = await RequestFMemberAsset(file, account, range, token);
        bool canRenew = provider == Fakku ? FakkuReaderPath.IsMatch(file.FMemberPage.AbsolutePath) : FantasyPath.IsMatch(file.FMemberPage.AbsolutePath);
        if (canRenew && response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            response.Dispose();
            var selectedAccount = file.RequiresAccount ? account : null;
            var package = provider == Fakku ? await DiscoverFakku(file.FMemberPage, "", selectedAccount, token) :
                await DiscoverFantasyMassage(file.FMemberPage, "", selectedAccount, token);
            var current = MatchFMemberAsset(file, package, provider);
            if (current == null) throw new IOException("The member site no longer publishes the selected file.");
            response = await RequestFMemberAsset(current, selectedAccount, range, token);
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The member site returned a page instead of the file.");
        }
        return RequireSavedDeliverySize(response, file, "The member site");
    }

    private Task<HttpResponseMessage> RequestFMemberAsset(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token) =>
        GetFollowing(file.Url, token, (request, target) =>
        {
            if (!IsFMemberDelivery(target, file.FMemberProvider)) throw new InvalidDataException("The file redirected outside its media service.");
            request.Headers.Referrer = target.Host == file.FMemberPage.Host ? file.FMemberPage : new Uri(file.FMemberPage.GetLeftPart(UriPartial.Authority) + "/");
            if (file.RequiresAccount && FMemberCookie(account, target) is { } cookie) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            range(request, target);
        });
}
