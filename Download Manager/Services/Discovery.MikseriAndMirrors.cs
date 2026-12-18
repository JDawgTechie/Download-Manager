using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Mikseri = "mikseri.net";
    private const string Milfzr = "milfzr.com";
    private static readonly HashSet<string> MightyShortHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "123link.pro", "123short.com", "2ck.cc", "2click.us", "2shorten.com", "2xs.io",
        "7r6.com", "adbilty.me", "adlink.guru", "adlinkcash.com", "almrf.com", "americansvsarabs.com",
        "arabdollar.com", "artiicle.xyz", "asrar-alrb7.com", "best-cpm.com", "best3link.com", "best5link.com",
        "bolssc.com", "caat.site", "cash4url.com", "cashat.net", "cashurl.win", "cepmuzikindir.me",
        "chrt.pw", "clik.pw", "clk.sh", "cll.press", "ctkings.com", "cu6.io",
        "cut-one.com", "cut-urls.com", "cut1.ga", "cutearn.ca", "cutpaid.com", "cutt.us.com",
        "cutwin.com", "cutwin.us", "donia2link.com", "earticale.xyz", "easy4earn.com", "eglink.info",
        "egypt-mix.com", "egyptiangy.net", "empir33.com", "empireshort.com", "encurta.net", "enrt.eu",
        "ex-foary.com", "exe.app", "exe.io", "exee.app", "exee.io", "exeo.app",
        "exep.app", "exey.io", "exeygo.com", "falpus.com", "fant1asy.com", "gamez-ar.com",
        "glory-link.com", "gram.im", "hoastie.com", "ibly.co", "icutit.ca", "iddeas.xyz",
        "idsly.bid", "idsly.net", "ier.ai", "igram.im", "iir.ai", "iir.la",
        "ilinkshort.com", "infothon.com", "itiurl.co", "janusnotes.com", "l.shortzzy.in", "linclik.com",
        "link-yz.com", "link-zero.com", "linkat4all.com", "linkawynet.xyz", "linksad.net", "linkshorty.com",
        "linkshrink.ca", "linktor.io", "lkky.co", "loadurl.com", "loopdiet.com", "mat3sports.com",
        "mealip.com", "mediumarticles.com", "met.bz", "mitly.us", "miui.space", "msms4.com",
        "nashr.online", "oei.la", "oii.la", "oke.io", "oko.sh", "paylink.pro",
        "payskip.org", "pnd.tl", "pwrpa.cc", "rapid-cut.com", "safelinku.com", "safelinku.net",
        "savircity.com", "sewrn.com", "short.pe", "shortadz.org", "shortawy.com", "shortearn.eu",
        "shorted4us.com", "shortenow.com", "shortit.ca", "shortli.net", "shortmony.com", "shortmony.me",
        "shorts-link.com", "shortyup.com", "shortzon.com", "shortzzy.com", "shortzzy.in", "shortzzy.link",
        "shrinkearn.com", "shrinkhere.xyz", "shrt10.com", "shrtz.me", "skip-url.me", "skip4all.com",
        "solo-link.com", "sougkniss.com", "srts.me", "techbeast.xyz", "techofaqs.com", "thefreech.com",
        "tmearn.com", "tmearn.net", "tny.so", "todaynewspk.win", "up4cash.com", "updatetribun.org",
        "uii.io", "szs.pw", "passgen.icu", "wordcounter.icu", "wordcount.im", "urlcero.com", "urlcero.us", "urlcloud.us", "urle.co", "viralhacks.net", "wealthh.xyz",
        "webo.one", "wi.cr", "wicr.me", "win4cut.com", "xpshort.com", "z2i.com",
        "za.gl", "zee.gl", "zlshorte.net", "zoom-link.com",
    };
    private static readonly Regex MightyShortCode = new(@"\A/(?:s/)?[A-Za-z0-9]+/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex MikseriArtist = new(@"\A/artists/(?:[^/]+(?:/[^/]+/[0-9]+)?/?)?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MikseriTrack = new(@"\A#dm-mikseri-track-(?<id>[0-9]{1,16})\z");
    private static readonly Regex MikseriTrackId = new(@"/[^/]+/[^/]+/(?<id>[0-9]{1,16})/?\z");
    private static readonly Regex MikseriArtistId = new(@"\.(?<id>[0-9]{1,16})/?\z");
    private static readonly Regex MikseriSongIds = new(
        """(?:sharelinks_|id=["']player-|/music/play\.php\?id=|name=["']song_id["']\s+value=["'])(?<id>[0-9]{1,16})\b""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MilfzrPath = new(@"\A/[a-z0-9%-]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MilfzrTitle = new(
        """<h1\b[^>]*class=["'][^"']*\bentry-title\b[^"']*["'][^>]*>(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MilfzrSources = new(
        """\bsources["']?\s*:\s*(?<list>\[[^\]]+\])""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MilfzrHeight = new(@"(?<height>[0-9]{3,4})p?\b", RegexOptions.IgnoreCase);

    private static bool IsMightyShortLink(Uri address)
    {
        if (!IsWeb(address) || !address.IsDefaultPort || address.UserInfo.Length != 0) return false;
        string host = address.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? address.Host.Substring(4) : address.Host;
        return MightyShortHosts.Contains(host) && MightyShortCode.IsMatch(address.AbsolutePath) &&
            address.AbsolutePath.Trim('/').ToLowerInvariant() is not
                ("login" or "register" or "signup" or "contact" or "privacy" or "terms" or "dashboard" or "api" or "s");
    }

    private async Task<Package> DiscoverMikseri(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Mikseri) || !MikseriArtist.IsMatch(source.AbsolutePath)) return null;
        Uri artistPage = JPublicAddress(source);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string track = MikseriTrackId.Match(source.AbsolutePath).Groups["id"].Value;
        if (track.Length > 0)
        {
            ids.Add(track);
        }
        else
        {
            string artist = MikseriArtistId.Match(source.AbsolutePath).Groups["id"].Value;
            if (artist.Length > 0) artistPage = new Uri("https://www.mikseri.net/artists/?id=" + artist);
            var (_, html) = await ReadPublicVideoPost(artistPage, Mikseri, token);
            if (html == null) return null;
            foreach (Match match in MikseriSongIds.Matches(html))
                ids.Add(match.Groups["id"].Value);
        }

        var package = new Package { Source = source, Name = "Mikseri", Destination = destination };
        foreach (string id in ids)
        {
            var (media, name, size) = await ReadMikseriSong(id, token);
            if (media == null) continue;
            var stable = new UriBuilder(artistPage) { Fragment = "dm-mikseri-track-" + id }.Uri;
            package.Files.Add(new DownloadFile
            {
                Name = name, Url = stable, Size = size, HasEstimatedSize = size.HasValue, Category = FileNames.Category(name)
            });
        }

        if (package.Files.Count == 1) package.Name = Path.GetFileNameWithoutExtension(package.Files[0].Name);
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<DownloadFile> ResolveQueuedMikseri(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool IsPage(Uri url) => IsPostVideoAddress(url, Mikseri) && MikseriArtist.IsMatch(url.AbsolutePath);
        var page = IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null) return null;
        string id = MikseriTrack.Match(page.Fragment).Groups["id"].Value;
        if (id.Length == 0) id = MikseriTrackId.Match(page.AbsolutePath).Groups["id"].Value;
        if (id.Length > 0)
        {
            var (media, name, _) = await ReadMikseriSong(id, token);
            if (media == null) return null;
            var address = new UriBuilder(page) { Fragment = "dm-mikseri-track-" + id }.Uri;
            var current = new DownloadFile { Url = address, Name = name, Category = FileNames.Category(name) };
            var expected = !IsPage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
            return await ProbeQueuedFile(saved, current, (file, range, cancellation) =>
                OpenKFileDelivery(file, media, range, cancellation, JPublicAddress(page)), token, expected);
        }

        if (IsPage(saved.Url) || !IsPublishedFileDelivery(saved.Url)) return null;
        var package = await DiscoverMikseri(page, destination, token);
        var matches = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches?.Length == 1 ? await ProbeQueuedFile(saved, matches[0], OpenMikseri, token, saved.Url) : null;
    }

    private async Task<(Uri Media, string Name, long? Size)> ReadMikseriSong(string id, CancellationToken token)
    {
        var endpoint = new Uri("https://www.mikseri.net/player/songlist.php?newsession=1&type=1&parameter=" + id);
        using var response = await GetFollowing(endpoint, token, (_, address) =>
        {
            if (address.Scheme != "https" || !IsPostVideoAddress(address, Mikseri))
                throw new IOException("Mikseri redirected outside its music service.");
        });
        if (!response.IsSuccessStatusCode) return default;
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync();
            using var reader = XmlReader.Create(stream,
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 256 * 1024 });
            var fields = XDocument.Load(reader).Descendants().ToLookup(element => element.Name.LocalName);
            string Field(string name) => fields[name].FirstOrDefault()?.Value.Trim() ?? "";
            var media = ReadMediaLink(endpoint, Field("SongUrl"));
            string title = Field("SongName");
            long? size = int.TryParse(Field("Minutes"), out int minutes) && minutes is >= 0 and <= 10000 &&
                int.TryParse(Field("Seconds"), out int seconds) && seconds is >= 0 and < 60 &&
                int.TryParse(Field("BitRate"), out int rate) && rate is > 0 and <= 10000
                    ? (minutes * 60L + seconds) * rate * 128 : null;
            return (media, FileNames.Safe(id + (title.Length == 0 ? "" : "." + title) + ".mp3"), size);
        }
        catch (XmlException)
        {
            return default;
        }
    }

    private async Task<HttpResponseMessage> OpenMikseri(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (media, _, _) = await ReadMikseriSong(MikseriTrack.Match(file.Url.Fragment).Groups["id"].Value, token);
        if (media == null) throw new IOException("Mikseri did not renew the audio.");
        return await OpenKFileDelivery(file, media, range, token, JPublicAddress(file.Url));
    }

    private static bool IsMilfzr(Uri address) => IsPostVideoAddress(address, Milfzr) &&
        (MilfzrPath.IsMatch(address.AbsolutePath) || address.AbsolutePath == "/" &&
            Regex.IsMatch(address.Query, @"(?:^\?|&)p=[0-9]+(?:&|\z)"));

    private async Task<(Uri Page, Uri Media, string Title)> ReadMilfzr(Uri source, CancellationToken token)
    {
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Milfzr, token);
        if (html == null || !IsMilfzr(page)) return default;
        string sources = MilfzrSources.Match(html).Groups["list"].Value;
        var media = ArdObjects(sources.Length > 0 ? Parse("{\"sources\":" + sources + "}") : null, "sources")
            .Select(entry => (Address: ReadMediaLink(page, Get(entry, "file")), Height: MilfzrHeight.Match(Get(entry, "label") ?? "")))
            .Where(entry => entry.Address != null)
            .OrderByDescending(entry => int.TryParse(entry.Height.Groups["height"].Value, out int height) ? height : 0)
            .Select(entry => entry.Address).FirstOrDefault() ??
            ReadMediaLink(page, ManHubSource.Match(html).Groups["url"].Value) ?? HPublishedVideo(page, html).FirstOrDefault();
        string title = FilePageValue(MilfzrTitle, html);
        return (page, media, title.Length == 0 ? EGalleryTitle(page, html) : FileNames.Safe(title));
    }

    private async Task<Package> DiscoverMilfzr(Uri source, string destination, CancellationToken token)
    {
        if (!IsMilfzr(source)) return null;
        var (page, media, title) = await ReadMilfzr(source, token);
        if (media == null) return null;
        string suffix = FileNames.Extension(media.AbsolutePath).ToLowerInvariant();
        if (suffix == ".m3u8") return await DiscoverHlsPackage(page, media, title, destination, token, page);
        var package = new Package { Source = source, Name = title, Destination = destination };
        AddEGalleryFile(package, page, title + (suffix == ".flv" ? suffix : ".mp4"));
        return package;
    }

    private async Task<HttpResponseMessage> OpenMilfzr(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var (page, media, _) = await ReadMilfzr(file.Url, token);
        if (media == null) throw new IOException("The video site did not renew the file.");
        return await OpenKFileDelivery(file, media, range, token, page);
    }

    private static readonly Regex MirrorAceRoute = new(@"\A/m/[a-z0-9]+(?:/[0-9]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MirroredRoute = new(@"\A/(?:multilinks/[a-z0-9]+|(?:files/)?[a-z0-9]{8}|download\.php)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MirroredId = new(@"(?:[?&]uid=|/)(?<id>[a-z0-9]{8})(?:[&/]|$)", RegexOptions.IgnoreCase);
    private static readonly Regex MirrorAnchors = new(
        """<a\b(?<attrs>[^>]*)>(?<label>[\s\S]*?)</a\s*>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MirrorChallenge = new(
        """(?:class=["'][^"']*(?:g-recaptcha|h-captcha)|data-sitekey\s*=)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MirrorStage = new(@"\A/(?:download|mstats?|mirstats?|getlink|downlink)\.php\z", RegexOptions.IgnoreCase);

    private static bool IsMirrorAce(Uri address) => IsPostVideoAddress(address, "mirrorace.com") || IsPostVideoAddress(address, "mirrorace.org");

    private static bool IsMirrored(Uri address) => IsPostVideoAddress(address, "mirrored.to") ||
        IsPostVideoAddress(address, "mirrorcreator.com") || IsPostVideoAddress(address, "mir.cr");

    private async Task<IReadOnlyList<Package>> DiscoverMirrorLinks(Uri source, string destination, CancellationToken token)
    {
        bool ace = IsMirrorAce(source);
        if (ace ? !MirrorAceRoute.IsMatch(source.AbsolutePath) : !IsMirrored(source) || !MirroredRoute.IsMatch(source.AbsolutePath))
            return null;
        string id = !ace && !source.AbsolutePath.StartsWith("/multilinks/", StringComparison.OrdinalIgnoreCase)
            ? MirroredId.Match(source.PathAndQuery).Groups["id"].Value : "";
        if (!ace && source.AbsolutePath == "/download.php" && id.Length == 0) return null;
        Uri entry = id.Length > 0 ? new Uri("https://www.mirrored.to/download.php?uid=" + id) : JPublicAddress(source);
        var pending = new Queue<Uri>();
        var visited = new HashSet<Uri>();
        var targets = new HashSet<Uri>();
        var cookies = new CookieContainer();
        pending.Enqueue(entry);
        while (pending.Count > 0 && visited.Count < 48)
        {
            var page = pending.Dequeue();
            if (!visited.Add(page)) continue;
            using var request = new HttpRequestMessage(HttpMethod.Get, page);
            if (page.Host == entry.Host) request.Headers.Referrer = entry;
            string header = cookies.GetCookieHeader(page);
            if (header.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", header);
            using var response = await SendForHeaders(request, token);
            if (response.Headers.TryGetValues("Set-Cookie", out var updates))
                foreach (string update in updates)
                    try { cookies.SetCookies(page, update); }
                    catch (CookieException) { }
            if (response.Headers.Location is { } redirect &&
                (int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var next = ReadMediaLink(page, redirect.OriginalString);
                if (next != null)
                {
                    if (ace ? IsMirrorAce(next) : IsMirrored(next)) pending.Enqueue(next);
                    else targets.Add(next);
                }
                continue;
            }

            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") continue;
            string html = await ReadText(response.Content, token);
            foreach (Match match in MirrorAnchors.Matches(html))
            {
                string attributes = match.Groups["attrs"].Value;
                var next = ReadMediaLink(page, ReadHtmlAttribute(attributes, "href"));
                if (next == null || next == page) continue;
                if (ace ? IsMirrorAce(next) : IsMirrored(next))
                {
                    if (ace ? MirrorAceRoute.IsMatch(next.AbsolutePath) && next.Query.StartsWith("?t=", StringComparison.Ordinal) :
                        MirroredRoute.IsMatch(next.AbsolutePath) || MirrorStage.IsMatch(next.AbsolutePath))
                        pending.Enqueue(next);
                    continue;
                }
                string label = Regex.Replace(match.Groups["label"].Value, "<[^>]*>", "").Trim();
                if (ace ? ReadHtmlAttribute(attributes, "class").StartsWith("uk-button", StringComparison.OrdinalIgnoreCase) &&
                    Regex.IsMatch(next.Query, @"(?:^\?|&)k=[^&]+") :
                    ReadHtmlAttribute(attributes, "target").Equals("_blank", StringComparison.OrdinalIgnoreCase) &&
                    Regex.IsMatch(label, @"\b(?:download|mirror|link)\b", RegexOptions.IgnoreCase))
                    targets.Add(next);
            }

            if (targets.Count == 0 && MirrorChallenge.IsMatch(html) && RequestBrowserLink != null)
            {
                var resolved = await RequestBrowserLink(page, token);
                if (IsDebridPublicLink(resolved.Address) && !IsMirrorAce(resolved.Address) && !IsMirrored(resolved.Address))
                    targets.Add(resolved.Address);
            }
        }

        return targets.Count == 0 ? null : await DiscoverBundleTargets(targets, destination, token);
    }
}
