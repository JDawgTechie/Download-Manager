using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string HulkShare = "hulkshare.com";
    private static readonly Uri HulkOrigin = new("https://www.hulkshare.com/");
    private static readonly Regex HulkFile = new(@"\A/(?:dl/)?(?<value>[a-z0-9]{12})(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HulkSong = new(@"\A/playlistsong/(?<value>[0-9]{1,18})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HulkPlaylist = new(@"\A/playlist/[0-9]{1,18}(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HulkProfile = new(@"\A/[a-z0-9_-]{2,150}(?:/[a-z0-9_-]{1,150})?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex HulkId = new(@"\A[a-z0-9]{12}\z", RegexOptions.IgnoreCase);
    private static readonly Regex HulkLongLink = new("""\blongLink\s*=\s*["'](?<value>https?://[^"'<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HulkProfileId = new(@"\?uid=(?<value>[0-9]{1,18})\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HulkTrackCount = new(@">All Music\s*<i>\s*(?<value>[0-9]{1,9})", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HulkTrackCode = new("""\bid\s*=\s*["']filecode-(?<value>[a-z0-9]{12})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HulkPlayer = new("""\bid\s*=\s*["']hsPlayer[^"']+["'][^>]*\brel\s*=\s*["'](?<value>[0-9, ]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex HulkDelivery = new("""["'](?<value>https://[^"'<> ]+?/(?:d|download)/[^"'<> ]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsHulkShare(Uri address) => IsPostVideoAddress(address, HulkShare) || IsPostVideoAddress(address, "hu.lk") ||
        IsPostVideoAddress(address, "hulksharedecrypted.com");

    private async Task<CookieContainer> OpenHulkAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: HulkShare }) throw new IOException("Select an enabled HulkShare account.");
        var jar = new CookieContainer();
        string password = account.Secret();
        if (string.IsNullOrEmpty(password)) throw new IOException("Enter a HulkShare password or browser session cookies.");
        if (IsAbbyWintersCookie(password) || password.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, HulkOrigin, password, HulkShare);
        else
            await ReadScopedMemberPage(HulkOrigin, new Uri(HulkOrigin, "ajax/login.php"), jar, token,
                new Dictionary<string, string>
                {
                    ["simple"] = "1", ["autologin"] = "1", ["username"] = account.Name, ["password"] = password
                }, HulkShare, request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
        var (_, profile) = await ReadScopedMemberPage(HulkOrigin, HulkOrigin, jar, token, siteName: HulkShare);
        if (jar.GetCookies(HulkOrigin)["xfss"] == null ||
            !(profile.IndexOf("logout", StringComparison.OrdinalIgnoreCase) >= 0 || jar.GetCookies(HulkOrigin)["hsrememberme"] != null))
            throw new IOException("HulkShare did not accept the saved account.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverHulkShare(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsHulkShare(source) || account != null && account.Provider != HulkShare) return null;
        var start = new Uri(HulkOrigin, source.PathAndQuery);
        var jar = account == null ? new CookieContainer() : await OpenHulkAccount(account, token);
        string id = FilePageValue(HulkFile, start.AbsolutePath);
        string playlistSong = FilePageValue(HulkSong, start.AbsolutePath);
        if (id.Length == 0 && playlistSong.Length > 0) id = await ResolveHulkSong(playlistSong, jar, token);
        if (id.Length != 0) start = new Uri(HulkOrigin, id);
        else if (!expand || !HulkPlaylist.IsMatch(start.AbsolutePath) && !HulkProfile.IsMatch(start.AbsolutePath)) return null;
        var (page, html) = await ReadScopedMemberPage(HulkOrigin, start, jar, token, siteName: HulkShare);
        if (html.IndexOf("doesn't allow downloading", StringComparison.OrdinalIgnoreCase) >= 0) return null;
        string title = EGalleryTitle(page, html);
        var package = new Package { Source = source, Destination = destination, Name = title, Account = account };
        if (id.Length > 0)
        {
            AddTrack(page, title);
            return package;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var longLink = ReadMediaLink(page, FilePageValue(HulkLongLink, html));
        if (IsHulkShare(longLink)) AddCode(FilePageValue(HulkFile, longLink.AbsolutePath));
        foreach (string song in FilePageValue(HulkPlayer, html).Split(','))
        {
            string track = song.Trim();
            if (!Regex.IsMatch(track, @"\A[0-9]{1,18}\z")) continue;
            if (seen.Add("playlist:" + track)) AddTrack(new Uri(HulkOrigin, "playlistsong/" + track), title + " " + track);
        }
        AddArtistTracks(html);
        string userId = FilePageValue(HulkProfileId, html);
        if (userId.Length != 0 && int.TryParse(FilePageValue(HulkTrackCount, html), out int count))
        {
            for (int number = 2; number <= 100 && (number - 1) * 25 < count; number++)
            {
                var endpoint = new Uri(HulkOrigin, "userPublic.php");
                var (_, metadata) = await ReadScopedMemberPage(HulkOrigin, endpoint, jar, token, new Dictionary<string, string>
                {
                    ["ajax_pagination"] = "1", ["uid"] = userId, ["page"] = number.ToString(), ["fav"] = "0", ["isvid"] = "0",
                    ["fld_id"] = "0", ["per_page"] = "25", ["up"] = "0", ["is_following"] = "1", ["type"] = "music",
                    ["last_create_from_previous_list"] = ""
                }, HulkShare, request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
                if (metadata.TrimStart().StartsWith("{", StringComparison.Ordinal)) metadata = Get(Parse(metadata), "html") ?? "";
                int before = package.Files.Count;
                AddArtistTracks(metadata);
                if (package.Files.Count == before) break;
            }
        }
        return package.Files.Count == 0 ? null : package;

        void AddArtistTracks(string markup)
        {
            foreach (Match match in HulkTrackCode.Matches(markup)) AddCode(match.Groups["value"].Value);
        }

        void AddCode(string code)
        {
            if (HulkId.IsMatch(code) && seen.Add(code)) AddTrack(new Uri(HulkOrigin, code), code);
        }

        void AddTrack(Uri link, string name)
        {
            if (FileNames.Extension(name).Length == 0) name += ".mp3";
            AddEGalleryFile(package, link, name);
            var file = package.Files.Last();
            file.FFilePage = new PublishedFilePage(HulkShare, link, account?.Name, null);
            file.RequiresAccount = account != null;
            file.HttpPolicy = new SavedHttpPolicy(true, account != null, 0, MaximumChunks: account == null ? 1 : 0);
        }
    }

    private async Task<string> ResolveHulkSong(string track, CookieContainer jar, CancellationToken token)
    {
        var endpoint = new Uri(HulkOrigin, "mp3PlayerScripts/flConfig_hsPlayerLight.php?id=" + track + "&playlist=1");
        var (_, xml) = await ReadScopedMemberPage(HulkOrigin, endpoint, jar, token, new Dictionary<string, string>(), HulkShare,
            request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
        return Regex.Match(xml, @"hulkshare\.com/dl/([a-z0-9]{12})", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)).Groups[1].Value;
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveHulkShare(Uri source, SavedAccount account, CancellationToken token)
    {
        var jar = account == null ? new CookieContainer() : await OpenHulkAccount(account, token);
        string id = FilePageValue(HulkFile, source.AbsolutePath);
        if (id.Length == 0 && FilePageValue(HulkSong, source.AbsolutePath) is { Length: > 0 } song)
            id = await ResolveHulkSong(song, jar, token);
        if (!HulkId.IsMatch(id)) return (null, jar);
        var (page, html) = await ReadScopedMemberPage(HulkOrigin, new Uri(HulkOrigin, id), jar, token, siteName: HulkShare);
        if (html.IndexOf("doesn't allow downloading", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new IOException("The HulkShare uploader has disabled downloads.");
        var link = ReadMediaLink(page, FilePageValue(HulkDelivery, html));
        foreach (Match item in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = item.Groups["attributes"].Value;
            string label = AlphaMarkupTags.Replace(item.Groups["label"].Value, "").Trim();
            if (label.Equals("Download", StringComparison.OrdinalIgnoreCase) || ReadHtmlAttribute(attrs, "class").IndexOf("bigDownloadBtn", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                if (address != null && address != page && !HulkFile.IsMatch(address.AbsolutePath)) link = address;
                if (link != null) break;
            }
        }
        if (link != null) return (link, jar);
        string json = new JavaScriptSerializer().Serialize(new
        {
            header = new { clientRevision = 1.3m, system = "Windows", userId = "" },
            function = "file", parameters = new { fileCode = new[] { id } }
        });
        var endpoint = new Uri(HulkOrigin, "api.php?q=" + Uri.EscapeDataString(json));
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        string cookie = jar.GetCookieHeader(endpoint);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await SendForHeaders(request, token);
        return ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location ?
            ReadMediaLink(endpoint, location.OriginalString) : null, jar);
    }
}
