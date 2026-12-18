using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Parteeey = "parteeey.de";
    private static readonly Uri ParteeeyOrigin = new("https://www.parteeey.de/");
    private static readonly Regex ParteeeyCollection = new(@"\A/galerie/(?:uploads/)?[a-z0-9_-]+-[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex ParteeeyFileIds = new(@"\b(?:filId\s*:\s*|handleClick\(|datei\?p=|mulFile-)(?<id>[0-9]{1,18})",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ParteeeyMeta = new(@"<meta\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ParteeeyTitle = new(@"<h1\b[^>]*>(?<value>[^<]+)</h1>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string ParteeeyPhotoId(Uri address)
    {
        if (!IsPostVideoAddress(address, Parteeey)) return null;
        string id = address.Fragment.StartsWith("#mulFile-", StringComparison.OrdinalIgnoreCase) ?
            address.Fragment.Substring(9) : address.AbsolutePath == "/galerie/datei" ?
                HttpUtility.ParseQueryString(address.Query)["p"] : null;
        return BaiduIdentity.IsMatch(id ?? "") ? id : null;
    }

    internal static bool IsParteeeyPhotoOrGallery(Uri address) =>
        ParteeeyPhotoId(address) != null || IsPostVideoAddress(address, Parteeey) && ParteeeyCollection.IsMatch(address.AbsolutePath);

    private async Task<CookieContainer> ParteeeySession(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true, Provider: Parteeey }) return jar;
        var secret = account.Secret() ?? "";
        var login = new Uri(ParteeeyOrigin, "login");
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, ParteeeyOrigin, secret, Parteeey);
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0)
                throw new IOException("Enter the Parteeey username and password.");
            var (page, html) = await ReadScopedMemberPage(ParteeeyOrigin, login, jar, token, siteName: "Parteeey");
            var (action, fields) = ReadRegionalForm(ParteeeyOrigin, page, html, (_, body) =>
                HasPublishedFormField(body, "loginData[authsysAuthProvider][username]") &&
                HasPublishedFormField(body, "loginData[authsysAuthProvider][password]"));
            if (action == null) throw new IOException("Parteeey did not publish a supported sign-in form.");
            fields["loginData[authsysAuthProvider][username]"] = account.Name;
            fields["loginData[authsysAuthProvider][password]"] = secret;
            fields["loginData[authsysAuthProvider][rememberLogin]"] = "on";
            await ReadScopedMemberPage(ParteeeyOrigin, action, jar, token, fields, "Parteeey");
        }
        var (_, profile) = await ReadScopedMemberPage(ParteeeyOrigin, ParteeeyOrigin, jar, token, siteName: "Parteeey");
        if (string.IsNullOrWhiteSpace(jar.GetCookies(ParteeeyOrigin)["login-token"]?.Value) ||
            profile.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("Parteeey did not accept the saved sign-in.");
        return jar;
    }

    private async Task CheckParteeey(SavedAccount account, CancellationToken token)
    {
        await ParteeeySession(account, token);
        account.EngineStatus = "Signed in";
    }

    private static Uri ParteeeyPhoto(string id) => new(ParteeeyOrigin, "galerie/datei?p=" + id);

    private async Task<Package> DiscoverParteeey(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsParteeeyPhotoOrGallery(source) || account != null && account.Provider != Parteeey) return null;
        var package = new Package { Source = source, Destination = destination, Account = account, Name = "Parteeey" };
        var ids = new HashSet<string>();
        if (ParteeeyPhotoId(source) is { } id) ids.Add(id);
        else
        {
            var jar = await ParteeeySession(account, token);
            var address = new Uri(ParteeeyOrigin, source.PathAndQuery);
            var (page, html) = await ReadScopedMemberPage(ParteeeyOrigin, address, jar, token, siteName: "Parteeey");
            string title = FilePageValue(ParteeeyTitle, html);
            if (title.Length > 0) package.Name = FileNames.Safe(title);
            var pending = new Queue<Uri>();
            var read = new HashSet<Uri> { address, page };
            pending.Enqueue(page);
            while (pending.Count > 0 && read.Count <= 100 && ids.Count < 10000)
            {
                var current = pending.Dequeue();
                string markup = current == page ? html :
                    (await ReadScopedMemberPage(ParteeeyOrigin, current, jar, token, siteName: "Parteeey")).Html;
                foreach (Match photo in ParteeeyFileIds.Matches(markup)) ids.Add(photo.Groups["id"].Value);
                foreach (Match anchor in MirrorAnchors.Matches(markup))
                {
                    var next = ReadMediaLink(current, ReadHtmlAttribute(anchor.Groups["attrs"].Value, "href"));
                    if (!IsTakefileOrigin(ParteeeyOrigin, next) || next.AbsolutePath != page.AbsolutePath ||
                        !BaiduIdentity.IsMatch(HttpUtility.ParseQueryString(next.Query)["p"] ?? "") || !read.Add(next)) continue;
                    if (read.Count <= 100) pending.Enqueue(next);
                }
            }
        }
        foreach (string photo in ids)
        {
            AddEGalleryFile(package, ParteeeyPhoto(photo), "Parteeey - " + photo + ".jpg", null);
            BindFileToAccount(package.Files.Last(), account);
            package.Files.Last().RequiresAccount = true;
            package.Files.Last().HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumChunks: 1, ProbeRanges: false);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<DownloadFile> ResolveQueuedParteeey(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Parteeey } || saved.FileAccount?.Matches(account) == false) return null;
        var page = ParteeeyPhotoId(saved.Url) != null ? saved.Url :
            IsParteeeyPhotoOrGallery(source) ? source : IsParteeeyPhotoOrGallery(saved.Url) ? saved.Url : null;
        if (page == null) return null;
        var package = await DiscoverParteeey(page, destination, account, token);
        var matches = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        return await ProbeQueuedFile(saved, matches[0],
            (file, range, cancellation) => OpenParteeeyPhoto(file, account, range, cancellation), token,
            !IsParteeeyPhotoOrGallery(saved.Url) && IsTakefileOrigin(ParteeeyOrigin, saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenParteeeyPhoto(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Parteeey } || file.FileAccount?.Matches(account) == false)
            throw new IOException("Select the saved Parteeey account for this photo.");
        var jar = await ParteeeySession(account, token);
        var (page, html) = await ReadScopedMemberPage(ParteeeyOrigin, ParteeeyPhoto(ParteeeyPhotoId(file.Url)), jar,
            token, siteName: "Parteeey");
        var image = ParteeeyMeta.Matches(html).Cast<Match>().Select(meta => meta.Groups["attrs"].Value)
            .Where(attributes => ReadHtmlAttribute(attributes, "property") == "og:image")
            .Select(attributes => ReadMediaLink(page, ReadHtmlAttribute(attributes, "content")))
            .FirstOrDefault(address => IsTakefileOrigin(ParteeeyOrigin, address) && FileNames.Category(address.AbsolutePath) == FileCategory.Images);
        if (image == null) throw new IOException("Parteeey did not publish an image for this photo.");
        var response = await GetFollowing(image, token, (request, target) =>
        {
            if (!IsTakefileOrigin(ParteeeyOrigin, target))
                throw new InvalidDataException("Parteeey redirected outside the image host.");
            string cookie = jar.GetCookieHeader(target);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            request.Headers.Referrer = page;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Parteeey returned a page instead of the requested photo.");
        }
        return response;
    }
}
