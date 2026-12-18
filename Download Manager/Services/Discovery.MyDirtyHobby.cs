using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string MyDirtyHobby = "mydirtyhobby.com";
    private static readonly Uri MyDirtyOrigin = new("https://www.mydirtyhobby.com/");
    private static readonly Regex MyDirtyVideo = new(
        @"\A/profil/[0-9]+[a-z0-9-]+/videos/(?<id>[0-9]+)(?<slug>[a-z0-9-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MyDirtyName = new(
        """<h[1-6]\b[^>]*class=["'][^"']*\bpage-title\b[^"']*["'][^>]*>(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MyDirtyPlayer = new(
        """\bProfileVideo\s*,\s*["']profile_page["']\s*,\s*(?<value>\{[\s\S]*?\})\s*\)\s*;?\s*</script>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MyDirtyLogout = new(
        """(?:/\?ac=dologout|/logout(?:/|["']))""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsMyDirtyVideo(Uri address) =>
        (IsPostVideoAddress(address, MyDirtyHobby) || IsPostVideoAddress(address, "mydirtyhobby.de")) &&
        MyDirtyVideo.IsMatch(address.AbsolutePath);

    private async Task<CookieContainer> OpenMyDirtyHobby(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account == null) return jar;
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, MyDirtyOrigin, secret, MyDirtyHobby);
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(secret))
                throw new IOException("Enter the MyDirtyHobby sign-in.");
            var endpoint = new Uri(MyDirtyOrigin, "n/login");
            var (_, form) = await ReadScopedMemberPage(MyDirtyOrigin, endpoint, jar, token, siteName: MyDirtyHobby);
            if (ShareChallenge.IsMatch(form ?? ""))
                throw new IOException("Complete the MyDirtyHobby sign-in in your browser and enter the saved session cookies.");
            var fields = new Dictionary<string, string>
            {
                ["username"] = account.Name, ["password"] = secret, ["regContinuity"] = "1",
                ["continuity_redirect"] = "/", ["rv"] = "true"
            };
            var (_, result) = await ReadScopedMemberPage(MyDirtyOrigin, endpoint, jar, token, fields, MyDirtyHobby, request =>
            {
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            });
            if (result == null || !result.TrimStart().StartsWith("{", StringComparison.Ordinal) || Number(Parse(result), "result") != 1)
                throw new IOException("MyDirtyHobby did not accept the sign-in.");
        }
        var (_, home) = await ReadScopedMemberPage(MyDirtyOrigin, MyDirtyOrigin, jar, token, siteName: MyDirtyHobby);
        if (!MyDirtyLogout.IsMatch(home ?? "")) throw new IOException("MyDirtyHobby did not accept the saved account.");
        return jar;
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadMyDirtyVideo(Uri source, SavedAccount account, CancellationToken token)
    {
        var jar = await OpenMyDirtyHobby(account, token);
        var (page, html) = await ReadScopedMemberPage(MyDirtyOrigin, new Uri(MyDirtyOrigin, source.PathAndQuery), jar, token, siteName: MyDirtyHobby);
        if (html == null || !IsMyDirtyVideo(page)) return default;
        string title = FilePageValue(MyDirtyName, html);
        if (title.Length == 0) title = MyDirtyVideo.Match(page.AbsolutePath).Groups["slug"].Value.Trim('-').Replace('-', ' ');
        string player = MyDirtyPlayer.Match(html).Groups["value"].Value;
        var purchase = player.Length == 0 ? null : Map(Map(Parse(player), "content"), "videoPurchased");
        var media = ArdObjects(purchase, "src")
            .Where(item => string.Equals(Get(item, "type"), "video/mp4", StringComparison.OrdinalIgnoreCase))
            .Select(item => ReadMediaLink(page, Get(item, "src"))).FirstOrDefault(uri => uri != null);
        return (page, media, FileNames.Safe(title));
    }

    private async Task<Package> DiscoverMyDirtyHobby(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsMyDirtyVideo(source) || account != null && account.Provider != MyDirtyHobby) return null;
        var (page, _, name) = await ReadMyDirtyVideo(source, account, token);
        if (page == null) return null;
        var package = new Package { Source = page, Name = name, Destination = destination, Account = account };
        AddEGalleryFile(package, page, name + ".mp4");
        BindFileToAccount(package.Files[0], account);
        package.Files[0].RequiresAccount = true;
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedMyDirtyHobby(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: MyDirtyHobby } || saved.FileAccount?.Matches(account) == false) return null;
        var page = IsMyDirtyVideo(saved.Url) ? saved.Url : IsMyDirtyVideo(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverMyDirtyHobby(page, destination, account, token);
        var previous = !IsMyDirtyVideo(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenMyDirtyDownload(file, account, range, cancellation), token, previous);
    }

    private async Task<HttpResponseMessage> OpenMyDirtyDownload(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (account?.Provider != MyDirtyHobby || file.FileAccount?.Matches(account) == false)
            throw new IOException("Select the MyDirtyHobby account that owns this video.");
        var (page, media, _) = await ReadMyDirtyVideo(file.Url, account, token);
        if (media == null) throw new IOException("MyDirtyHobby did not publish a purchased video file for the selected account.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }
}
