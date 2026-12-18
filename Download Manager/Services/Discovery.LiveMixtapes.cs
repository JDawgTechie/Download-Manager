using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string LiveMixtapes = "livemixtapes.com";
    private static readonly Uri MixtapesOrigin = new("https://www.livemixtapes.com/");
    private static readonly Uri MixtapesApi = new("https://api.livemixtapes.com/");
    private static readonly Uri MixtapesClub = new("https://club.livemixtapes.com/");
    private static readonly Regex MixtapesAlbums = new(@"\A/(?:download|mixtapes)/(?<id>[0-9]+)(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MixtapesSlug = new(@"\A/mixtape/(?<slug>[a-z0-9-]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MixtapesTrack = new(@"\A/play/(?<id>[0-9]+)(?:\.mp[34])?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MixtapesNextData = new(
        """<script\b[^>]*\bid\s*=\s*["']__NEXT_DATA__["'][^>]*>(?<json>.*?)</script>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex MixtapesBuildId = new("""["']buildId["']\s*:\s*["'](?<id>[a-z0-9_-]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string MixtapesTrackId(Uri address) => IsPostVideoAddress(address, LiveMixtapes) && address.Host == MixtapesClub.Host
        ? MixtapesTrack.Match(address.AbsolutePath).Groups["id"].Value : "";

    private static string MixtapesAlbumId(Uri address) => IsPostVideoAddress(address, LiveMixtapes)
        ? MixtapesAlbums.Match(address.AbsolutePath).Groups["id"].Value : "";

    private async Task<string> OpenMixtapesAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: LiveMixtapes } ||
            string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(account.Secret()))
            throw new IOException("Enter the LiveMixtapes account username and password.");
        var result = await PostKFileJson(MixtapesApi, "v3/auth/login", new Dictionary<string, object>
        {
            ["user"] = account.Name, ["pass"] = account.Secret()
        }, token);
        string bearer = Get(result, "access_token");
        var profile = Map(result, "user");
        if (bearer is not { Length: > 0 and <= 4096 } || !HttpToken68.IsMatch(bearer) || Number(profile, "id") == null)
            throw new IOException("LiveMixtapes did not accept the saved credentials.");
        account.EngineStatus = KFileTrue(profile, "premium") ? "Premium account" : "Signed in";
        return bearer;
    }

    private async Task<DownloadFile> ResolveQueuedLiveMixtapes(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || saved.RequiresAccount && account == null ||
            account != null && account.Provider != LiveMixtapes || saved.FileAccount?.Matches(account) == false) return null;
        var address = saved.Url;
        var track = MixtapesTrackId(address).Length > 0 ? address : MixtapesTrackId(source).Length > 0 ? source : null;
        if (track != null)
        {
            if (saved.RequiresAccount) return null;
            var songs = await DiscoverLiveMixtapes(track, destination, null, false, token);
            var song = songs?.Files.SingleOrDefault();
            if (song == null || FileNames.Category(saved.Name) != FileCategory.Audio) return null;
            song.Name = saved.Name;
            if (song.Size == saved.Size)
                return RestoreIdentifiedQueuedFile(saved, song, ReadQueuedChecksum(saved));
            return await ProbeQueuedFile(saved, song, (file, range, cancellation) => OpenMixtapesTrack(file.Url, range, cancellation), token);
        }

        bool IsAlbum(Uri page) => MixtapesAlbumId(page).Length > 0 ||
            IsPostVideoAddress(page, LiveMixtapes) && MixtapesSlug.IsMatch(page.AbsolutePath);
        var release = IsAlbum(address) ? address : IsAlbum(source) ? source : null;
        if (release == null) return null;
        var package = await DiscoverLiveMixtapes(release, destination, account, true, token);
        var candidates = package?.Files.Where(file => MixtapesAlbumId(file.Url).Length > 0 &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (candidates?.Length != 1 || candidates[0].RequiresAccount && account == null) return null;
        var current = candidates[0];
        current.RequiresAccount |= saved.RequiresAccount;
        current.FileAccount = account == null ? null : new DownloadAccount(account.Provider, account.Name);
        return await ProbeQueuedFile(saved, current,
            (file, range, cancellation) => OpenMixtapesFile(file, account, range, cancellation, allowBrowser: false), token);
    }

    private async Task<Package> DiscoverLiveMixtapes(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        bool shortUrl = IsPostVideoAddress(source, "livemixtap.es") && HostrCode.IsMatch(source.AbsolutePath);
        if (!shortUrl && !IsPostVideoAddress(source, LiveMixtapes) || account != null && account.Provider != LiveMixtapes) return null;
        var start = JPublicAddress(source);
        if (shortUrl)
        {
            using var response = await GetFollowing(start, token, (_, target) =>
            {
                if (target.Scheme != "https" || !IsPostVideoAddress(target, LiveMixtapes) && !IsPostVideoAddress(target, "livemixtap.es"))
                    throw new InvalidDataException("The short link redirected outside LiveMixtapes.");
            });
            if (!response.IsSuccessStatusCode) return null;
            start = response.RequestMessage.RequestUri;
        }

        string trackId = MixtapesTrackId(start);
        if (trackId.Length > 0)
        {
            using var response = await OpenMixtapesTrack(start, null, token, HttpMethod.Head);
            if (!response.IsSuccessStatusCode || !HasAnonymousAttachment(response) &&
                response.Content.Headers.ContentType?.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true) return null;
            var (_, name, size) = AnonymousAttachment(response);
            var single = new Package { Source = source, Name = name, Destination = destination };
            AddEGalleryFile(single, start, name, size);
            return single;
        }

        string albumId = MixtapesAlbumId(start);
        string slug = MixtapesSlug.Match(start.AbsolutePath).Groups["slug"].Value;
        if (albumId.Length == 0 && slug.Length == 0) return null;
        var (page, html) = await ReadPublicVideoPost(start, LiveMixtapes, token);
        if (html == null) return null;
        string title = EGalleryTitle(page, html);
        var package = new Package { Source = source, Destination = destination, Account = account, Name = title };
        if (slug.Length > 0 && expand)
        {
            string nextJson = MixtapesNextData.Match(html).Groups["json"].Value.Trim();
            var props = nextJson.StartsWith("{", StringComparison.Ordinal) ? Map(Parse(nextJson), "props") : null;
            var initial = Map(Map(props, "pageProps"), "initialMixtape");
            if (initial == null)
            {
                string build = MixtapesBuildId.Match(html).Groups["id"].Value;
                if (build.Length > 0)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(MixtapesOrigin,
                        "_next/data/" + build + "/mixtape/" + slug + ".json?slug=" + Uri.EscapeDataString(slug)));
                    request.Headers.Referrer = page;
                    using var response = await SendForHeaders(request, token);
                    if (response.IsSuccessStatusCode)
                    {
                        string json = await ReadText(response.Content, token);
                        if (json.TrimStart().StartsWith("{", StringComparison.Ordinal))
                            initial = Map(Map(Parse(json), "pageProps"), "initialMixtape");
                    }
                }
            }
            var data = Map(initial, "data");
            if (Number(data, "id") is { } id)
                albumId = id.ToString(CultureInfo.InvariantCulture);
            string name = Get(data, "title");
            string artist = Get(data, "artist");
            if (name is { Length: > 0 })
                package.Name = FileNames.Safe(string.IsNullOrWhiteSpace(artist) ? name : artist + " - " + name);
            int index = 0;
            foreach (var track in ArdObjects(Map(initial, "included"), "tracks"))
            {
                if (Number(track, "id") is not { } itemId) continue;
                string trackName = Get(track, "title") ?? itemId.ToString(CultureInfo.InvariantCulture);
                string trackArtist = Get(track, "artist");
                if (!string.IsNullOrWhiteSpace(trackArtist)) trackName = trackArtist + " - " + trackName;
                string label = (++index).ToString("00", CultureInfo.InvariantCulture) + ". " + trackName + ".mp3";
                AddEGalleryFile(package, new Uri(MixtapesClub, "play/" + itemId.ToString(CultureInfo.InvariantCulture)), label);
            }
        }
        if (albumId.Length > 0)
        {
            var album = new Uri(MixtapesOrigin, "download/" + albumId + (slug.Length == 0 ? "" : "/" + slug + ".html"));
            AddEGalleryFile(package, album, package.Name + ".zip");
            var file = package.Files.Last();
            file.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
            file.RequiresAccount = html.IndexOf("download-member-only", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        return package.Files.Count == 0 ? null : package;
    }

    private Task<HttpResponseMessage> OpenMixtapesTrack(Uri page, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        HttpMethod method = null) => GetFollowing(page, token, (request, address) =>
    {
        if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("The track redirected to an invalid address.");
        if (address.Host == page.Host) request.Headers.Referrer = MixtapesOrigin;
        range?.Invoke(request, address);
    }, method);

    private async Task<HttpResponseMessage> OpenMixtapesFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowBrowser = true)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account?.Provider != LiveMixtapes)
            throw new IOException("Select the saved LiveMixtapes account for this archive.");
        if (MixtapesTrackId(file.Url).Length > 0)
        {
            var response = await OpenMixtapesTrack(JPublicAddress(file.Url), range, token);
            if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
            {
                using (response) throw new IOException("LiveMixtapes returned a page instead of the track.");
            }
            return response;
        }
        string id = MixtapesAlbumId(file.Url);
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(file.Url), LiveMixtapes, token);
        Uri delivery = null;
        if (html != null && !ShareChallenge.IsMatch(html))
        {
            delivery = AlphaEpisodeAnchors.Matches(html).Cast<Match>().Select(match => match.Groups["attributes"].Value)
                .Where(attrs => JpgDownloadAttribute.IsMatch(attrs)).Select(attrs => ReadMediaLink(page, ReadHtmlAttribute(attrs, "href")))
                .FirstOrDefault(address => address != null && address != page && MixtapesAlbumId(address).Length == 0);
        }
        if (delivery == null && account?.Provider == LiveMixtapes)
        {
            string session = await OpenMixtapesAccount(account, token);
            var result = await PostKFileJson(MixtapesApi, "v3/mixtapes/" + id + "/download", new Dictionary<string, object>(), token, session,
                page ?? MixtapesOrigin);
            delivery = ReadMediaLink(page ?? MixtapesOrigin, Get(result, "download_url"));
        }
        if (delivery == null && allowBrowser && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page ?? file.Url, token);
            if (IsPublishedFileDelivery(selected) && selected != (page ?? file.Url) && MixtapesAlbumId(selected).Length == 0)
                delivery = selected;
        }
        if (delivery == null) throw new IOException("LiveMixtapes did not publish an album archive. Open the album in your browser to continue.");
        return await OpenKFileDelivery(file, delivery, range, token);
    }
}
