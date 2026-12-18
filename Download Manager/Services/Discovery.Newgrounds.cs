using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Newgrounds = "newgrounds.com";
    private static readonly Uri NewgroundsOrigin = new("https://www.newgrounds.com/");
    private static readonly Regex NewgroundsMediaPath = new(@"\A/(?<type>portal/view|audio/listen)/(?<id>[0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NewgroundsArtPath = new(@"\A/art/view/[\w-]+/[\w-]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NewgroundsProfile = new(@"\A/(?:art|audio|movies|games)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex NewgroundsArtFile = new(
        """["'](?<value>(?:https?:)?//art\.ngfiles\.com/(?:comments|images|medium_views)/[^"'<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex NewgroundsAudioSource = new(
        """\bembedController\s*\(\s*\[\s*\{\s*["']url["']\s*:\s*["'](?<value>https?:[^"'<>]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsNewgroundsMedia(Uri address) => IsPostVideoAddress(address, Newgrounds) &&
        NewgroundsMediaPath.IsMatch(address.AbsolutePath);

    private static bool IsNewgroundsDelivery(Uri address) => IsPublishedFileDelivery(address) &&
        (IsPostVideoAddress(address, Newgrounds) || IsPostVideoAddress(address, "ngfiles.com"));

    private async Task<CookieContainer> OpenNewgrounds(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account == null) return jar;
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, NewgroundsOrigin, secret, Newgrounds);
        else
        {
            var (page, html) = await ReadScopedMemberPage(NewgroundsOrigin, new Uri(NewgroundsOrigin, "passport"),
                jar, token, siteName: Newgrounds);
            var (address, fields) = ReadRegionalForm(NewgroundsOrigin, page, html ?? "", (target, form) =>
                target.AbsolutePath.StartsWith("/passport/", StringComparison.Ordinal) &&
                HasPublishedFormField(form, "username") && HasPublishedFormField(form, "password"));
            if (address == null) throw new IOException("Complete the Newgrounds sign-in in your browser and enter the session cookies.");
            fields["username"] = account.Name;
            fields["password"] = secret;
            fields["remember"] = "1";
            await ReadScopedMemberPage(NewgroundsOrigin, address, jar, token, fields, Newgrounds);
        }

        var (_, profile) = await ReadScopedMemberPage(NewgroundsOrigin, new Uri(NewgroundsOrigin, "social"),
            jar, token, siteName: Newgrounds);
        if (profile == null || !Regex.IsMatch(profile, """(?:href|action)=["'][^"']*/logout\b""", RegexOptions.IgnoreCase))
            throw new IOException("Newgrounds did not accept the saved session. Complete any sign-in verification in your browser.");
        return jar;
    }

    private async Task<(Uri Page, Uri Media, string Title, string Extension)> ReadNewgroundsMedia(Uri source, CookieContainer jar,
        CancellationToken token)
    {
        var selection = NewgroundsMediaPath.Match(source.AbsolutePath);
        string id = selection.Groups["id"].Value;
        var (page, html) = await ReadScopedMemberPage(NewgroundsOrigin, new Uri(NewgroundsOrigin, source.AbsolutePath), jar, token, siteName: Newgrounds);
        if (html == null || html.IndexOf("You must be logged in", StringComparison.OrdinalIgnoreCase) >= 0) return default;
        string title = EGalleryTitle(page, html);
        if (selection.Groups["type"].Value.Equals("audio/listen", StringComparison.OrdinalIgnoreCase))
            return (page, new Uri(NewgroundsOrigin, "audio/download/" + id), FileNames.Safe(title + "_" + id), ".mp3");

        var media = ReadMediaLink(page, FilePageValue(NewgroundsAudioSource, html.Replace(@"\/", "/")));
        if (!IsNewgroundsDelivery(media)) media = HPublishedVideo(page, html).FirstOrDefault(IsNewgroundsDelivery);
        if (media == null)
        {
            var endpoint = new Uri(NewgroundsOrigin, "portal/video/" + id);
            var (_, body) = await ReadScopedMemberPage(NewgroundsOrigin, endpoint, jar, token, siteName: Newgrounds, headers: request =>
            {
                request.Headers.Referrer = page;
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            });
            var data = body != null && body.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
            var sources = Map(data, "sources");
            title = Get(data, "title") ?? title;
            if (sources != null)
                media = sources.OrderByDescending(sourceItem => sourceItem.Key.ToLowerInvariant() switch
                    {
                        "4k" => 2160, "2k" => 1440, _ => int.TryParse(sourceItem.Key.TrimEnd('p', 'P'), out int height) ? height : 0
                    })
                    .Where(sourceItem => sourceItem.Value is IList)
                    .SelectMany(sourceItem => ((IList)sourceItem.Value).OfType<Dictionary<string, object>>())
                    .Select(sourceItem => ReadMediaLink(page, Get(sourceItem, "src"))).FirstOrDefault(IsNewgroundsDelivery);
        }
        string extension = FileNames.Extension(media?.AbsolutePath);
        return (page, media, FileNames.Safe(title + "_" + id), extension.Length == 0 ? ".mp4" : extension);
    }

    private async Task<Package> DiscoverNewgroundsArt(Uri source, string destination, SavedAccount account, CookieContainer jar,
        CancellationToken token)
    {
        var (page, html) = await ReadScopedMemberPage(NewgroundsOrigin, new Uri(NewgroundsOrigin, source.AbsolutePath), jar,
            token, siteName: Newgrounds);
        if (html == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html), Account = account };
        var assets = NewgroundsArtFile.Matches(html.Replace(@"\/", "/").Replace("\\\"", "\"")).Cast<Match>()
            .Select(match => ReadMediaLink(page, match.Groups["value"].Value)).Where(IsNewgroundsDelivery).Distinct();
        foreach (var asset in assets)
        {
            AddEGalleryFile(package, asset);
            package.Files.Last().SavedHttpHeaders = new Dictionary<string, string> { ["Referer"] = page.AbsoluteUri };
            BindFileToAccount(package.Files.Last(), account);
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<IReadOnlyList<Package>> DiscoverNewgrounds(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Newgrounds) || account != null && account.Provider != Newgrounds) return null;
        bool media = IsNewgroundsMedia(source);
        bool art = NewgroundsArtPath.IsMatch(source.AbsolutePath);
        bool profile = source.Host != Newgrounds && source.Host != NewgroundsOrigin.Host && NewgroundsProfile.IsMatch(source.AbsolutePath);
        if (!media && !art && !profile) return null;
        var jar = await OpenNewgrounds(account, token);
        if (art)
            return await DiscoverNewgroundsArt(source, destination, account, jar, token) is { } imagePackage ? new[] { imagePackage } : null;
        if (media)
            return await DiscoverNewgroundsTrack(source, destination, account, jar, token) is { } track ? new[] { track } : null;

        var origin = new Uri("https://" + source.Host + "/");
        var pending = new Uri(origin, source.AbsolutePath.TrimEnd('/') + "?page=1&isAjaxRequest=1");
        var visited = new HashSet<Uri>();
        var items = new HashSet<Uri>();
        var packages = new List<Package>();
        while (pending != null && pending.Host == origin.Host && visited.Add(pending))
        {
            token.ThrowIfCancellationRequested();
            var (page, html) = await ReadScopedMemberPage(origin, pending, jar, token, siteName: Newgrounds, headers: request =>
            {
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            });
            if (html == null) break;
            var data = html.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(html) : null;
            var years = Map(data, "items");
            var markup = years == null ? new[] { html } : years.Values.OfType<IList>().SelectMany(year => year.OfType<string>());
            foreach (string row in markup)
            {
                foreach (Match anchor in MirrorAnchors.Matches(row))
                {
                    var address = ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attrs"].Value, "href"));
                    if (!IsPostVideoAddress(address, Newgrounds) || !items.Add(address)) continue;
                    Package result = null;
                    if (NewgroundsArtPath.IsMatch(address.AbsolutePath))
                        result = await DiscoverNewgroundsArt(address, destination, account, jar, token);
                    else if (IsNewgroundsMedia(address))
                        result = await DiscoverNewgroundsTrack(address, destination, account, jar, token);
                    if (result != null) packages.Add(result);
                }
            }
            pending = string.IsNullOrWhiteSpace(Get(data, "load_more")) ? null : ReadMediaLink(page, Get(data, "url"));
        }
        return packages;
    }

    private async Task<Package> DiscoverNewgroundsTrack(Uri source, string destination, SavedAccount account, CookieContainer jar,
        CancellationToken token)
    {
        var (page, media, title, extension) = await ReadNewgroundsMedia(source, jar, token);
        if (media == null) return null;
        if (extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var stream = await DiscoverHlsPackage(page, media, title, destination, token, page);
            if (stream == null) return null;
            stream.Account = account;
            foreach (var file in stream.Files) BindFileToAccount(file, account);
            return stream;
        }
        var package = new Package { Source = source, Name = title, Destination = destination, Account = account };
        AddEGalleryFile(package, page, title + extension);
        BindFileToAccount(package.Files[0], account);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedNewgrounds(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != Newgrounds) return null;
        bool IsArt(Uri address) => IsPostVideoAddress(address, Newgrounds) && NewgroundsArtPath.IsMatch(address.AbsolutePath);
        var page = IsNewgroundsMedia(saved.Url) ? saved.Url : IsNewgroundsMedia(source) || IsArt(source) ? source : null;
        if (page == null) return null;
        var package = (await DiscoverNewgrounds(page, destination, account, token))?.SingleOrDefault();
        if (package == null) return null;
        if (IsArt(page))
        {
            var image = package.Files.SingleOrDefault(file => file.Url == saved.Url &&
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase));
            return await ProbeQueuedFile(saved, image,
                (file, range, cancellation) => OpenKFileDelivery(file, file.Url, range, cancellation, page), token, saved.Url);
        }
        if (package.Files.Any(file => file.Hls != null)) return MatchQueuedHlsVariant(saved, package);
        if (saved.Hls != null || saved.Dash != null) return null;
        return await ProbeQueuedFile(saved, package.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenNewgroundsFile(file, account, range, cancellation), token,
            !IsNewgroundsMedia(saved.Url) && IsNewgroundsDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<Uri> RenewNewgroundsPlaylist(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account?.Provider != Newgrounds)
            throw new IOException("Select the saved Newgrounds account.");
        var jar = await OpenNewgrounds(file.RequiresAccount ? account : null, token);
        var (_, media, _, _) = await ReadNewgroundsMedia(file.Url, jar, token);
        if (!IsNewgroundsDelivery(media) || !IsPlaylist(media))
            throw new IOException("Newgrounds did not renew its media playlist.");
        return media;
    }

    private async Task<HttpResponseMessage> OpenNewgroundsFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account?.Provider != Newgrounds)
            throw new IOException("Select the saved Newgrounds account.");
        var jar = await OpenNewgrounds(file.RequiresAccount ? account : null, token);
        var (page, media, _, _) = await ReadNewgroundsMedia(file.Url, jar, token);
        if (!IsNewgroundsDelivery(media)) throw new IOException("Newgrounds did not publish the selected media.");
        var response = await GetFollowing(media, token, (request, address) =>
        {
            if (!IsNewgroundsDelivery(address)) throw new InvalidDataException("Newgrounds redirected outside its media service.");
            request.Headers.Referrer = page;
            range(request, address);
        }, cookies: jar);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Newgrounds returned a page instead of the file.");
        }
        return response;
    }
}
