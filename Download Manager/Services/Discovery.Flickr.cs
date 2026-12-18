using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Flickr = "flickr.com";
    private static readonly Uri FlickrOrigin = new("https://www.flickr.com/");
    private static readonly Regex FlickrPhoto = new(@"\A/photos/[^/]+/(?<id>[0-9]{1,20})(?:/sizes/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FlickrCollection = new(@"\A/photos/[^/]+(?:/(?:albums|sets|galleries|favorites)(?:/[0-9]{1,20})?)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FlickrShort = new(@"\A/(?:p|s)/[a-zA-Z0-9]{1,24}/?\z");
    private static readonly Regex FlickrTags = new(@"<(?:meta|img|source|a|link)\b(?<attrs>[^>]+)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FlickrSizeAsset = new("""["'](?:url|source|downloadUrl|contentUrl)["']\s*:\s*["'](?<url>https?://[^"'\s<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FlickrSessionState = new("""(?:[?&](?:logout|signout)=|/(?:logout|signout)(?:[/"'?]|$)|["']isSignedIn["']\s*:\s*true)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsFlickrAsset(Uri address) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (IsHost(address, "staticflickr.com") || IsHost(address, "static.flickr.com") || IsHost(address, "live.staticflickr.com"));

    private async Task<CookieContainer> OpenFlickrSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Flickr }) throw new IOException("Select an enabled Flickr account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret) || !IsAbbyWintersCookie(secret) && !secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            throw new IOException("Sign in to Flickr in your browser and enter the session cookies.");
        var jar = new CookieContainer();
        ImportTakefileSession(jar, FlickrOrigin, secret, Flickr);
        var (_, html) = await ReadScopedMemberPage(FlickrOrigin, new Uri(FlickrOrigin, "photos/me/"), jar, token, siteName: Flickr);
        if (!FlickrSessionState.IsMatch(html)) throw new IOException("Flickr did not confirm the saved session.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<IReadOnlyList<Package>> DiscoverFlickr(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (account != null && (account.Provider != Flickr || !account.Enabled)) return null;
        if (IsPostVideoAddress(source, "flic.kr") && FlickrShort.IsMatch(source.AbsolutePath))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri);
            using var response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } link ||
                !Uri.TryCreate(source, link, out source) || !IsPostVideoAddress(source, Flickr)) return null;
        }
        if (!IsPostVideoAddress(source, Flickr)) return null;
        bool individual = FlickrPhoto.IsMatch(source.AbsolutePath);
        if (!individual && (!expand || !FlickrCollection.IsMatch(source.AbsolutePath))) return null;

        var start = new Uri(FlickrOrigin, source.PathAndQuery);
        var jar = account == null ? new CookieContainer() : await OpenFlickrSession(account, token);
        var (page, html) = await ReadScopedMemberPage(FlickrOrigin, start, jar, token, siteName: Flickr);
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html), Account = account };
        if (individual)
        {
            AddPhoto(page, html);
            return package.Files.Count == 0 ? null : new[] { package };
        }
        var visited = new HashSet<Uri>();
        var discovered = new HashSet<string>(StringComparer.Ordinal);
        for (int step = 0; step < 100 && visited.Add(page); step++)
        {
            Uri next = null;
            foreach (Match element in FlickrTags.Matches(html))
            {
                string attrs = element.Groups["attrs"].Value;
                var link = PublicPostMediaLink(page, ReadHtmlAttribute(attrs, "href"), Flickr);
                if (link == null || !IsTakefileOrigin(FlickrOrigin, link)) continue;
                var photo = FlickrPhoto.Match(link.AbsolutePath);
                if (photo.Success)
                {
                    if (discovered.Count >= 4000 || !discovered.Add(photo.Groups["id"].Value)) continue;
                    var (entry, photoHtml) = await ReadScopedMemberPage(FlickrOrigin, link, jar, token, siteName: Flickr);
                    AddPhoto(entry, photoHtml);
                }
                else if (!visited.Contains(link) && ReadHtmlAttribute(attrs, "rel").Equals("next", StringComparison.OrdinalIgnoreCase) &&
                    (FlickrCollection.IsMatch(link.AbsolutePath) || link.AbsolutePath.StartsWith(start.AbsolutePath.TrimEnd('/') + "/page", StringComparison.OrdinalIgnoreCase)))
                    next = link;
            }
            if (next == null) break;
            (page, html) = await ReadScopedMemberPage(FlickrOrigin, next, jar, token, siteName: Flickr);
        }
        return package.Files.Count == 0 ? null : new[] { package };

        void AddPhoto(Uri address, string markup)
        {
            var media = FindFlickrImage(address, markup);
            if (media == null) return;
            string extension = FileNames.Extension(media.AbsolutePath);
            string title = WebUtility.HtmlDecode(PostVideoTitle.Match(markup).Groups["title"].Value).Trim();
            if (title.EndsWith(" | Flickr", StringComparison.OrdinalIgnoreCase)) title = title.Substring(0, title.Length - 9).Trim();
            if (title.Length == 0) title = EGalleryTitle(address, markup);
            AddEGalleryFile(package, address, title + (extension.Length == 0 ? ".jpg" : extension));
            var file = package.Files[package.Files.Count - 1];
            file.FFilePage = new PublishedFilePage(Flickr, address, account?.Name, null);
            file.RequiresAccount = account != null;
            file.HttpPolicy = new SavedHttpPolicy(true, true, 250);
        }
    }

    private static Uri FindFlickrImage(Uri page, string html)
    {
        string id = FlickrPhoto.Match(page.AbsolutePath).Groups["id"].Value;
        if (id.Length == 0) return null;
        var candidates = new HashSet<Uri>();
        foreach (Match tag in FlickrTags.Matches(html))
        {
            string attrs = tag.Groups["attrs"].Value;
            string property = ReadHtmlAttribute(attrs, "property");
            if (property is "og:image" or "og:image:secure_url" or "og:video" or "og:video:secure_url")
            {
                Add(ReadHtmlAttribute(attrs, "content"), true);
                continue;
            }
            if (ReadHtmlAttribute(attrs, "rel") is "image_src") Add(ReadHtmlAttribute(attrs, "href"), true);
        }
        foreach (Match match in FlickrSizeAsset.Matches(html.Replace(@"\/", "/")))
            Add(match.Groups["url"].Value, false);
        return candidates.OrderByDescending(Score).FirstOrDefault();

        void Add(string raw, bool primary)
        {
            if (!Uri.TryCreate(page, WebUtility.HtmlDecode(raw), out var image) || !IsFlickrAsset(image)) return;
            if (!primary && !Uri.UnescapeDataString(image.Segments.Last()).StartsWith(id + "_", StringComparison.Ordinal)) return;
            candidates.Add(image);
        }

        static int Score(Uri delivery)
        {
            string extension = FileNames.Extension(delivery.AbsolutePath).ToLowerInvariant();
            if (extension == ".mp4") return 20;
            string filename = delivery.Segments.Last();
            return Regex.Match(filename, @"_(?<size>[a-z0-9]+)\.[a-z0-9]+$", RegexOptions.IgnoreCase).Groups["size"].Value switch
            {
                "o" => 19, "6k" => 18, "5k" => 17, "4k" => 16, "3k" => 15, "k" => 14, "h" => 13, "b" => 12,
                "c" => 11, "z" => 10, "m" => 4, "t" => 3, "s" => 2, _ => 8
            };
        }
    }

    private async Task<Uri> ResolveFlickr(Uri page, SavedAccount account, CancellationToken token)
    {
        if (!IsTakefileOrigin(FlickrOrigin, page) || !FlickrPhoto.IsMatch(page.AbsolutePath)) return null;
        var jar = account == null ? new CookieContainer() : await OpenFlickrSession(account, token);
        var (address, html) = await ReadScopedMemberPage(FlickrOrigin, page, jar, token, siteName: Flickr);
        return FindFlickrImage(address, html);
    }
}
