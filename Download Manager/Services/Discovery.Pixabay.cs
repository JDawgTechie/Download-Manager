using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Pixabay = "pixabay.com";
    private static readonly Uri PixabayOrigin = new("https://pixabay.com/");
    private static readonly Regex PixabayPath = Route(
        @"/(?:en/)?(?:(?<kind>photos|gifs|illustrations|vectors|videos|music|sound-effects|images/download|animations/download)/)?(?<slug>[a-z0-9-]+)-(?<id>[0-9]+)");
    private static readonly Regex PixabayOption = new(
        """\b(?<value>[a-z0-9_-]+[.](?:jpe?g|png|gif|svg|webp|zip|mp4|mp3|wav))\z""", RegexOptions.IgnoreCase);
    private static readonly Regex PixabaySize = new(@"[_/-](?<value>[0-9]{2,5})(?:[_.-]|\z)", RegexOptions.IgnoreCase);
    private static readonly Regex PixabayContent = new(
        """"contentUrl"\s*:\s*"(?<value>[^"]+)"""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsPixabayItem(Uri address) =>
        IsPostVideoAddress(address, Pixabay) && PixabayPath.IsMatch(address.AbsolutePath);

    private async Task<CookieContainer> PixabaySession(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true, Provider: Pixabay }) return jar;
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, PixabayOrigin, secret, Pixabay);
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0)
                throw new IOException("Enter the Pixabay username and password.");
            var (page, html) = await ReadScopedMemberPage(PixabayOrigin, new Uri(PixabayOrigin, "accounts/login/"), jar,
                token, siteName: "Pixabay");
            var (action, fields) = ReadRegionalForm(PixabayOrigin, page, html, (_, body) =>
                HasPublishedFormField(body, "username") && HasPublishedFormField(body, "password"));
            if (action == null) throw new IOException("Complete the Pixabay sign-in in your browser and save its session cookies.");
            fields["username"] = account.Name;
            fields["password"] = secret;
            await ReadScopedMemberPage(PixabayOrigin, action, jar, token, fields, "Pixabay");
        }
        var (_, profile) = await ReadScopedMemberPage(PixabayOrigin, new Uri(PixabayOrigin, "accounts/media/"), jar, token, siteName: "Pixabay");
        if (profile.IndexOf("/accounts/logout/", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("Pixabay did not accept the saved account.");
        return jar;
    }

    private async Task CheckPixabay(SavedAccount account, CancellationToken token)
    {
        await PixabaySession(account, token);
        account.EngineStatus = "Signed in";
    }

    private static bool PixabayDelivery(Uri target) => IsPublishedFileDelivery(target) &&
        (IsHost(target, Pixabay) || IsHost(target, "pixabaycdn.com"));

    private async Task<(Uri Page, string Title, Uri Media)> ReadPixabay(Uri source, CookieContainer jar, bool signedIn, CancellationToken token)
    {
        var selection = PixabayPath.Match(source.AbsolutePath);
        string kind = selection.Groups["kind"].Value;
        var request = new Uri(PixabayOrigin, source.PathAndQuery);
        if (kind is "images/download" or "animations/download") return (request, selection.Groups["slug"].Value, request);
        var (page, html) = await ReadScopedMemberPage(PixabayOrigin, request, jar, token, siteName: "Pixabay");
        var options = new List<(Uri Address, int Quality)>();
        foreach (Match option in TakefileInputs.Matches(html))
        {
            string attrs = option.Groups["attributes"].Value;
            if (!ReadHtmlAttribute(attrs, "name").Equals("download", StringComparison.OrdinalIgnoreCase)) continue;
            string label = ReadHtmlAttribute(attrs, "value");
            string permission = ReadHtmlAttribute(attrs, "data-perm");
            if (permission == "auth" && !signedIn) continue;
            if (!PixabayOption.IsMatch(label)) continue;
            int.TryParse(FilePageValue(PixabaySize, label), out int quality);
            var endpoint = new Uri(PixabayOrigin, (kind == "gifs" ? "animations" : "images") +
                "/download/" + Uri.EscapeDataString(label) + "?attachment");
            options.Add((endpoint, quality + (signedIn ? 100000 : 10000)));
        }
        foreach (Match match in PixabayContent.Matches(html))
            AddPublished(match.Groups["value"].Value, 8000);
        foreach (Match tag in ImageAssetTag.Matches(html))
        {
            string attrs = tag.Groups["attrs"].Value;
            string property = ReadHtmlAttribute(attrs, "property");
            if (property is "og:image" or "og:video" or "og:audio")
                AddPublished(ReadHtmlAttribute(attrs, "content"), 100);
            if (ReadHtmlAttribute(attrs, "class").Contains("audio-download"))
                AddPublished(ReadHtmlAttribute(attrs, "href"), 8000);
            string name = tag.Groups["tag"].Value.ToLowerInvariant();
            if (name is "source" or "video" or "img") AddPublished(ReadHtmlAttribute(attrs, "src"), 1000);
            foreach (string value in ReadHtmlAttribute(attrs, "srcset").Split(','))
                AddPublished(value.Trim().Split(' ')[0], 1000);
        }
        string title = FilePageValue(PasteTitle, html);
        if (title.Length == 0) title = selection.Groups["slug"].Value.Replace('-', ' ');
        return (page, FileNames.Safe(title), options.OrderByDescending(item => item.Quality).FirstOrDefault().Address);

        void AddPublished(string value, int rank)
        {
            var target = ReadMediaLink(page, value.Replace(@"\/", "/"));
            if (!PixabayDelivery(target) || !PixabayOption.IsMatch(target.Segments.Last().Trim('/'))) return;
            string extension = FileNames.Extension(target.AbsolutePath).ToLowerInvariant();
            if (kind == "videos" && extension != ".mp4" || kind is "music" or "sound-effects" && extension is not (".mp3" or ".wav")) return;
            if (target.AbsolutePath.StartsWith("/static/", StringComparison.OrdinalIgnoreCase)) return;
            int.TryParse(FilePageValue(PixabaySize, target.AbsolutePath), out int quality);
            options.Add((target, rank + quality));
        }
    }

    private async Task<Package> DiscoverPixabay(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPixabayItem(source) || account != null && account.Provider != Pixabay) return null;
        var (page, title, media) = await ReadPixabay(source, await PixabaySession(account, token), account != null, token);
        var package = new Package { Name = title, Source = page, Destination = destination, Account = account };
        if (media == null) return null;
        string extension = FileNames.Extension(media.AbsolutePath);
        if (extension.Length == 0) extension = ".jpg";
        AddEGalleryFile(package, page, title + extension, null);
        BindFileToAccount(package.Files[0], account);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenPixabay(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowBrowser = true)
    {
        account = SelectBoundProviderAccount(file, account, Pixabay);
        var jar = await PixabaySession(account, token);
        var (page, _, media) = await ReadPixabay(file.Url, jar, account != null, token);
        if (media == null) throw new IOException("Pixabay did not provide this file.");
        var response = await OpenPixabayMedia(media, page, jar, range, token);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            response.Dispose();
            if (allowBrowser && RequestBrowserLink != null)
            {
                var (address, _) = await RequestBrowserLink(page, token);
                if (PixabayDelivery(address)) return await OpenKFileDelivery(file, address, range, token, page);
            }
            throw new IOException("Pixabay returned a page instead of the selected file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedPixabay(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != Pixabay) return null;
        var page = IsPixabayItem(saved.Url) ? saved.Url : IsPixabayItem(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverPixabay(page, destination, account, token);
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenPixabay(file, account, range, cancellation, allowBrowser: false), token,
            IsPublishedFileDelivery(saved.Url) && !IsPixabayItem(saved.Url) && PixabayDelivery(saved.Url) ? saved.Url : null);
    }

    private Task<HttpResponseMessage> OpenPixabayMedia(Uri media, Uri page, CookieContainer jar,
        Action<HttpRequestMessage, Uri> range, CancellationToken token) =>
        GetFollowing(media, token, (request, address) =>
        {
            if (!PixabayDelivery(address)) throw new InvalidDataException("Pixabay redirected outside its download service.");
            if (IsTakefileOrigin(PixabayOrigin, address))
            {
                string cookie = jar.GetCookieHeader(address);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
                request.Headers.Referrer = page;
            }
            range(request, address);
        });
}
