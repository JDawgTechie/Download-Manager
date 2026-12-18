using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string MyMail = "my.mail.ru";
    private static readonly Uri MyMailOrigin = new("https://my.mail.ru/");
    private static readonly Uri MyMailLogin = new("https://auth.mail.ru/cgi-bin/auth");
    private static readonly Regex MyMailVideoPath = new(
        @"\A/(?<owner>[\w.-]+/[\w.-]+)/video/(?:embed/)?(?<album>[\w-]+)/(?<id>[0-9]+)(?:\.html)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MyMailApiEmbed = new(
        @"\A/videos/embed/(?<owner>[\w.-]+/[\w.-]+)/(?<album>[\w-]+)/(?<id>[0-9]+)\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex MyMailVideoKey = new(
        @"\A(?:#video=)?/(?<owner>[\w.-]+/[\w.-]+)/(?<album>[\w-]+)/(?<id>[0-9]+)\z", RegexOptions.IgnoreCase);
    private static readonly Regex MyMailNumericEmbed = new(@"\A/video/embed/-?[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MyMailAlbum = new(@"\A/(?<owner>[\w.-]+/[\w.-]+)/photo/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MyMailPhoto = new(@"\A/(?<owner>[\w.-]+/[\w.-]+)/photo/[0-9]+/(?<id>[0-9]+)\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex MyMailPhotoSource = new(
        """\bdata-(?:filedimageurl|original)\s*=\s*["'](?<value>[^"'<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MyMailAlbums = new(
        """["']albumsAll["']\s*:\s*(?<list>\[[^\]]*\])""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MyMailSlide = new(@"\A[a-z0-9_-]{1,120}\z", RegexOptions.IgnoreCase);
    private static readonly Regex MyMailPhotoLinks = new(
        """["'](?<value>(?:https?://my\.mail\.ru)?/[\w.-]+/[\w.-]+/photo/[0-9]+/[0-9]+\.html)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsMyMailApi(Uri source) => IsPostVideoAddress(source, MyMail) ||
        IsPostVideoAddress(source, "api.video.mail.ru") || IsPostVideoAddress(source, "videoapi.my.mail.ru");

    private static bool IsMyMailInput(Uri source) => IsMyMailApi(source) &&
        (MyMailVideoPath.IsMatch(source.AbsolutePath) || MyMailApiEmbed.IsMatch(source.AbsolutePath) ||
            MyMailNumericEmbed.IsMatch(source.AbsolutePath) || MyMailAlbum.IsMatch(source.AbsolutePath) ||
            MyMailPhoto.IsMatch(source.AbsolutePath) || source.AbsolutePath.EndsWith("/video/top", StringComparison.OrdinalIgnoreCase) &&
            MyMailVideoKey.IsMatch(source.Fragment));

    private async Task<CookieContainer> OpenMyMail(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account == null) return jar;
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, MyMailOrigin, secret, "mail.ru");
        else
        {
            string[] address = (account.Name ?? "").Split('@');
            if (address.Length != 2 || address.Any(string.IsNullOrWhiteSpace) || secret.Length == 0)
                throw new IOException("Enter the Mail.ru email and password.");
            using var request = new HttpRequestMessage(HttpMethod.Post, MyMailLogin);
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["level"] = "1", ["page"] = MyMailOrigin.AbsoluteUri, ["Login"] = address[0], ["Domain"] = address[1], ["Password"] = secret
            });
            using var response = await SendForHeaders(request, token);
            if (response.Headers.TryGetValues("Set-Cookie", out var updates))
                foreach (string update in updates)
                    try { jar.SetCookies(MyMailLogin, update); }
                    catch (CookieException) { }
        }
        var (_, home) = await ReadScopedMemberPage(MyMailOrigin, MyMailOrigin, jar, token, siteName: MyMail);
        if (home == null || !Regex.IsMatch(home, @"(?:/logout|cgi-bin/logout)", RegexOptions.IgnoreCase) &&
            jar.GetCookies(MyMailOrigin)["Mpop"] == null)
            throw new IOException("Sign in to Mail.ru in your browser and enter the saved session cookies.");
        return jar;
    }

    private static string MyMailField(string html, string name)
    {
        string value = Regex.Match(html ?? "", @"""" + Regex.Escape(name) + @"""\s*:\s*(?<json>""(?:\\.|[^""\\])*"")",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)).Groups["json"].Value;
        return value.Length == 0 ? null : new JavaScriptSerializer().Deserialize<string>(value);
    }

    private async Task<(Uri Page, Uri Media, string Title)> ReadMyMailMedia(Uri source, CookieContainer jar, CancellationToken token)
    {
        var photo = MyMailPhoto.Match(source.AbsolutePath);
        if (photo.Success)
        {
            var (page, html) = await ReadScopedMemberPage(MyMailOrigin, new Uri(MyMailOrigin, source.PathAndQuery), jar, token, siteName: MyMail);
            if (html == null) return default;
            var image = ReadMediaLink(page, FilePageValue(MyMailPhotoSource, html));
            return (page, image, photo.Groups["id"].Value);
        }
        var match = MyMailVideoPath.Match(source.AbsolutePath);
        if (!match.Success) match = MyMailApiEmbed.Match(source.AbsolutePath);
        if (!match.Success) match = MyMailVideoKey.Match(source.Fragment);
        if (!match.Success && MyMailNumericEmbed.IsMatch(source.AbsolutePath))
        {
            var (_, embed) = await ReadScopedMemberPage(MyMailOrigin, new Uri(MyMailOrigin, source.AbsolutePath), jar, token, siteName: MyMail);
            string original = MyMailField(embed, "movieSrc");
            if (original != null && Uri.TryCreate(MyMailOrigin, original, out var originalPage) && IsMyMailApi(originalPage))
            {
                match = MyMailApiEmbed.Match(originalPage.AbsolutePath);
                if (!match.Success) match = MyMailVideoPath.Match(originalPage.AbsolutePath);
                if (!match.Success) match = MyMailVideoKey.Match(originalPage.AbsolutePath);
            }
        }
        if (!match.Success) return default;

        string owner = match.Groups["owner"].Value;
        string album = match.Groups["album"].Value;
        string id = match.Groups["id"].Value;
        var watch = new Uri(MyMailOrigin, owner + "/video/" + album + "/" + id + ".html");
        var endpoint = new Uri(MyMailOrigin, owner + "/ajax?ajax_call=1&func_name=video.get_item&mna=&mnb=&arg_id=" + id);
        var (_, body) = await ReadScopedMemberPage(MyMailOrigin, endpoint, jar, token, siteName: MyMail, headers: request =>
        {
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            request.Headers.Referrer = watch;
        });
        string title = MyMailField(body, "videoTitle") ?? id;
        var config = ReadMediaLink(watch, MyMailField(body, "signVideoUrl"));
        if (!IsMyMailApi(config)) return default;
        using var response = await GetFollowing(config, token, (request, uri) =>
        {
            if (uri.Scheme != "https" || !IsMyMailApi(uri)) throw new InvalidDataException("Mail.ru redirected outside its video service.");
            request.Headers.Referrer = watch;
        }, cookies: jar);
        if (!response.IsSuccessStatusCode) return default;
        var data = Parse(await ReadText(response.Content, token));
        var media = ArdObjects(data, "videos")
            .Select(rendition => (Address: ReadMediaLink(config, Get(rendition, "url")),
                Height: int.TryParse((Get(rendition, "key") ?? "").TrimEnd('p', 'P'), out int height) ? height : 0))
            .Where(rendition => rendition.Address != null).OrderByDescending(rendition => rendition.Height)
            .Select(rendition => rendition.Address).FirstOrDefault();
        return (watch, media, FileNames.Safe(WebUtility.HtmlDecode(title)));
    }

    private async Task<IReadOnlyList<Package>> DiscoverMyMail(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsMyMailInput(source) || account != null && account.Provider != MyMail) return null;
        var jar = await OpenMyMail(account, token);
        var selection = MyMailAlbum.Match(source.AbsolutePath);
        if (!selection.Success)
        {
            var (page, media, name) = await ReadMyMailMedia(source, jar, token);
            if (media == null) return null;
            var result = new Package { Source = page, Name = name, Destination = destination, Account = account };
            AddEGalleryFile(result, page, name + (MyMailPhoto.IsMatch(page.AbsolutePath) ? ".jpg" : ".mp4"));
            BindFileToAccount(result.Files[0], account);
            return new[] { result };
        }

        var entry = new Uri(MyMailOrigin, source.PathAndQuery);
        var (album, html) = await ReadScopedMemberPage(MyMailOrigin, entry, jar, token, siteName: MyMail);
        if (html == null) return null;
        string owner = selection.Groups["owner"].Value;
        string id = HttpUtility.ParseQueryString(source.Query)["album_id"];
        if (string.IsNullOrEmpty(id))
        {
            string list = MyMailAlbums.Match(html).Groups["list"].Value;
            if (list.Length == 0) return new[] { await ReadMyMailAlbum(album, owner, null, html, destination, account, jar, token) };
            var packages = new List<Package>();
            foreach (string child in new JavaScriptSerializer().Deserialize<string[]>(list).Where(value => MyMailSlide.IsMatch(value ?? "")).Distinct())
            {
                var address = new Uri(MyMailOrigin, owner + "/photo?album_id=" + Uri.EscapeDataString(child));
                var (childPage, childHtml) = await ReadScopedMemberPage(MyMailOrigin, address, jar, token, siteName: MyMail);
                if (childHtml != null) packages.Add(await ReadMyMailAlbum(childPage, owner, child, childHtml, destination, account, jar, token));
            }
            return packages.Where(package => package.Files.Count != 0).ToArray();
        }
        return new[] { await ReadMyMailAlbum(album, owner, id, html, destination, account, jar, token) };
    }

    private async Task<Package> ReadMyMailAlbum(Uri page, string owner, string id, string html, string destination,
        SavedAccount account, CookieContainer jar, CancellationToken token)
    {
        var package = new Package { Source = page, Name = EGalleryTitle(page, html), Destination = destination, Account = account };
        var visited = new HashSet<Uri>();
        string size = Regex.Match(html, """["']imagesOffset["']\s*:\s*["']?(?<value>[0-9]+)""").Groups["value"].Value;
        string total = Regex.Match(html, """["']imagesTotal["']\s*:\s*["']?(?<value>[0-9]+)""").Groups["value"].Value;
        int pageSize = int.TryParse(size, out int parsedSize) ? parsedSize : 0;
        int count = int.TryParse(total, out int parsedCount) ? parsedCount : 0;
        int offset = 0;
        while (true)
        {
            int before = visited.Count;
            foreach (Match match in MyMailPhotoLinks.Matches(html.Replace(@"\/", "/").Replace("\\\"", "\"")))
            {
                var photo = ReadMediaLink(page, match.Groups["value"].Value);
                if (photo == null || !IsPostVideoAddress(photo, MyMail) || !visited.Add(photo)) continue;
                AddEGalleryFile(package, photo, MyMailPhoto.Match(photo.AbsolutePath).Groups["id"].Value + ".jpg");
                BindFileToAccount(package.Files.Last(), account);
            }

            if (id == null || pageSize <= 0 || count <= pageSize || count - offset <= pageSize || visited.Count == before) break;
            offset += pageSize;
            var address = new Uri(MyMailOrigin, owner + "/ajax?ajax_call=1&func_name=photo.photostream&mna=false&mnb=false" +
                "&encoding=windows-1251&arg_offset=" + offset + "&arg_album_id=" + Uri.EscapeDataString(id));
            (_, html) = await ReadScopedMemberPage(MyMailOrigin, address, jar, token, siteName: MyMail,
                headers: request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
            if (html == null) break;
        }
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedMyMail(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != MyMail ||
            saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool IsItem(Uri address) => IsMyMailInput(address) && !MyMailAlbum.IsMatch(address.AbsolutePath);
        var page = IsItem(saved.Url) ? saved.Url : IsMyMailInput(source) ? source : IsMyMailInput(saved.Url) ? saved.Url : null;
        if (page == null) return null;
        var packages = await DiscoverMyMail(page, destination, account, token);
        var candidates = packages?.SelectMany(package => package.Files)
            .Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (candidates?.Length != 1 && IsItem(saved.Url) && MyMailPhoto.IsMatch(saved.Url.AbsolutePath) &&
            string.Equals(saved.Name, MyMailPhoto.Match(saved.Url.AbsolutePath).Groups["id"].Value + ".jpg", StringComparison.OrdinalIgnoreCase))
        {
            var photos = packages?.SelectMany(package => package.Files).Take(2).ToArray();
            if (photos?.Length != 1) return null;
            photos[0].Name = saved.Name;
            candidates = photos;
        }
        if (candidates?.Length != 1) return null;
        var asset = !IsMyMailInput(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, candidates[0],
            (file, range, cancellation) => OpenMyMailFile(file, account, range, cancellation), token, asset);
    }

    private async Task<HttpResponseMessage> OpenMyMailFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (account?.Provider != MyMail) account = null;
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account == null)
            throw new IOException("Select the saved Mail.ru account for this file.");
        var jar = await OpenMyMail(account, token);
        var (page, media, _) = await ReadMyMailMedia(file.Url, jar, token);
        if (media == null) throw new IOException("Mail.ru did not renew the media address.");
        var response = await GetFollowing(media, token, (request, address) =>
        {
            if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("Mail.ru redirected to an invalid media address.");
            if (address.Host == media.Host) request.Headers.Referrer = page;
            range(request, address);
        }, cookies: jar);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Mail.ru returned a page instead of the selected media.");
        }
        return response;
    }
}
