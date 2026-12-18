using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string GloriaTv = "gloria.tv";
    private static readonly Uri GloriaOrigin = new("https://gloria.tv/");
    private static readonly Regex GloriaPath = new(@"\A/(?:media|video|post|share)/(?<value>[a-z0-9]{1,120})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GloriaSession = new("""(?:\b(?:href|action)\s*=\s*["'][^"']*(?:/logout|[?&]signout\b)|\b(?:signin|login)\s*:\s*false\b)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GloriaMedia = new("""["'](?<url>https?://[a-z0-9.-]+\.gloria\.tv/[^"'\s<>]*?/mediafile[^"'\s<>]*)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GloriaAudio = new("""\b(?<type>mp3|m4a|src)\s*:\s*["'](?<url>https?://[^"'\s<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GloriaResolution = new(@"\b[0-9]{2,4}x[0-9]{2,4}\b", RegexOptions.IgnoreCase);
    private static readonly Regex GloriaSize = new(@"\b(?<value>[0-9]+(?:[.,][0-9]+)?\s*(?:MB|GB|M|G))\b", RegexOptions.IgnoreCase);

    private async Task<CookieContainer> OpenGloriaAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: GloriaTv }) throw new IOException("Select an enabled Gloria.tv account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the Gloria.tv password or browser session cookies.");
        var jar = new CookieContainer();
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, GloriaOrigin, secret, GloriaTv);
        else
        {
            var fields = new Dictionary<string, string> { ["signin"] = "", ["username"] = account.Name, ["password"] = secret };
            await ReadScopedMemberPage(GloriaOrigin, GloriaOrigin, jar, token, fields, "Gloria.tv");
        }
        var (_, profile) = await ReadScopedMemberPage(GloriaOrigin, GloriaOrigin, jar, token, siteName: "Gloria.tv");
        if (!GloriaSession.IsMatch(profile) && !MemberLogoutLink.IsMatch(profile))
            throw new IOException("Gloria.tv did not confirm the saved account.");
        account.EngineStatus = "Signed in";
        account.EngineUnlimitedTraffic = true;
        return jar;
    }

    private async Task<IReadOnlyList<Package>> DiscoverGloria(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, GloriaTv) || account != null && (!account.Enabled || account.Provider != GloriaTv)) return null;
        string id = FilePageValue(GloriaPath, source.AbsolutePath);
        if (id.Length == 0) return null;
        var start = new Uri(GloriaOrigin, source.PathAndQuery);
        var jar = account == null ? new CookieContainer() : await OpenGloriaAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(GloriaOrigin, start, jar, token, siteName: "Gloria.tv");
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html), Account = account };
        var output = new List<Package>();
        var seen = new HashSet<Uri>();
        bool mediaPage = GloriaPath.IsMatch(page.AbsolutePath);
        if (!mediaPage) return null;
        string raw = WebUtility.HtmlDecode(html).Replace(@"\/", "/").Replace(@"\'", "'");
        foreach (Match match in GloriaMedia.Matches(raw))
            Add(match.Groups["url"].Value, "mp4");
        foreach (Match tag in GelbooruSource.Matches(html))
        {
            string attrs = tag.Groups["attrs"].Value;
            var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "src"));
            if (address == null) continue;
            string ext = FileNames.Extension(address.AbsolutePath).TrimStart('.');
            if (ext is "mp4" or "webm" or "mp3" or "m4a") Add(address.AbsoluteUri, ext);
            else if (ext == "m3u8" && account == null && IsHost(address, GloriaTv) && seen.Add(address))
            {
                var playlist = await DiscoverHlsPackage(page, address, package.Name, destination, token);
                if (playlist != null) output.Add(playlist);
            }
        }
        foreach (Match audio in GloriaAudio.Matches(raw))
        {
            string type = audio.Groups["type"].Value.ToLowerInvariant();
            Add(audio.Groups["url"].Value, type == "src" ? "mp3" : type);
        }

        if (account != null)
        {
            var options = new Uri(GloriaOrigin, "?media=" + id + "&mission=download&language=KiaLEJq2fBR&particular=");
            var (_, menu) = await ReadScopedMemberPage(GloriaOrigin, options, jar, token, siteName: "Gloria.tv");
            foreach (Match link in AlphaEpisodeAnchors.Matches(menu))
            {
                string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
                var address = ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (address != null && label.IndexOf("Download", StringComparison.OrdinalIgnoreCase) >= 0)
                    Add(address.AbsoluteUri, label.IndexOf("audio", StringComparison.OrdinalIgnoreCase) >= 0 ? "mp3" : "mp4",
                        GloriaResolution.Match(label).Value, ParseDataHuSize(FilePageValue(GloriaSize, label)));
            }
        }
        if (package.Files.Count != 0) output.Insert(0, package);
        return output.Count == 0 ? null : output;

        void Add(string rawAddress, string extension, string label = null, long? size = null)
        {
            if (!Uri.TryCreate(page, rawAddress, out var address) || !IsPostVideoAddress(address, GloriaTv)) return;
            var secure = new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            if (!seen.Add(secure)) return;
            if (string.IsNullOrEmpty(label)) label = (package.Files.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            AddEGalleryFile(package, secure, package.Name + " - " + label + "." + extension, size);
            var file = package.Files.Last();
            file.FFilePage = new PublishedFilePage(GloriaTv, start, account?.Name, null);
            file.RequiresAccount = account != null;
        }
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveGloria(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(file.Url, GloriaTv) || !GloriaPath.IsMatch(file.FFilePage.Page.AbsolutePath)) return default;
        return (file.Url, account == null ? null : await OpenGloriaAccount(account, token));
    }
}
